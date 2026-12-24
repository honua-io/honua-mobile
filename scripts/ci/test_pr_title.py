import pathlib
import re
import unittest

WORKFLOW = pathlib.Path(__file__).resolve().parents[2] / ".github/workflows/pr-validation.yml"


def read_javascript_regex(name: str) -> re.Pattern[str]:
    pattern, flags = re.search(rf"const {name} = /(.+)/(i?)\.?(?:test|;)", WORKFLOW.read_text("utf-8")).groups()
    return re.compile(pattern, re.IGNORECASE if flags else 0)


class PullRequestTitleTests(unittest.TestCase):
    def test_accepts_conventional_titles(self) -> None:
        for title in ("feat: add a layer", "fix(maui): stop judging", "feat!: drop a method", "fix(sdk)!: rename a member"):
            with self.subTest(title):
                self.assertRegex(title, read_javascript_regex("titleFormat"))

    def test_refuses_other_titles(self) -> None:
        for title in ("add a layer", "feat add a layer", "feat!!: add", "feat!(sdk): add", "feat!:"):
            with self.subTest(title):
                self.assertNotRegex(title, read_javascript_regex("titleFormat"))

    def test_the_marker_asks_for_the_breaking_changes_section(self) -> None:
        self.assertRegex("fix(sdk)!: rename a member", read_javascript_regex("hasBreakingMarker"))
        self.assertNotRegex("fix(sdk): rename a member!: now", read_javascript_regex("hasBreakingMarker"))


if __name__ == "__main__":
    unittest.main()
