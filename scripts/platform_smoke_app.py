"""Installs, configures and reads the Honua.Mobile.PlatformSmoke app on an Android device."""

from __future__ import annotations

import json
from pathlib import Path
import shlex
import subprocess
import tempfile
import time
from typing import Any, Optional

PACKAGE_ID = "io.honua.mobile.platformsmoke"
CONFIG_FILE = "honua-mobile-platform-smoke-config.json"
RESULT_FILE = "honua-mobile-platform-smoke-result.json"


def check(condition: bool, message: str) -> None:
    if not condition:
        raise AssertionError(message)


def write_json(path: Path, payload: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def compare_replica_to_oracle(
    android_result: dict[str, Any],
    oracle_features: dict[int, dict[str, Any]],
    *,
    phase_name: str,
) -> dict[str, Any]:
    reported = {key: value for key, value in android_result.items() if key != "features"}
    check(android_result.get("success") is True, f"{phase_name}: Android result failed: {reported}")
    check(android_result.get("syncFailed", 0) == 0, f"{phase_name}: sync reported failures: {reported}")
    checkpoint = android_result.get("checkpoint")
    check(isinstance(checkpoint, str) and len(checkpoint) > 0, f"{phase_name}: missing checkpoint: {reported}")
    check(android_result.get("pageToken") is None, f"{phase_name}: non-null pageToken after completion: {reported}")
    check(android_result.get("stagingRowCount") == 0, f"{phase_name}: staging rows not drained: {reported}")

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
        f"{phase_name}: the device holds {len(actual_ids)} objectIds and the server {len(expected_ids)}; "
        f"the first that differ are {sorted(set(actual_ids) ^ set(expected_ids))[:10]}",
    )

    for oid in expected_ids:
        expected = oracle_features[oid]
        actual = android_by_id[oid]
        for field in ("globalId", "name", "status", "amount", "hasGeometry"):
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
