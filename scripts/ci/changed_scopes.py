#!/usr/bin/env python3
"""Decide which groups of CI jobs a change needs.

Reads the changed paths from standard input, one per line, and writes "<scope>=true|false" lines to the file
in GITHUB_OUTPUT, or to standard output. A job may be skipped only when its scope is false.
"""

from __future__ import annotations

import argparse
import os
import re
import sys

BUILD_SETTINGS = r"Directory\.(Build|Packages)\.props|global\.json|NuGet\.config"

SCOPES = {
    "core": rf"(src|apps|templates|proto|quality|scripts|tests|\.github/workflows)/|{BUILD_SETTINGS}|package(-lock)?\.json",
    "platform": (
        rf"(src|apps|templates)/|{BUILD_SETTINGS}"
        r"|tests/(fixtures/maps|Honua\.Mobile\.(Maui\.Tests|Maui\.Maps\.Tests|PlatformSmoke|ScenarioServer|ServerIntegration\.Tests|AndroidMap\.Smoke|AppleMap\.Smoke|WindowsMap\.Smoke))/"
        r"|scripts/(ci/|validate-template|check-maps-package|check-android-packaged-sqlite|with-scenario-server|conformance_layer|platform_smoke_app|native_replica|test-android-|run-(android|ios|windows)-|(install|launch)-ios-)"
        r"|\.github/workflows/(ci|android-native-replica-gate)\.yml"
    ),
    "packaging": (
        rf"{BUILD_SETTINGS}|build/|(src|apps)/.*\.(csproj|props|targets)$|src/Honua\.Mobile\.MapHost/package(-lock)?\.json"
        r"|scripts/check-maps-package\.py|\.github/workflows/(ci|publish-dotnet-mobile)\.yml"
    ),
}


def changed_scopes(paths: list[str], run_everything: bool = False) -> dict[str, bool]:
    return {
        scope: run_everything or any(re.match(pattern, path) for path in paths)
        for scope, pattern in SCOPES.items()
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--all", action="store_true", help="Select every scope, whatever changed")
    run_everything = parser.parse_args().all
    paths = sys.stdin.read().splitlines()
    lines = [f"{scope}={str(selected).lower()}" for scope, selected in changed_scopes(paths, run_everything).items()]
    print("Changed files:", *paths, "Scopes:", *lines, sep="\n")
    if output := os.environ.get("GITHUB_OUTPUT"):
        with open(output, "a", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")


if __name__ == "__main__":
    main()
