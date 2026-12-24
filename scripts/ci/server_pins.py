#!/usr/bin/env python3
"""Name what the live tests run against, and fail when its pins do not belong together.

Directory.Build.props pins the commit of the SDK conformance suite, the server image, the database image and the
version of the protocol fixtures. The suite at that commit names the images it was written for, and the source of that
server names the protocol version it speaks. A change to one pin alone therefore fails.
"""

from __future__ import annotations

import json
import os
from pathlib import Path
import re
import sys
import time
from urllib.error import URLError
from urllib.request import urlopen
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[2]
SERVER_SOURCES = "https://raw.githubusercontent.com/honua-io/honua-server"
PROPERTIES = {
    "suite-commit": "HonuaConformanceSuiteCommit",
    "server-image": "HonuaServerImage",
    "database-image": "HonuaServerDatabaseImage",
    "fixtures-version": "HonuaConformanceFixturesVersion",
    "fixtures-repository": "HonuaConformanceFixturesRepository",
}
SUITE_USE = re.compile(r"honua-server/\.github/actions/sdk-conformance[\w/-]*@(\S+)")
SERVER_IMAGE = re.compile(r"[\w./-]*honua-server(?::(?!nightly\b)[\w.-]+|@sha256:\w+)")
PROTOCOL_VERSION = re.compile(r'Include="Geospatial\.Grpc"\s+Version="([^"]+)"')


def read_pins(properties: str) -> dict[str, str]:
    document = ElementTree.fromstring(properties)
    return {name: document.findtext(f"PropertyGroup/{element}", "").strip() for name, element in PROPERTIES.items()}


def pin_problems(pins: dict[str, str], lock: dict[str, str], server_packages: str) -> list[str]:
    protocol = PROTOCOL_VERSION.search(server_packages)
    expected = {
        "server-image": lock["serverImage"],
        "database-image": lock["databaseImage"],
        "fixtures-version": protocol.group(1) if protocol else "unknown",
    }
    return [
        f"{PROPERTIES[name]} is {pins[name]}, and the suite at {pins['suite-commit']} belongs with {value}"
        for name, value in expected.items() if pins[name] != value
    ]


def workflow_problems(pins: dict[str, str], texts: dict[str, str]) -> list[str]:
    """A workflow cannot take the commit of an action from a property, so it repeats that pin and no other."""
    found = []
    for name, text in texts.items():
        found += [f"{name} uses the suite at {commit}, and {PROPERTIES['suite-commit']} is {pins['suite-commit']}"
                  for commit in SUITE_USE.findall(text) if commit != pins["suite-commit"]]
        found += [f"{name} names the image {image}. Read it from Directory.Build.props"
                  for image in SERVER_IMAGE.findall(SUITE_USE.sub("", text))]
    return found


def fetch(commit: str, path: str) -> str:
    for attempt in range(1, 5):
        try:
            with urlopen(f"{SERVER_SOURCES}/{commit}/{path}", timeout=30) as response:
                return response.read().decode("utf-8")
        except URLError:
            if attempt == 4:
                raise
            time.sleep(5 * attempt)
    raise AssertionError("unreachable")


def main() -> None:
    pins = read_pins((ROOT / "Directory.Build.props").read_text(encoding="utf-8"))
    lines = [f"{name}={value}" for name, value in pins.items()]
    print("Pinned in Directory.Build.props:", *lines, sep="\n")
    if output := os.environ.get("GITHUB_OUTPUT"):
        with open(output, "a", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(summary, "a", encoding="utf-8") as handle:
            handle.write("### Pins in Directory.Build.props\n\n| Pin | Value |\n| --- | --- |\n")
            handle.writelines(f"| {name} | `{value}` |\n" for name, value in pins.items())

    lock = json.loads(fetch(pins["suite-commit"], "tests/sdk-conformance/server.lock.json"))
    workflows = {str(path.relative_to(ROOT)): path.read_text(encoding="utf-8")
                 for path in sorted((ROOT / ".github").rglob("*.yml"))}
    found = [*pin_problems(pins, lock, fetch(lock["serverSourceCommit"], "Directory.Packages.props")),
             *workflow_problems(pins, workflows)]
    for problem in found:
        print(f"::error::{problem}")
    sys.exit(1 if found else 0)


if __name__ == "__main__":
    main()
