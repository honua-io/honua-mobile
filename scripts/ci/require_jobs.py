#!/usr/bin/env python3
"""Fail unless every job that a change needs has succeeded.

NEEDS holds the "needs" context of the gate job as JSON. The arguments name every job of the gate as
"<job>=<scope>". A job may be skipped only when the job "changes" reported its scope as false. The scope
"always" allows no skip.
"""

from __future__ import annotations

import json
import os
import sys
from typing import Any


def problems(needs: dict[str, Any], scope_of_job: dict[str, str]) -> list[str]:
    scopes = {**needs.get("changes", {}).get("outputs", {}), "always": "true"}
    found = []
    for job in sorted(needs.keys() | scope_of_job.keys()):
        if job not in needs or job not in scope_of_job:
            found.append(f"{job} must be listed both in the needs of the gate and in its arguments")
            continue
        result, scope = needs[job]["result"], scope_of_job[job]
        is_unneeded_skip = result == "skipped" and scopes.get(scope) == "false"
        if result != "success" and not is_unneeded_skip:
            found.append(f"{job} ended with {result}, and its scope {scope} is {scopes.get(scope, 'unknown')}")
    return found


def main() -> None:
    needs = json.loads(os.environ["NEEDS"])
    found = problems(needs, dict(argument.split("=") for argument in sys.argv[1:]))
    for job, details in needs.items():
        print(f"{job}: {details['result']}")
    for problem in found:
        print(f"::error::{problem}")
    sys.exit(1 if found else 0)


if __name__ == "__main__":
    main()
