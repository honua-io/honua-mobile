#!/usr/bin/env python3
"""Tests of the rule that every skipped test has a reason and an expiry date."""

from __future__ import annotations

from datetime import date
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))

from check_test_skips import problems

TODAY = date(2026, 12, 23)
SKIPPED = ("Suite.NeedsServer", "NotExecuted")
PASSED = ("Suite.Works", "Passed")


class CheckTestSkipsTests(unittest.TestCase):
    def setUp(self) -> None:
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.results = Path(directory.name)

    def problems(self, *outcomes: tuple[str, str], expires: str | None = None, reason: str = "No server") -> list[str]:
        rows = "".join(
            f'<UnitTestResult testName="{name}" outcome="{outcome}"><Output><ErrorInfo><Message>No server</Message>'
            "</ErrorInfo></Output></UnitTestResult>" for name, outcome in outcomes)
        (self.results / "suite.trx").write_text(
            '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f"<Results>{rows}</Results></TestRun>", encoding="utf-8")
        allowed = [{"test": SKIPPED[0], "reason": reason, "expires": expires}] if expires else []
        return problems(self.results, allowed, TODAY)

    def test_a_run_without_skips_is_accepted(self) -> None:
        self.assertEqual([], self.problems(PASSED))

    def test_a_skip_that_is_not_listed_is_refused_with_its_reason(self) -> None:
        self.assertRegex(self.problems(PASSED, SKIPPED)[0], "NeedsServer.*not in allowed-skips.json: No server")

    def test_a_listed_skip_is_accepted_until_it_expires(self) -> None:
        self.assertEqual([], self.problems(PASSED, SKIPPED, expires="2026-12-23"))
        self.assertRegex(self.problems(PASSED, SKIPPED, expires="2026-12-22")[0], "expired on 2026-12-22")

    def test_an_entry_without_a_reason_allows_nothing(self) -> None:
        self.assertEqual(1, len(self.problems(PASSED, SKIPPED, expires="2027-01-01", reason="")))

    def test_a_run_in_which_no_test_ran_is_refused(self) -> None:
        self.assertEqual(["No test ran in suite.trx"], self.problems())
        self.assertIn("No test ran in suite.trx", self.problems(SKIPPED, expires="2027-01-01"))

    def test_a_missing_result_file_is_refused(self) -> None:
        self.assertEqual(1, len(problems(self.results, [], TODAY)))


if __name__ == "__main__":
    unittest.main()
