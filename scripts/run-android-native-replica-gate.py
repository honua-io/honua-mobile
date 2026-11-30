#!/usr/bin/env python3
"""Installed Android multipage native Geo gRPC replica interrupt gate.

Verifies the honua-mobile#92 Android gate end-to-end on a live Android emulator
or device against a real PostGIS-backed Honua Server instance:

1. Phase 1 (Multipage Interrupt & Process Death):
   - Starts an HTTP/2 fault proxy configured to allow page 1 (stream #1) to
     complete and hold page 2 (stream #2) before forwarding it to Honua Server.
   - Launches the installed Android app (`io.honua.mobile.platformsmoke`) in
     `native-replica` mode with `pageSize=2` against the 3-row seeded layer.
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
   - Audits the Honua Server HTTP request log to prove every replica pull used
     `/geospatial.v1.FeatureService/DownloadReplicaPage` over `HTTP/2` with
     status `200`, Phase 1 completed exactly 1 page before process death, and
     zero FeatureServer REST requests originated from the Android client.
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import re
import secrets
import shlex
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
from typing import Any, Optional
from urllib.parse import quote, quote_plus, urlencode
from urllib.request import Request, urlopen
import uuid

SCRIPT_DIR = Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

from native_replica_h2_fault_proxy import Http2StreamInterruptProxy

PACKAGE_ID = "io.honua.mobile.platformsmoke"
CONFIG_FILE = "honua-mobile-platform-smoke-config.json"
RESULT_FILE = "honua-mobile-platform-smoke-result.json"
DEFAULT_DB_FILE = "honua-native-replica-gate.gpkg"
ORACLE_USER_AGENT = "honua-android-replica-gate-oracle/1.0"
REPLICA_GRPC_PATH = "/geospatial.v1.FeatureService/DownloadReplicaPage"

REQUEST_LOG_PREFIX = re.compile(r"^\[\d{2}:\d{2}:\d{2} [A-Z]{3}\] HTTP ")
REQUEST_LOG = re.compile(
    r"^\[\d{2}:\d{2}:\d{2} [A-Z]{3}\] HTTP (\S+) (\S+) responded (\d{3}) in [\d.]+ ms (\{.*\})$"
)
REST_SERVICES_PATH = re.compile(r"(?:^|/)(?:rest/services|sharing/rest)(?:/|$)|/(?:FeatureServer|MapServer)(?:/|$)", re.I)


def check(condition: bool, message: str) -> None:
    if not condition:
        raise AssertionError(message)


def allocate_free_ports(count: int) -> list[int]:
    sockets: list[socket.socket] = []
    try:
        ports: list[int] = []
        for _ in range(count):
            sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            sock.bind(("127.0.0.1", 0))
            ports.append(int(sock.getsockname()[1]))
            sockets.append(sock)
        return ports
    finally:
        for sock in sockets:
            sock.close()


def write_json(path: Path, payload: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def normalize_oracle_features(payload: dict[str, Any]) -> dict[int, dict[str, Any]]:
    features = payload.get("features")
    check(isinstance(features, list), f"Oracle query missing features list: {payload}")
    by_id: dict[int, dict[str, Any]] = {}
    for item in features:
        attrs = item.get("attributes") or {}
        raw_oid = attrs.get("objectid") if "objectid" in attrs else attrs.get("OBJECTID")
        check(raw_oid is not None, f"Oracle feature missing objectid: {item}")
        oid = int(raw_oid)
        by_id[oid] = {
            "objectId": oid,
            "globalId": attrs.get("globalid") or attrs.get("GLOBALID"),
            "siteName": attrs.get("site_name"),
            "status": attrs.get("status"),
            "priority": attrs.get("priority"),
            "hasGeometry": item.get("geometry") is not None,
        }
    return by_id


def compare_replica_to_oracle(
    android_result: dict[str, Any],
    oracle_features: dict[int, dict[str, Any]],
    *,
    phase_name: str,
) -> dict[str, Any]:
    check(android_result.get("success") is True, f"{phase_name}: Android result failed: {android_result}")
    check(android_result.get("syncFailed", 0) == 0, f"{phase_name}: sync reported failures: {android_result}")
    checkpoint = android_result.get("checkpoint")
    check(isinstance(checkpoint, str) and len(checkpoint) > 0, f"{phase_name}: missing checkpoint: {android_result}")
    check(android_result.get("pageToken") is None, f"{phase_name}: non-null pageToken after completion: {android_result}")
    check(android_result.get("stagingRowCount") == 0, f"{phase_name}: staging rows not drained: {android_result}")

    raw_features = android_result.get("features")
    check(isinstance(raw_features, list), f"{phase_name}: missing features list in Android result")
    android_by_id: dict[int, dict[str, Any]] = {}
    for row in raw_features:
        oid = int(row["objectId"])
        check(oid not in android_by_id, f"{phase_name}: duplicate objectId {oid} in Android GeoPackage")
        android_by_id[oid] = row

    expected_ids = sorted(oracle_features.keys())
    actual_ids = sorted(android_by_id.keys())
    check(
        actual_ids == expected_ids,
        f"{phase_name}: objectId set mismatch (android={actual_ids}, oracle={expected_ids})",
    )

    for oid in expected_ids:
        expected = oracle_features[oid]
        actual = android_by_id[oid]
        for field in ("globalId", "siteName", "status", "priority", "hasGeometry"):
            check(
                actual.get(field) == expected.get(field),
                f"{phase_name}: objectId {oid} field '{field}' mismatch "
                f"(android={actual.get(field)!r}, oracle={expected.get(field)!r})",
            )

    return {
        "phase": phase_name,
        "featureCount": len(actual_ids),
        "objectIds": actual_ids,
        "checkpoint": checkpoint,
        "pageToken": android_result.get("pageToken"),
        "stagingRowCount": android_result.get("stagingRowCount"),
        "matchedOracle": True,
    }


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


def parse_server_requests(server_log: Path, start_offset: int, end_offset: Optional[int] = None) -> list[dict[str, Any]]:
    with server_log.open("rb") as handle:
        handle.seek(0, os.SEEK_END)
        file_size = handle.tell()
        check(file_size >= start_offset, "Server log was truncated")
        handle.seek(start_offset)
        raw = handle.read(None if end_offset is None else max(0, end_offset - start_offset))

    entries: list[dict[str, Any]] = []
    for line in raw.decode("utf-8", errors="replace").splitlines():
        if not REQUEST_LOG_PREFIX.match(line):
            continue
        match = REQUEST_LOG.fullmatch(line)
        if not match:
            continue
        method, path, status_text, props_text = match.groups()
        try:
            props = json.loads(props_text)
        except json.JSONDecodeError:
            continue
        entries.append(
            {
                "method": method,
                "path": path,
                "status": int(status_text),
                "protocol": props.get("Protocol"),
                "userAgent": props.get("UserAgent"),
                "requestHost": props.get("RequestHost"),
            }
        )
    return entries


def wait_for_replica_log_flush(server_log: Path, start_offset: int, min_calls: int = 1, timeout: float = 5.0) -> int:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        end_offset = server_log.stat().st_size
        entries = parse_server_requests(server_log, start_offset, end_offset)
        if sum(1 for e in entries if e["path"] == REPLICA_GRPC_PATH) >= min_calls:
            return end_offset
        time.sleep(0.1)
    return server_log.stat().st_size


def verify_transport_log(
    server_log: Path,
    phase_offsets: dict[str, tuple[int, int]],
    *,
    expected_resume_pages: int = 1,
    oracle_user_agent: str = ORACLE_USER_AGENT,
) -> dict[str, Any]:
    phase_replica_counts: dict[str, int] = {}
    unexpected_android_rest: list[dict[str, Any]] = []
    non_http2_replica: list[dict[str, Any]] = []
    failed_replica: list[dict[str, Any]] = []
    total_replica_calls = 0

    for phase, (start, end) in phase_offsets.items():
        entries = parse_server_requests(server_log, start, end)
        replica_calls = [e for e in entries if e["path"] == REPLICA_GRPC_PATH]
        phase_replica_counts[phase] = len(replica_calls)
        total_replica_calls += len(replica_calls)

        for entry in replica_calls:
            if entry["protocol"] != "HTTP/2":
                non_http2_replica.append({"phase": phase, **entry})
            if entry["status"] != 200:
                failed_replica.append({"phase": phase, **entry})

        for entry in entries:
            if REST_SERVICES_PATH.search(entry["path"]) and entry.get("userAgent") != oracle_user_agent:
                unexpected_android_rest.append({"phase": phase, **entry})

    check(not non_http2_replica, f"Replica calls used non-HTTP/2 protocol: {non_http2_replica}")
    check(not failed_replica, f"Replica calls returned non-200 status: {failed_replica}")
    check(not unexpected_android_rest, f"Android client unexpectedly hit REST FeatureServer: {unexpected_android_rest}")
    check(
        phase_replica_counts.get("phase1_interrupt") == 1,
        f"Expected exactly 1 completed DownloadReplicaPage before force-stop, got {phase_replica_counts}",
    )
    check(
        phase_replica_counts.get("phase2_resume") == expected_resume_pages,
        f"Expected exactly {expected_resume_pages} DownloadReplicaPage call(s) on resume "
        f"(consuming persisted continuation token rather than restarting baseline), got {phase_replica_counts}",
    )
    check(
        phase_replica_counts.get("phase3_delta_upsert", 0) >= 1,
        f"Expected >= 1 DownloadReplicaPage for delta upsert, got {phase_replica_counts}",
    )
    check(
        phase_replica_counts.get("phase4_delta_tombstone", 0) >= 1,
        f"Expected >= 1 DownloadReplicaPage for delta tombstone, got {phase_replica_counts}",
    )
    check(
        total_replica_calls >= 3 + expected_resume_pages,
        f"Expected >= {3 + expected_resume_pages} total DownloadReplicaPage RPCs, got {total_replica_calls}",
    )

    return {
        "grpcPath": REPLICA_GRPC_PATH,
        "expectedResumePages": expected_resume_pages,
        "phaseDownloadReplicaPageCounts": phase_replica_counts,
        "totalDownloadReplicaPageCalls": total_replica_calls,
        "unexpectedAndroidRestRequests": 0,
        "allHttp2And200": True,
    }


def redact_server_log(server_log: Path, output_path: Path, secrets_to_redact: list[str]) -> None:
    variants: set[str] = set()
    for secret in secrets_to_redact:
        if not secret:
            continue
        variants.update((secret, quote(secret, safe=""), quote_plus(secret, safe="")))
    ordered = sorted(variants, key=len, reverse=True)
    text = server_log.read_text(encoding="utf-8", errors="replace") if server_log.is_file() else ""
    for value in ordered:
        text = text.replace(value, "[REDACTED]")
    lines = text.splitlines()[-400:]
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


class AdbClient:
    def __init__(self, serial: Optional[str]) -> None:
        self.serial = serial

    def _base(self) -> list[str]:
        return ["adb", "-s", self.serial] if self.serial else ["adb"]

    def run(self, *args: str, check_rc: bool = True, capture: bool = True) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [*self._base(), *args],
            check=check_rc,
            text=True,
            stdout=subprocess.PIPE if capture else None,
            stderr=subprocess.PIPE if capture else None,
        )

    def run_bytes(self, *args: str, check_rc: bool = True) -> bytes:
        proc = subprocess.run(
            [*self._base(), *args],
            check=check_rc,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
        )
        return proc.stdout

    def wait_booted(self, timeout: float = 180.0) -> str:
        self.run("wait-for-device")
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            val = self.run("shell", "getprop", "sys.boot_completed", check_rc=False).stdout.strip()
            if val == "1":
                sdk = self.run("shell", "getprop", "ro.build.version.sdk").stdout.strip()
                return sdk
            time.sleep(1.0)
        raise TimeoutError("Timed out waiting for Android device sys.boot_completed=1")

    def screencap(self, dest: Path) -> None:
        dest.parent.mkdir(parents=True, exist_ok=True)
        try:
            png = self.run_bytes("exec-out", "screencap", "-p", check_rc=True)
            if png:
                dest.write_bytes(png)
        except Exception:
            pass

    def push_config(self, config: dict[str, Any], *, remove_result: bool = True) -> None:
        with tempfile.NamedTemporaryFile("w", encoding="utf-8", suffix=".json", delete=False) as tmp:
            json.dump(config, tmp, separators=(",", ":"))
            tmp_path = Path(tmp.name)
        try:
            self.run("push", str(tmp_path), f"/data/local/tmp/{CONFIG_FILE}")
            self.run("shell", "chmod", "644", f"/data/local/tmp/{CONFIG_FILE}")
            rm_cmd = f" && rm -f files/{RESULT_FILE}" if remove_result else ""
            inner_cmd = f"mkdir -p files && cp /data/local/tmp/{CONFIG_FILE} files/{CONFIG_FILE}{rm_cmd}"
            self.run(
                "shell",
                f"run-as {PACKAGE_ID} sh -c {shlex.quote(inner_cmd)}",
            )
        finally:
            tmp_path.unlink(missing_ok=True)

    def read_result_if_present(self) -> Optional[dict[str, Any]]:
        proc = self.run("shell", "run-as", PACKAGE_ID, "cat", f"files/{RESULT_FILE}", check_rc=False)
        text = proc.stdout.replace("\r", "").strip()
        if proc.returncode != 0 or not text:
            return None
        return json.loads(text)

    def wait_for_result(self, timeout: float = 90.0) -> dict[str, Any]:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            payload = self.read_result_if_present()
            if payload is not None:
                return payload
            time.sleep(0.5)
        logcat = self.run("logcat", "-d", "-v", "time", check_rc=False).stdout
        honua_lines = [line for line in logcat.splitlines() if "Honua" in line or "AndroidRuntime" in line or "mono" in line.lower()][-80:]
        raise TimeoutError(
            f"Android app did not write files/{RESULT_FILE} within {timeout:.0f}s.\n"
            + "\n".join(honua_lines)
        )

    def launch_app(self) -> None:
        self.run("shell", "monkey", "-p", PACKAGE_ID, "-c", "android.intent.category.LAUNCHER", "1")

    def force_stop(self) -> None:
        self.run("shell", "am", "force-stop", PACKAGE_ID, check_rc=False)

    def pull_app_file_if_exists(self, rel_path: str, dest: Path) -> bool:
        test_proc = self.run("shell", "run-as", PACKAGE_ID, "test", "-f", rel_path, check_rc=False)
        if test_proc.returncode != 0:
            return False
        data = self.run_bytes("exec-out", "run-as", PACKAGE_ID, "cat", rel_path, check_rc=True)
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(data)
        return True

    def pull_geopackage_snapshot(self, db_filename: str, dest_dir: Path) -> Path:
        dest_dir.mkdir(parents=True, exist_ok=True)
        main_dest = dest_dir / db_filename
        pulled = self.pull_app_file_if_exists(f"files/{db_filename}", main_dest)
        check(pulled, f"Android app GeoPackage files/{db_filename} was not created")
        for suffix in ("-wal", "-shm"):
            self.pull_app_file_if_exists(f"files/{db_filename}{suffix}", dest_dir / f"{db_filename}{suffix}")
        return main_dest


class OracleClient:
    def __init__(self, base_url: str, service_id: str, layer_id: int, api_key: str) -> None:
        self.layer_url = f"{base_url.rstrip('/')}/rest/services/{service_id}/FeatureServer/{layer_id}"
        self.api_key = api_key

    def _request_json(self, path: str, form_data: Optional[dict[str, str]] = None) -> dict[str, Any]:
        headers = {
            "X-API-Key": self.api_key,
            "User-Agent": ORACLE_USER_AGENT,
        }
        data = None
        if form_data is not None:
            data = urlencode(form_data).encode("utf-8")
            headers["Content-Type"] = "application/x-www-form-urlencoded"
        req = Request(self.layer_url + path, data=data, headers=headers)
        with urlopen(req, timeout=30) as resp:
            return json.loads(resp.read().decode("utf-8"))

    def query_all(self) -> tuple[dict[str, Any], dict[int, dict[str, Any]]]:
        query = urlencode({"where": "1=1", "outFields": "*", "returnGeometry": "true", "f": "json"})
        raw = self._request_json(f"/query?{query}")
        return raw, normalize_oracle_features(raw)

    def add_feature(self, site_name: str, global_id: str) -> int:
        feature = {
            "attributes": {
                "globalid": global_id,
                "site_name": site_name,
                "status": "open",
                "priority": "normal",
                "assigned_to": "android-replica-gate",
                "inspection_date": "2026-11-30T18:00:00Z",
                "sync_version": 1,
                "offline_action": "android-gate-upsert",
                "notes": "Created by Android native replica interrupt gate oracle",
            },
            "geometry": {
                "x": -158.0123,
                "y": 21.3145,
                "spatialReference": {"wkid": 4326},
            },
        }
        result = self._request_json(
            "/applyEdits",
            {"f": "json", "adds": json.dumps([feature]), "forceWrite": "true"},
        )
        add_results = result.get("addResults") or []
        check(
            len(add_results) == 1 and add_results[0].get("success") is True,
            f"Oracle add_feature failed: {result}",
        )
        oid = int(add_results[0]["objectId"])
        check(oid > 0, f"Invalid objectId from oracle add_feature: {result}")
        return oid

    def delete_feature(self, object_id: int) -> None:
        result = self._request_json(
            "/applyEdits",
            {"f": "json", "deletes": str(object_id), "forceWrite": "true"},
        )
        delete_results = result.get("deleteResults") or []
        check(
            len(delete_results) == 1 and delete_results[0].get("success") is True,
            f"Oracle delete_feature({object_id}) failed: {result}",
        )


def start_honua_server(
    server_cmd: list[str],
    server_cwd: Path,
    server_log: Path,
    env: dict[str, str],
    base_url: str,
) -> subprocess.Popen[bytes]:
    log_handle = server_log.open("ab")
    proc = subprocess.Popen(
        server_cmd,
        cwd=str(server_cwd),
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=log_handle,
        stderr=subprocess.STDOUT,
    )
    log_handle.close()
    deadline = time.monotonic() + 120.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"Honua.Server exited prematurely with code {proc.returncode}")
        try:
            with urlopen(f"{base_url}/healthz/ready", timeout=2) as resp:
                if resp.status == 200:
                    return proc
        except Exception:
            pass
        time.sleep(1.0)
    proc.terminate()
    raise TimeoutError(f"Timed out waiting for Honua.Server readiness at {base_url}/healthz/ready")


def stop_process(proc: Optional[subprocess.Popen[bytes]]) -> None:
    if proc is None or proc.poll() is not None:
        return
    proc.terminate()
    try:
        proc.wait(timeout=15)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=5)


def run_gate(args: argparse.Namespace) -> int:
    report_dir = Path(args.report_dir).resolve()
    report_dir.mkdir(parents=True, exist_ok=True)
    work_dir = Path(tempfile.mkdtemp(prefix="honua-android-replica-gate-"))
    server_log = work_dir / "server.log"
    container_name = f"honua-android-replica-pg-{secrets.token_hex(4)}"

    admin_key = secrets.token_hex(24)
    db_password = secrets.token_hex(24)
    master_key = secrets.token_hex(24)
    encryption_salt = "bW9iaWxlLWxpdmUtaW1hZ2Utc2FsdA=="

    pg_port, rest_port, grpc_port = allocate_free_ports(3)
    base_url = f"http://127.0.0.1:{rest_port}"
    server_proc: Optional[subprocess.Popen[bytes]] = None
    proxy: Optional[Http2StreamInterruptProxy] = None
    adb = AdbClient(args.serial)
    reversed_ports: list[int] = []

    try:
        android_sdk = adb.wait_booted()
        adb.run("shell", "input", "keyevent", "82", check_rc=False)
        print(f"[gate] Android device ready (API {android_sdk})")

        # 1. Start disposable PostGIS
        subprocess.run(
            [
                "docker",
                "run",
                "--detach",
                "--rm",
                "--name",
                container_name,
                "--publish",
                f"127.0.0.1:{pg_port}:5432",
                "-e",
                "POSTGRES_DB=honua",
                "-e",
                "POSTGRES_USER=honua",
                "-e",
                f"POSTGRES_PASSWORD={db_password}",
                args.postgis_image,
            ],
            check=True,
            stdout=subprocess.DEVNULL,
        )

        pg_deadline = time.monotonic() + 90.0
        while time.monotonic() < pg_deadline:
            ready = subprocess.run(
                [
                    "docker",
                    "exec",
                    "-e",
                    f"PGPASSWORD={db_password}",
                    container_name,
                    "psql",
                    "-h",
                    "127.0.0.1",
                    "-U",
                    "honua",
                    "-d",
                    "honua",
                    "-c",
                    "SELECT 1;",
                ],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            if ready.returncode == 0:
                break
            time.sleep(1.0)
        else:
            raise TimeoutError("PostGIS did not become ready in time")

        if args.server_binary:
            server_binary = Path(args.server_binary).resolve()
            server_cmd = [str(server_binary)]
            server_cwd = server_binary.parent
        else:
            server_dll = Path(args.server_dll).resolve()
            server_cmd = ["dotnet", str(server_dll), "--contentRoot", str(server_dll.parent)]
            server_cwd = server_dll.parent

        server_env = dict(os.environ)
        server_env.update(
            {
                "ASPNETCORE_ENVIRONMENT": "Development",
                "Logging__LogLevel__Default": "Information",
                "HONUA_BENCHMARK_QUIET_LOGS": "false",
                "Kestrel__Endpoints__Http__Url": base_url,
                "Kestrel__Endpoints__Http__Protocols": "Http1",
                "Kestrel__Endpoints__Grpc__Url": f"http://127.0.0.1:{grpc_port}",
                "Kestrel__Endpoints__Grpc__Protocols": "Http2",
                "ConnectionStrings__DefaultConnection": (
                    f"Host=127.0.0.1;Port={pg_port};Database=honua;Username=honua;Password={db_password}"
                ),
                "Licensing__DevGrantEdition": "Enterprise",
                "Routing__Provider": "mock",
                "Geocoding__Enabled": "false",
                "HONUA_ADMIN_PASSWORD": admin_key,
                "Security__ConnectionEncryption__MasterKey": master_key,
                "Security__ConnectionEncryption__Salt": encryption_salt,
                "Database__MigrationSafety__ContractApplyPolicy": "Auto",
            }
        )

        # 2. Boot Honua.Server once to apply migrations, seed fixture SQL, then restart
        server_proc = start_honua_server(server_cmd, server_cwd, server_log, server_env, base_url)
        seed_sql = Path(args.seed_sql).resolve().read_bytes()
        subprocess.run(
            [
                "docker",
                "exec",
                "-i",
                "-e",
                f"PGPASSWORD={db_password}",
                container_name,
                "psql",
                "-h",
                "127.0.0.1",
                "-U",
                "honua",
                "-d",
                "honua",
                "-v",
                "ON_ERROR_STOP=1",
            ],
            input=seed_sql,
            check=True,
            stdout=subprocess.DEVNULL,
        )
        stop_process(server_proc)
        server_proc = start_honua_server(server_cmd, server_cwd, server_log, server_env, base_url)
        print(f"[gate] Honua.Server ready on HTTP {rest_port} / gRPC h2c {grpc_port}")

        oracle = OracleClient(base_url, args.service_id, args.layer_id, admin_key)
        baseline_oracle_raw, baseline_oracle = oracle.query_all()
        check(
            len(baseline_oracle) >= args.page_size + 1,
            f"Seeded layer {args.layer_id} has {len(baseline_oracle)} rows; need >= {args.page_size + 1} for multipage test",
        )
        print(f"[gate] Oracle baseline verified: {len(baseline_oracle)} seeded features on layer {args.layer_id}")

        # 3. Install APK, clear state, start HTTP/2 interrupt proxy, set up adb reverse
        adb.run("install", "-r", str(Path(args.apk).resolve()))
        adb.run("shell", "pm", "clear", PACKAGE_ID)
        adb.run("logcat", "-c", check_rc=False)

        interrupt_signal_path = report_dir / "phase1-proxy-interrupt-signal.json"
        proxy = Http2StreamInterruptProxy(
            upstream_host="127.0.0.1",
            upstream_port=grpc_port,
            listen_host="127.0.0.1",
            listen_port=0,
            interrupt_before_stream_ordinal=2,
            signal_path=interrupt_signal_path,
        )
        proxy_port = proxy.start()
        for port in (rest_port, proxy_port):
            adb.run("reverse", f"tcp:{port}", f"tcp:{port}")
            reversed_ports.append(port)

        package_id = "android-native-replica-gate"
        source_id = "inspections"
        layer_key = f"sdk-package:{package_id}:{source_id}"
        smoke_config = {
            "mode": "native-replica",
            "baseUrl": f"http://127.0.0.1:{rest_port}",
            "grpcUrl": f"http://127.0.0.1:{proxy_port}",
            "serviceId": args.service_id,
            "layerId": args.layer_id,
            "apiKey": admin_key,
            "packageId": package_id,
            "sourceId": source_id,
            "accountScope": "android-replica-gate",
            "pageSize": args.page_size,
            "databaseFileName": DEFAULT_DB_FILE,
            "timeoutSeconds": 45,
        }

        phase_offsets: dict[str, tuple[int, int]] = {}

        # ---------------- PHASE 1: Interrupt mid-multipage download ----------------
        phase1_start = server_log.stat().st_size
        adb.push_config(smoke_config, remove_result=True)
        adb.force_stop()
        adb.launch_app()

        interrupt_info = proxy.wait_for_interrupt(timeout=90.0)
        adb.screencap(report_dir / "phase1-interrupted.png")
        adb.force_stop()
        phase1_end = wait_for_replica_log_flush(server_log, phase1_start, min_calls=1)
        phase_offsets["phase1_interrupt"] = (phase1_start, phase1_end)

        # Verify result JSON was NOT written before process death
        check(
            adb.read_result_if_present() is None,
            "Phase 1: Android app unexpectedly wrote completion result despite stream #2 hold + force-stop",
        )

        # Pull read-only snapshot of GeoPackage (+ WAL/SHM) and verify mid-transfer state
        gpkg_snapshot = adb.pull_geopackage_snapshot(DEFAULT_DB_FILE, work_dir / "phase1-gpkg")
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
        expected_resume_pages = math.ceil((len(baseline_oracle) - args.page_size) / args.page_size)
        proxy.switch_to_passthrough()
        phase2_start = server_log.stat().st_size
        adb.launch_app()
        phase2_result = adb.wait_for_result(timeout=90.0)
        adb.screencap(report_dir / "phase2-resumed-baseline.png")
        phase2_end = wait_for_replica_log_flush(server_log, phase2_start, min_calls=expected_resume_pages)
        phase_offsets["phase2_resume"] = (phase2_start, phase2_end)

        resumed_wire_payload = proxy.get_first_resumed_request_data()
        expected_token_bytes = interrupted_state["pageToken"].encode("utf-8")
        check(
            expected_token_bytes in resumed_wire_payload,
            "Phase 2: first resumed DownloadReplicaPage request did not carry the persisted continuation PageToken on the wire",
        )

        write_json(report_dir / "phase2-resumed-result.json", phase2_result)
        write_json(report_dir / "phase2-oracle-readback.json", baseline_oracle_raw)
        phase2_summary = compare_replica_to_oracle(phase2_result, baseline_oracle, phase_name="phase2_resume")
        phase2_summary["resumedWithPersistedPageToken"] = True
        print(f"[gate] Phase 2 PASS: resumed from persisted pageToken ({phase2_summary['featureCount']} rows match oracle)")

        # ---------------- PHASE 3: Server Add + Restart + Delta Upsert ----------------
        run_tag = uuid.uuid4().hex[:8]
        added_site_name = f"Android Gate Delta Upsert {run_tag}"
        added_global_id = f"android-gate-{run_tag}"
        added_object_id = oracle.add_feature(added_site_name, added_global_id)
        upsert_oracle_raw, upsert_oracle = oracle.query_all()
        check(added_object_id in upsert_oracle, f"Added feature {added_object_id} missing from oracle query")

        phase3_start = server_log.stat().st_size
        adb.force_stop()
        adb.push_config(smoke_config, remove_result=True)
        adb.launch_app()
        phase3_result = adb.wait_for_result(timeout=90.0)
        adb.screencap(report_dir / "phase3-delta-upsert.png")
        phase3_end = wait_for_replica_log_flush(server_log, phase3_start, min_calls=1)
        phase_offsets["phase3_delta_upsert"] = (phase3_start, phase3_end)

        write_json(report_dir / "phase3-delta-upsert-result.json", phase3_result)
        write_json(report_dir / "phase3-oracle-readback.json", upsert_oracle_raw)
        phase3_summary = compare_replica_to_oracle(phase3_result, upsert_oracle, phase_name="phase3_delta_upsert")
        check(
            phase3_summary["checkpoint"] != phase2_summary["checkpoint"],
            "Phase 3: checkpoint did not advance after server upsert",
        )
        print(f"[gate] Phase 3 PASS: delta upsert recovered objectId {added_object_id} and advanced checkpoint")

        # ---------------- PHASE 4: Server Delete + Restart + Tombstone ----------------
        oracle.delete_feature(added_object_id)
        tombstone_oracle_raw, tombstone_oracle = oracle.query_all()
        check(added_object_id not in tombstone_oracle, f"Deleted feature {added_object_id} still present in oracle")

        phase4_start = server_log.stat().st_size
        adb.force_stop()
        adb.push_config(smoke_config, remove_result=True)
        adb.launch_app()
        phase4_result = adb.wait_for_result(timeout=90.0)
        adb.screencap(report_dir / "phase4-delta-tombstone.png")
        phase4_end = wait_for_replica_log_flush(server_log, phase4_start, min_calls=1)
        phase_offsets["phase4_delta_tombstone"] = (phase4_start, phase4_end)

        write_json(report_dir / "phase4-delta-tombstone-result.json", phase4_result)
        write_json(report_dir / "phase4-oracle-readback.json", tombstone_oracle_raw)
        phase4_summary = compare_replica_to_oracle(phase4_result, tombstone_oracle, phase_name="phase4_delta_tombstone")
        check(
            phase4_summary["checkpoint"] != phase3_summary["checkpoint"],
            "Phase 4: checkpoint did not advance after tombstone deletion",
        )
        check(
            added_object_id not in phase4_summary["objectIds"],
            f"Phase 4: deleted objectId {added_object_id} still present in Android GeoPackage",
        )
        print(f"[gate] Phase 4 PASS: delta tombstone removed objectId {added_object_id} and advanced checkpoint")

        # ---------------- PHASE 5: Server Log Transport Proof ----------------
        transport_proof = verify_transport_log(
            server_log,
            phase_offsets,
            expected_resume_pages=expected_resume_pages,
        )
        write_json(report_dir / "transport-proof.json", transport_proof)

        gate_summary = {
            "passed": True,
            "completedAtUtc": datetime.now(timezone.utc).isoformat(),
            "androidApiLevel": android_sdk,
            "packageId": PACKAGE_ID,
            "serverRevision": args.server_revision or None,
            "serviceId": args.service_id,
            "layerId": args.layer_id,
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
        print(json.dumps(gate_summary, indent=2, sort_keys=True))
        return 0
    finally:
        redact_server_log(
            server_log,
            report_dir / "server-diagnostics.log",
            [admin_key, db_password, master_key, encryption_salt],
        )
        for port in reversed_ports:
            adb.run("reverse", "--remove", f"tcp:{port}", check_rc=False)
        if proxy is not None:
            proxy.close()
        stop_process(server_proc)
        subprocess.run(
            ["docker", "rm", "-f", container_name],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        shutil.rmtree(work_dir, ignore_errors=True)


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apk", required=True, help="Path to signed Honua.Mobile.PlatformSmoke APK")
    server_group = parser.add_mutually_exclusive_group(required=True)
    server_group.add_argument("--server-binary", help="Path to published Honua.Server native executable")
    server_group.add_argument("--server-dll", help="Path to Honua.Server.dll to run with dotnet")
    parser.add_argument("--seed-sql", required=True, help="Path to tests/seed/mobile-offline-demo-v1.sql")
    parser.add_argument("--report-dir", required=True, help="Directory for evidence artifacts")
    parser.add_argument("--serial", default=None, help="Optional adb device serial")
    parser.add_argument("--postgis-image", default="postgis/postgis:17-3.5-alpine", help="PostGIS Docker image")
    parser.add_argument("--service-id", default="mobile_offline_demo", help="FeatureServer service ID")
    parser.add_argument("--layer-id", type=int, default=68910, help="FeatureServer layer ID")
    parser.add_argument("--page-size", type=int, default=2, help="Replica page size (must be < seeded row count)")
    parser.add_argument("--server-revision", default="", help="Optional Honua Server git commit SHA for report")
    return parser.parse_args(argv)


if __name__ == "__main__":
    sys.exit(run_gate(parse_args(sys.argv[1:])))
