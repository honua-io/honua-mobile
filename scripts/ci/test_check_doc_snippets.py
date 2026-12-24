#!/usr/bin/env python3
"""Tests of the rules that decide which code of a document is compiled, and how."""

from __future__ import annotations

import importlib.util
from pathlib import Path
import sys
import unittest

SCRIPT = Path(__file__).resolve().parents[1] / "check-doc-snippets.py"
SPEC = importlib.util.spec_from_file_location("check_doc_snippets", SCRIPT)
snippets = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = snippets
SPEC.loader.exec_module(snippets)


class ReadBlocksTests(unittest.TestCase):
    def read(self, markdown: str) -> tuple[list, list[str]]:
        problems = snippets.Problems()
        return snippets.read_blocks("page.md", markdown, problems), problems

    def assert_refused(self, markdown: str, reason: str) -> None:
        problems = self.read(markdown)[1]
        self.assertEqual(1, len(problems), problems)
        self.assertIn(reason, problems[0])

    def test_a_block_keeps_its_line_language_wrapper_and_code(self) -> None:
        blocks, problems = self.read("Text\n\n```csharp wrapper=startup\nRun();\n```\n")
        self.assertEqual([], problems)
        self.assertEqual([("page.md:3", "csharp", "startup", "Run();\n")], [(b.place, b.language, b.wrapper, b.code) for b in blocks])

    def test_other_names_of_the_language_are_compiled(self) -> None:
        for label in ("cs", "c#", "C#", "CSharp"):
            with self.subTest(label=label):
                self.assertEqual("csharp", self.read(f"```{label}\nRun();\n```\n")[0][0].language)

    def test_indented_quoted_and_tilde_fences_are_read(self) -> None:
        for markdown in ("- item\n\n  ```csharp\n  Run();\n  ```\n", "> ```csharp\n> Run();\n> ```\n", "~~~csharp\nRun();\n~~~\n"):
            with self.subTest(markdown=markdown):
                self.assertEqual(["Run();\n"], [block.code for block in self.read(markdown)[0]])

    def test_a_fence_inside_a_longer_fence_is_content(self) -> None:
        self.assertEqual(["```csharp\nsample\n```\n"], [block.code for block in self.read("````text\n```csharp\nsample\n```\n````\n")[0]])

    def test_a_block_without_a_language_is_refused(self) -> None:
        self.assert_refused("```\nRun();\n```\n", "name the language")

    def test_a_block_cannot_ask_to_be_skipped(self) -> None:
        for option in ("skip", "ignore", "no-compile", "wrapper=", "wrapper=../x"):
            with self.subTest(option=option):
                self.assert_refused(f"```csharp {option}\nRun();\n```\n", "is not a block option")

    def test_code_under_another_label_is_refused(self) -> None:
        for block in ("text\nusing Honua.Mobile.Sdk;", "text\nawait client.QueryAsync(request)", "text\nbuilder.Services.AddHonuaScenes()",
                      "text\nvar count = 1;", "text\nclient.QueryAsync(request);", "xml\n<honua:HonuaMapView />", "xml\n<Grid><Label Text=\"a\" /></Grid>",
                      "xml\n<Color x:Key=\"Primary\">#000000</Color>"):
            with self.subTest(block=block):
                self.assert_refused(f"```{block}\n```\n", "label C# as csharp")

    def test_code_that_the_compiler_would_leave_out_is_refused(self) -> None:
        for branch in ("#if ANDROID\nRun();", "#if DEBUG\nRun();\n#else\nnot code", "#if DEBUG\nRun();\n#elif DEBUG\nnot code"):
            with self.subTest(branch=branch):
                self.assert_refused(f"```csharp\n{branch}\n#endif\n```\n", "only #if DEBUG")

    def test_an_unknown_language_is_refused(self) -> None:
        for label in ("c-sharp", "java"):
            with self.subTest(label=label):
                self.assert_refused(f"```{label}\na\n```\n", "is not in the list of languages")

    def test_code_outside_of_a_fence_is_refused(self) -> None:
        for code in ("    await client.QueryAsync(request);", "\tvar count = 1;", "<pre>Run();</pre>"):
            with self.subTest(code=code):
                self.assert_refused(f"Text\n\n{code}\n", "put code in a fence")

    def test_a_tag_that_the_text_names_is_accepted(self) -> None:
        self.assertEqual([], self.read("Do not use `<pre>` here.\n")[1])

    def test_prose_in_a_nested_list_is_accepted(self) -> None:
        for text in ("public in some places (for example a VPN)", "Call `services.AddHonuaScenes()` before you build the app.",
                     "A `<Grid>` works well.", "Register the client;"):
            for start in ("- Startup\n  - Register it.\n    ", "- Startup\n\n    "):
                with self.subTest(text=text, start=start):
                    self.assertEqual([], self.read(f"{start}{text}\n")[1])

    def test_text_that_only_looks_like_code_is_accepted(self) -> None:
        for block in ("text\n1 change waits", "text\nawait the answer of the server (at most 10 s)", "typescript\nawait client.load();", "mermaid\ngraph TD", "bash\nfor a in b; do\n  run\ndone", "xml\n<ApplicationTitle>My app</ApplicationTitle>"):
            with self.subTest(block=block):
                self.assertEqual([], self.read(f"```{block}\n```\n")[1])

    def test_a_block_without_an_end_is_refused(self) -> None:
        self.assert_refused("```csharp\nRun();\n", "no closing fence")

    def test_every_problem_of_a_page_is_reported(self) -> None:
        self.assertEqual(2, len(self.read("```\na\n```\n\n```csharp skip\nb\n```\n")[1]))


