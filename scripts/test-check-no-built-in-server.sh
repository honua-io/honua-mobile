#!/usr/bin/env bash
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

set -euo pipefail

check="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/check-no-built-in-server.sh"
fixture="$(mktemp -d)"
trap 'rm -rf -- "${fixture}"' EXIT
git -C "${fixture}" init --quiet

expect() {
  local outcome="$1" content="$2" actual=accepted
  printf '%s\n' "${content}" > "${fixture}/sample.cs"
  git -C "${fixture}" add sample.cs
  bash "${check}" "${fixture}" > /dev/null || actual=rejected
  if [[ "${actual}" != "${outcome}" ]]; then
    echo "Expected '${content}' to be ${outcome}, but it was ${actual}." >&2
    exit 1
  fi
}

expect rejected 'BaseUri = new Uri("https://api.honua.io"),'
expect rejected 'export HONUA_BASE_URL=https://staging.demo.honua.com'
expect rejected 'API key: demo_key_field_collection'
expect rejected 'ApiKey = "sk-1234567890abcdef",'
expect accepted 'BaseUri = new Uri("https://honua.example.com"),'
expect accepted 'ApiKey = "your-api-key-here",'
expect accepted 'ApiKey = configuration.ApiKey,'
expect accepted 'xmlns:honua="http://schemas.honua.io/maui/maps"'
expect accepted '[Support](https://honua.io/support.html)'

rm -rf -- "${fixture}/.git"
if bash "${check}" "${fixture}" > /dev/null 2>&1; then
  echo "Expected the check to fail when the search cannot run." >&2
  exit 1
fi

echo "Verified check-no-built-in-server.sh."
