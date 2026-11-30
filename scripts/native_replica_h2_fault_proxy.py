#!/usr/bin/env python3
"""Stdlib HTTP/2 (h2c) fault proxy for deterministic multipage gRPC interruption.

Forwards HTTP/2 frames between an Android client (typically over ``adb reverse``)
and a local Honua Server gRPC endpoint. When ``interrupt_before_stream_ordinal``
is configured (for example ``2``), stream #1 (page 1) completes normally in both
directions, and the instant the client sends ``HEADERS`` for stream #2 (page 2),
the proxy writes an atomic signal file and holds stream #2 without forwarding it
to the server. That proves page 1 was already committed to local SQLite before
the harness executes ``adb shell am force-stop`` for real Android process death.
"""

from __future__ import annotations

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import socket
import threading
from typing import Optional

H2_CLIENT_PREFACE = b"PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"
H2_FRAME_DATA = 0x00
H2_FRAME_HEADERS = 0x01
H2_FLAG_END_STREAM = 0x01


def _recv_exact(sock: socket.socket, count: int) -> Optional[bytes]:
    chunks = bytearray()
    while len(chunks) < count:
        try:
            data = sock.recv(count - len(chunks))
        except OSError:
            return None
        if not data:
            return None
        chunks.extend(data)
    return bytes(chunks)


