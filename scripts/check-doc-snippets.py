#!/usr/bin/env python3
# Copyright (c) Honua, Inc. and contributors.
# Licensed under the Apache License, Version 2.0.

"""Compile every C# and XAML block of the documents against the packed packages.

Every opening fence names its language. A C# or XAML block is a complete file, or a fragment that names the file in
tests/Honua.Mobile.DocSnippets/wrappers that it belongs in: ```csharp wrapper=startup. The blocks of a page compile
together, so a page can show a XAML page and its code. XML blocks must be well formed. Nothing can be skipped.
"""

from __future__ import annotations

import argparse
from collections import Counter
from collections.abc import Iterator
from contextlib import contextmanager
from dataclasses import dataclass, field
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "tests" / "Honua.Mobile.DocSnippets"
PACKAGES = ("Honua.Mobile.Sdk", "Honua.Mobile.Offline", "Honua.Mobile.Maui", "Honua.Mobile.Maui.Maps", "Honua.Mobile.Offline.Tasks")
LANGUAGES = {"cs": "csharp", "c#": "csharp"}
SNIPPET = {"csharp": "//#snippet", "xaml": "<!--#snippet-->"}
SUFFIX = {"csharp": ".cs", "xaml": ".xaml"}
FENCE = re.compile(r"^(?P<indent>[ \t]*)(?P<quote>(?:>[ \t]*)*)(?P<fence>`{3,}|~{3,})[ \t]*(?P<info>[^`]*)$")
USING = re.compile(r"\s*using\s+(?:static\s+)?[\w.]+(?:\s*=\s*[\w.<>, ]+)?;\s*")
OTHER_LANGUAGES = {"bash", "json", "markdown", "mermaid", "powershell", "sh", "sql", "text", "typescript", "xml", "yaml"}
CSHARP_CODE = re.compile(
    r"^\s*(?:using [A-Z][\w.]*;|(?:var|await|public|private|protected|internal)\s.*[;={]\s*$|await [\w.]+\()"
    r"|\bnew Honua\w+\s*[({]|\bbuilder\.\w+\.?\w*\(|\bservices\.Add\w+\(", re.MULTILINE)
STATEMENT = re.compile(r"[\w)\]}\"];[ \t]*$", re.MULTILINE)
MAUI_MARKUP = re.compile(
    r"clr-namespace:|<honua:|schemas\.microsoft\.com/dotnet/2021/maui|\bx:(?:Key|Name|Class|DataType)="
    r"|<(?:Border|Button|CollectionView|ContentPage|ContentView|DataTemplate|Entry|Grid|Image|Label|Picker|ScrollView|Shell|ShellContent"
    r"|Slider|StackLayout|Style|Switch|HorizontalStackLayout|VerticalStackLayout)[\s/>]")
CONDITION = re.compile(r"^\s*#\s*(if|elif|else)\b(.*)$", re.MULTILINE)
INLINE_CODE = re.compile(r"(`+).+?\1")
PREFORMATTED = re.compile(r"<pre\b", re.IGNORECASE)


class SnippetError(Exception):
    pass


class Problems(list[str]):
    """The problems found so far, so that one run reports all of them."""

    @contextmanager
    def collect(self) -> Iterator[None]:
        try:
            yield
        except SnippetError as error:
            self.append(str(error))


@dataclass
class Block:
    page: str
    line: int
    language: str
    code: str
    wrapper: str | None = None

    @property
    def place(self) -> str:
        return f"{self.page}:{self.line}"


@dataclass
class Page:
    path: str
    blocks: list[Block] = field(default_factory=list)

    @property
    def compiled_blocks(self) -> list[Block]:
        return [block for block in self.blocks if block.language in SNIPPET]

    @property
    def project(self) -> str:
        return re.sub(r"\W+", "_", self.path.removesuffix(".md"))


def read_blocks(page: str, markdown: str, problems: Problems) -> list[Block]:
    """Returns every fenced block of a page. A fence that hides what it holds is a problem."""
    blocks: list[Block] = []
    lines = markdown.splitlines()
    index = 0
    is_indented_block = False
    while index < len(lines):
        opening = FENCE.match(lines[index])
        start = index + 1
        index += 1
        if opening is None:
            line = INLINE_CODE.sub("", lines[start - 1])
            is_indented_block = line.expandtabs(4).startswith("    ") and (is_indented_block or start == 1 or not lines[start - 2].strip())
            if PREFORMATTED.search(line) or (is_indented_block and holds_code(line, "")):
                problems.append(f"{page}:{start}: put code in a fence, so that it is compiled")
            continue
        is_indented_block = False
        prefix = len(opening["indent"] + opening["quote"])
        content = []
        while index < len(lines) and not is_closing(lines[index], opening["fence"]):
            line = lines[index]
            content.append(line[prefix:] if not line[:prefix].strip(" \t>") else line.lstrip())
            index += 1
        if index == len(lines):
            problems.append(f"{page}:{start}: the block has no closing fence")
        index += 1
        with problems.collect():
            blocks.append(create_block(page, start, opening["info"].split(), "\n".join(content) + "\n"))
    return blocks


