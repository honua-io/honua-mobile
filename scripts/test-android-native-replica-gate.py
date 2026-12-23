#!/usr/bin/env python3
"""Unit tests for the Android native replica interrupt gate & HTTP/2 fault proxy."""

from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import socket
import sqlite3
import sys
import tempfile
import threading
import unittest

SCRIPT_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SCRIPT_DIR))

from platform_smoke_app import AdbClient
from native_replica_h2_fault_proxy import (
    H2_CLIENT_PREFACE,
    H2_FLAG_END_STREAM,
    H2_FRAME_DATA,
    H2_FRAME_HEADERS,
    Http2StreamInterruptProxy,
)


def _load_script(name: str):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), SCRIPT_DIR / f"{name}.py")
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


gate = _load_script("run-android-native-replica-gate")
smoke = _load_script("run-android-platform-smoke")


def _h2_frame(frame_type: int, flags: int, stream_id: int, payload: bytes = b"") -> bytes:
    length = len(payload)
    header = bytes(
        [
            (length >> 16) & 0xFF,
            (length >> 8) & 0xFF,
            length & 0xFF,
            frame_type & 0xFF,
            flags & 0xFF,
        ]
    ) + (stream_id & 0x7FFFFFFF).to_bytes(4, "big")
    return header + payload


def _recv_exact(sock: socket.socket, count: int) -> bytes:
    buf = bytearray()
    while len(buf) < count:
        chunk = sock.recv(count - len(buf))
        if not chunk:
            raise EOFError("socket closed")
        buf.extend(chunk)
    return bytes(buf)


def _recv_frame(sock: socket.socket) -> tuple[int, int, int, bytes]:
    hdr = _recv_exact(sock, 9)
    length = (hdr[0] << 16) | (hdr[1] << 8) | hdr[2]
    frame_type = hdr[3]
    flags = hdr[4]
    stream_id = int.from_bytes(hdr[5:9], "big") & 0x7FFFFFFF
    payload = _recv_exact(sock, length) if length else b""
    return frame_type, flags, stream_id, payload


class FakeH2Server:
    """Minimal loopback HTTP/2 frame responder for proxy unit tests."""

    def __init__(self) -> None:
        self.received_streams: list[int] = []
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self._srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self._srv.bind(("127.0.0.1", 0))
        self._srv.listen(8)
        self._srv.settimeout(0.2)
        self.port = int(self._srv.getsockname()[1])
        self._thread = threading.Thread(target=self._loop, daemon=True)
        self._thread.start()

    def _loop(self) -> None:
        while not self._stop.is_set():
            try:
                conn, _ = self._srv.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=self._serve, args=(conn,), daemon=True).start()

    def _serve(self, conn: socket.socket) -> None:
        try:
            preface = _recv_exact(conn, len(H2_CLIENT_PREFACE))
            assert preface == H2_CLIENT_PREFACE
            while not self._stop.is_set():
                ftype, flags, sid, _ = _recv_frame(conn)
                if ftype == H2_FRAME_HEADERS and sid > 0:
                    with self._lock:
                        self.received_streams.append(sid)
                    # Echo DATA + trailing HEADERS with END_STREAM
                    conn.sendall(_h2_frame(H2_FRAME_DATA, 0, sid, f"page-stream-{sid}".encode()))
                    conn.sendall(_h2_frame(H2_FRAME_HEADERS, H2_FLAG_END_STREAM, sid, b"grpc-status:0"))
        except (EOFError, OSError):
            pass
        finally:
            conn.close()

    def close(self) -> None:
        self._stop.set()
        self._srv.close()
        self._thread.join(timeout=2.0)


