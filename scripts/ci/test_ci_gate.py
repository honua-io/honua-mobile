#!/usr/bin/env python3
"""Tests of the rules that decide which CI jobs run and when the gate is green."""

from __future__ import annotations

from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))

from changed_scopes import changed_paths, changed_scopes
from require_jobs import problems

JOBS = {"changes": "always", "test": "core"}


def needs(result: str, core: str = "true") -> dict:
    return {"changes": {"result": "success", "outputs": {"core": core}}, "test": {"result": result, "outputs": {}}}


class ChangedScopesTests(unittest.TestCase):
    def test_a_dependency_update_selects_every_scope(self) -> None:
        self.assertTrue(all(changed_scopes(["Directory.Packages.props"]).values()))

    def test_a_document_selects_no_scope(self) -> None:
        self.assertFalse(any(changed_scopes(["docs/guides/security.md", "README.md"]).values()))

    def test_every_library_source_selects_the_platform_jobs_and_leaves_packing_to_the_nightly_run(self) -> None:
        for library in sorted((Path(__file__).resolve().parents[2] / "src").iterdir()):
            with self.subTest(library=library.name):
                self.assertEqual({"core": True, "platform": True, "packaging": False},
                                 changed_scopes([f"src/{library.name}/Feature.cs"]))

    def test_a_project_file_selects_packing(self) -> None:
        self.assertTrue(changed_scopes(["src/Honua.Mobile.Maui.Maps/Honua.Mobile.Maui.Maps.csproj"])["packaging"])

    def test_a_check_of_the_packed_files_selects_packing(self) -> None:
        for script in ("check-maps-package.py", "check_package_docs.py"):
            with self.subTest(script=script):
                self.assertTrue(changed_scopes([f"scripts/{script}"])["packaging"])

    def test_shared_build_files_and_the_live_query_test_select_the_platform_jobs(self) -> None:
        for path in ("build/Honua.Mobile.BuildMetadata.props", "tests/Honua.Mobile.Smoke.Tests/SmokeTests.cs",
                     ".github/actions/server-pins/action.yml",
                     "tests/Honua.Mobile.TestSupport/FeatureScenarioServer.cs"):
            with self.subTest(path=path):
                scopes = changed_scopes([path])
                self.assertTrue(scopes["core"] and scopes["platform"])

    def test_a_file_that_moves_out_of_the_sources_counts_at_its_old_path(self) -> None:
        self.assertEqual({"docs/a.cs", "src/a.cs"}, self.paths_after_moving("src/a.cs", "docs/a.cs"))

    def test_a_path_outside_ascii_keeps_its_name(self) -> None:
        self.assertEqual({"src/\u00e9.cs", "src/b.cs"}, self.paths_after_moving("src/b.cs", "src/\u00e9.cs"))

    def paths_after_moving(self, source: str, target: str) -> set[str]:
        with tempfile.TemporaryDirectory() as directory:
            repository = Path(directory)

            def git(*arguments: str) -> None:
                subprocess.run(["git", "-c", "user.name=test", "-c", "user.email=test@example.com", *arguments],
                               cwd=repository, check=True, capture_output=True)

            git("init")
            (repository / source).parent.mkdir(parents=True)
            (repository / source).write_text("class A;\n", encoding="utf-8")
            git("add", ".")
            git("commit", "-m", "first")
            (repository / target).parent.mkdir(parents=True, exist_ok=True)
            git("mv", source, target)
            git("commit", "-m", "second")
            return set(changed_paths("HEAD~1..HEAD", repository))

    def test_a_scheduled_run_selects_every_scope(self) -> None:
        self.assertTrue(all(changed_scopes([], run_everything=True).values()))


class RequireJobsTests(unittest.TestCase):
    def test_success_is_accepted(self) -> None:
        self.assertEqual([], problems(needs("success"), JOBS))

    def test_a_needed_job_that_did_not_succeed_is_refused(self) -> None:
        for result in ("skipped", "failure", "cancelled"):
            with self.subTest(result=result):
                self.assertEqual(1, len(problems(needs(result), JOBS)))

    def test_only_a_skip_outside_the_changed_scope_is_accepted(self) -> None:
        self.assertEqual([], problems(needs("skipped", core="false"), JOBS))
        self.assertEqual(1, len(problems(needs("failure", core="false"), JOBS)))

    def test_a_skip_is_refused_when_the_scopes_are_unknown(self) -> None:
        results = needs("skipped")
        results["changes"] = {"result": "failure", "outputs": {}}
        self.assertEqual(2, len(problems(results, JOBS)))

    def test_a_job_missing_on_either_side_is_refused(self) -> None:
        self.assertEqual(1, len(problems(needs("success"), {"changes": "always"})))
        self.assertEqual(1, len(problems(needs("success"), {**JOBS, "build": "core"})))


if __name__ == "__main__":
    unittest.main()
