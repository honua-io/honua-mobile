#!/usr/bin/env python3
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0.

"""Pack Maps and build a standalone Windows consumer using the candidate packages."""

import argparse
import filecmp
import json
import os
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
MAPS = "Honua.Mobile.Maui.Maps"
MOBILE_DEPENDENCIES = ("Honua.Mobile.Sdk", "Honua.Mobile.Offline", "Honua.Mobile.Maui", MAPS)
WINDOWS_TFM = "net11.0-windows10.0.19041.0"
HOST = ROOT / "src" / "Honua.Embed" / "dist" / "map-host"


def nuget_config(path, local_feed=None):
    config = ET.Element("configuration")
    sources = ET.SubElement(config, "packageSources")
    ET.SubElement(sources, "clear")
    ET.SubElement(sources, "add", key="nuget.org", value="https://api.nuget.org/v3/index.json")
    if local_feed:
        ET.SubElement(sources, "add", key="candidate", value=str(local_feed))
        mapping = ET.SubElement(config, "packageSourceMapping")
        ET.SubElement(ET.SubElement(mapping, "packageSource", key="candidate"), "package", pattern="Honua.Mobile.*")
        ET.SubElement(ET.SubElement(mapping, "packageSource", key="nuget.org"), "package", pattern="*")
    ET.ElementTree(config).write(path, encoding="utf-8", xml_declaration=True)


def check_package(version, output, scratch):
    package_dir = scratch / "packages"
    package_dir.mkdir()
    config = scratch / "NuGet.config"
    nuget_config(config)

    # Build the dependency graph at the same version that NuGet encodes in the Maps nuspec.
    for name in MOBILE_DEPENDENCIES:
        project = ROOT / "src" / name / f"{name}.csproj"
        subprocess.run(
            ["dotnet", "pack", project, "-c", "Release", "-o", package_dir,
             f"-p:RestoreConfigFile={config}", f"-p:PackageVersion={version}",
             f"-p:Version={version}", "-p:TreatWarningsAsErrors=true"],
            cwd=ROOT, check=True,
        )

    maps = package_dir / f"{MAPS}.{version}.nupkg"
    with ZipFile(maps) as archive:
        assemblies = {name for name in archive.namelist() if name.startswith("lib/") and name.endswith(f"/{MAPS}.dll")}
        # NuGet canonicalizes the Windows platform version by omitting its trailing zero.
        expected = {f"lib/net11.0/{MAPS}.dll", f"lib/net11.0-windows10.0.19041/{MAPS}.dll"}
        if assemblies != expected:
            raise ValueError(f"Unexpected Maps assemblies: {sorted(assemblies)}")

    consumer = scratch / "consumer"
    consumer.mkdir()
    project = consumer / "Consumer.csproj"
    project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>{WINDOWS_TFM}</TargetFramework>
    <WindowsPackageType>None</WindowsPackageType>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="{MAPS}" Version="[{version}]" /></ItemGroup>
</Project>
""", encoding="utf-8")
    (consumer / "Consumer.cs").write_text(
        "public class Consumer { public Honua.Mobile.Maui.Controls.HonuaMapView? Map { get; set; } }\n",
        encoding="utf-8",
    )
    nuget_config(config, package_dir)
    env = dict(os.environ, NUGET_PACKAGES=str(scratch / "restored"))
    consumer_output = scratch / "output"
    subprocess.run(
        ["dotnet", "build", project, "-c", "Release", "-o", consumer_output,
         "--disable-build-servers", f"-p:RestoreConfigFile={config}"],
        cwd=ROOT, check=True, env=env,
    )
    assets = json.loads((consumer / "obj" / "project.assets.json").read_text(encoding="utf-8-sig"))
    restored = next(iter(assets["targets"].values()))
    for name in MOBILE_DEPENDENCIES:
        if f"{name}/{version}" not in restored:
            raise ValueError(f"Consumer did not restore {name} at {version}")
    windows_dll = f"lib/net11.0-windows10.0.19041/{MAPS}.dll"
    if windows_dll not in restored[f"{MAPS}/{version}"]["compile"]:
        raise ValueError("Windows consumer did not select the platform-specific Maps assembly")

    expected_files = {p.relative_to(HOST) for p in HOST.rglob("*") if p.is_file()}
    installed = consumer_output / "HonuaMapAssets"
    actual_files = {p.relative_to(installed) for p in installed.rglob("*") if p.is_file()}
    if Path("map-host.html") not in expected_files or actual_files != expected_files:
        raise ValueError(f"Consumer host asset mismatch: {sorted(expected_files ^ actual_files)}")
    for path in expected_files:
        if not filecmp.cmp(HOST / path, installed / path, shallow=False):
            raise ValueError(f"Consumer asset differs from map-host build: {path}")

    output.mkdir(parents=True, exist_ok=True)
    shutil.copy2(maps, output / maps.name)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("version", help="Mobile NuGet candidate version")
    parser.add_argument("output", type=Path, help="Output directory for the checked Maps package")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        check_package(args.version, args.output.resolve(), Path(directory))