class Http2FaultProxyTests(unittest.TestCase):
    def test_holds_second_stream_and_allows_passthrough_after_restart(self) -> None:
        upstream = FakeH2Server()
        try:
            with tempfile.TemporaryDirectory() as tmp:
                signal_path = Path(tmp) / "interrupt.json"
                with Http2StreamInterruptProxy(
                    upstream_host="127.0.0.1",
                    upstream_port=upstream.port,
                    interrupt_before_stream_ordinal=2,
                    signal_path=signal_path,
                ) as proxy:
                    # Phase 1: Stream 1 succeeds, Stream 3 is held and never forwarded
                    with socket.create_connection(("127.0.0.1", proxy.listen_port), timeout=5) as cli:
                        cli.settimeout(5)
                        cli.sendall(H2_CLIENT_PREFACE)
                        cli.sendall(_h2_frame(0x04, 0, 0, b""))  # SETTINGS
                        cli.sendall(_h2_frame(H2_FRAME_HEADERS, H2_FLAG_END_STREAM, 1, b"page1"))

                        ftype, flags, sid, payload = _recv_frame(cli)
                        self.assertEqual((ftype, flags, sid, payload), (H2_FRAME_DATA, 0, 1, b"page-stream-1"))
                        ftype, flags, sid, _ = _recv_frame(cli)
                        self.assertEqual((ftype, flags, sid), (H2_FRAME_HEADERS, H2_FLAG_END_STREAM, 1))

                        # Now client commits page 1 and requests page 2 on stream 3
                        cli.sendall(_h2_frame(H2_FRAME_HEADERS, H2_FLAG_END_STREAM, 3, b"page2"))
                        info = proxy.wait_for_interrupt(timeout=5.0)
                        self.assertEqual(info["event"], "interrupt_stream_held")
                        self.assertEqual(info["streamId"], 3)
                        self.assertEqual(info["streamOrdinal"], 2)
                        self.assertTrue(signal_path.is_file())
                        self.assertEqual(json.loads(signal_path.read_text())["streamId"], 3)
                        # Upstream must NOT have seen stream 3
                        self.assertEqual(upstream.received_streams, [1])

                    # Phase 2: Switch to pass-through and reconnect (simulating Android restart)
                    proxy.switch_to_passthrough()
                    with socket.create_connection(("127.0.0.1", proxy.listen_port), timeout=5) as cli2:
                        cli2.settimeout(5)
                        cli2.sendall(H2_CLIENT_PREFACE)
                        cli2.sendall(_h2_frame(H2_FRAME_HEADERS, 0, 1, b"resume-headers"))
                        cli2.sendall(_h2_frame(H2_FRAME_DATA, H2_FLAG_END_STREAM, 1, b"\x00\x00\x00\x00\x0ctok-page-two"))
                        ftype, _, sid, payload = _recv_frame(cli2)
                        self.assertEqual((ftype, sid, payload), (H2_FRAME_DATA, 1, b"page-stream-1"))
                        _recv_frame(cli2)  # trailers
                        cli2.sendall(_h2_frame(H2_FRAME_HEADERS, H2_FLAG_END_STREAM, 3, b"delta"))
                        ftype, _, sid, payload = _recv_frame(cli2)
                        self.assertEqual((ftype, sid, payload), (H2_FRAME_DATA, 3, b"page-stream-3"))
                        _recv_frame(cli2)  # trailers

                    self.assertIn(b"tok-page-two", proxy.get_first_resumed_request_data())
                    self.assertEqual(upstream.received_streams, [1, 1, 3])
        finally:
            upstream.close()


def request_log(*paths: str, header_names: tuple[str, ...] | list[str] = ("te",), status: int = 200) -> list[dict]:
    return [
        entry
        for sequence, path in enumerate(paths)
        for entry in (
            {"event": "request", "sequence": sequence, "path": path, "headerNames": header_names},
            {"event": "response", "sequence": sequence, "path": path, "status": status},
        )
    ]


