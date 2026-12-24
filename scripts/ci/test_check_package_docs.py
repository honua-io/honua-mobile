from pathlib import Path
import sys
import tempfile
import unittest
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))

from check_package_docs import find_problems  # noqa: E402

PACKAGE = "Honua.Mobile.Sdk"
COMMIT = "a" * 40
DOCUMENTATION = (
    f"<doc><assembly><name>{PACKAGE}</name></assembly>"
    "<members><member name='T:Client'><summary>Reads features.</summary></member></members></doc>"
)
SYMBOLS = f'BSJB{{"documents":{{"/_/*":"https://raw.githubusercontent.com/honua-io/honua-mobile/{COMMIT}/*"}}}}'


class PackageDocsTests(unittest.TestCase):
    def setUp(self) -> None:
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)

    def find(self, documentation: str | None = DOCUMENTATION, symbols: str | None = SYMBOLS) -> list[str]:
        with ZipFile(self.directory / f"{PACKAGE}.1.0.0.nupkg", "w") as package:
            package.writestr(f"{PACKAGE}.nuspec", f"<package><metadata><repository commit='{COMMIT}' /></metadata></package>")
            package.writestr(f"lib/net11.0/{PACKAGE}.dll", "")
            if documentation:
                package.writestr(f"lib/net11.0/{PACKAGE}.xml", documentation)
        if symbols is not None:
            with ZipFile(self.directory / f"{PACKAGE}.1.0.0.snupkg", "w") as package:
                if symbols:
                    package.writestr(f"lib/net11.0/{PACKAGE}.pdb", symbols)
        return find_problems(self.directory, PACKAGE, "1.0.0")

    def test_accepts_a_documented_package_with_linked_symbols(self) -> None:
        self.assertEqual([], self.find())

    def test_refuses_a_package_without_documentation(self) -> None:
        empty = DOCUMENTATION.split("<member ")[0] + "</members></doc>"
        for documentation in (None, empty):
            with self.subTest(documentation):
                self.assertEqual([f"{PACKAGE} has no API documentation for lib/net11.0/{PACKAGE}.dll"], self.find(documentation))

    def test_refuses_missing_symbols(self) -> None:
        self.assertEqual([f"{PACKAGE} has no symbol package"], self.find(symbols=None))
        self.assertEqual([f"{PACKAGE} has no symbols for lib/net11.0/{PACKAGE}.dll"], self.find(symbols=""))

    def test_refuses_symbols_that_do_not_link_to_the_source_of_the_package(self) -> None:
        for symbols in ("BSJB", SYMBOLS.replace(COMMIT, "b" * 40)):
            with self.subTest(symbols):
                self.assertIn("do not link to the source", self.find(symbols=symbols)[0])

    def test_workflows_keep_symbols_with_their_packages(self) -> None:
        for name in ("ci.yml", "publish-dotnet-mobile.yml"):
            with self.subTest(name):
                workflow = (ROOT / ".github/workflows" / name).read_text("utf-8")
                self.assertGreater(workflow.count("*.nupkg"), 0)
                self.assertEqual(workflow.count("*.nupkg"), workflow.count("*.snupkg"))


if __name__ == "__main__":
    unittest.main()
