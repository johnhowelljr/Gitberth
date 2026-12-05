#!/usr/bin/env python3
"""Gitberth's coverage, merged from any set of Cobertura files, in a few lines.

  summary.py INPUT... [--tree DIR] [--top N] [--files PATTERN... [--show]] [--floors FILE [--raise]] [--out FILE] [--brief]

INPUT: Cobertura files, or folders searched for them (every *.xml whose root is <coverage>): the unit run's
(out/unit/coverage.xml), each lane's server.xml and js.xml (out/<lane>/coverage/), an earlier run's. A line is covered
when any input reached it, and counts when any input lists it.

What counts (the rest is listed as not counted):
  C#          hand-written C# under src/Gitberth (not Data/Migrations/**, not obj/**: generated)
  UI          every .razor component
  JS          wwwroot/js/gitberth.js, help.js, tips.js, workbench.js
It prints the headline by kind, by area (top folder), the worst files, every exclusion (C#'s
[ExcludeFromCodeCoverage(Justification = "...")], JS's // coverage-exclude-... markers, read from --tree, the repo by
default), and files whose lines differ between inputs (an input made from another version of the file).

  --files PATTERN...  those files' uncovered lines (a pattern is part of the path, or a glob), --show with their code
  --floors FILE       fail (exit 1) when a kind is under its floor: which, how far, and the files that lost lines
  --raise             write the current figures to FILE instead (floors only go up; refused while one is under)
  --out FILE          the same text into FILE too
  --brief             print only the headline, the warnings, --files and the floors (FILE still gets everything)
Standard library only (Python 3.8 or later).
"""
import fnmatch
import json
import math
import os
import re
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
JS = {"wwwroot/js/gitberth.js", "wwwroot/js/help.js", "wwwroot/js/tips.js", "wwwroot/js/workbench.js"}
KINDS = ("C#", "UI", "JS")
ALL = "All counted"
COND = re.compile(r"\((\d+)/(\d+)\)")
EXCLUDE_CS = re.compile(r"ExcludeFromCodeCoverage(?:Attribute)?\s*(\((.*?)\))?\s*\]")
JUSTIFICATION = re.compile(r'Justification\s*=\s*"((?:[^"\\]|\\.)*)"')
EXCLUDE_JS = re.compile(r"//\s*coverage-exclude-(next-line|start)\b:?\s*(.*)$")


def project_path(name, sources):
    """A file's path under src/Gitberth/ (forward slashes), from a class's filename and the report's sources."""
    name = name.replace("\\", "/")
    full = name
    if not name.startswith("/") and not re.match(r"^[A-Za-z]:/", name):
        for s in sources:
            if s:
                full = s.replace("\\", "/").rstrip("/") + "/" + name
                break
    i = full.rfind("src/Gitberth/")
    return full[i + len("src/Gitberth/"):] if i >= 0 else name


def kind(path):
    if path in JS:
        return "JS"
    if path.endswith(".razor"):
        return "UI"
    if path.endswith(".cs") and not path.startswith(("Data/Migrations/", "obj/")) and "/obj/" not in path:
        return "C#"
    return None


def area(path):
    parts = path.split("/")
    if len(parts) == 1:
        return "(project root)"
    if parts[0] == "Components" and len(parts) > 2:
        return "Components/" + parts[1]
    return parts[0]


def inputs_of(args):
    files = []
    for a in args:
        if os.path.isdir(a):
            for d, _, names in os.walk(a):
                for n in sorted(names):
                    if n.endswith(".xml"):
                        p = os.path.join(d, n)
                        try:
                            with open(p, "rb") as f:
                                head = f.read(400)
                        except OSError:
                            continue
                        if b"<coverage" in head:
                            files.append(p)
        elif os.path.isfile(a):
            files.append(a)
        else:
            raise SystemExit(f"summary: no such file or folder: {a}")
    return sorted(set(files))


