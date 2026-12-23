#!/usr/bin/env bash
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

# Fails when a tracked file names a Honua-hosted server or carries a credential value.
# Examples use https://honua.example.com and "your-api-key-here".

set -euo pipefail

cd "${1:-$(dirname "${BASH_SOURCE[0]}")/..}"

self=":(exclude)scripts/*check-no-built-in-server.sh"
failed=0

report() {
  local message="$1" matches="$2"
  if [[ -n "${matches}" ]]; then
    printf '%s\n' "${matches}"
    echo "::error::${message}"
    failed=1
  fi
}

report "Name no Honua-hosted server. Use https://honua.example.com in examples." \
  "$(git grep -nIiP '(?<![a-z0-9.-])(?!schemas\.|www\.)([a-z0-9-]+\.)+honua\.(io|com)\b' -- . "${self}" || true)"

report "Publish no credential. Use \"your-api-key-here\" in examples." \
  "$(git grep -nIP 'demo_key_\w+|\b(ApiKey|BearerToken)\s*=\s*"(?!your-|YOUR_|")[^"]+"' -- . ':(exclude)tests/' "${self}" || true)"

exit "${failed}"