def _atomic_write_json(path: Path, payload: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = path.with_name(f".{path.name}.tmp.{os.getpid()}.{threading.get_ident()}")
    tmp_path.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    os.replace(tmp_path, path)


class Http2StreamInterruptProxy:
    """TCP/HTTP2 proxy that can hold a chosen client-initiated gRPC stream."""

    def __init__(
        self,
        upstream_host: str,
        upstream_port: int,
        listen_host: str = "127.0.0.1",
        listen_port: int = 0,
        interrupt_before_stream_ordinal: Optional[int] = None,
        signal_path: Optional[Path] = None,
    ) -> None:
        self.upstream_host = upstream_host
        self.upstream_port = upstream_port
        self.listen_host = listen_host
        self._requested_port = listen_port
        self._interrupt_before_stream_ordinal = interrupt_before_stream_ordinal
        self.signal_path = signal_path

        self._lock = threading.Lock()
        self._stop_event = threading.Event()
        self._interrupt_release_event = threading.Event()
        self.interrupted_event = threading.Event()

        self._server_socket: Optional[socket.socket] = None
        self._accept_thread: Optional[threading.Thread] = None
        self._active_sockets: set[socket.socket] = set()
        self._threads: list[threading.Thread] = []

        self.listen_port: int = 0
        self.client_stream_count: int = 0
        self.completed_upstream_streams: int = 0
        self.interrupted_stream_info: Optional[dict] = None
        self._passthrough_started: bool = False
        self._first_resumed_stream_key: Optional[tuple[int, int]] = None
        self._first_resumed_request_data = bytearray()

    def start(self) -> int:
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind((self.listen_host, self._requested_port))
        srv.listen(32)
        srv.settimeout(0.2)
        self._server_socket = srv
        self.listen_port = int(srv.getsockname()[1])
        self._accept_thread = threading.Thread(
            target=self._accept_loop,
            name=f"h2-proxy-accept-{self.listen_port}",
            daemon=True,
        )
        self._accept_thread.start()
        return self.listen_port

    def __enter__(self) -> "Http2StreamInterruptProxy":
        self.start()
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.close()

    def switch_to_passthrough(self) -> None:
        """Disable stream interruption and drop any held pre-kill sockets."""
        with self._lock:
            self._interrupt_before_stream_ordinal = None
            self._passthrough_started = True
            self._first_resumed_stream_key = None
            self._first_resumed_request_data.clear()
            sockets = list(self._active_sockets)
        self._interrupt_release_event.set()
        for sock in sockets:
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                sock.close()
            except OSError:
                pass

    def get_first_resumed_request_data(self) -> bytes:
        """Return client DATA frame payload bytes of the first stream sent after passthrough."""
        with self._lock:
            return bytes(self._first_resumed_request_data)

    def wait_for_interrupt(self, timeout: float) -> dict:
        if not self.interrupted_event.wait(timeout):
            raise TimeoutError(
                f"Timed out after {timeout:.1f}s waiting for HTTP/2 stream interrupt "
                f"(client_streams={self.client_stream_count}, completed_upstream={self.completed_upstream_streams})."
            )
        with self._lock:
            assert self.interrupted_stream_info is not None
            return dict(self.interrupted_stream_info)

    def close(self) -> None:
        self._stop_event.set()
        self._interrupt_release_event.set()
        if self._server_socket is not None:
            try:
                self._server_socket.close()
            except OSError:
                pass
        with self._lock:
            sockets = list(self._active_sockets)
            threads = list(self._threads)
        for sock in sockets:
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                sock.close()
            except OSError:
                pass
        if self._accept_thread is not None:
            self._accept_thread.join(timeout=2.0)
        for thread in threads:
            thread.join(timeout=2.0)

    def _register_socket(self, sock: socket.socket) -> None:
        with self._lock:
            self._active_sockets.add(sock)

    def _unregister_socket(self, sock: socket.socket) -> None:
        with self._lock:
            self._active_sockets.discard(sock)
        try:
            sock.close()
        except OSError:
            pass

    def _accept_loop(self) -> None:
        assert self._server_socket is not None
        while not self._stop_event.is_set():
            try:
                client_sock, _ = self._server_socket.accept()
            except socket.timeout:
                continue
            except OSError:
                break

            worker = threading.Thread(
                target=self._handle_connection,
                args=(client_sock,),
                name="h2-proxy-conn",
                daemon=True,
            )
            with self._lock:
                self._threads.append(worker)
            worker.start()

    def _handle_connection(self, client_sock: socket.socket) -> None:
        client_sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self._register_socket(client_sock)
        upstream_sock: Optional[socket.socket] = None
        try:
            upstream_sock = socket.create_connection((self.upstream_host, self.upstream_port), timeout=10.0)
            upstream_sock.settimeout(None)
            upstream_sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            self._register_socket(upstream_sock)

            up_thread = threading.Thread(
                target=self._forward_upstream_to_client,
                args=(upstream_sock, client_sock),
                name="h2-proxy-up2cli",
                daemon=True,
            )
            with self._lock:
                self._threads.append(up_thread)
            up_thread.start()

            self._forward_client_to_upstream(client_sock, upstream_sock)
            up_thread.join(timeout=2.0)
        except OSError:
            pass
        finally:
            self._unregister_socket(client_sock)
            if upstream_sock is not None:
                self._unregister_socket(upstream_sock)

    def _forward_client_to_upstream(self, client_sock: socket.socket, upstream_sock: socket.socket) -> None:
        preface = _recv_exact(client_sock, len(H2_CLIENT_PREFACE))
        if preface is None:
            return
        upstream_sock.sendall(preface)
        if preface != H2_CLIENT_PREFACE:
            self._pipe_raw(client_sock, upstream_sock)
            return

        seen_streams: set[int] = set()
        while not self._stop_event.is_set():
            header = _recv_exact(client_sock, 9)
            if header is None:
                return
            length = (header[0] << 16) | (header[1] << 8) | header[2]
            frame_type = header[3]
            stream_id = int.from_bytes(header[5:9], "big") & 0x7FFFFFFF
            payload = _recv_exact(client_sock, length) if length > 0 else b""
            if payload is None:
                return

            should_hold = False
            conn_key = id(client_sock)
            if frame_type == H2_FRAME_HEADERS and stream_id > 0 and (stream_id % 2 == 1):
                if stream_id not in seen_streams:
                    seen_streams.add(stream_id)
                    with self._lock:
                        self.client_stream_count += 1
                        ordinal = self.client_stream_count
                        if self._passthrough_started and self._first_resumed_stream_key is None:
                            self._first_resumed_stream_key = (conn_key, stream_id)
                        target = self._interrupt_before_stream_ordinal
                        if target is not None and ordinal == target and not self.interrupted_event.is_set():
                            should_hold = True
                            info = {
                                "event": "interrupt_stream_held",
                                "streamId": stream_id,
                                "streamOrdinal": ordinal,
                                "completedUpstreamStreams": self.completed_upstream_streams,
                                "timestampUtc": datetime.now(timezone.utc).isoformat(),
                            }
                            self.interrupted_stream_info = info
                            if self.signal_path is not None:
                                _atomic_write_json(self.signal_path, info)
                            self.interrupted_event.set()
            elif frame_type == H2_FRAME_DATA and stream_id > 0 and (stream_id % 2 == 1):
                with self._lock:
                    if self._first_resumed_stream_key == (conn_key, stream_id):
                        self._first_resumed_request_data.extend(payload)

            if should_hold:
                # Hold this connection without forwarding the second RPC to Honua Server.
                # The harness kills the Android process via `adb shell am force-stop`,
                # then switches the proxy to pass-through before relaunching the app.
                self._interrupt_release_event.wait()
                return

            upstream_sock.sendall(header + payload)

    def _forward_upstream_to_client(self, upstream_sock: socket.socket, client_sock: socket.socket) -> None:
        while not self._stop_event.is_set():
            header = _recv_exact(upstream_sock, 9)
            if header is None:
                return
            length = (header[0] << 16) | (header[1] << 8) | header[2]
            frame_type = header[3]
            flags = header[4]
            stream_id = int.from_bytes(header[5:9], "big") & 0x7FFFFFFF
            payload = _recv_exact(upstream_sock, length) if length > 0 else b""
            if payload is None:
                return

            try:
                client_sock.sendall(header + payload)
            except OSError:
                return

            if (
                stream_id > 0
                and (stream_id % 2 == 1)
                and frame_type in (H2_FRAME_DATA, H2_FRAME_HEADERS)
                and (flags & H2_FLAG_END_STREAM)
            ):
                with self._lock:
                    self.completed_upstream_streams += 1

    def _pipe_raw(self, src: socket.socket, dst: socket.socket) -> None:
        while not self._stop_event.is_set():
            try:
                data = src.recv(65536)
            except OSError:
                return
            if not data:
                return
            try:
                dst.sendall(data)
            except OSError:
                return
