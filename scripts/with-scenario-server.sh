#!/usr/bin/env bash
# Run a command with HONUA_MOBILE_SMOKE_* set to a loopback server that holds a layer of 2500 features.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/tests/Honua.Mobile.ScenarioServer"
work_dir="$(mktemp -d)"
settings="$work_dir/settings.env"

dotnet build "$project" --configuration Release
dotnet "$project/bin/Release/net11.0/Honua.Mobile.ScenarioServer.dll" 2500 "$settings" &
server=$!
trap 'kill "$server" 2>/dev/null || true; rm -rf "${work_dir:?}"' EXIT

for ((attempt = 1; attempt <= 60; attempt++)); do
  [[ ! -f "$settings" ]] || break
  kill -0 "$server"
  sleep 1
done

set -a
# shellcheck source=/dev/null
source "$settings"
set +a
"$@"