class PlatformSmokeTests(unittest.TestCase):
    ROW_COUNT = 2500

    def setUp(self) -> None:
        self.rows = {
            object_id: {"objectId": object_id, "globalId": f"g-{object_id}", "name": f"n-{object_id}",
                        "status": "seeded", "amount": 7, "hasGeometry": True}
            for object_id in range(self.ROW_COUNT)
        }
        self.result = {"success": True, "syncFailed": 0, "checkpoint": "cp", "pageToken": None, "stagingRowCount": 0,
                       "queriedFeatureCount": self.ROW_COUNT, "features": list(self.rows.values())}
        self.log = request_log(smoke.QUERY_PATHS[1], *[smoke.REPLICA_PAGE_PATH] * 3)

    def test_accepts_an_app_that_holds_every_row_of_the_server(self) -> None:
        smoke.verify_app_result(self.result, self.rows, self.log)

    def test_refuses_an_app_that_stopped_after_the_first_page(self) -> None:
        with self.assertRaisesRegex(AssertionError, "queried 1000"):
            smoke.verify_app_result({**self.result, "queriedFeatureCount": 1000}, self.rows, self.log)
        with self.assertRaisesRegex(AssertionError, "holds 1000 objectIds"):
            smoke.verify_app_result({**self.result, "features": self.result["features"][:1000]}, self.rows, self.log)

    def test_refuses_a_layer_or_a_download_of_one_page(self) -> None:
        with self.assertRaisesRegex(AssertionError, "fit in one page"):
            smoke.verify_app_result(self.result, dict(list(self.rows.items())[:1000]), self.log)
        with self.assertRaisesRegex(AssertionError, r"in 1 page\(s\)"):
            smoke.verify_app_result(self.result, self.rows, request_log(smoke.QUERY_PATHS[1], smoke.REPLICA_PAGE_PATH))

    def test_fails_without_a_server(self) -> None:
        for path in (None, "", "/missing/environment.json"):
            with self.subTest(path=path), self.assertRaisesRegex(SystemExit, "needs a running Honua Server"):
                smoke.load_environment(path)


