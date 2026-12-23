#!/usr/bin/env python3
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0.

"""Fail when a package has no API documentation, or no symbol package that links to its source."""

from __future__ import annotations

import argparse
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET
from zipfile import ZipFile

SOURCE_LINK = re.compile(rb"https://raw\.githubusercontent\.com/honua-io/honua-mobile/([0-9a-f]{40})/\*")


def check_package_set(directory: Path, package_ids: tuple[str, ...], version: str) -> None:
    problems = [problem for package_id in package_ids for problem in find_problems(directory, package_id, version)]
    if problems:
        raise ValueError("\n".join(problems))
    print(f"Verified the documentation and symbols of {len(package_ids)} packages", flush=True)


def find_problems(directory: Path, package_id: str, version: str) -> list[str]:
    symbols_path = directory / f"{package_id}.{version}.snupkg"
    if not symbols_path.is_file():
        return [f"{package_id} has no symbol package"]
    with ZipFile(directory / f"{package_id}.{version}.nupkg") as package, ZipFile(symbols_path) as symbols:
        names = set(package.namelist())
        assemblies = sorted(name for name in names if name.startswith("lib/") and name.endswith(f"/{package_id}.dll"))
        if not assemblies:
            return [f"{package_id} has no assembly"]
        commit = ET.fromstring(package.read(f"{package_id}.nuspec")).find(".//{*}repository").get("commit", "")
        problems = []
        for assembly in assemblies:
            documentation = assembly.removesuffix(".dll") + ".xml"
            if documentation not in names or not is_documentation(package.read(documentation), package_id):
                problems.append(f"{package_id} has no API documentation for {assembly}")
            pdb = assembly.removesuffix(".dll") + ".pdb"
            if pdb not in symbols.namelist():
                problems.append(f"{package_id} has no symbols for {assembly}")
            elif (link := SOURCE_LINK.search(symbols.read(pdb))) is None or link[1].decode() != commit:
                problems.append(f"The symbols of {assembly} do not link to the source of commit {commit or '<none>'}")
        return problems


def is_documentation(content: bytes, package_id: str) -> bool:
    document = ET.fromstring(content)
    return document.findtext("assembly/name") == package_id and document.find("members/member/summary") is not None


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, help="Directory that holds the packages")
    parser.add_argument("version", help="Version of the packages")
    parser.add_argument("package_ids", nargs="+", metavar="package-id")
    arguments = parser.parse_args()
    try:
        check_package_set(arguments.directory, arguments.package_ids, arguments.version)
    except ValueError as problems:
        print(problems, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
