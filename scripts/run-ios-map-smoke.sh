#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app_dir="$root/apps/Honua.Mobile.App"
bundle_id=io.honua.mobile.mapsmoke
case "$(uname -m)" in
  arm64) rid=iossimulator-arm64 ;;
  x86_64) rid=iossimulator-x64 ;;
  *) echo "Unsupported simulator architecture" >&2; exit 1 ;;
esac
configuration="${CONFIGURATION:-Debug}"

# Use a dedicated bundle ID and only remove a simulator we created ourselves.
udid="${IOS_SIMULATOR_UDID:-}"
if [[ -z "$udid" ]]; then
  reuse_booted=false
  if [[ "${GITHUB_ACTIONS:-}" == true && "${RUNNER_ENVIRONMENT:-}" == github-hosted ]]; then
    reuse_booted=true
  fi
  read -r mode runtime device < <(xcrun simctl list -j devices available | python3 -c '
import json,re,sys
choices = []
for runtime, devices in json.load(sys.stdin)["devices"].items():
    m = re.fullmatch(r"com\.apple\.CoreSimulator\.SimRuntime\.iOS-(\d+(?:-\d+)*)", runtime)
    if m:
        version = tuple(map(int, m[1].split("-")))
        if version[0] >= 27:
            choices += [(version, runtime, d) for d in devices
                        if d["deviceTypeIdentifier"].startswith("com.apple.CoreSimulator.SimDeviceType.iPhone-")]
if not choices:
    sys.exit("An iOS 27 or newer iPhone simulator runtime is required.")
_, runtime, device = max(choices, key=lambda entry: (entry[0], entry[2]["state"] == "Booted"))
if sys.argv[1] == "true" and device["state"] == "Booted":
    print("reuse", runtime, device["udid"])
else:
    print("create", runtime, device["deviceTypeIdentifier"])
' "$reuse_booted")
  if [[ "$mode" == reuse ]]; then
    udid="$device"
  else
    udid="$(xcrun simctl create "Honua Map Smoke $$" "$device" "$runtime")"
    trap 'xcrun simctl delete "$udid" 9>&- >/dev/null' EXIT
  fi
fi

# A second process targeting the same simulator must not replace the app or consume its result.
# flock(2) applies to the open file description, retained by this shell until it exits.
if [[ ! "$udid" =~ ^[[:xdigit:]]{8}-[[:xdigit:]]{4}-[[:xdigit:]]{4}-[[:xdigit:]]{4}-[[:xdigit:]]{12}$ ]]; then
  echo "Invalid simulator UDID: $udid" >&2
  exit 1
fi
lock_id="$(printf '%s' "$udid" | tr '[:lower:]' '[:upper:]')"
lock_directory="$(python3 -c 'import os, pwd; print(pwd.getpwuid(os.getuid()).pw_dir)')/Library/Caches/io.honua.mobile.mapsmoke/locks"
mkdir -p -m 700 "$lock_directory"
exec 9>>"$lock_directory/$lock_id.lock"
python3 -c '
import fcntl, sys
try:
    fcntl.flock(9, fcntl.LOCK_EX | fcntl.LOCK_NB)
except BlockingIOError:
    sys.exit("Another Honua map smoke is using simulator " + sys.argv[1])
' "$udid"

run_map_smoke() {
  xcrun simctl boot "$udid" >/dev/null 2>&1 || true
  xcrun simctl bootstatus "$udid" -b
  dotnet build "$app_dir/Honua.Mobile.App.csproj" -f net11.0-ios -c "$configuration" -r "$rid" \
    -p:HonuaMapsBuildApple=true -p:HonuaMapSmoke=true -p:ApplicationId="$bundle_id" -p:TreatWarningsAsErrors=true
  app="$app_dir/bin/$configuration/net11.0-ios/$rid/Honua.Mobile.App.app"
  xcrun simctl install "$udid" "$app"
  container="$(xcrun simctl get_app_container "$udid" "$bundle_id" data)"
  result="$container/Documents/honua-ios-map-smoke.txt"
  rm -f "$result"
  bash "$root/scripts/launch-ios-simulator-app.sh" "$udid" "$bundle_id"
  deadline=$((SECONDS + 150))
  while [[ ! -s "$result" && $SECONDS -lt $deadline ]]; do sleep 1; done
  if [[ ! -s "$result" ]]; then
    xcrun simctl spawn "$udid" log show --last 3m --style compact --predicate 'process == "Honua.Mobile.App"' | tail -100 || true
    echo "Timed out waiting for the iOS WKWebView map smoke result." >&2
    exit 1
  fi
  cat "$result"
  echo
  [[ "$(cat "$result")" == PASS ]]
}

run_map_smoke 9>&-