class GateVerificationTests(unittest.TestCase):
    def test_compare_replica_to_oracle_checks_rows_attributes_and_checkpoint(self) -> None:
        oracle = {
            6891001: {
                "objectId": 6891001,
                "globalId": "g-1",
                "name": "Site 1",
                "status": "open",
                "amount": 7,
                "hasGeometry": True,
            }
        }
        good_android = {
            "success": True,
            "syncFailed": 0,
            "checkpoint": "cp-1",
            "pageToken": None,
            "stagingRowCount": 0,
            "features": [
                {
                    "objectId": 6891001,
                    "globalId": "g-1",
                    "name": "Site 1",
                    "status": "open",
                    "amount": 7,
                    "hasGeometry": True,
                }
            ],
        }
        summary = gate.compare_replica_to_oracle(good_android, oracle, phase_name="phase2_resume")
        self.assertTrue(summary["matchedOracle"])
        self.assertEqual(summary["objectIds"], [6891001])

        bad_attr = json.loads(json.dumps(good_android))
        bad_attr["features"][0]["name"] = "Wrong"
        with self.assertRaises(AssertionError):
            gate.compare_replica_to_oracle(bad_attr, oracle, phase_name="phase2_resume")

        bad_token = json.loads(json.dumps(good_android))
        bad_token["pageToken"] = "still-open"
        with self.assertRaises(AssertionError):
            gate.compare_replica_to_oracle(bad_token, oracle, phase_name="phase2_resume")

    def test_inspect_local_geopackage_reads_wal_committed_interrupted_state(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            db = Path(tmp) / "replica.gpkg"
            conn = sqlite3.connect(str(db))
            conn.execute("PRAGMA journal_mode=WAL;")
            conn.execute("CREATE TABLE honua_native_replica_layers (layer_key TEXT PRIMARY KEY, cursor_key TEXT NOT NULL);")
            conn.execute("CREATE TABLE honua_sync_state (cursor_key TEXT PRIMARY KEY, cursor_value TEXT NOT NULL);")
            conn.execute("CREATE TABLE honua_native_replica_staging (cursor_key TEXT NOT NULL, object_id INTEGER NOT NULL, feature_json TEXT NOT NULL);")
            conn.execute("CREATE TABLE honua_features (layer_key TEXT NOT NULL, object_id INTEGER NOT NULL, feature_json TEXT NOT NULL);")
            conn.execute("INSERT INTO honua_native_replica_layers VALUES ('sdk-package:p:s', 'k1');")
            conn.execute("""INSERT INTO honua_sync_state VALUES ('k1', '{"Checkpoint":null,"PageToken":"tok-page-2"}');""")
            conn.execute("INSERT INTO honua_native_replica_staging VALUES ('k1', 6891001, '{}');")
            conn.execute("INSERT INTO honua_native_replica_staging VALUES ('k1', 6891002, '{}');")
            conn.commit()
            conn.close()

            state = gate.inspect_local_geopackage(db, "sdk-package:p:s")
            self.assertEqual(state["pageToken"], "tok-page-2")
            self.assertIsNone(state["checkpoint"])
            self.assertEqual(state["stagingRowCount"], 2)
            self.assertEqual(state["stagedObjectIds"], [6891001, 6891002])
            self.assertEqual(state["cachedFeatureCount"], 0)

    def test_verify_transport_counts_the_pages_of_each_phase(self) -> None:
        logs = {
            "phase1_interrupt": request_log(gate.REPLICA_PAGE_PATH),
            "phase2_resume": request_log(gate.REPLICA_PAGE_PATH),
            "phase3_delta_upsert": request_log(gate.REPLICA_PAGE_PATH),
            "phase4_delta_tombstone": request_log(gate.REPLICA_PAGE_PATH),
        }
        proof = gate.verify_transport(logs, expected_resume_pages=1)
        self.assertEqual(dict.fromkeys(logs, 1), proof["replicaPageCalls"])

        restarted = {**logs, "phase2_resume": request_log(gate.REPLICA_PAGE_PATH, gate.REPLICA_PAGE_PATH)}
        with self.assertRaisesRegex(AssertionError, "on resume"):
            gate.verify_transport(restarted, expected_resume_pages=1)

    def test_count_native_grpc_calls_refuses_every_other_transport_and_every_failure(self) -> None:
        path = gate.REPLICA_PAGE_PATH
        self.assertEqual(2, gate.count_native_grpc_calls(request_log(path, path), (path,)))
        for rest_path in ("/rest/services/s/FeatureServer/1/query", "/ogc/features/collections/1/items"):
            with self.subTest(path=rest_path), self.assertRaisesRegex(AssertionError, "REST"):
                gate.count_native_grpc_calls(request_log(path, rest_path), (path,))
        with self.assertRaisesRegex(AssertionError, "native gRPC"):
            gate.count_native_grpc_calls(request_log(path, header_names=["content-type"]), (path,))
        with self.assertRaisesRegex(AssertionError, "no HTTP 200 answer"):
            gate.count_native_grpc_calls(request_log(path, status=502), (path,))
        with self.assertRaisesRegex(AssertionError, "no HTTP 200 answer"):
            gate.count_native_grpc_calls(request_log(path)[:1], (path,))

    def test_push_config_quotes_remote_sh_command(self) -> None:
        recorded: list[tuple[str, ...]] = []

        class RecordingAdb(AdbClient):
            def run(self, *args: str, check_rc: bool = True, capture: bool = True):
                recorded.append(args)
                return None  # type: ignore[return-value]

        adb = RecordingAdb("emulator-5554")
        adb.push_config({"mode": "native-replica"}, remove_result=True)
        shell_calls = [args for args in recorded if args[0] == "shell" and "run-as" in args[1]]
        self.assertEqual(len(shell_calls), 1)
        cmd = shell_calls[0][1]
        self.assertIn("sh -c 'mkdir -p files && cp /data/local/tmp/", cmd)
        self.assertIn("rm -f files/honua-mobile-platform-smoke-result.json'", cmd)


if __name__ == "__main__":
    unittest.main()