def is_closing(line: str, fence: str) -> bool:
    text = line.lstrip(" \t>").rstrip()
    return len(text) >= len(fence) and set(text) == {fence[0]}


def holds_code(text: str, language: str) -> bool:
    if MAUI_MARKUP.search(text):
        return True
    if language == "typescript":
        return False
    return bool(CSHARP_CODE.search(text) or (language == "text" and STATEMENT.search(text)))


def create_block(page: str, line: int, info: list[str], code: str) -> Block:
    place = f"{page}:{line}"
    if not info:
        raise SnippetError(f"{place}: name the language of the block, or text")
    language = LANGUAGES.get(info[0].lower(), info[0].lower())
    if language not in SNIPPET and language not in OTHER_LANGUAGES:
        raise SnippetError(f"{place}: '{info[0]}' is not in the list of languages of this check")
    block = Block(page, line, language, code)
    for option in info[1:]:
        if language not in SNIPPET or not (match := re.fullmatch(r"wrapper=([a-z][a-z0-9-]*)", option)):
            raise SnippetError(f"{place}: '{option}' is not a block option")
        block.wrapper = match[1]
    if language not in SNIPPET and holds_code(code, language):
        raise SnippetError(f"{place}: label C# as csharp and MAUI markup as xaml, so that the block is compiled")
    if language == "csharp" and any((keyword, condition.strip()) != ("if", "DEBUG") for keyword, condition in CONDITION.findall(code)):
        raise SnippetError(f"{place}: only #if DEBUG is compiled; describe other branches in words")
    return block


def find_pages(root: Path, problems: Problems) -> list[Page]:
    names = subprocess.run(
        ["git", "ls-files", "--cached", "--others", "--exclude-standard", "*.md"],
        cwd=root, check=True, capture_output=True, text=True).stdout.splitlines()
    return [Page(name, read_blocks(name, (root / name).read_text("utf-8"), problems)) for name in sorted(names) if (root / name).is_file()]


def write_page(page: Page, directory: Path, used_wrappers: set[str], problems: Problems) -> None:
    """Writes the project that compiles the blocks of a page."""
    directory.mkdir()
    shutil.copy(PROJECT / "Page.csproj", directory / f"{page.project}.csproj")
    shutil.copy(PROJECT / "App.cs", directory)
    for block in page.compiled_blocks:
        with problems.collect():
            write_block(block, directory, used_wrappers)


def write_block(block: Block, directory: Path, used_wrappers: set[str]) -> None:
    name = f"Line{block.line}"
    target = directory / (name + SUFFIX[block.language])
    if block.wrapper is None:
        target.write_text(line_directive(block, 1) + block.code, "utf-8")
        return
    wrapper = PROJECT / "wrappers" / (block.wrapper + SUFFIX[block.language])
    if not wrapper.is_file():
        raise SnippetError(f"{block.place}: there is no wrapper {wrapper.name}")
    used_wrappers.add(wrapper.name)
    target.write_text(fill_wrapper(wrapper.read_text("utf-8"), block, name), "utf-8")
    code_behind = wrapper.with_name(wrapper.name + ".cs")
    if block.language == "xaml" and code_behind.is_file():
        used_wrappers.add(code_behind.name)
        target.with_name(target.name + ".cs").write_text(code_behind.read_text("utf-8").replace("SnippetNamespace", name), "utf-8")


def fill_wrapper(wrapper: str, block: Block, namespace: str) -> str:
    marker = SNIPPET[block.language]
    if wrapper.count(marker) != 1:
        raise SnippetError(f"The wrapper {block.wrapper} needs one line {marker}")
    code = block.code
    usings = ""
    first_line = 1
    if block.language == "csharp":
        lines = code.splitlines(keepends=True)
        count = 0
        while count < len(lines) and (re.fullmatch(r"\s*(//.*)?\s*", lines[count]) or USING.fullmatch(lines[count])):
            count += 1
        usings = line_directive(block, 1) + "".join(lines[:count])
        code = "".join(lines[count:])
        first_line += count
    before, after = wrapper.replace("SnippetNamespace", namespace).split(marker)
    return usings + restore_lines(block) + before + "\n" + line_directive(block, first_line) + code + restore_lines(block) + after


def line_directive(block: Block, first_line: int) -> str:
    return f'#line {block.line + first_line} "/{block.page}"\n' if block.language == "csharp" else ""


def restore_lines(block: Block) -> str:
    return "#line default\n" if block.language == "csharp" else ""


