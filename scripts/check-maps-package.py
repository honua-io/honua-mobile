#!/usr/bin/env python3
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0.

"""Pack Maps, build clean NuGet consumers, and exercise the installed Windows map host."""

import argparse
import hashlib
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


def asset_hashes(directory):
    return {
        path.relative_to(directory).as_posix(): hashlib.sha256(path.read_bytes()).hexdigest()
        for path in directory.rglob("*") if path.is_file()
    }


def check_consumer(tfm, version, config, scratch, package_dir):
    windows = tfm == WINDOWS_TFM
    consumer = scratch / tfm
    consumer.mkdir()
    project = consumer / "Consumer.csproj"
    project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>{tfm}</TargetFramework>
    <OutputType>{"Library" if windows else "Exe"}</OutputType>
    <WindowsPackageType>None</WindowsPackageType>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="{MAPS}" Version="[{version}]" /></ItemGroup>
</Project>
""", encoding="utf-8")
    if windows:
        code = "public class Consumer { public Honua.Mobile.Maui.Controls.HonuaMapView? Map { get; set; } }"
    else:
        code = """using Honua.Mobile.Maui.Maps;
using var controller = new HonuaMapController();
if (controller.Camera != HonuaCameraState.Default) throw new System.Exception("Unexpected initial camera");"""
    (consumer / "Consumer.cs").write_text(code + "\n", encoding="utf-8")
    env = dict(os.environ, NUGET_PACKAGES=str(scratch / "restored"))
    output = consumer / "output"
    options = cross_target(windows)
    if options:
        # MAUI's native PRI resources require the Windows SDK's MakePri.exe.
        # Cross-build the consumer and deploy its content without expanding those resources.
        options.append("-p:ExpandPriResources=false")
    subprocess.run(
        ["dotnet", "build", project, "-c", "Release", "-o", output, "--disable-build-servers",
         f"-p:RestoreConfigFile={config}", *options],
        cwd=ROOT, check=True, env=env,
    )
    assets = json.loads((consumer / "obj" / "project.assets.json").read_text(encoding="utf-8-sig"))
    restored = next(iter(assets["targets"].values()))
    for name in MOBILE_DEPENDENCIES:
        key = f"{name}/{version}"
        if key not in restored or assets["libraries"][key]["type"] != "package":
            raise ValueError(f"{tfm} did not restore {key} as a NuGet package")
        # Verify the bytes NuGet installed even when a candidate version already exists publicly.
        relative = assets["libraries"][key]["path"]
        installed = Path(env["NUGET_PACKAGES"]) / relative / f"{name}.{version}.nupkg".lower()
        if installed.read_bytes() != (package_dir / f"{name}.{version}.nupkg").read_bytes():
            raise ValueError(f"{tfm} installed different bytes for {key}")
    lib_tfm = "net11.0-windows10.0.19041" if windows else tfm
    dll = f"lib/{lib_tfm}/{MAPS}.dll"
    maps = restored[f"{MAPS}/{version}"]
    if dll not in maps["compile"] or dll not in maps["runtime"]:
        raise ValueError(f"{tfm} did not select {dll}")
    if not windows:
        subprocess.run(["dotnet", output / "Consumer.dll"], cwd=ROOT, check=True, env=env)
        if (output / "HonuaMapAssets").exists():
            raise ValueError("The headless consumer unexpectedly deployed browser assets")
    print(f"Verified {tfm} consumer using {dll}", flush=True)
    return output


def cross_target(windows):
    return ["-p:EnableWindowsTargeting=true"] if windows and os.name != "nt" else []


def check_package(version, output, scratch):
    package_dir = scratch / "packages"
    package_dir.mkdir()
    config = scratch / "NuGet.config"
    nuget_config(config)

    # Pack the dependency graph at the version that NuGet encodes in the Maps nuspec.
    for name in MOBILE_DEPENDENCIES:
        project = ROOT / "src" / name / f"{name}.csproj"
        subprocess.run(
            ["dotnet", "pack", project, "-c", "Release", "-o", package_dir,
             f"-p:RestoreConfigFile={config}", f"-p:PackageVersion={version}",
             f"-p:Version={version}", "-p:TreatWarningsAsErrors=true", *cross_target(name == MAPS)],
            cwd=ROOT, check=True,
        )

    maps = package_dir / f"{MAPS}.{version}.nupkg"
    with ZipFile(maps) as archive:
        if f"buildTransitive/{MAPS}.targets" not in archive.namelist():
            raise ValueError("The package is missing the MSBuild target that deploys the Windows host assets")
        assemblies = {name for name in archive.namelist() if name.startswith("lib/") and name.endswith(f"/{MAPS}.dll")}
        # NuGet canonicalizes the Windows platform version by omitting its trailing zero.
        expected = {f"lib/net11.0/{MAPS}.dll", f"lib/net11.0-windows10.0.19041/{MAPS}.dll"}
        if assemblies != expected:
            raise ValueError(f"Unexpected Maps assemblies: {sorted(assemblies)}")
        prefix = "HonuaMapAssets/"
        bundle = {
            name[len(prefix):]: hashlib.sha256(archive.read(name)).hexdigest()
            for name in archive.namelist() if name.startswith(prefix) and not name.endswith("/")
        }
    if "map-host.html" not in bundle or bundle != asset_hashes(HOST):
        raise ValueError("The packaged map host differs from the slim embed build")

    nuget_config(config, package_dir)
    check_consumer("net11.0", version, config, scratch, package_dir)
    windows = check_consumer(WINDOWS_TFM, version, config, scratch, package_dir)
    installed_host = windows / "HonuaMapAssets"
    if asset_hashes(installed_host) != bundle:
        raise ValueError("The installed Windows map host differs from the candidate package")
    print(f"Verified {len(bundle)} installed host assets against {maps.name}", flush=True)
    subprocess.run(
        [shutil.which("npm"), "run", "test:map-host:browser", "--", "--grep", "bundled host renders"],
        cwd=ROOT / "src" / "Honua.Embed", check=True,
        env=dict(os.environ, HONUA_MAP_BROWSER_ASSET_DIR=str(installed_host)),
    )
    output.mkdir(parents=True, exist_ok=True)
    shutil.copy2(maps, output / maps.name)
    print(f"Verified package: {output / maps.name}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("version", help="Mobile NuGet candidate version")
    parser.add_argument("output", type=Path, help="Output directory for the checked Maps package")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        check_package(args.version, args.output.resolve(), Path(directory))
