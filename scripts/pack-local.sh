#!/usr/bin/env bash
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

# Packs every package from this checkout into a folder, to try them in an app before they are published.
# Without a platform option Maps holds only the net11.0 target, which needs no mobile workload.

set -euo pipefail

usage() {
  echo "Usage: $0 <package-folder> <version> [--android] [--apple]" >&2
  exit 2
}

[[ $# -ge 2 ]] || usage
mkdir -p "$1"
feed="$(cd "$1" && pwd)"
version="$2"
shift 2

platforms=()
for option in "$@"; do
  case "${option}" in
    --android) platforms+=(-p:HonuaMapsBuildAndroid=true) ;;
    --apple) platforms+=(-p:HonuaMapsBuildApple=true) ;;
    *) usage ;;
  esac
done

cd "$(dirname "${BASH_SOURCE[0]}")/.."
if [[ ${#platforms[@]} -gt 0 && ! -f src/Honua.Mobile.MapHost/dist/map-host/map-host.html ]]; then
  echo "Build the map first: npm ci --prefix src/Honua.Mobile.MapHost && npm run build --prefix src/Honua.Mobile.MapHost" >&2
  exit 1
fi
for package in Honua.Mobile.Sdk Honua.Mobile.Offline Honua.Mobile.Maui Honua.Mobile.Offline.Tasks; do
  dotnet pack "src/${package}/${package}.csproj" --configuration Release --output "${feed}" \
    -p:PackageVersion="${version}" -p:Version="${version}" -verbosity:quiet
done
dotnet pack src/Honua.Mobile.Maui.Maps/Honua.Mobile.Maui.Maps.csproj --configuration Release --output "${feed}" \
  -p:PackageVersion="${version}" -p:Version="${version}" -p:HonuaMapsLocalPackage=true ${platforms[@]+"${platforms[@]}"} -verbosity:quiet
