#!/usr/bin/env python3
"""Query a layer and download it for offline use over gRPC in the installed app, and compare both with the server.

Needs one Android device or emulator and the Honua Server of the SDK conformance action.
"""

from __future__ import annotations

import argparse
import math
from pathlib import Path
import sys
from urllib.parse import urlsplit

from conformance_layer import (
    LAYER_ID,
    QUERY_PATHS,
    REPLICA_PAGE_PATH,
    SERVICE_ID,
    ConformanceLayer,
    count_native_grpc_calls,
    environment_argument,
    load_environment,
)
from platform_smoke_app import PACKAGE_ID, AdbClient, check, compare_replica_to_oracle, write_json

PAGE_SIZE = 500  # The most that the server allows in one replica page


def verify_app_result(result: dict, rows: dict[int, dict], log: list[dict]) -> None:
    """The app must hold every row of the server, and must have needed more than one page to get them."""
    check(len(rows) > PAGE_SIZE, f"The layer has {len(rows)} features, which fit in one page of {PAGE_SIZE}")
    compare_replica_to_oracle(result, rows, phase_name="offline download")
    check(result.get("queriedFeatureCount") == len(rows),
          f"The app queried {result.get('queriedFeatureCount')} features and the server holds {len(rows)}")
    check(count_native_grpc_calls(log, QUERY_PATHS) >= 1, "The app did not query over gRPC")
    pages = count_native_grpc_calls(log, (REPLICA_PAGE_PATH,))
    check(pages >= math.ceil(len(rows) / PAGE_SIZE), f"The app downloaded {len(rows)} features in {pages} page(s)")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--environment", **environment_argument())
    parser.add_argument("--apk", type=Path, required=True, help="Signed APK of Honua.Mobile.PlatformSmoke")
    parser.add_argument("--report-dir", type=Path, required=True, help="Directory for the result and a screenshot")
    parser.add_argument("--serial", help="Serial number of the device, when there are several")
    arguments = parser.parse_args()

    layer = ConformanceLayer(load_environment(arguments.environment))
    adb = AdbClient(arguments.serial)
    port = urlsplit(layer.app_url).port
    adb.wait_booted()
    adb.run("install", "-r", str(arguments.apk))
    adb.run("shell", "pm", "clear", PACKAGE_ID)
    adb.run("reverse", f"tcp:{port}", f"tcp:{port}")
    try:
        layer.clear_request_log()
        adb.push_config({
            "mode": "query-and-download", "baseUrl": layer.app_url, "apiKey": layer.api_key,
            "serviceId": SERVICE_ID, "layerId": LAYER_ID, "pageSize": PAGE_SIZE,
        })
        adb.launch_app()
        result = adb.wait_for_result(timeout=120)
        adb.screencap(arguments.report_dir / "screen.png")
        write_json(arguments.report_dir / "result.json", result)
        rows = layer.read_all()
        print(f"Server {layer.server_image}: {len(rows)} features on layer {LAYER_ID} of {SERVICE_ID}")
        print(f"App: {result.get('queriedFeatureCount')} features queried and {result.get('featureCount')} downloaded "
              f"over gRPC in {result['elapsedMilliseconds']} ms")
        verify_app_result(result, rows, layer.request_log())
    finally:
        adb.run("reverse", "--remove", f"tcp:{port}", check_rc=False)
    print("Android platform smoke passed.")


if __name__ == "__main__":
    try:
        main()
    except (AssertionError, TimeoutError) as failure:
        sys.exit(f"::error::Android platform smoke failed. {failure}")
