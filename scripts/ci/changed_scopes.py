#!/usr/bin/env python3
"""Decide which groups of CI jobs a change needs.

Prints "<scope>=true|false" for each group, and adds the lines to the file in GITHUB_OUTPUT when that is set. A job
may be skipped only when its scope is false.
"""

from __future__ import annotations

import argparse
import os
import re
import subprocess
from pathlib import Path

BUILD_SETTINGS = r"Directory\.(Build|Packages)\.props|global\.json|NuGet\.config"

SCOPES = {
    "core": rf"(src|apps|build|templates|proto|quality|scripts|tests|\.github/(workflows|actions))/|{BUILD_SETTINGS}|package(-lock)?\.json",
    "platform": (
        rf"(src|apps|build|templates)/|{BUILD_SETTINGS}"
        r"|tests/(fixtures/maps|Honua\.Mobile\.(Maui\.Tests|Maui\.Maps\.Tests|PlatformSmoke|Smoke\.Tests|ScenarioServer|TestSupport|ServerIntegration\.Tests|AndroidMap\.Smoke|AppleMap\.Smoke|WindowsMap\.Smoke))/"
        r"|scripts/(ci/|validate-template|check-maps-package|check-android-packaged-sqlite|with-scenario-server|conformance_layer|platform_smoke_app|native_replica|test-android-|run-(android|ios|windows)-|(install|launch)-ios-)"
        r"|\.github/(actions/|workflows/(ci|android-native-replica-gate)\.yml)"
    ),
    "packaging": (
        rf"{BUILD_SETTINGS}|build/|(src|apps)/.*\.(csproj|props|targets)$|src/Honua\.Mobile\.MapHost/package(-lock)?\.json"
        r"|scripts/check(-maps-package|_package_docs)\.py|\.github/workflows/(ci|publish-dotnet-mobile)\.yml"
    ),
}


def changed_scopes(paths: list[str], run_everything: bool = False) -> dict[str, bool]:
    return {
        scope: run_everything or any(re.match(pattern, path) for path in paths)
        for scope, pattern in SCOPES.items()
    }


def changed_paths(revisions: str, repository: Path = Path(".")) -> list[str]:
    """The paths that differ. A moved file counts at its old and its new path."""
    names = subprocess.run(
        ["git", "diff", "--name-only", "--no-renames", "-z", revisions],
        cwd=repository, check=True, capture_output=True, text=True).stdout
    return names.split("\0")[:-1]


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    selection = parser.add_mutually_exclusive_group(required=True)
    selection.add_argument("--all", action="store_true", help="Select every scope, whatever changed")
    selection.add_argument("--range", help="Revisions to compare, as git diff takes them")
    arguments = parser.parse_args()
    paths = [] if arguments.all else changed_paths(arguments.range)
    lines = [f"{scope}={str(selected).lower()}" for scope, selected in changed_scopes(paths, arguments.all).items()]
    print("Changed files:", *paths, "Scopes:", *lines, sep="\n")
    if output := os.environ.get("GITHUB_OUTPUT"):
        with open(output, "a", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")


if __name__ == "__main__":
    main()
