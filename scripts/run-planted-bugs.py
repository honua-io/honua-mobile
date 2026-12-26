#!/usr/bin/env python3
"""Plant one bug at a time in the sources and fail unless its tests notice it.

tests/planted-bugs/catalog.json lists the bugs. Each one names a file, an exact text that the file holds once, its
replacement, and the test methods that must fail. The run fails when a bug is not caught by every one of its tests, when
the build breaks, when the text is no longer in the file, or when a listed test does not exist or fails without the bug.
"""

from __future__ import annotations

import argparse
from contextlib import contextmanager
from dataclasses import dataclass
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from typing import Any, Iterator
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "scripts" / "ci"))

from changed_scopes import changed_paths  # noqa: E402

CATALOG = Path("tests/planted-bugs/catalog.json")
RUNNER_FILES = {
    "scripts/run-planted-bugs.py",
    ".github/workflows/planted-bugs.yml",
    "scripts/ci/changed_scopes.py",
}
NAMESPACE = {"trx": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
LIVE_TEST_CLASS = "Live"
BUILD_TIMEOUT_SECONDS = 600
HANGING_TEST_TIMEOUT = "3m"


@dataclass(frozen=True)
class Test:
    """A test method by its full name. Its namespace is the name of its project."""

    name: str

    @property
    def test_class(self) -> str:
        return self.name.split(".")[-2]

    @property
    def project(self) -> str:
        project = self.name.rsplit(".", 2)[0]
        return f"tests/{project}/{project}.csproj"

    @property
    def project_dir(self) -> str:
        return Path(self.project).parent.as_posix()

    @property
    def is_live(self) -> bool:
        return self.test_class.startswith(LIVE_TEST_CLASS)


@dataclass(frozen=True)
class PlantedBug:
    id: str
    file: str
    text: str
    replacement: str
    tests: tuple[Test, ...]

    def is_touched_by(self, paths: set[str]) -> bool:
        test_files = {f"{test.test_class}.cs" for test in self.tests}
        return self.file in paths or any(Path(path).name in test_files for path in paths)


def referenced_test_project_dirs(project: str, root: Path) -> set[str]:
    """Transitively collects repo-relative directories of test helper projects referenced by a test project."""
    resolved: set[str] = set()
    pending = [root / project]
    seen: set[Path] = set()
    root_resolved = root.resolve()
    while pending:
        current = pending.pop().resolve()
        if current in seen or not current.is_file():
            continue
        seen.add(current)
        tree = ElementTree.parse(current).getroot()
        for element in tree.iter():
            if not element.tag.endswith("ProjectReference"):
                continue
            include = element.get("Include", "").replace("\\", "/")
            if not include:
                continue
            target = (current.parent / include).resolve()
            try:
                relative = target.relative_to(root_resolved)
            except ValueError:
                continue
            if relative.parts and relative.parts[0] == "tests":
                resolved.add(relative.parent.as_posix())
                pending.append(target)
    return resolved


def is_helper_change_for_test(test: Test, paths: set[str], referenced_dirs: set[str]) -> bool:
    """True when a shared helper project file or a non-*Tests.cs helper inside the test project changed."""
    project_prefix = f"{test.project_dir}/"
    referenced_prefixes = tuple(f"{directory}/" for directory in referenced_dirs)
    for path in paths:
        if any(path.startswith(prefix) for prefix in referenced_prefixes) and path.endswith((".cs", ".csproj")):
            return True
        if path.startswith(project_prefix) and path.endswith(".cs") and not Path(path).name.endswith("Tests.cs"):
            return True
    return False


@dataclass(frozen=True)
class TestRun:
    """The outcomes of each test method with those of all its data rows, or the output of a build that broke."""

    outcomes: dict[str, set[str]]
    output: str
    is_build_broken: bool = False


def read_catalog(document: list[dict[str, Any]]) -> list[PlantedBug]:
    bugs = [PlantedBug(entry["id"], entry["file"], entry["text"], entry["replacement"],
                       tuple(Test(name) for name in entry["tests"])) for entry in document]
    ids = [bug.id for bug in bugs]
    if len(set(ids)) != len(ids):
        raise ValueError("Two planted bugs have the same id")
    if incomplete := [bug.id for bug in bugs if not bug.tests or bug.text == bug.replacement]:
        raise ValueError(f"These planted bugs have no test or change nothing: {', '.join(incomplete)}")
    return bugs


def select(bugs: list[PlantedBug], paths: set[str], earlier: list[PlantedBug], root: Path = ROOT) -> list[PlantedBug]:
    """The bugs whose file, tests, shared test helpers or entry changed, or all of them when the runner changed."""
    if paths & RUNNER_FILES:
        return bugs
    referenced_by_project: dict[str, set[str]] = {}
    selected: list[PlantedBug] = []
    for bug in bugs:
        if bug not in earlier or bug.is_touched_by(paths):
            selected.append(bug)
            continue
        for test in bug.tests:
            referenced = referenced_by_project.setdefault(
                test.project, referenced_test_project_dirs(test.project, root))
            if is_helper_change_for_test(test, paths, referenced):
                selected.append(bug)
                break
    return selected


def catalog_before(revisions: str, repository: Path) -> list[PlantedBug]:
    """The catalogue at the start of the revisions, which is empty when there was none."""
    if "..." in revisions:
        start = git(repository, "merge-base", *revisions.split("...")).stdout.strip()
    else:
        start = revisions.split("..")[0]
    if not git(repository, "ls-tree", "--name-only", start, "--", CATALOG.as_posix()).stdout:
        return []
    return read_catalog(json.loads(git(repository, "show", f"{start}:{CATALOG.as_posix()}").stdout))


def git(repository: Path, *arguments: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(["git", *arguments], cwd=repository, check=True, capture_output=True, text=True)


def entry_problem(bug: PlantedBug, root: Path) -> str | None:
    file = root / bug.file
    count = file.read_text(encoding="utf-8").count(bug.text) if file.is_file() else 0
    return None if count == 1 else f"{bug.id} is out of date: {bug.file} holds its text {count} times instead of once"


@contextmanager
def planted(bug: PlantedBug, root: Path) -> Iterator[None]:
    file = root / bug.file
    original = file.read_bytes()
    try:
        file.write_bytes(original.replace(bug.text.encode("utf-8"), bug.replacement.encode("utf-8")))
        yield
    finally:
        file.write_bytes(original)


def outcomes(results: Path, tests: tuple[Test, ...]) -> dict[str, set[str]]:
    found: dict[str, set[str]] = {test.name: set() for test in tests}
    for file in results.rglob("*.trx"):
        for result in ElementTree.parse(file).getroot().findall("trx:Results/trx:UnitTestResult", NAMESPACE):
            method = result.get("testName", "").split("(")[0]
            if method in found:
                found[method].add(result.get("outcome", ""))
    return found


def run_tests(tests: tuple[Test, ...]) -> TestRun:
    """Builds and runs the tests."""
    output = ""
    with tempfile.TemporaryDirectory() as results:
        for project in sorted({test.project for test in tests}):
            build = subprocess.run(
                ["dotnet", "build", project, "--configuration", "Release", "--nologo", "--verbosity", "quiet"],
                cwd=ROOT, capture_output=True, text=True, timeout=BUILD_TIMEOUT_SECONDS)
            if build.returncode:
                return TestRun({}, build.stdout + build.stderr, is_build_broken=True)
            names = "|".join(f"FullyQualifiedName={test.name}" for test in tests if test.project == project)
            output += subprocess.run(
                ["dotnet", "test", project, "--no-build", "--configuration", "Release", "--filter", names,
                 "--logger", "trx", "--results-directory", results,
                 "--blame-hang-timeout", HANGING_TEST_TIMEOUT, "--blame-hang-dump-type", "none"],
                cwd=ROOT, capture_output=True, text=True).stdout
        return TestRun(outcomes(Path(results), tests), output)


def baseline_problems(tests: tuple[Test, ...], moment: str) -> list[str]:
    """A test that fails without a planted bug proves nothing when it fails with one."""
    run = run_tests(tests)
    problems = [f"{name} must pass {moment} planted bug, and it ended with {sorted(ended) or 'no result'}"
                for name, ended in run.outcomes.items() if ended != {"Passed"}]
    if run.is_build_broken:
        problems = [f"The build is broken {moment} planted bug"]
    if problems:
        print(run.output)
    return problems


def planted_problems(bug: PlantedBug, run: TestRun) -> list[str]:
    if run.is_build_broken:
        return [f"{bug.id} breaks the build"]
    return [f"{bug.id} was not caught by {name}" for name, ended in run.outcomes.items() if "Failed" not in ended]


def replay(bugs: list[PlantedBug]) -> list[str]:
    problems = [problem for bug in bugs if (problem := entry_problem(bug, ROOT))]
    if problems or not bugs:
        return problems
    every_test = tuple(sorted({test for bug in bugs for test in bug.tests}, key=lambda test: test.name))
    if problems := baseline_problems(every_test, "before the first"):
        return problems
    for bug in bugs:
        with planted(bug, ROOT):
            run = run_tests(bug.tests)
        if found := planted_problems(bug, run):
            print(run.output)
            problems += found
        print(f"{'NOT CAUGHT' if found else 'caught'}: {bug.id}", flush=True)
    return problems + baseline_problems(every_test, "after the last")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    selection = parser.add_mutually_exclusive_group(required=True)
    selection.add_argument("--all", action="store_true", help="Replay every planted bug")
    selection.add_argument("--range", help="Replay the bugs whose file, tests or entry changed between these revisions")
    selection.add_argument("--id", action="append", help="Replay the bug with this id")
    parser.add_argument("--list", action="store_true", help="Name the selected bugs and do not replay them")
    arguments = parser.parse_args()

    bugs = read_catalog(json.loads((ROOT / CATALOG).read_text(encoding="utf-8")))
    if arguments.range:
        bugs = select(bugs, set(changed_paths(arguments.range, ROOT)), catalog_before(arguments.range, ROOT))
    elif arguments.id:
        if unknown := set(arguments.id) - {bug.id for bug in bugs}:
            parser.error(f"The catalogue has no planted bug {', '.join(sorted(unknown))}")
        bugs = [bug for bug in bugs if bug.id in arguments.id]
    print(f"Selected {len(bugs)} planted bugs:", *(bug.id for bug in bugs), sep="\n", flush=True)
    if arguments.list:
        if output := os.environ.get("GITHUB_OUTPUT"):
            needs_server = any(test.is_live for bug in bugs for test in bug.tests)
            with open(output, "a", encoding="utf-8") as handle:
                handle.write(f"count={len(bugs)}\nneeds-server={str(needs_server).lower()}\n")
        return

    problems = replay(bugs)
    for problem in problems:
        print(f"::error::{problem}")
    sys.exit(1 if problems else 0)


if __name__ == "__main__":
    main()
