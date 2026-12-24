#!/usr/bin/env python3
"""Fail when the given address is not the HTTPS address of a server.

An app that is built without a usable address stops at its first start.
"""

from __future__ import annotations

from ipaddress import IPv4Address, IPv6Address
import re
import sys

ADDRESS = re.compile(r"https://(?P<host>\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9._-]+)(?::(?P<port>[0-9]{1,5}))?(?:/[A-Za-z0-9._~%-]+)*/?")
LABEL = re.compile(r"[A-Za-z0-9](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9])?")


def is_server_address(address: str) -> bool:
    match = ADDRESS.fullmatch(address)
    return match is not None and is_host(match["host"]) and (match["port"] is None or 0 < int(match["port"]) <= 65535)


def is_host(host: str) -> bool:
    labels = host.removesuffix(".").split(".")
    is_ipv6 = host.startswith("[")
    if not is_ipv6 and not labels[-1].isdigit():
        return all(LABEL.fullmatch(label) for label in labels)
    try:
        IPv6Address(host[1:-1]) if is_ipv6 else IPv4Address(host)
    except ValueError:
        return False
    return True


def main() -> int:
    if len(sys.argv) == 2 and is_server_address(sys.argv[1]):
        return 0
    print("::error::server_address must be the HTTPS address of your server, such as https://honua.example.com, without credentials or a query.")
    return 1


if __name__ == "__main__":
    sys.exit(main())
