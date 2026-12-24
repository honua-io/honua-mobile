#!/usr/bin/env python3
"""Tests of the rules that keep the pins of the live tests together."""

from __future__ import annotations

from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))

from server_pins import PROPERTIES, ROOT, pin_problems, read_pins, workflow_problems

PINS = {
    "suite-commit": "a" * 40,
    "server-image": "registry.example/honua-server@sha256:1",
    "database-image": "registry.example/postgis@sha256:2",
    "fixtures-version": "1.7.0",
    "fixtures-repository": "honua-io/geospatial-grpc",
}
LOCK = {"serverImage": PINS["server-image"], "databaseImage": PINS["database-image"]}
SERVER_PACKAGES = '<PackageVersion Include="Geospatial.Grpc" Version="1.7.0" />'
ACTION = "uses: honua-io/honua-server/.github/actions/sdk-conformance"


class PinProblemsTests(unittest.TestCase):
    def test_pins_that_belong_together_are_accepted(self) -> None:
        self.assertEqual([], pin_problems(PINS, LOCK, SERVER_PACKAGES))

    def test_one_pin_changed_alone_is_refused(self) -> None:
        for name in ("server-image", "database-image", "fixtures-version"):
            with self.subTest(name=name):
                problems = pin_problems({**PINS, name: "other"}, LOCK, SERVER_PACKAGES)
                self.assertEqual(1, len(problems))
                self.assertIn(PROPERTIES[name], problems[0])

    def test_a_server_without_a_protocol_version_is_refused(self) -> None:
        self.assertEqual(1, len(pin_problems(PINS, LOCK, "")))

    def test_the_repository_has_every_pin(self) -> None:
        pins = read_pins((ROOT / "Directory.Build.props").read_text(encoding="utf-8"))
        self.assertTrue(all(pins.values()), pins)


class WorkflowProblemsTests(unittest.TestCase):
    def test_the_pinned_suite_and_the_moving_image_are_accepted(self) -> None:
        text = f"{ACTION}@{'a' * 40}\n{ACTION}/verify@{'a' * 40}\nimage: honuaio/honua-server:nightly\n"
        self.assertEqual([], workflow_problems(PINS, {"ci.yml": text}))

    def test_another_suite_commit_is_refused(self) -> None:
        self.assertEqual(1, len(workflow_problems(PINS, {"ci.yml": f"{ACTION}@{'b' * 40}"})))

    def test_an_image_in_a_workflow_is_refused(self) -> None:
        for image in ("ghcr.io/honua-io/honua-server@sha256:abc", "honuaio/honua-server:2026.1"):
            with self.subTest(image=image):
                self.assertEqual(1, len(workflow_problems(PINS, {"ci.yml": f"image: {image}"})))


if __name__ == "__main__":
    unittest.main()
