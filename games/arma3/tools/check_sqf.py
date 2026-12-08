#!/usr/bin/env python3
"""A quick check of the addon: balanced brackets, closed strings, and every CfgFunctions entry has its file."""
import re
import sys
from pathlib import Path

PAIRS = {")": "(", "]": "[", "}": "{"}


def check(text: str):
    stack, i, line = [], 0, 1
    while i < len(text):
        c = text[i]
        if text.startswith("//", i):
            i = text.find("\n", i) if "\n" in text[i:] else len(text)
            continue
        if text.startswith("/*", i):
            end = text.index("*/", i) + 2
            line += text.count("\n", i, end)
            i = end
            continue
        if c in "\"'":
            end = text.find(c, i + 1)
            if end < 0:
                return f"line {line}: string is never closed"
            line += text.count("\n", i, end)
            i = end
        elif c in "([{":
            stack.append((c, line))
        elif c in ")]}":
            if not stack or stack.pop()[0] != PAIRS[c]:
                return f"line {line}: unexpected {c}"
        elif c == "\n":
            line += 1
        i += 1
    return f"line {stack[-1][1]}: {stack[-1][0]} is never closed" if stack else None


addon = Path(sys.argv[1])
errors = [f"{p}: {e}" for p in sorted(addon.rglob("*.sqf")) + [addon / "config.cpp"] if (e := check(p.read_text()))]
declared = set(re.findall(r"class (\w+) \{(?: \w+ = 1; )?\};", (addon / "config.cpp").read_text()))
files = {p.stem.removeprefix("fn_") for p in addon.glob("functions/*.sqf")}
if declared != files:
    errors.append(f"config.cpp and functions/ differ: {sorted(declared ^ files)}")
sys.exit("\n".join(errors) if errors else 0)