class Merged:
    def __init__(self):
        self.lines = defaultdict(dict)       # path -> {line: hits}
        self.branches = defaultdict(dict)    # path -> {line: (covered, total)}
        self.seen = defaultdict(list)        # path -> [(input, frozenset of its lines)]

    def add(self, path_in):
        root = ET.parse(path_in).getroot()
        sources = [s.text or "" for s in root.iter("source")]
        mine = defaultdict(dict)
        for cls in root.iter("class"):
            path = project_path(cls.get("filename") or "", sources)
            for ln in cls.iter("line"):
                n = int(ln.get("number"))
                hits = int(float(ln.get("hits") or 0))
                mine[path][n] = mine[path].get(n, 0) + hits
                m = COND.search(ln.get("condition-coverage") or "")
                if m:
                    c, t = int(m.group(1)), int(m.group(2))
                    old = self.branches[path].get(n, (0, 0))
                    self.branches[path][n] = (max(old[0], c), max(old[1], t))
        for path, lines in mine.items():
            here = self.lines[path]
            for n, hits in lines.items():
                here[n] = here.get(n, 0) + hits
            self.seen[path].append((path_in, frozenset(lines)))

    def stale(self):
        """Files whose coverable lines differ between inputs."""
        out = []
        for path, seen in self.seen.items():
            sets = {s for _, s in seen}
            if len(sets) > 1 and kind(path):
                out.append((path, [os.path.relpath(p) if not os.path.isabs(p) else p for p, _ in seen]))
        return sorted(out)


def figures(m):
    """{kind: [lines, covered, branches covered, branches]} and {path: (lines, covered)} for counted files."""
    by_kind = {k: [0, 0, 0, 0] for k in (*KINDS, ALL)}
    by_area = defaultdict(lambda: [0, 0])
    per_file = {}
    not_counted = [0, 0]
    for path, lines in m.lines.items():
        k = kind(path)
        total, covered = len(lines), sum(1 for h in lines.values() if h)
        if k is None:
            not_counted[0] += total
            not_counted[1] += covered
            continue
        bc = sum(c for c, _ in m.branches[path].values())
        bt = sum(t for _, t in m.branches[path].values())
        for key in (k, ALL):
            f = by_kind[key]
            f[0] += total
            f[1] += covered
            f[2] += bc
            f[3] += bt
        a = by_area[(k, area(path))]
        a[0] += total
        a[1] += covered
        per_file[path] = (total, covered)
    return by_kind, by_area, per_file, not_counted


def pct(a, b):
    return 100.0 * a / b if b else 100.0


def ranges(nums):
    out, start, prev = [], None, None
    for n in sorted(nums):
        if start is None:
            start = prev = n
        elif n == prev + 1:
            prev = n
        else:
            out.append(f"{start}" if start == prev else f"{start}-{prev}")
            start = prev = n
    if start is not None:
        out.append(f"{start}" if start == prev else f"{start}-{prev}")
    return ", ".join(out)


def exclusions(tree):
    """[(path, line, what, why)] from the source tree."""
    out = []
    src = os.path.join(tree, "src", "Gitberth")
    for d, dirs, names in os.walk(src):
        dirs[:] = [x for x in dirs if x not in ("bin", "obj")]
        for n in sorted(names):
            p = os.path.join(d, n)
            rel = os.path.relpath(p, src).replace("\\", "/")
            if n.endswith((".cs", ".razor")):
                try:
                    with open(p, encoding="utf-8") as f:
                        lines = f.read().split("\n")
                except (OSError, UnicodeDecodeError):
                    continue
                for i, line in enumerate(lines):
                    if "ExcludeFromCodeCoverage" not in line or line.lstrip().startswith(("//", "///", "*")):
                        continue
                    m = EXCLUDE_CS.search(line)
                    if not m:
                        continue
                    j = JUSTIFICATION.search(m.group(2) or "")
                    what = next((x.strip() for x in lines[i + 1:i + 6] if x.strip() and not x.strip().startswith("[")), "")
                    out.append((rel, i + 1, what[:90], j.group(1) if j else "NO REASON GIVEN"))
            elif rel in JS:
                with open(p, encoding="utf-8") as f:
                    for i, line in enumerate(f.read().split("\n")):
                        m = EXCLUDE_JS.search(line)
                        if m:
                            out.append((rel, i + 1, "the next line" if m.group(1) == "next-line" else "to coverage-exclude-end",
                                        m.group(2).strip() or "NO REASON GIVEN"))
    return out


