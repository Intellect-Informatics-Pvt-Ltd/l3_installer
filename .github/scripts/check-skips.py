#!/usr/bin/env python3
"""Fail when a test skipped on a leg where its dependency is present.

Reads a TRX. A skipped (NotExecuted) test is allowed only when its skip reason says it needs a
sibling repository of the L2-R2 estate that this repository's CI does not check out; those are
printed by name. Any other skip - a live MySQL, a Linux-only path - is an error on this leg.
"""
import sys
import xml.etree.ElementTree as ET

# The reasons the workspace tests give (tests/Installer.UnitTests: SecretGateTests,
# PayloadConfigRewriterTests). Matched as substrings of the skip message.
WORKSPACE_ONLY = (
    "is not checked out beside this repository",
    "topology/sibling-urls.json is not generated",
)

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def main(path: str) -> int:
    root = ET.parse(path).getroot()
    allowed, refused = [], []
    for result in root.iterfind(".//t:UnitTestResult", NS):
        if result.get("outcome") != "NotExecuted":
            continue
        name = result.get("testName", "?")
        message = " ".join(
            (m.text or "").strip() for m in result.iterfind(".//t:Message", NS)
        ) or "(no reason given)"
        (allowed if any(w in message for w in WORKSPACE_ONLY) else refused).append((name, message))

    for name, message in allowed:
        print(f"skipped, needs the estate workspace: {name} - {message}")
    for name, message in refused:
        print(f"::error::skipped where its dependency is present: {name} - {message}")
    print(f"skipped: {len(allowed)} workspace-only (allowed), {len(refused)} other (refused)")
    return 1 if refused else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
