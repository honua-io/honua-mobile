#!/usr/bin/env bash
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

set -euo pipefail

MODE="headless"
if [[ "${1:-}" == "--android" ]]; then
  MODE="android"
  shift
fi

if [[ $# -ne 0 ]]; then
  echo "Usage: $0 [--android]" >&2
  exit 2
fi

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TEMPLATE_DIR="${REPO_ROOT}/templates/honua-fieldcollector"

SCRATCH_DIR="$(mktemp -d)"
cleanup() {
  rm -rf -- "${SCRATCH_DIR}"
}
trap cleanup EXIT

CLI_HOME="${SCRATCH_DIR}/dotnet-home"
mkdir -p "${CLI_HOME}"
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_NOLOGO=1

cp "${REPO_ROOT}/global.json" "${SCRATCH_DIR}/global.json"
cat > "${SCRATCH_DIR}/NuGet.config" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
</configuration>
EOF

APP_DIR="${SCRATCH_DIR}/SampleFieldCollector"

DOTNET_CLI_HOME="${CLI_HOME}" dotnet new install "${TEMPLATE_DIR}" > /dev/null
if missing_server_output="$(DOTNET_CLI_HOME="${CLI_HOME}" dotnet new honua-fieldcollector \
  --name MissingServer \
  --output "${SCRATCH_DIR}/MissingServer" \
  --skipRestore 2>&1)"; then
  echo "Template created a project without a server address." >&2
  exit 1
fi
if ! grep -Fq -- "--serverEndpoint" <<< "${missing_server_output}"; then
  echo "Template does not name the missing server address parameter: ${missing_server_output}" >&2
  exit 1
fi

DOTNET_CLI_HOME="${CLI_HOME}" dotnet new honua-fieldcollector \
  --name SampleFieldCollector \
  --output "${APP_DIR}" \
  --companyName "Acme Field Services" \
  --serverEndpoint "https://field.example.test" \
  --apiKey "sample-api-key" \
  --skipRestore

CSPROJ="${APP_DIR}/SampleFieldCollector.csproj"
XAML="${APP_DIR}/MainPage.xaml"

for required_pkg in \
  "Honua.Mobile.Sdk" \
  "Honua.Mobile.Offline" \
  "Honua.Mobile.Maui" \
  "Honua.Mobile.Maui.Maps"; do
  if ! grep -Fq "Include=\"${required_pkg}\"" "${CSPROJ}"; then
    echo "Template project is missing PackageReference '${required_pkg}'." >&2
    exit 1
  fi
done

if grep -Fq "http://schemas.honua.com/mobile/2024" "${XAML}"; then
  echo "Template MainPage.xaml still references an undefined XAML namespace URI." >&2
  exit 1
fi

if [[ "${MODE}" == "android" ]]; then
  dotnet build "${CSPROJ}" \
    --configuration Release \
    --framework net11.0-android \
    -p:RestoreConfigFile="${SCRATCH_DIR}/NuGet.config" \
    /p:RuntimeIdentifier=android-x64 \
    /p:RuntimeIdentifiers=android-x64 \
    /p:TreatWarningsAsErrors=true
else
  dotnet build "${CSPROJ}" \
    --configuration Release \
    -p:RestoreConfigFile="${SCRATCH_DIR}/NuGet.config" \
    -p:TargetFrameworks=net11.0 \
    -p:TargetFramework=net11.0 \
    /p:TreatWarningsAsErrors=true
fi

echo "Verified honua-fieldcollector template (${MODE})."