def check_floors(floors, by_kind, per_file):
    """Lines saying what failed (empty when nothing did)."""
    out = []
    for k, floor in floors.get("kinds", {}).items():
        if k not in by_kind:
            continue
        if by_kind[k][0] == 0 and float(floor) > 0:
            out.append(f"FLOOR FAILED: {k} has no lines in any input (its floor is {float(floor):.2f}%): an input is missing")
            continue
        now = pct(by_kind[k][1], by_kind[k][0])
        if now + 1e-9 < float(floor):
            out.append(f"FLOOR FAILED: {k} is at {now:.2f}%, {float(floor) - now:.2f} points under its floor of {float(floor):.2f}%")
    if out:
        lost = []
        for path, (total, covered) in per_file.items():
            then = floors.get("files", {}).get(path)
            if then and covered < then[1]:
                lost.append((then[1] - covered, path, then, (total, covered)))
        lost.sort(reverse=True)
        if lost:
            out.append("files that lost covered lines since the floors were raised:")
            out += [f"  {path}: {now[1]} of {now[0]} covered, was {then[1]} of {then[0]} (-{n})" for n, path, then, now in lost[:40]]
            if len(lost) > 40:
                out.append(f"  ... and {len(lost) - 40} more")
        else:
            out.append("no file lost covered lines (the floors were raised from a run with more files, or files were added)")
    return out