class FillWrapperTests(unittest.TestCase):
    def test_usings_move_to_the_top_and_errors_keep_the_line_of_the_page(self) -> None:
        block = snippets.Block("page.md", 10, "csharp", "// In MauiProgram.cs\nusing Honua.Mobile.Sdk;\n\nRun();\n", "startup")
        code = snippets.fill_wrapper("namespace SnippetNamespace;\nvoid M()\n{\n//#snippet\n}\n", block, "Line10")
        self.assertLess(code.index("using Honua.Mobile.Sdk;"), code.index("namespace Line10;"))
        self.assertIn('#line 14 "/page.md"\nRun();\n', code)

    def test_a_using_statement_stays_in_the_method(self) -> None:
        block = snippets.Block("page.md", 1, "csharp", "using var stream = Open();\n", "startup")
        code = snippets.fill_wrapper("{\n//#snippet\n}\n", block, "Line1")
        self.assertLess(code.index("{"), code.index("using var stream"))


class CheckXmlTests(unittest.TestCase):
    def check(self, code: str) -> None:
        snippets.check_xml(snippets.Block("page.md", 1, "xml", code))

    def test_fragments_with_several_elements_and_prefixes_are_accepted(self) -> None:
        self.check('<!-- a --><A android:name="x" /><B />')

    def test_malformed_xml_is_refused(self) -> None:
        with self.assertRaisesRegex(snippets.SnippetError, "not well formed"):
            self.check("<A>")

    def test_an_unknown_package_is_refused(self) -> None:
        with self.assertRaisesRegex(snippets.SnippetError, "no package Honua.Mobile.Core"):
            self.check('<PackageReference Include="Honua.Mobile.Core" Version="1.0.0" />')


class CheckVersionTests(unittest.TestCase):
    def test_a_command_that_installs_another_maui_version_is_refused(self) -> None:
        command = "dotnet add package Microsoft.Maui.Controls --version 11.0.1\n"
        with self.assertRaisesRegex(snippets.SnippetError, "11.0.10"):
            snippets.check_maui_version(snippets.Block("page.md", 1, "bash", command), "11.0.10")


if __name__ == "__main__":
    unittest.main()
