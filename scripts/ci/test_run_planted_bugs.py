from importlib.util import module_from_spec, spec_from_file_location
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
SPEC = spec_from_file_location("run_planted_bugs", ROOT / "scripts/run-planted-bugs.py")
assert SPEC and SPEC.loader
runner = module_from_spec(SPEC)
sys.modules[SPEC.name] = runner
SPEC.loader.exec_module(runner)

TEST = "Honua.Mobile.Offline.Tests.QueueTests.Keeps"


def make_bug(**changes: object) -> "runner.PlantedBug":
    entry = {"id": "bug", "file": "src/Queue.cs", "text": "keep()", "replacement": "drop()", "tests": [TEST]}
    return runner.read_catalog([{**entry, **changes}])[0]


class PlantedBugTests(unittest.TestCase):
    def test_every_entry_of_the_catalog_fits_the_sources(self) -> None:
        bugs = runner.read_catalog(json.loads((ROOT / runner.CATALOG).read_text(encoding="utf-8")))
        self.assertEqual([], [problem for bug in bugs if (problem := runner.entry_problem(bug, ROOT))])
        self.assertEqual([], [test.name for bug in bugs for test in bug.tests if not (ROOT / test.project).is_file()])

    def test_catalog_refuses_an_entry_that_cannot_fail(self) -> None:
        for changes in ({"tests": []}, {"replacement": "keep()"}):
            with self.assertRaises(ValueError):
                make_bug(**changes)

    def test_changed_source_or_test_selects_its_bugs(self) -> None:
        bug = make_bug()
        for path in ("src/Queue.cs", "tests/Honua.Mobile.Offline.Tests/QueueTests.cs",
                     "scripts/run-planted-bugs.py", "scripts/ci/changed_scopes.py"):
            self.assertEqual([bug], runner.select([bug], {path}, [bug]), path)
        self.assertEqual([], runner.select([bug], {"src/Other.cs"}, [bug]))

    def test_changed_shared_test_helper_selects_bugs_in_affected_projects(self) -> None:
        offline_bug = make_bug()
        sdk_bug = make_bug(id="sdk-bug", file="src/Client.cs",
                           tests=["Honua.Mobile.Sdk.Tests.ClientTests.Reads"])
        both = [offline_bug, sdk_bug]
        # A helper file in TestSupport (referenced by both projects) selects both bugs.
        self.assertEqual(both, runner.select(both, {"tests/Honua.Mobile.TestSupport/FeatureScenarioServer.cs"}, both))
        # A project-local helper file selects only bugs with tests in that project.
        self.assertEqual([offline_bug], runner.select(both, {"tests/Honua.Mobile.Offline.Tests/TestCulture.cs"}, both))
        # An unrelated helper in another project (not referenced by these) selects nothing.
        self.assertEqual([], runner.select(both, {"tests/Honua.Mobile.Maui.Maps.Tests/FakeHonuaMapRenderer.cs"}, both))
        # An unrelated *Tests.cs file in the same project does not select unrelated bugs.
        self.assertEqual([], runner.select(both, {"tests/Honua.Mobile.Offline.Tests/OtherTests.cs"}, both))

    def test_changed_referenced_helper_project_follows_csproj_references(self) -> None:
        bug = make_bug()
        with TemporaryDirectory() as directory:
            root = Path(directory)
            test_proj = root / "tests/Honua.Mobile.Offline.Tests/Honua.Mobile.Offline.Tests.csproj"
            helper_proj = root / "tests/Honua.Mobile.SharedHelpers/Honua.Mobile.SharedHelpers.csproj"
            test_proj.parent.mkdir(parents=True)
            helper_proj.parent.mkdir(parents=True)
            test_proj.write_text(
                '<Project><ItemGroup>'
                '<ProjectReference Include="..\\Honua.Mobile.SharedHelpers\\Honua.Mobile.SharedHelpers.csproj" />'
                '</ItemGroup></Project>',
                encoding="utf-8")
            helper_proj.write_text("<Project />", encoding="utf-8")
            self.assertEqual(
                [bug],
                runner.select([bug], {"tests/Honua.Mobile.SharedHelpers/FakeClock.cs"}, [bug], root=root))
            self.assertEqual(
                [],
                runner.select([bug], {"tests/Honua.Mobile.Unrelated/FakeClock.cs"}, [bug], root=root))

    def test_changed_nested_helper_in_test_project_selects_project_bugs(self) -> None:
        bug = make_bug()
        self.assertEqual(
            [bug],
            runner.select([bug], {"tests/Honua.Mobile.Offline.Tests/Fixtures/SeedHelper.cs"}, [bug]))

    def test_changed_shared_helper_selects_live_bugs_and_sets_needs_server(self) -> None:
        live_bug = make_bug(id="live", file="src/Sync.cs",
                            tests=["Honua.Mobile.ServerIntegration.Tests.LiveOfflineSyncTests.Syncs"])
        self.assertEqual(
            [live_bug],
            runner.select([live_bug], {"tests/Honua.Mobile.ServerIntegration.Tests/LiveConformanceServer.cs"}, [live_bug]))
        self.assertTrue(live_bug.tests[0].is_live)

    def test_new_or_changed_entry_selects_only_itself(self) -> None:
        kept, changed = make_bug(), make_bug(id="changed")
        paths = {"tests/planted-bugs/catalog.json"}
        self.assertEqual([changed], runner.select([kept, changed], paths, [kept]))
        self.assertEqual([changed], runner.select([kept, changed], paths, [kept, make_bug(id="changed", replacement="")]))

    def test_catalog_before_a_change_is_that_of_its_first_revision(self) -> None:
        with TemporaryDirectory() as directory:
            root = Path(directory)

            def commit() -> str:
                runner.git(root, "add", "--all")
                runner.git(root, "-c", "user.name=test", "-c", "user.email=test@example.com",
                           "commit", "--quiet", "--allow-empty", "--message", "change")
                return runner.git(root, "rev-parse", "HEAD").stdout.strip()

            runner.git(root, "init", "--quiet")
            empty = commit()
            catalog = root / runner.CATALOG
            catalog.parent.mkdir(parents=True)
            catalog.write_text(json.dumps([{"id": "bug", "file": "src/Queue.cs", "text": "keep()",
                                            "replacement": "drop()", "tests": [TEST]}]), encoding="utf-8")
            filled = commit()
            catalog.write_text("[]", encoding="utf-8")
            cleared = commit()
            for separator in ("..", "..."):
                self.assertEqual([], runner.catalog_before(f"{empty}{separator}{filled}", root))
                self.assertEqual([make_bug()], runner.catalog_before(f"{filled}{separator}{cleared}", root))

    def test_text_that_is_missing_or_repeated_is_out_of_date(self) -> None:
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "src").mkdir()
            file = root / "src/Queue.cs"
            for source, is_current in (("keep();", True), ("save();", False), ("keep(); keep();", False)):
                file.write_text(source, encoding="utf-8")
                self.assertEqual(is_current, runner.entry_problem(make_bug(), root) is None, source)

    def test_file_is_restored_after_a_failure(self) -> None:
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "src").mkdir()
            file = root / "src/Queue.cs"
            file.write_bytes(b"\xef\xbb\xbfkeep();\r\n")
            with self.assertRaises(RuntimeError), runner.planted(make_bug(), root):
                self.assertEqual(b"\xef\xbb\xbfdrop();\r\n", file.read_bytes())
                raise RuntimeError
            self.assertEqual(b"\xef\xbb\xbfkeep();\r\n", file.read_bytes())

    def test_one_failed_row_of_a_theory_catches_the_bug(self) -> None:
        with TemporaryDirectory() as directory:
            Path(directory, "results.trx").write_text(
                f'<TestRun xmlns="{runner.NAMESPACE["trx"]}"><Results>'
                f'<UnitTestResult testName="{TEST}(row: 1)" outcome="Passed" />'
                f'<UnitTestResult testName="{TEST}(row: 2)" outcome="Failed" />'
                f'<UnitTestResult testName="{TEST}Longer" outcome="Failed" />'
                "</Results></TestRun>", encoding="utf-8")
            self.assertEqual({TEST: {"Passed", "Failed"}}, runner.outcomes(Path(directory), make_bug().tests))

    def replay(self, *runs: "runner.TestRun") -> list[str]:
        with mock.patch.object(runner, "entry_problem", return_value=None), \
                mock.patch.object(runner, "planted"), \
                mock.patch.object(runner, "run_tests", side_effect=runs):
            return runner.replay([make_bug()])

    def test_only_a_failing_test_that_passes_without_the_bug_catches_it(self) -> None:
        passed, failed, missing = (runner.TestRun({TEST: ended}, "") for ended in ({"Passed"}, {"Failed"}, set()))
        self.assertEqual([], self.replay(passed, failed, passed))
        self.assertIn("was not caught", self.replay(passed, passed, passed)[0])
        self.assertIn("was not caught", self.replay(passed, missing, passed)[0])
        self.assertIn("before the first planted bug", self.replay(missing)[0])
        self.assertIn("before the first planted bug", self.replay(failed)[0])
        self.assertIn("after the last planted bug", self.replay(passed, failed, failed)[0])
        broken_build = runner.TestRun({}, "CS1002", is_build_broken=True)
        self.assertIn("breaks the build", self.replay(passed, broken_build, passed)[0])


if __name__ == "__main__":
    unittest.main()
