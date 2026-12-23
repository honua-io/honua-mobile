#!/usr/bin/env python3
"""Fail when the given address is not the HTTPS address of a server.

An app that is built without a usable address stops at its first start.
"""

from __future__ import annotations

import sys
from urllib.parse import urlsplit


def is_server_address(address: str) -> bool:
    try:
        parts = urlsplit(address)
        parts.port
    except ValueError:
        return False
    return (
        address.isprintable()
        and " " not in address
        and parts.scheme == "https"
        and bool(parts.hostname)
        and "@" not in parts.netloc
        and not parts.query
        and not parts.fragment
    )


def main() -> int:
    if len(sys.argv) == 2 and is_server_address(sys.argv[1]):
        return 0
    print("::error::server_address must be the HTTPS address of your server, such as https://honua.example.com, without credentials or a query.")
    return 1


if __name__ == "__main__":
    sys.exit(main())