def main(argv):
    opts = {"tree": REPO, "top": 30, "files": [], "show": False, "floors": None, "raise": False, "out": None, "brief": False}
    paths = []
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ("--tree", "--top", "--floors", "--out"):
            if i + 1 >= len(argv):
                print(f"{a} needs a value", file=sys.stderr)
                return 2
            opts[a[2:]] = int(argv[i + 1]) if a == "--top" else argv[i + 1]
            i += 2
        elif a == "--files":
            i += 1
            while i < len(argv) and not argv[i].startswith("--"):
                opts["files"].append(argv[i])
                i += 1
        elif a in ("--show", "--raise", "--brief"):
            opts[a[2:]] = True
            i += 1
        elif a in ("-h", "--help"):
            print(__doc__.strip())
            return 0
        else:
            paths.append(a)
            i += 1
    if opts["raise"] and not opts["floors"]:
        print("--raise goes with --floors FILE", file=sys.stderr)
        return 2
    files = inputs_of(paths)
    if not files:
        print("summary: no Cobertura files in " + (", ".join(paths) or "(nothing given)"), file=sys.stderr)
        return 2
    m = Merged()
    for f in files:
        m.add(f)
    by_kind, by_area, per_file, not_counted = figures(m)
    out = [f"Coverage merged from {len(files)} input(s):"] + [f"  {f}" for f in files[:12]]
    if len(files) > 12:
        out.append(f"  ... and {len(files) - 12} more")
    out.append("")
    out.append(f"{'':12} {'lines':>8} {'covered':>8} {'uncovered':>10} {'line %':>8} {'branch %':>9}")
    for k in (*KINDS, ALL):
        t, c, bc, bt = by_kind[k]
        label = {"UI": "UI (.razor)"}.get(k, k)
        branch = f"{pct(bc, bt):8.2f}%" if bt else f"{'n/a':>9}"
        line = f"{pct(c, t):7.2f}%" if t else f"{'n/a':>8}"
        out.append(f"{label:12} {t:8} {c:8} {t - c:10} {line} {branch}" + ("   (no input had any)" if not t else ""))
    out.append(f"(not counted: {not_counted[0]} lines of generated code, migrations and the like, {not_counted[1]} reached)")
    detail = len(out)
    out.append("")
    out.append("By area (top folder), most uncovered first:")
    for (k, a), (t, c) in sorted(by_area.items(), key=lambda kv: -(kv[1][0] - kv[1][1]))[:40]:
        out.append(f"  {k:3} {a:28} {t:7} lines {pct(c, t):7.2f}%  {t - c:6} uncovered")
    out.append("")
    worst = sorted(per_file.items(), key=lambda kv: (-(kv[1][0] - kv[1][1]), kv[0]))
    worst = [w for w in worst if w[1][0] > w[1][1]][:opts["top"]]
    out.append(f"The {len(worst)} files with the most uncovered lines:")
    for path, (t, c) in worst:
        out.append(f"  {t - c:6} uncovered of {t:6} ({pct(c, t):6.2f}%)  {path}")
    excl = exclusions(opts["tree"])
    out.append("")
    out.append(f"Exclusions ({len(excl)}):" + ("" if excl else " none"))
    for path, line, what, why in excl:
        out.append(f"  {path}:{line}  {what}  -- {why}")
    detail = (detail, len(out))
    stale = m.stale()
    if stale:
        out.append("")
        out.append(f"Files whose lines differ between inputs ({len(stale)}; an input is from another version of them, so its "
                   "counts for them are off):")
        out += [f"  {p}" for p, _ in stale[:20]] + ([f"  ... and {len(stale) - 20} more"] if len(stale) > 20 else [])
    if opts["files"]:
        out.append("")
        chosen = [p for p in sorted(m.lines) if kind(p) and any(
            pat.lower() in p.lower() or fnmatch.fnmatch(p, pat) for pat in opts["files"])]
        if not chosen:
            out.append("--files: no counted file matches " + " ".join(opts["files"]))
        for p in chosen:
            lines = m.lines[p]
            missing = sorted(n for n, h in lines.items() if not h)
            out.append(f"{p}: {len(lines) - len(missing)} of {len(lines)} lines covered; uncovered: {ranges(missing) or 'none'}")
            if opts["show"] and missing:
                try:
                    with open(os.path.join(opts["tree"], "src", "Gitberth", p), encoding="utf-8") as f:
                        text = f.read().split("\n")
                    out += [f"  {n:5}  {text[n - 1].rstrip()[:150]}" for n in missing if n <= len(text)]
                except OSError as e:
                    out.append(f"  (couldn't read it: {e})")
    rc = 0
    if opts["floors"]:
        out.append("")
        floors = {}
        if os.path.exists(opts["floors"]):
            with open(opts["floors"], encoding="utf-8") as f:
                floors = json.load(f)
        if opts["raise"]:
            under = check_floors(floors, by_kind, per_file)
            if under:
                out += ["Not raised: a kind is under its floor."] + under
                rc = 1
            else:
                kinds = {k: max(float(floors.get("kinds", {}).get(k, 0)), math.floor(pct(by_kind[k][1], by_kind[k][0]) * 100) / 100)
                         for k in (*KINDS, ALL)}
                note = floors.get("note", "Coverage floors (tests/coverage/summary.py --floors checks them, --raise writes them; "
                                          "they only go up). files: each counted file's [lines, covered] when they were raised.")
                rows = [f"  {json.dumps(p)}: [{t}, {c}]" for p, (t, c) in sorted(per_file.items())]
                with open(opts["floors"], "w", encoding="utf-8", newline="\n") as f:
                    f.write("{\n" + f' "note": {json.dumps(note)},\n "kinds": {json.dumps(kinds)},\n "files": {{\n'
                            + ",\n".join(rows) + "\n }\n}\n")
                out.append("Floors raised: " + ", ".join(f"{k} {v:.2f}%" for k, v in kinds.items()))
        else:
            failed = check_floors(floors, by_kind, per_file)
            if failed:
                out += failed
                rc = 1
            elif not floors.get("kinds"):
                out.append(f"Floors: none yet ({opts['floors']} isn't there; --raise writes it)")
            else:
                out.append("Floors: met (" + ", ".join(f"{k} {float(v):.2f}%" for k, v in floors.get("kinds", {}).items()) + ")")
    text = "\n".join(out) + "\n"
    if opts["brief"]:
        sys.stdout.write("\n".join(out[:detail[0]] + [f"({len(excl)} exclusion(s); areas, the worst files and the exclusions: "
                                                     f"{opts['out'] or 'without --brief'})"] + out[detail[1]:]) + "\n")
    else:
        sys.stdout.write(text)
    if opts["out"]:
        with open(opts["out"], "w", encoding="utf-8") as f:
            f.write(text)
    return rc


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
