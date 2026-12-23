#!/usr/bin/env python3
"""Tests of the rules that decide which CI jobs run and when the gate is green."""

from __future__ import annotations

from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))

from changed_scopes import changed_scopes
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