def check_xml(block: Block) -> None:
    body = re.sub(r"^\s*<\?xml[^>]*\?>", "", block.code)
    prefixes = {prefix for prefix in re.findall(r"[<\s/](\w+):\w+", re.sub(r'"[^"]*"', '""', body)) if prefix not in ("xml", "xmlns")}
    declarations = "".join(f' xmlns:{prefix}="urn:{prefix}"' for prefix in sorted(prefixes))
    try:
        document = ET.fromstring(f"<block{declarations}>{re.sub(r'<!DOCTYPE[^>]*>', '', body)}</block>")
    except ET.ParseError as error:
        raise SnippetError(f"{block.place}: the XML is not well formed: {error}") from error
    for reference in document.iter("PackageReference"):
        name = reference.get("Include", "")
        if name.startswith("Honua.Mobile.") and name not in PACKAGES:
            raise SnippetError(f"{block.place}: there is no package {name}")


def check_maui_version(block: Block, version: str) -> None:
    for named in re.findall(r"Microsoft\.Maui\.Controls --version (\S+)", block.code):
        if named != version:
            raise SnippetError(f"{block.place}: the packages need MAUI {version}, not {named}")


def pack(feed: Path, version: str) -> None:
    run(["bash", ROOT / "scripts" / "pack-local.sh", feed, version], ROOT)


def run(command: list[str | Path], directory: Path) -> None:
    result = subprocess.run(command, cwd=directory, check=False, env=dict(os.environ, DOTNET_NOLOGO="1"))
    if result.returncode != 0:
        raise SnippetError(f"{' '.join(str(part) for part in command[:2])} failed")


def write_nuget_config(path: Path, feed: Path) -> None:
    path.write_text(f"""<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
    <add key="packed" value="{feed}" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="packed"><package pattern="Honua.Mobile.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
""", "utf-8")


def read_maui_version() -> str:
    return ET.parse(ROOT / "Directory.Build.props").findtext(".//MauiVersion")


def check(root: Path, scratch: Path) -> str:
    problems = Problems()
    pages = find_pages(root, problems)
    used_wrappers: set[str] = set()
    xml_blocks = [block for page in pages for block in page.blocks if block.language == "xml"]
    for block in xml_blocks:
        with problems.collect():
            check_xml(block)
    maui_version = read_maui_version()
    for block in (block for page in pages for block in page.blocks):
        with problems.collect():
            check_maui_version(block, maui_version)
    pages = [page for page in pages if page.compiled_blocks]
    for page in pages:
        write_page(page, scratch / page.project, used_wrappers, problems)
    unused = {path.name for path in (PROJECT / "wrappers").iterdir()} - used_wrappers
    if root == ROOT and unused:
        problems.append(f"No block uses the wrappers {', '.join(sorted(unused))}")
    if not pages:
        problems.append("The documents hold no C# or XAML block")

    version = f"0.0.0-docs.{time.time_ns()}"
    feed = scratch / "feed"
    pack(feed, version)
    write_nuget_config(scratch / "NuGet.config", feed)
    shutil.copy(ROOT / "global.json", scratch / "global.json")
    entries = "".join(f'<Project Path="{page.project}/{page.project}.csproj" />' for page in pages)
    (scratch / "Pages.slnx").write_text(f"<Solution>{entries}</Solution>", "utf-8")
    try:
        with problems.collect():
            run(["dotnet", "build", scratch / "Pages.slnx", f"-p:HonuaMobileVersion={version}",
                 f"-p:DocsMauiVersion={maui_version}", "-verbosity:quiet", "-consoleLoggerParameters:NoSummary"], scratch)
    finally:
        remove_from_cache(version)
    if problems:
        raise SnippetError("\n".join(problems))
    counts = Counter(block.language for page in pages for block in page.compiled_blocks)
    return (f"Compiled {counts['csharp']} C# and {counts['xaml']} XAML blocks of {len(pages)} pages against the packed packages "
            f"and parsed {len(xml_blocks)} XML blocks.")


def remove_from_cache(version: str) -> None:
    cache = Path(os.environ.get("NUGET_PACKAGES") or Path.home() / ".nuget" / "packages")
    for package in PACKAGES:
        shutil.rmtree(cache / package.lower() / version, ignore_errors=True)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--documents", type=Path, default=ROOT, help="Checkout that holds the documents. Default: this one.")
    arguments = parser.parse_args()
    with tempfile.TemporaryDirectory() as directory:
        try:
            print(check(arguments.documents.resolve(), Path(directory).resolve()))
        except SnippetError as error:
            for problem in str(error).splitlines():
                print(f"::error::{problem}" if os.environ.get("GITHUB_ACTIONS") else f"error: {problem}", file=sys.stderr)
            return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
