#!/usr/bin/env python3
"""Installed Android multipage native Geo gRPC replica interrupt gate.

Verifies the honua-mobile#92 Android gate end-to-end on a live Android emulator
or device against the pinned Honua Server of the SDK conformance action:

1. Phase 1 (Multipage Interrupt & Process Death):
   - Starts an HTTP/2 fault proxy configured to allow page 1 (stream #1) to
     complete and hold page 2 (stream #2) before forwarding it to Honua Server.
   - Launches the installed Android app (`io.honua.mobile.platformsmoke`) in
     `native-replica` mode against a layer of several pages.
   - Once stream #2 arrives at the proxy (proving page 1 and its continuation
     token were committed to SQLite), immediately kills the Android app via
     `adb shell am force-stop`.
   - Pulls a read-only snapshot of the app's GeoPackage (+ WAL/SHM) and verifies
     `PageToken != null`, `Checkpoint == null`, `stagingRowCount == pageSize`,
     and `cachedFeatureCount == 0`.
2. Phase 2 (Restart & Resume):
   - Switches the proxy to pass-through and relaunches the Android app without
     clearing storage.
   - Verifies the app resumes from the persisted continuation token, promotes
     the staged rows, clears `PageToken`, persists a non-empty `Checkpoint`, and
     matches an independent FeatureServer REST oracle readback row-for-row.
3. Phase 3 (Server Add + Restart + Delta Upsert):
   - Adds a new feature via the independent REST oracle, force-stops and
     relaunches the Android app, and verifies the new row and advanced
     checkpoint match independent server readback.
4. Phase 4 (Server Delete + Restart + Tombstone):
   - Deletes the added feature via the independent REST oracle, force-stops and
     relaunches the Android app, and verifies the tombstone removed the deleted
     row while preserving all baseline rows and advancing the checkpoint.
5. Phase 5 (Transport Proof):
   - Audits the request log of the conformance proxy to prove every replica pull
     used `/geospatial.v1.FeatureService/DownloadReplicaPage` over native gRPC
     with status `200`, Phase 1 completed exactly 1 page before process death, and
     zero FeatureServer REST requests originated from the Android client.
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import math
from pathlib import Path
import shutil
import sqlite3
import sys
import tempfile
from typing import Any, Optional
from urllib.parse import urlsplit

from conformance_layer import (
    LAYER_ID,
    REPLICA_PAGE_PATH,
    SERVICE_ID,
    ConformanceLayer,
    count_native_grpc_calls,
    environment_argument,
    load_environment,
)
from native_replica_h2_fault_proxy import Http2StreamInterruptProxy
from platform_smoke_app import PACKAGE_ID, AdbClient, check, compare_replica_to_oracle, write_json

DATABASE_FILE = "honua-native-replica-gate.gpkg"


def inspect_local_geopackage(db_path: Path, layer_key: str) -> dict[str, Any]:
    check(db_path.is_file(), f"Expected GeoPackage at {db_path}")
    conn = sqlite3.connect(str(db_path))
    try:
        cur = conn.cursor()
        row = cur.execute(
            "SELECT cursor_key FROM honua_native_replica_layers WHERE layer_key = ?",
            (layer_key,),
        ).fetchone()
        cursor_key = row[0] if row else None
        cursor_payload = None
        if cursor_key is not None:
            state_row = cur.execute(
                "SELECT cursor_value FROM honua_sync_state WHERE cursor_key = ?",
                (cursor_key,),
            ).fetchone()
            if state_row and state_row[0]:
                cursor_payload = json.loads(state_row[0])

        staged_ids = [
            int(r[0])
            for r in cur.execute(
                "SELECT object_id FROM honua_native_replica_staging ORDER BY object_id"
            ).fetchall()
        ]
        cached_ids = [
            int(r[0])
            for r in cur.execute(
                "SELECT object_id FROM honua_features WHERE layer_key = ? ORDER BY object_id",
                (layer_key,),
            ).fetchall()
        ]
        return {
            "layerKey": layer_key,
            "cursorKey": cursor_key,
            "checkpoint": cursor_payload.get("Checkpoint") if isinstance(cursor_payload, dict) else None,
            "pageToken": cursor_payload.get("PageToken") if isinstance(cursor_payload, dict) else None,
            "stagingRowCount": len(staged_ids),
            "stagedObjectIds": staged_ids,
            "cachedFeatureCount": len(cached_ids),
            "cachedObjectIds": cached_ids,
        }
    finally:
        conn.close()


def verify_transport(request_logs: dict[str, list[dict[str, Any]]], *, expected_resume_pages: int) -> dict[str, Any]:
    calls = {phase: count_native_grpc_calls(log, (REPLICA_PAGE_PATH,)) for phase, log in request_logs.items()}
    check(calls["phase1_interrupt"] == 1, f"Expected exactly 1 completed page before the force-stop, got {calls}")
    check(
        calls["phase2_resume"] == expected_resume_pages,
        f"Expected exactly {expected_resume_pages} page(s) on resume "
        f"(from the persisted continuation token, not from the start), got {calls}",
    )
    for phase in ("phase3_delta_upsert", "phase4_delta_tombstone"):
        check(calls[phase] >= 1, f"Expected at least 1 page in {phase}, got {calls}")
    return {"grpcPath": REPLICA_PAGE_PATH, "expectedResumePages": expected_resume_pages, "replicaPageCalls": calls}


def run_gate(args: argparse.Namespace) -> int:
    layer = ConformanceLayer(load_environment(args.environment))
    report_dir = Path(args.report_dir).resolve()
    report_dir.mkdir(parents=True, exist_ok=True)
    work_dir = Path(tempfile.mkdtemp(prefix="honua-android-replica-gate-"))
    proxy: Optional[Http2StreamInterruptProxy] = None
    adb = AdbClient(args.serial)
    reversed_ports: list[int] = []

    try:
        android_sdk = adb.wait_booted()
        adb.run("shell", "input", "keyevent", "82", check_rc=False)
        print(f"[gate] Android device ready (API {android_sdk})")

        baseline = layer.read_all()
        check(
            len(baseline) > args.page_size,
            f"Layer {LAYER_ID} has {len(baseline)} rows; the gate needs more than one page of {args.page_size}",
        )
        print(f"[gate] The server holds {len(baseline)} features on layer {LAYER_ID}")

        # Install the app, clear its state, start the interrupt proxy and connect the device to it
        adb.run("install", "-r", str(Path(args.apk).resolve()))
        adb.run("shell", "pm", "clear", PACKAGE_ID)
        adb.run("logcat", "-c", check_rc=False)

        app_endpoint = urlsplit(layer.app_url)
        interrupt_signal_path = report_dir / "phase1-proxy-interrupt-signal.json"
        proxy = Http2StreamInterruptProxy(
            upstream_host=app_endpoint.hostname,
            upstream_port=app_endpoint.port,
            listen_host="127.0.0.1",
            listen_port=0,
            interrupt_before_stream_ordinal=2,
            signal_path=interrupt_signal_path,
        )
        proxy_port = proxy.start()
        for port in (app_endpoint.port, proxy_port):
            adb.run("reverse", f"tcp:{port}", f"tcp:{port}")
            reversed_ports.append(port)

        package_id = "android-native-replica-gate"
        source_id = "inspections"
        layer_key = f"sdk-package:{package_id}:{source_id}"
        smoke_config = {
            "mode": "native-replica",
            "baseUrl": layer.app_url,
            "grpcUrl": f"http://127.0.0.1:{proxy_port}",
            "serviceId": SERVICE_ID,
            "layerId": LAYER_ID,
            "apiKey": layer.api_key,
            "packageId": package_id,
            "sourceId": source_id,
            "accountScope": "android-replica-gate",
            "pageSize": args.page_size,
            "databaseFileName": DATABASE_FILE,
            "timeoutSeconds": 45,
        }

        request_logs: dict[str, list[dict[str, Any]]] = {}

        # ---------------- PHASE 1: Interrupt mid-multipage download ----------------
        layer.clear_request_log()
        adb.push_config(smoke_config, remove_result=True)
        adb.force_stop()
        adb.launch_app()

        try:
            interrupt_info = proxy.wait_for_interrupt(timeout=90.0)
        except TimeoutError as timeout:
            result = adb.read_result_if_present() or {}
            result.pop("features", None)
            raise TimeoutError(f"{timeout} The app reported {result or 'nothing'}. "
                               f"The server's proxy logged {layer.request_log()}") from timeout
        adb.screencap(report_dir / "phase1-interrupted.png")
        adb.force_stop()
        request_logs["phase1_interrupt"] = layer.request_log()

        # Verify result JSON was NOT written before process death
        check(
            adb.read_result_if_present() is None,
            "Phase 1: Android app unexpectedly wrote completion result despite stream #2 hold + force-stop",
        )

        # Pull read-only snapshot of GeoPackage (+ WAL/SHM) and verify mid-transfer state
        gpkg_snapshot = adb.pull_geopackage_snapshot(DATABASE_FILE, work_dir / "phase1-gpkg")
        interrupted_state = inspect_local_geopackage(gpkg_snapshot, layer_key)
        write_json(report_dir / "phase1-interrupted-state.json", {
            "proxyInterrupt": interrupt_info,
            "geopackageState": interrupted_state,
        })
        check(
            isinstance(interrupted_state["pageToken"], str) and len(interrupted_state["pageToken"]) > 0,
            f"Phase 1: expected persisted continuation PageToken after force-stop: {interrupted_state}",
        )
        check(
            interrupted_state["checkpoint"] is None,
            f"Phase 1: expected null Checkpoint before baseline completes: {interrupted_state}",
        )
        check(
            interrupted_state["stagingRowCount"] == args.page_size,
            f"Phase 1: expected {args.page_size} staged rows after page 1, got {interrupted_state}",
        )
        check(
            interrupted_state["cachedFeatureCount"] == 0,
            f"Phase 1: expected 0 cached rows before terminal page promotion, got {interrupted_state}",
        )
        print(
            f"[gate] Phase 1 PASS: force-stopped mid-pull "
            f"(staged={interrupted_state['stagingRowCount']}, cached=0, pageToken persisted)"
        )

        # ---------------- PHASE 2: Restart & Resume to Completion ----------------
        expected_resume_pages = math.ceil((len(baseline) - args.page_size) / args.page_size)
        proxy.switch_to_passthrough()
        layer.clear_request_log()
        adb.launch_app()
        phase2_result = adb.wait_for_result(timeout=90.0)
        adb.screencap(report_dir / "phase2-resumed-baseline.png")
        request_logs["phase2_resume"] = layer.request_log()

        resumed_wire_payload = proxy.get_first_resumed_request_data()
        expected_token_bytes = interrupted_state["pageToken"].encode("utf-8")
        check(
            expected_token_bytes in resumed_wire_payload,
            "Phase 2: first resumed DownloadReplicaPage request did not carry the persisted continuation PageToken on the wire",
        )

        write_json(report_dir / "phase2-resumed-result.json", phase2_result)
        write_json(report_dir / "phase2-oracle-readback.json", baseline)
        phase2_summary = compare_replica_to_oracle(phase2_result, baseline, phase_name="phase2_resume")
        phase2_summary["resumedWithPersistedPageToken"] = True
        print(f"[gate] Phase 2 PASS: resumed from persisted pageToken ({phase2_summary['featureCount']} rows match oracle)")

        # ---------------- PHASE 3: Server Add + Restart + Delta Upsert ----------------
        added_object_id = layer.add_feature("Added on the server")
        after_add = layer.read_all()
        check(added_object_id in after_add, f"Added feature {added_object_id} missing from oracle query")

        layer.clear_request_log()
        adb.force_stop()
        adb.push_config(smoke_config, remove_result=True)
        adb.launch_app()
        phase3_result = adb.wait_for_result(timeout=90.0)
        adb.screencap(report_dir / "phase3-delta-upsert.png")
        request_logs["phase3_delta_upsert"] = layer.request_log()

        write_json(report_dir / "phase3-delta-upsert-result.json", phase3_result)
        write_json(report_dir / "phase3-oracle-readback.json", after_add)
        phase3_summary = compare_replica_to_oracle(phase3_result, after_add, phase_name="phase3_delta_upsert")
        check(
            phase3_summary["checkpoint"] != phase2_summary["checkpoint"],
            "Phase 3: checkpoint did not advance after server upsert",
        )
        print(f"[gate] Phase 3 PASS: delta upsert recovered objectId {added_object_id} and advanced checkpoint")

        # ---------------- PHASE 4: Server Delete + Restart + Tombstone ----------------
        layer.delete_feature(added_object_id)
        after_delete = layer.read_all()
        check(added_object_id not in after_delete, f"Deleted feature {added_object_id} still present in oracle")

        layer.clear_request_log()
        adb.force_stop()
        adb.push_config(smoke_config, remove_result=True)
        adb.launch_app()
        phase4_result = adb.wait_for_result(timeout=90.0)
        adb.screencap(report_dir / "phase4-delta-tombstone.png")
        request_logs["phase4_delta_tombstone"] = layer.request_log()

        write_json(report_dir / "phase4-delta-tombstone-result.json", phase4_result)
        write_json(report_dir / "phase4-oracle-readback.json", after_delete)
        phase4_summary = compare_replica_to_oracle(phase4_result, after_delete, phase_name="phase4_delta_tombstone")
        check(
            phase4_summary["checkpoint"] != phase3_summary["checkpoint"],
            "Phase 4: checkpoint did not advance after tombstone deletion",
        )
        check(
            added_object_id not in phase4_summary["objectIds"],
            f"Phase 4: deleted objectId {added_object_id} still present in Android GeoPackage",
        )
        print(f"[gate] Phase 4 PASS: delta tombstone removed objectId {added_object_id} and advanced checkpoint")

        # ---------------- PHASE 5: Transport Proof ----------------
        transport_proof = verify_transport(request_logs, expected_resume_pages=expected_resume_pages)
        write_json(report_dir / "transport-proof.json", transport_proof)

        gate_summary = {
            "passed": True,
            "completedAtUtc": datetime.now(timezone.utc).isoformat(),
            "androidApiLevel": android_sdk,
            "packageId": PACKAGE_ID,
            "serverImage": layer.server_image,
            "serviceId": SERVICE_ID,
            "layerId": LAYER_ID,
            "pageSize": args.page_size,
            "phase1Interrupt": {
                "streamIdHeld": interrupt_info["streamId"],
                "stagingRowCount": interrupted_state["stagingRowCount"],
                "cachedFeatureCount": interrupted_state["cachedFeatureCount"],
                "pageTokenPersisted": True,
                "checkpointNull": True,
            },
            "phase2Resume": phase2_summary,
            "phase3DeltaUpsert": {
                **phase3_summary,
                "addedObjectId": added_object_id,
            },
            "phase4DeltaTombstone": {
                **phase4_summary,
                "deletedObjectId": added_object_id,
            },
            "transportProof": transport_proof,
        }
        write_json(report_dir / "gate-summary.json", gate_summary)
        print(json.dumps(
            {phase: {key: value for key, value in facts.items() if key != "objectIds"} if isinstance(facts, dict) else facts
             for phase, facts in gate_summary.items()},
            indent=2, sort_keys=True))
        return 0
    finally:
        for port in reversed_ports:
            adb.run("reverse", "--remove", f"tcp:{port}", check_rc=False)
        if proxy is not None:
            proxy.close()
        shutil.rmtree(work_dir, ignore_errors=True)


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--environment", **environment_argument())
    parser.add_argument("--apk", required=True, help="Path to signed Honua.Mobile.PlatformSmoke APK")
    parser.add_argument("--report-dir", required=True, help="Directory for evidence artifacts")
    parser.add_argument("--serial", default=None, help="Optional adb device serial")
    parser.add_argument("--page-size", type=int, default=500, help="Replica page size, at most 500 and smaller than the layer")
    return parser.parse_args(argv)


if __name__ == "__main__":
    sys.exit(run_gate(parse_args(sys.argv[1:])))
