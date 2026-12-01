#!/usr/bin/env bash
set -euo pipefail

udid="${1:?missing simulator UDID}"
app="${2:?missing app bundle}"
previous_bundle_id="${3:-}"

# The hosted simulator can shut down between a successful boot and installation.
for attempt in 1 2; do
  xcrun simctl bootstatus "$udid" -b
  if [[ -n "$previous_bundle_id" ]]; then
    xcrun simctl uninstall "$udid" "$previous_bundle_id" >/dev/null 2>&1 || true
  fi
  if output="$(xcrun simctl install "$udid" "$app" 2>&1)"; then
    exit 0
  else
    status=$?
  fi
  printf '%s\n' "$output" >&2
  if [[ "$output" != *'Unable to lookup in current state: Shutdown'* || "$attempt" == 2 ]]; then
    exit "$status"
  fi
done
