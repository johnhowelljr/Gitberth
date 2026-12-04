#!/usr/bin/env python3
"""Gitberth's own JavaScript's coverage, from a coverage run's raw counts, as Cobertura lines.

  jscov.py RAW_DIR TREE OUT [--source-root PATH]

RAW_DIR holds what the scenario runner took (tests/e2e/scenarios/e2e/jscov.py, *.json.gz, searched in subfolders too):
Chromium's precise block coverage of src/Gitberth/wwwroot/js/{gitberth,help,tips,workbench}.js, many takes that add
up. TREE is the repo they ran from (the scripts are read there: the ranges are offsets into them). OUT is the Cobertura
file, whose paths are under --source-root (/src/src/Gitberth/, as the C# reports' are, so they merge with them).

A line counts when it holds code: not blank, not only a comment. Its hits are the most any of its code got (a range's
count is the innermost block around it). Lines can be left out of the count, each with its reason:
    // coverage-exclude-next-line: <why>
    // coverage-exclude-start: <why>   ...   // coverage-exclude-end
tests/coverage/summary.py lists them. A script no page loaded is in the report with every line uncovered.
Standard library only.
"""
import glob
import gzip
import json
import os
import re
import sys
import time
from xml.sax.saxutils import quoteattr

FILES = ("gitberth", "help", "tips", "workbench")
OWN = re.compile(r"/js/(gitberth|help|tips|workbench)(?:\.[A-Za-z0-9]+)?\.js(?:[?#].*)?$")
MARK = re.compile(r"//\s*coverage-exclude-(next-line|start|end)\b:?\s*(.*)$")
# After these, a / starts a regular expression; after anything else (a name, a number, ) or ]) it divides.
REGEX_AFTER = set("(,=:[!&|?{};+-*%<>~^") | {""}
REGEX_WORDS = {"return", "typeof", "case", "do", "else", "in", "of", "new", "delete", "void", "throw", "yield", "await", "instanceof"}


def code_mask(text):
    """For each character: True when it's code (not whitespace, not inside a comment)."""
    n = len(text)
    mask = [False] * n
    i = 0
    prev = ""        # the last significant character, or a keyword before a /
    braces = []      # template literals' ${ ... } nesting: the brace depth each one returns at
    depth = 0

    def word_before(j):
        k = j
        while k > 0 and (text[k - 1].isalnum() or text[k - 1] in "_$"):
            k -= 1
        return text[k:j]

    while i < n:
        c = text[i]
        if c in " \t\r\n\f\v ﻿":
            i += 1
            continue
        nxt = text[i + 1] if i + 1 < n else ""
        if c == "/" and nxt == "/":
            while i < n and text[i] != "\n":
                i += 1
            continue
        if c == "/" and nxt == "*":
            end = text.find("*/", i + 2)
            i = n if end < 0 else end + 2
            continue
        start = i
        if c in "'\"":
            i += 1
            while i < n and text[i] != c and text[i] != "\n":
                i += 2 if text[i] == "\\" else 1
            i += 1
            prev = "a"
        elif c == "`" or (c == "}" and braces and braces[-1] == depth):
            # A template literal's text, from its start (or the } that ends a ${...}) to its end or its next ${.
            if c == "}":
                braces.pop()
                depth -= 1
            i += 1
            while i < n:
                if text[i] == "\\":
                    i += 2
                    continue
                if text[i] == "`":
                    i += 1
                    break
                if text[i] == "$" and i + 1 < n and text[i + 1] == "{":
                    i += 2
                    depth += 1
                    braces.append(depth)
                    break
                i += 1
            prev = "a" if text[i - 1] == "`" else "{"
        elif c == "/" and (prev in REGEX_AFTER or prev in REGEX_WORDS):
            i += 1
            in_class = False
            while i < n and text[i] != "\n":
                ch = text[i]
                if ch == "\\":
                    i += 2
                    continue
                if ch == "[":
                    in_class = True
                elif ch == "]":
                    in_class = False
                elif ch == "/" and not in_class:
                    i += 1
                    while i < n and text[i].isalpha():
                        i += 1
                    break
                i += 1
            prev = "a"
        elif c.isalnum() or c in "_$":
            while i < n and (text[i].isalnum() or text[i] in "_$"):
                i += 1
            w = text[start:i]
            prev = w if w in REGEX_WORDS else "a"
        else:
            if c == "{":
                depth += 1
            elif c == "}":
                depth -= 1
            i += 1
            prev = c if c not in ")]" else "a"
        for k in range(start, min(i, n)):
            if not text[k].isspace():
                mask[k] = True
    return mask


