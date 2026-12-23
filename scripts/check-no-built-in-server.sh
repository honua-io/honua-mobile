#!/usr/bin/env bash
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

# Fails when a tracked file names a Honua-hosted server or carries a credential value.
# Examples use https://honua.example.com and "your-api-key-here".

set -euo pipefail

cd "${1:-$(dirname "${BASH_SOURCE[0]}")/..}"

self=":(exclude)scripts/*check-no-built-in-server.sh"
failed=0

# git grep exits with 1 when nothing matches; any higher status means the check did not run.
matches_of() {
  local status=0
  git grep -nIP "$@" || status=$?
  ((status <= 1))
}

report() {
  local message="$1" matches="$2"
  if [[ -n "${matches}" ]]; then
    printf '%s\n' "${matches}"
    echo "::error::${message}"
    failed=1
  fi
}

hosts="$(matches_of -i '(?<![a-z0-9.-])(?!schemas\.|www\.)([a-z0-9-]+\.)+honua\.(io|com)\b' -- . "${self}")"
report "Name no Honua-hosted server. Use https://honua.example.com in examples." "${hosts}"

credentials="$(matches_of 'demo_key_\w+|\b(ApiKey|BearerToken)\s*=\s*"(?!your-|YOUR_|")[^"]+"' -- . ':(exclude)tests/' "${self}")"
report "Publish no credential. Use \"your-api-key-here\" in examples." "${credentials}"

exit "${failed}"
