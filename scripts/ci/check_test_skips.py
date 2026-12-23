#!/usr/bin/env python3
"""Fail when a test run holds a skipped test that tests/allowed-skips.json does not allow today.

Reads every TRX file under the given directory. Also fails when there is no result file, or when a file holds no
test that ran, because such a run proves nothing.
"""

from __future__ import annotations

import argparse
from datetime import date
import json
from pathlib import Path
import sys
from xml.etree import ElementTree

NAMESPACE = {"trx": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
ALLOWED_SKIPS = Path(__file__).resolve().parents[2] / "tests" / "allowed-skips.json"


def problems(results: Path, allowed: list[dict[str, str]], today: date) -> list[str]:
    expiry_of_test = {entry["test"]: date.fromisoformat(entry["expires"]) for entry in allowed if entry["reason"]}
    files = sorted(results.rglob("*.trx"))
    found = [] if files else [f"{results} holds no test results"]
    for file in files:
        outcomes = ElementTree.parse(file).getroot().findall("trx:Results/trx:UnitTestResult", NAMESPACE)
        skipped = [outcome for outcome in outcomes if outcome.get("outcome") == "NotExecuted"]
        if len(skipped) == len(outcomes):
            found.append(f"No test ran in {file.name}")
        for outcome in skipped:
            name = outcome.get("testName", "")
            expiry = expiry_of_test.get(name)
            reason = outcome.findtext("trx:Output/trx:ErrorInfo/trx:Message", "no reason", NAMESPACE)
            if expiry is None:
                found.append(f"{name} was skipped and is not in {ALLOWED_SKIPS.name}: {reason}")
            elif expiry < today:
                found.append(f"{name} was skipped, and its entry in {ALLOWED_SKIPS.name} expired on {expiry}")
    return found


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("results", type=Path, help="Directory with the TRX files of the run")
    parser.add_argument("--allow-none", action="store_true", help="Refuse the listed skips too")
    arguments = parser.parse_args()
    allowed = [] if arguments.allow_none else json.loads(ALLOWED_SKIPS.read_text(encoding="utf-8"))
    found = problems(arguments.results, allowed, date.today())
    for problem in found:
        print(f"::error::{problem}")
    sys.exit(1 if found else 0)


if __name__ == "__main__":
    main()
