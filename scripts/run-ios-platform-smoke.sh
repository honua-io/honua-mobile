#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT_PATH="${ROOT_DIR}/tests/Honua.Mobile.PlatformSmoke/Honua.Mobile.PlatformSmoke.csproj"
PROJECT_DIR="$(dirname "${PROJECT_PATH}")"
BUNDLE_ID="${HONUA_MOBILE_PLATFORM_SMOKE_BUNDLE_ID:-io.honua.mobile.platformsmoke}"
CONFIGURATION="${CONFIGURATION:-Debug}"
TARGET_FRAMEWORK="net11.0-ios"
if [[ "$(uname -m)" == "arm64" ]]; then
  RUNTIME_IDENTIFIER="${RUNTIME_IDENTIFIER:-iossimulator-arm64}"
else
  RUNTIME_IDENTIFIER="${RUNTIME_IDENTIFIER:-iossimulator-x64}"
fi
CONFIG_FILE="honua-mobile-platform-smoke-config.json"
RESULT_FILE="honua-mobile-platform-smoke-result.json"
STARTUP_FILE="honua-mobile-ios-scene-activated"

for name in BASE_URL GRPC_URL SERVICE_ID LAYER_ID FEATURE_COUNT; do
  setting="HONUA_MOBILE_SMOKE_${name}"
  if [[ -z "${!setting:-}" ]]; then
    echo "::error::${setting} is not set. The iOS platform smoke needs a server; scripts/with-scenario-server.sh starts one."
    exit 1
  fi
done

resolve_simulator_udid() {
  if [[ -n "${IOS_SIMULATOR_UDID:-}" ]]; then
    printf '%s\n' "${IOS_SIMULATOR_UDID}"
    return
  fi

  local runtime_id
  runtime_id="$(xcrun simctl list -j runtimes available | python3 -c '
import json
import re
import sys

runtimes = [
    runtime for runtime in json.load(sys.stdin).get("runtimes", [])
    if runtime.get("isAvailable")
    and re.fullmatch(r"com\.apple\.CoreSimulator\.SimRuntime\.iOS-\d+(?:-\d+)*", runtime["identifier"])
    and int(runtime["version"].split(".")[0]) >= 27
]
if not runtimes:
    raise SystemExit("No available iOS 27 or newer simulator runtime found.")
runtime = max(runtimes, key=lambda entry: tuple(map(int, entry["version"].split("."))))
print(runtime["identifier"])
')"

  local device
  device="$(xcrun simctl list -j devices available | python3 -c '
import json
import sys

devices = [
    device for device in json.load(sys.stdin).get("devices", {}).get(sys.argv[1], [])
    if device.get("name", "").startswith("iPhone")
]
if not devices:
    raise SystemExit("No available iPhone simulator device found for " + sys.argv[1])
for device in devices:
    if device.get("state") == "Booted":
        print("booted", device["udid"])
        break
else:
    print("create", devices[0]["deviceTypeIdentifier"])
' "${runtime_id}")"

  local action device_id
  read -r action device_id <<< "${device}"
  if [[ "${action}" == "booted" ]]; then
    printf '%s\n' "${device_id}"
    return
  fi

  xcrun simctl create "Honua Platform Smoke" "${device_id}" "${runtime_id}"
}

simulator_udid="$(resolve_simulator_udid)"

dotnet build "${PROJECT_PATH}" \
  --configuration "${CONFIGURATION}" \
  --framework "${TARGET_FRAMEWORK}" \
  /p:RuntimeIdentifier="${RUNTIME_IDENTIFIER}" \
  /p:_DeviceName=":v2:udid=${simulator_udid}" \
  /p:TreatWarningsAsErrors=true

app_path="$(find "${PROJECT_DIR}/bin/${CONFIGURATION}/${TARGET_FRAMEWORK}/${RUNTIME_IDENTIFIER}" -maxdepth 1 -type d -name "*.app" | head -n 1)"
if [[ -z "${app_path}" ]]; then
  echo "::error::iOS platform smoke app bundle was not produced."
  exit 1
fi

bash "${ROOT_DIR}/scripts/install-ios-simulator-app.sh" "${simulator_udid}" "${app_path}" "${BUNDLE_ID}"

data_container="$(xcrun simctl get_app_container "${simulator_udid}" "${BUNDLE_ID}" data)"
documents_dir="${data_container}/Documents"
mkdir -p "${documents_dir}"

rm -f "${documents_dir}/${STARTUP_FILE}"
SIMCTL_CHILD_HONUA_MOBILE_IOS_SCENE_STARTUP_ONLY=1 \
  bash "${ROOT_DIR}/scripts/launch-ios-simulator-app.sh" "${simulator_udid}" "${BUNDLE_ID}"
deadline=$((SECONDS + 45))
until [[ -s "${documents_dir}/${STARTUP_FILE}" ]]; do
  if (( SECONDS >= deadline )); then
    echo "::error::iOS platform smoke did not activate its MAUI window before timeout."
    xcrun simctl spawn "${simulator_udid}" log show --last 2m --style compact --predicate 'eventMessage CONTAINS "Honua"' || true
    exit 1
  fi
  sleep 1
done
echo "The iOS simulator activated the MAUI window through the UIKit scene lifecycle."

config_json="$(python3 - <<'PY'
import json
import os

payload = {
    "mode": "query-and-download",
    "baseUrl": os.environ["HONUA_MOBILE_SMOKE_BASE_URL"],
    "grpcUrl": os.environ["HONUA_MOBILE_SMOKE_GRPC_URL"],
    "serviceId": os.environ["HONUA_MOBILE_SMOKE_SERVICE_ID"],
    "layerId": int(os.environ["HONUA_MOBILE_SMOKE_LAYER_ID"]),
}
api_key = os.environ.get("HONUA_MOBILE_SMOKE_API_KEY")
if api_key:
    payload["apiKey"] = api_key
print(json.dumps(payload, separators=(",", ":")))
PY
)"

printf '%s' "${config_json}" > "${documents_dir}/${CONFIG_FILE}"
rm -f "${documents_dir}/${RESULT_FILE}"

bash "${ROOT_DIR}/scripts/launch-ios-simulator-app.sh" "${simulator_udid}" "${BUNDLE_ID}" >/dev/null

result_json=""
deadline=$((SECONDS + 120))
while (( SECONDS < deadline )); do
  if [[ -f "${documents_dir}/${RESULT_FILE}" ]]; then
    result_json="$(cat "${documents_dir}/${RESULT_FILE}")"
    break
  fi

  sleep 1
done

if [[ -z "${result_json}" ]]; then
  echo "::error::iOS platform smoke did not write ${RESULT_FILE} before timeout."
  xcrun simctl spawn "${simulator_udid}" log show --last 2m --style compact --predicate 'eventMessage CONTAINS "Honua"' || true
  exit 1
fi

printf '%s' "${result_json}" | python3 -c '
import json
import os
import sys

result = json.load(sys.stdin)
expected = int(os.environ["HONUA_MOBILE_SMOKE_FEATURE_COUNT"])
downloaded = {feature["objectId"] for feature in result.pop("features", None) or []}
print(json.dumps(result, indent=2))
print("Server:", expected, "features. App:", result.get("queriedFeatureCount"), "queried and", len(downloaded), "downloaded over gRPC.")
if result["success"] is not True or result.get("queriedFeatureCount") != expected or len(downloaded) != expected:
    sys.exit("::error::iOS platform smoke failed.")
'
