#!/usr/bin/env bash
set -euo pipefail

# FrontBoard can lag behind simctl install and get_app_container on a freshly booted device.
for ((attempt = 1; attempt <= 20; attempt++)); do
  if output="$(xcrun simctl launch --terminate-running-process "$@" 2>&1)"; then
    printf '%s\n' "$output"
    exit 0
  else
    status=$?
  fi
  printf '%s\n' "$output" >&2
  if [[ "$output" != *"is unknown to FrontBoard"* ]] || (( attempt == 20 )); then
    exit "$status"
  fi
  sleep 3
done