class Script:
    """One of Gitberth's scripts: its lines, which hold code, and where each UTF-16 unit (V8's offsets) falls."""

    def __init__(self, name, text):
        self.name = name
        self.text = text
        mask = code_mask(text)
        self.lines = text.split("\n")
        self.unit_line = []     # UTF-16 unit -> line number (1-based)
        self.unit_code = []     # UTF-16 unit -> code?
        line = 1
        for ch, is_code in zip(text, mask):
            units = 2 if ord(ch) > 0xFFFF else 1
            self.unit_line.extend([line] * units)
            self.unit_code.extend([is_code] * units)
            if ch == "\n":
                line += 1
        # Each line's runs of code units, for its max.
        self.runs = {}
        u = 0
        while u < len(self.unit_code):
            if not self.unit_code[u]:
                u += 1
                continue
            v = u
            while v < len(self.unit_code) and self.unit_code[v] and self.unit_line[v] == self.unit_line[u]:
                v += 1
            self.runs.setdefault(self.unit_line[u], []).append((u, v))
            u = v
        self.excluded = excluded(self.lines)
        self.coverable = sorted(n for n in self.runs if n not in self.excluded)
        self.hits = dict.fromkeys(self.coverable, 0)

    def add(self, functions):
        """One take's ranges for one load of the script: each code unit's count is its innermost range's."""
        counts = [0] * len(self.unit_code)
        ranges = [r for f in functions for r in f.get("ranges", [])]
        ranges.sort(key=lambda r: (r["startOffset"], -r["endOffset"]))
        for r in ranges:
            s, e = max(0, r["startOffset"]), min(len(counts), r["endOffset"])
            if e > s:
                counts[s:e] = [r["count"]] * (e - s)
        for n in self.coverable:
            best = max(max(counts[a:b]) for a, b in self.runs[n])
            if best:
                self.hits[n] += best


def excluded(lines):
    """Line numbers left out by the markers: {line: why}."""
    out, why_open = {}, None
    for i, line in enumerate(lines, start=1):
        m = MARK.search(line)
        if m and m.group(1) == "next-line":
            out[i + 1] = m.group(2).strip() or "(no reason given)"
        elif m and m.group(1) == "start":
            why_open = m.group(2).strip() or "(no reason given)"
        elif m and m.group(1) == "end":
            why_open = None
        elif why_open is not None:
            out[i] = why_open
    return out


def name_of(url):
    m = OWN.search(url or "")
    return m.group(1) if m else None


def cobertura(scripts, source_root):
    valid = sum(len(s.coverable) for s in scripts)
    covered = sum(1 for s in scripts for n in s.coverable if s.hits[n])
    rate = lambda a, b: f"{(a / b if b else 1):.4f}"  # noqa: E731
    out = ['<?xml version="1.0" encoding="utf-8"?>',
           f'<coverage line-rate="{rate(covered, valid)}" branch-rate="0" version="1.9" timestamp="{int(time.time())}" '
           f'lines-covered="{covered}" lines-valid="{valid}" branches-covered="0" branches-valid="0" complexity="0">',
           f"  <sources><source>{source_root}</source></sources>",
           "  <packages>",
           f'    <package name="Gitberth.js" line-rate="{rate(covered, valid)}" branch-rate="0" complexity="0">',
           "      <classes>"]
    for s in scripts:
        c = sum(1 for n in s.coverable if s.hits[n])
        path = f"wwwroot/js/{s.name}.js"
        out.append(f'        <class name={quoteattr("wwwroot/js/" + s.name)} filename={quoteattr(path)} '
                   f'line-rate="{rate(c, len(s.coverable))}" branch-rate="0" complexity="0">')
        out.append("          <methods />")
        out.append("          <lines>")
        out.extend(f'            <line number="{n}" hits="{s.hits[n]}" branch="False" />' for n in s.coverable)
        out.append("          </lines>")
        out.append("        </class>")
    out += ["      </classes>", "    </package>", "  </packages>", "</coverage>"]
    return "\n".join(out) + "\n"


def main(argv):
    root = "/src/src/Gitberth/"
    if "--source-root" in argv:
        i = argv.index("--source-root")
        root = argv[i + 1].rstrip("/") + "/"
        argv = argv[:i] + argv[i + 2:]
    if len(argv) != 3:
        print(__doc__.strip(), file=sys.stderr)
        return 2
    raw, tree, out = argv
    scripts = {}
    for name in FILES:
        path = os.path.join(tree, "src", "Gitberth", "wwwroot", "js", name + ".js")
        with open(path, encoding="utf-8") as f:
            scripts[name] = Script(name, f.read())
    takes = loads = 0
    for path in sorted(glob.glob(os.path.join(raw, "**", "*.json*"), recursive=True)):
        opener = gzip.open if path.endswith(".gz") else open
        try:
            with opener(path, "rt", encoding="utf-8") as f:
                entries = json.load(f)
        except (OSError, ValueError) as e:
            print(f"jscov: skipped {path}: {e}", file=sys.stderr)
            continue
        takes += 1
        for entry in entries:
            name = name_of(entry.get("url"))
            if name in scripts:
                scripts[name].add(entry.get("functions", []))
                loads += 1
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    with open(out, "w", encoding="utf-8") as f:
        f.write(cobertura([scripts[n] for n in FILES], root))
    for n in FILES:
        s = scripts[n]
        c = sum(1 for k in s.coverable if s.hits[k])
        print(f"jscov: {n}.js {c} of {len(s.coverable)} lines covered" + (f", {len(s.excluded)} excluded" if s.excluded else ""))
    print(f"jscov: {takes} take(s), {loads} script load(s) counted -> {out}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
