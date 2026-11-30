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

from native_replica_h2_fault_proxy import (
    H2_CLIENT_PREFACE,
    H2_FLAG_END_STREAM,
    H2_FRAME_DATA,
    H2_FRAME_HEADERS,
    Http2StreamInterruptProxy,
)


def _load_gate_module():
    spec = importlib.util.spec_from_file_location(
        "run_android_native_replica_gate",
        SCRIPT_DIR / "run-android-native-replica-gate.py",
    )
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


gate = _load_gate_module()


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


class GateVerificationTests(unittest.TestCase):
    def test_compare_replica_to_oracle_checks_rows_attributes_and_checkpoint(self) -> None:
        oracle = {
            6891001: {
                "objectId": 6891001,
                "globalId": "g-1",
                "siteName": "Site 1",
                "status": "open",
                "priority": "normal",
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
                    "siteName": "Site 1",
                    "status": "open",
                    "priority": "normal",
                    "hasGeometry": True,
                }
            ],
        }
        summary = gate.compare_replica_to_oracle(good_android, oracle, phase_name="phase2_resume")
        self.assertTrue(summary["matchedOracle"])
        self.assertEqual(summary["objectIds"], [6891001])

        bad_attr = json.loads(json.dumps(good_android))
        bad_attr["features"][0]["siteName"] = "Wrong"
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

    def test_verify_transport_log_enforces_http2_grpc_and_no_android_rest(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "server.log"
            p1 = '[12:00:01 INF] HTTP POST /geospatial.v1.FeatureService/DownloadReplicaPage responded 200 in 11.2 ms {"UserAgent":"grpc-dotnet/2.71","RequestHost":"127.0.0.1:5190","Protocol":"HTTP/2"}\n'
            p2 = '[12:00:05 INF] HTTP POST /geospatial.v1.FeatureService/DownloadReplicaPage responded 200 in 9.1 ms {"UserAgent":"grpc-dotnet/2.71","RequestHost":"127.0.0.1:5190","Protocol":"HTTP/2"}\n'
            p3 = (
                '[12:00:07 INF] HTTP POST /rest/services/mobile_offline_demo/FeatureServer/68910/applyEdits responded 200 in 8.0 ms {"UserAgent":"honua-android-replica-gate-oracle/1.0","RequestHost":"127.0.0.1:5189","Protocol":"HTTP/1.1"}\n'
                '[12:00:09 INF] HTTP POST /geospatial.v1.FeatureService/DownloadReplicaPage responded 200 in 7.4 ms {"UserAgent":"grpc-dotnet/2.71","RequestHost":"127.0.0.1:5190","Protocol":"HTTP/2"}\n'
            )
            p4 = '[12:00:12 INF] HTTP POST /geospatial.v1.FeatureService/DownloadReplicaPage responded 200 in 6.5 ms {"UserAgent":"grpc-dotnet/2.71","RequestHost":"127.0.0.1:5190","Protocol":"HTTP/2"}\n'

            content = p1 + p2 + p3 + p4
            log.write_text(content, encoding="utf-8")
            o1 = len(p1.encode())
            o2 = o1 + len(p2.encode())
            o3 = o2 + len(p3.encode())
            o4 = o3 + len(p4.encode())
            offsets = {
                "phase1_interrupt": (0, o1),
                "phase2_resume": (o1, o2),
                "phase3_delta_upsert": (o2, o3),
                "phase4_delta_tombstone": (o3, o4),
            }
            proof = gate.verify_transport_log(log, offsets, expected_resume_pages=1)
            self.assertEqual(proof["totalDownloadReplicaPageCalls"], 4)
            self.assertEqual(proof["expectedResumePages"], 1)
            self.assertTrue(proof["allHttp2And200"])

            # A full baseline restart (2 calls in phase2_resume instead of 1) must fail
            restarted_p2 = p2 + p2
            log.write_text(p1 + restarted_p2 + p3 + p4, encoding="utf-8")
            r2 = o1 + len(restarted_p2.encode())
            r3 = r2 + len(p3.encode())
            r4 = r3 + len(p4.encode())
            with self.assertRaises(AssertionError):
                gate.verify_transport_log(
                    log,
                    {
                        "phase1_interrupt": (0, o1),
                        "phase2_resume": (o1, r2),
                        "phase3_delta_upsert": (r2, r3),
                        "phase4_delta_tombstone": (r3, r4),
                    },
                    expected_resume_pages=1,
                )

            # Inject unexpected Android REST fallback -> must fail
            bad_p2 = p2 + '[12:00:06 INF] HTTP GET /rest/services/mobile_offline_demo/FeatureServer/68910/query responded 200 in 5.0 ms {"UserAgent":"honua-mobile-sdk/0.1.0","RequestHost":"127.0.0.1:5189","Protocol":"HTTP/1.1"}\n'
            log.write_text(p1 + bad_p2 + p3 + p4, encoding="utf-8")
            b2 = o1 + len(bad_p2.encode())
            b3 = b2 + len(p3.encode())
            b4 = b3 + len(p4.encode())
            with self.assertRaises(AssertionError):
                gate.verify_transport_log(log, {
                    "phase1_interrupt": (0, o1),
                    "phase2_resume": (o1, b2),
                    "phase3_delta_upsert": (b2, b3),
                    "phase4_delta_tombstone": (b3, b4),
                })

    def test_redact_server_log_removes_secrets(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "server.log"
            dst = Path(tmp) / "redacted.log"
            src.write_text("Password=top+secret/val ok\n", encoding="utf-8")
            gate.redact_server_log(src, dst, ["top+secret/val"])
            self.assertNotIn("top+secret/val", dst.read_text(encoding="utf-8"))
            self.assertIn("[REDACTED]", dst.read_text(encoding="utf-8"))

    def test_push_config_quotes_remote_sh_command(self) -> None:
        recorded: list[tuple[str, ...]] = []

        class RecordingAdb(gate.AdbClient):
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
