#!/usr/bin/env python3
"""Gitberth's regular expressions, covered pattern by pattern.

  regexcov.py GENERATED INPUT... [--tree DIR] [--only TEXT...] [--all] [--top N] [--json FILE]

Every [GeneratedRegex] member of Gitberth's is compiled by .NET's regex source generator into a class of its own (two
members with the same pattern and options share one): the search for where a match can start, and the match itself,
construct by construct. So that class's lines show what part of the pattern any input ever took. A line no test reached
is named by the generator's own comments around it: "1st capture group > Match with 2 alternative expressions >
Branch 1 > Match a character in the set [Pp]".

GENERATED: RegexGenerator.g.cs as the build the inputs measured made it. The regression's unit run writes it to
  tests/e2e/out/unit/RegexGenerator.g.cs. By hand: dotnet build or test with -p:EmitCompilerGeneratedFiles=true, then
  src/Gitberth/obj/<Configuration>/net10.0/generated/System.Text.RegularExpressions.Generator/
  System.Text.RegularExpressions.Generator.RegexGenerator/RegexGenerator.g.cs
INPUT: Cobertura files, or folders searched for them, as summary.py takes them; a line counts as reached when any
  input reached it.
--tree DIR    the repository (the default: this one), to say which file and line declares each pattern
--only TEXT   only the patterns whose name (Gitberth.Git.GitHubRepoRef.OwnerName) contains one of the TEXTs
--all         list the fully covered patterns too (the default lists the rest)
--top N       at most N never-reached parts per pattern (default 12; 0 for all)
--json FILE   everything as JSON as well

Some of the generator's lines can't be reached by any input, and are left out of the figures (counted as "not
reachable"): a timeout check (Gitberth sets no default match timeout); in a pattern anchored at the start (^ or \\A),
only ever tried at position 0, the match's own "at the beginning?" check; in a loop of at most one pass (an optional
part, "(...)?"), the jump back for a second pass, which the count of passes rules out; and the match's first check of
what the search already found where a match could start (the same string, or a character of the same set).
Standard library only (Python 3.8 or later).
"""
import argparse
import json
import os
import re
import sys
from collections import OrderedDict, defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import summary as cov  # noqa: E402

GENERATED_NS = "namespace System.Text.RegularExpressions.Generated"
WRAPPER = re.compile(r"Regex\s+(\w+)\s*(\(\s*\))?\s*(?:=>|\{\s*get\s*=>)\s*"
                     r"global::System\.Text\.RegularExpressions\.Generated\.(\w+)\.Instance")
TYPE_DECL = re.compile(r"\bpartial\s+(?:class|struct|interface|record(?:\s+(?:class|struct))?)\s+(\w+)")
NAMESPACE = re.compile(r"^\s*namespace\s+([\w.]+)")
CLASS = re.compile(r"^\s*file\s+sealed\s+class\s+(\w+)\s*:\s*Regex\b")
UTILITIES = re.compile(r"^\s*file\s+static\s+class\s+Utilities\b")
METHOD = re.compile(r"\b(Scan|TryFindNextPossibleStartingPosition|TryMatchAtCurrentPosition)\s*\(ReadOnlySpan<char>")
PATTERN = re.compile(r'^\s*base\.pattern\s*=\s*(".*");\s*$')
OPTIONS = re.compile(r"^\s*base\.roptions\s*=\s*(.+?);\s*$")
DECLARED = re.compile(r"\bRegex\s+(\w+)\s*(?:\(\s*\)|\{|=>|;)")
SOURCE_TYPE = re.compile(r"\b(?:class|struct|interface|record)\s+(\w+)")
PART = {"Scan": "scan", "TryFindNextPossibleStartingPosition": "search", "TryMatchAtCurrentPosition": "match"}
GIVE_UP = ("UncaptureUntil(0);", "return false; // The input didn't match.")
BOUND_ONE = "// The loop has an upper bound of 1. Continue iterating greedily if it hasn't yet been reached."
LEADS_STRING = re.compile(r'^// The pattern has the literal (".*") at the beginning of the pattern\.')
LEADS_SET = re.compile(r"^// The pattern begins with (.+)\.$")
TAKES_NOTHING = re.compile(r"^// (?:Match if at (?:a word boundary|the beginning of a line)\.|"
                           r"\d+(?:st|nd|rd|th) capture group\.|Atomic group\.)$")
STEP_STRING = re.compile(r'^// Match the string (".*")\.$')
STEP_LOOP = re.compile(r"^// Match (.+) (?:greedily|atomically) at least once\.$")
STEP_ONE = re.compile(r"^// Match (.+)\.$")


def csharp_string(literal):
    """The value of a C# regular string literal, as the generator writes base.pattern."""
    body = literal[1:-1]
    out, i = [], 0
    simple = {"\\": "\\", '"': '"', "'": "'", "0": "\0", "a": "\a", "b": "\b", "f": "\f", "n": "\n", "r": "\r",
              "t": "\t", "v": "\v"}
    while i < len(body):
        c = body[i]
        if c != "\\":
            out.append(c)
            i += 1
            continue
        e = body[i + 1]
        if e in simple:
            out.append(simple[e])
            i += 2
        elif e == "u":
            out.append(chr(int(body[i + 2:i + 6], 16)))
            i += 6
        elif e == "U":
            out.append(chr(int(body[i + 2:i + 10], 16)))
            i += 10
        elif e == "x":
            j = i + 2
            while j < len(body) and j < i + 6 and body[j] in "0123456789abcdefABCDEF":
                j += 1
            out.append(chr(int(body[i + 2:j], 16)))
            i = j
        else:
            out.append(e)
            i += 2
    return "".join(out)


class Generated:
    """RegexGenerator.g.cs: which member uses which class, each class's lines, and what each matcher line is for."""

    def __init__(self, text):
        self.text = text.split("\n")
        self.members = []                 # {"name", "owner", "member", "cls", "line"}
        self.classes = OrderedDict()      # cls -> {"start", "end", "pattern", "options", "parts": [(part, start, end)]}
        self.context = {}                 # line -> (part, (comment, ...))
        self.unreachable = {}             # line -> why no input can reach it
        self.shared = None                # (start, end) of the Utilities class
        self._wrappers()
        self._classes()
        for cls in self.classes.values():
            self._contexts(cls)

    def _wrappers(self):
        ns, stack, pending = "", [], None
        for n, line in enumerate(self.text, 1):
            s = line.strip()
            if s.startswith(GENERATED_NS):
                break
            if s.startswith("//"):
                continue
            m = NAMESPACE.match(line)
            if m:
                ns, stack, pending = m.group(1), [], None
                continue
            m = TYPE_DECL.search(s)
            if m and "Regex " not in s:
                pending = m.group(1)
                continue
            if s == "{":
                stack.append(pending)
                pending = None
                continue
            if s == "}":
                if stack:
                    stack.pop()
                continue
            m = WRAPPER.search(s)
            if m:
                types = [t for t in stack if t]
                owner = ns + "." + "+".join(types) if ns else "+".join(types)
                self.members.append({"name": f"{owner}.{m.group(1)}", "owner": owner, "member": m.group(1),
                                     "cls": m.group(3), "line": n})

    def _classes(self):
        starts = []
        for n, line in enumerate(self.text, 1):
            m = CLASS.match(line)
            if m:
                starts.append((n, m.group(1)))
            elif UTILITIES.match(line):
                starts.append((n, None))
        for i, (n, name) in enumerate(starts):
            end = starts[i + 1][0] - 1 if i + 1 < len(starts) else len(self.text)
            if name is None:
                self.shared = (n, end)
                continue
            cls = {"start": n, "end": end, "pattern": None, "options": "None", "parts": []}
            marks = []
            for k in range(n, end + 1):
                line = self.text[k - 1]
                if cls["pattern"] is None:
                    m = PATTERN.match(line)
                    if m:
                        cls["pattern"] = csharp_string(m.group(1))
                        continue
                m = OPTIONS.match(line)
                if m:
                    cls["options"] = re.sub(r"RegexOptions\.", "", m.group(1)).replace(" ", "")
                m = METHOD.search(line)
                if m and not line.strip().startswith("//"):
                    marks.append((PART[m.group(1)], k))
            for j, (part, k) in enumerate(marks):
                cls["parts"].append((part, k, marks[j + 1][1] - 1 if j + 1 < len(marks) else end))
            self.classes[name] = cls

    def _contexts(self, cls):
        """Each matcher line's place in the pattern: the generator's comments around it, outermost first.

        A comment on a line of its own names the code after it; one at the end of a line of code ("... // Match the
        string "sha256-".") names that statement, all its lines.
        """
        for part, start, end in cls["parts"]:
            stack, last, statement = [], None, []
            for k in range(start, end + 1):
                s = self.text[k - 1].strip()
                if s == "//{":
                    stack.append(last or "...")
                    last, statement = None, []
                elif s == "//}":
                    if stack:
                        stack.pop()
                    last, statement = None, []
                elif s.startswith("//"):
                    last, statement = plain(s.lstrip("/").strip()), []
                elif s:
                    code, note = split_comment(s)
                    if note and note not in ("The input didn't match.", "The input matched."):
                        last = plain(note)
                        for j in statement:
                            self.context[j] = (part, tuple(stack) + (last,))
                    self.context[k] = (part, tuple(stack) + ((last,) if last else ()))
                    statement = [] if code.endswith((";", "{", "}", ":")) else statement + [k]
        self._anchor(cls)
        self._timeouts(cls)
        self._bound_one(cls)
        self._found_already(cls)

    def _anchor(self, cls):
        """A pattern anchored at the start is only tried at position 0: the match's own check of that never fails."""
        scan = next(((s, e) for p, s, e in cls["parts"] if p == "scan"), None)
        match = next(((s, e) for p, s, e in cls["parts"] if p == "match"), None)
        if not scan or not match:
            return
        if not any("The pattern is anchored" in self.text[k - 1] for k in range(scan[0], scan[1] + 1)):
            return
        k = match[0]
        while k <= match[1] and not self.text[k - 1].strip().startswith("//"):
            k += 1
        if k > match[1] or self.text[k - 1].strip() != "// Match if at the beginning of the string.":
            return
        why = "anchored at the start, so only ever tried at position 0"
        # if (pos != 0) { [UncaptureUntil(0);] return false; }: the if's true side and the whole block. Only a block that
        # gives up: one that goes on to another alternative (an anchor inside an alternation) can be taken.
        if self.text[k].strip() == "if (pos != 0)" and self.text[k + 1].strip() == "{":
            block, j = [], k + 3
            while j <= match[1] and self.text[j - 1].strip() != "}":
                block.append(j)
                j += 1
            if all(self.text[b - 1].strip() in ("UncaptureUntil(0);", "return false; // The input didn't match.")
                   for b in block):
                self.unreachable[k + 1] = ("branch", why)
                for b in block:
                    self.unreachable[b] = ("line", why)

    def _timeouts(self, cls):
        """if (Utilities.s_hasTimeout) { base.CheckTimeout(); }: Gitberth sets no default match timeout, so never."""
        why = "a timeout check, and Gitberth sets no default match timeout"
        for k in range(cls["start"], cls["end"]):
            if self.text[k - 1].strip() == "if (Utilities.s_hasTimeout)":
                self.unreachable[k] = ("branch", why)
                j = k + 2
                while j <= cls["end"] and self.text[j - 1].strip() != "}":
                    self.unreachable[j] = ("line", why)
                    j += 1

    def _give_up_block(self, k, end):
        """The lines of the block after an `if` at line k when all it does is give up the match, else None."""
        if k >= end or self.text[k].strip() != "{":
            return None
        block, j = [], k + 2
        while j <= end and self.text[j - 1].strip() != "}":
            block.append(j)
            j += 1
        return block if block and all(self.text[b - 1].strip() in GIVE_UP for b in block) else None

    def _bound_one(self, cls):
        """A loop of at most one pass raises its count as a pass starts, so after the pass its "go back for another"
        (if (loop_iteration == 0) goto LoopBody;) never jumps: backtracking only re-enters a pass with the count above 0.
        Only when that count is raised once, and nowhere else changed, between the loop's label and the check."""
        why = "a loop of at most one pass: after its pass it never goes back for another"
        for part, start, end in cls["parts"]:
            if part != "match":
                continue
            for k in range(start, end - 3):
                if self.text[k - 1].strip() != BOUND_ONE:
                    continue
                m = re.fullmatch(r"if \((\w+) == 0\)", self.text[k].strip())
                g = re.fullmatch(r"goto (\w+);", self.text[k + 2].strip())
                if not m or not g or self.text[k + 1].strip() != "{" or self.text[k + 3].strip() != "}":
                    continue
                var, label = m.group(1), g.group(1)
                body = next((j for j in range(k, start - 1, -1) if self.text[j - 1].strip() == label + ":"), None)
                if body is None:
                    continue
                write = re.compile(r"\b" + var + r"\b\s*(?:[-+*/]?=(?!=)|\+\+|--)|(?:\+\+|--)" + var + r"\b")
                writes = [j for j in range(body + 1, k) if write.search(self.text[j - 1])]
                if len(writes) != 1 or self.text[writes[0] - 1].strip() != var + "++;":
                    continue
                self.unreachable[k + 1] = ("branch", why)
                self.unreachable[k + 3] = ("line", why)

    def _found_already(self, cls):
        """The search found where a match can start by the string the pattern begins with, or a character of the set it
        begins with; the match's first step that takes text checks that same thing at that same place, so its failure
        can't happen. Only past steps that take no text (a word boundary, a group opening), and only a check whose
        block just gives up."""
        search = next(((s, e) for p, s, e in cls["parts"] if p == "search"), None)
        match = next(((s, e) for p, s, e in cls["parts"] if p == "match"), None)
        if not search or not match:
            return
        found = None
        for k in range(search[0], search[1] + 1):
            s = self.text[k - 1].strip()
            m = LEADS_STRING.match(s)
            if m:
                found = ("string", m.group(1))
                break
            m = LEADS_SET.match(s)
            if m:
                found = ("set", m.group(1))
                break
            if s.startswith("// The pattern"):
                return
        if not found:
            return
        k = match[0]
        while k <= match[1] and not self.text[k - 1].strip().startswith("//"):
            k += 1
        while k <= match[1]:
            s = self.text[k - 1].strip()
            if s.startswith("//") and s != "//{" and not TAKES_NOTHING.match(s):
                break
            k += 1
        if k > match[1]:
            return
        s = self.text[k - 1].strip()
        loop = False
        if found[0] == "string":
            m = STEP_STRING.match(s)
            if not m or m.group(1) != found[1]:
                return
        else:
            m = STEP_LOOP.match(s)
            loop = bool(m and m.group(1) == found[1])
            if not loop:
                m = STEP_ONE.match(s)
                if not m or m.group(1) != found[1]:
                    return
        why = "the search found this already where the match starts"
        for j in range(k + 1, match[1] + 1):
            s = self.text[j - 1].strip()
            if s.startswith("//") and s != "//{":
                return
            if not s.startswith("if ("):
                continue
            if loop and not re.fullmatch(r"if \(iteration\d* == 0\)", s):
                continue
            block = self._give_up_block(j, match[1])
            if block:
                self.unreachable[j] = ("branches", why)
                for b in block:
                    self.unreachable[b] = ("line", why)
            return

    def class_of(self, line):
        for name, cls in self.classes.items():
            if cls["start"] <= line <= cls["end"]:
                return name
        return None


def split_comment(line):
    """A line of C# split at a // comment outside its string and char literals: (code, comment or None)."""
    i, quote = 0, None
    while i < len(line):
        c = line[i]
        if quote:
            if c == "\\":
                i += 2
                continue
            if c == quote:
                quote = None
        elif c in "\"'":
            quote = c
        elif line.startswith("//", i):
            return line[:i].rstrip(), line[i + 2:].strip()
        i += 1
    return line, None


def plain(comment):
    """A generator comment as text, without XML doc tags."""
    return re.sub(r"</?\w+>", "", comment).strip()


def declarations(tree):
    """(type's simple name, member) -> "path:line" of its [GeneratedRegex], from the source under src/Gitberth."""
    root = os.path.join(tree, "src", "Gitberth")
    found = {}
    for d, dirs, names in os.walk(root):
        dirs[:] = [x for x in dirs if x not in ("bin", "obj")]
        for name in names:
            if not name.endswith(".cs"):
                continue
            path = os.path.join(d, name)
            try:
                with open(path, encoding="utf-8-sig") as f:
                    lines = f.read().split("\n")
            except (OSError, UnicodeDecodeError):
                continue
            rel = os.path.relpath(path, tree).replace("\\", "/")
            types = []
            pending_attr = None
            for n, line in enumerate(lines, 1):
                for m in SOURCE_TYPE.finditer(line):
                    if not line.lstrip().startswith(("//", "///", "*")):
                        types.append(m.group(1))
                if "GeneratedRegex(" in line and not line.lstrip().startswith("//"):
                    pending_attr = n
                if pending_attr and "partial" in line:
                    m = DECLARED.search(line)
                    if m:
                        for t in reversed(types):
                            found.setdefault((t, m.group(1)), f"{rel}:{pending_attr}")
                        pending_attr = None
    return found


def analyze(generated, lines, branches, where=None):
    """Per pattern: its lines and branches, reached or not, and the parts no input took.

    generated: a Generated; lines: {line: hits} and branches: {line: (covered, total)} for RegexGenerator.g.cs, merged
    over every input; where: declarations() or None.
    """
    gen = generated
    per_cls = {}
    for name, cls in gen.classes.items():
        f = {"lines": 0, "covered": 0, "bc": 0, "bt": 0, "unreachable": 0, "missing": defaultdict(lambda: [0, 0]),
             "ran": False, "searched": False}
        for k in range(cls["start"], cls["end"] + 1):
            if k not in lines:
                continue
            hits = lines[k]
            c, t = branches.get(k, (0, 0))
            why = gen.unreachable.get(k)
            if why and why[0] == "line" and not hits:
                f["unreachable"] += 1
                continue
            if why and why[0] == "branch" and t:
                # One outcome can't happen, though coverlet can count it taken: it counts an outcome as taken when its
                # target runs, and this jump's target (the loop's label) runs on every entry to the loop. So that
                # outcome never counts, and the other one counts only when the check itself ran.
                t -= 1
                c = min(c, t) if hits else 0
                f["unreachable"] += 1
            if why and why[0] == "branches" and hits and c < t:
                # It ran, so the outcomes it took are the ones that go on; every other one leads to giving up.
                f["unreachable"] += t - c
                t = c
            f["lines"] += 1
            f["covered"] += 1 if hits else 0
            f["bc"] += c
            f["bt"] += t
            ctx = gen.context.get(k)
            if ctx and ctx[0] == "match" and hits:
                f["ran"] = True
            if ctx and ctx[0] == "search" and hits:
                f["searched"] = True
            if ctx and (not hits or c < t):
                key = (ctx[0], " > ".join(ctx[1]) or "(entering it)")
                f["missing"][key][0] += 0 if hits else 1
                f["missing"][key][1] += (t - c) if hits else 0
        per_cls[name] = f
    patterns = []
    for m in gen.members:
        cls = gen.classes.get(m["cls"])
        f = per_cls.get(m["cls"])
        if cls is None or f is None:
            continue
        owner_simple = m["owner"].replace("+", ".").rsplit(".", 1)[-1]
        patterns.append({
            "name": m["name"], "owner": m["owner"], "member": m["member"], "class": m["cls"],
            "declared": (where or {}).get((owner_simple, m["member"])),
            "pattern": cls["pattern"], "options": cls["options"],
            "called": bool(lines.get(m["line"])), "searched": f["searched"], "ran": f["ran"],
            "lines": f["lines"], "covered": f["covered"], "bc": f["bc"], "bt": f["bt"],
            "unreachable": f["unreachable"],
            "missing": [{"part": p, "where": w, "lines": a, "branches": b}
                        for (p, w), (a, b) in sorted(f["missing"].items(), key=lambda kv: (-kv[1][0] - kv[1][1], kv[0]))],
        })
    patterns.sort(key=lambda p: (pct(p["covered"], p["lines"]), pct(p["bc"], p["bt"]), p["name"]))
    # Lines the inputs count that are blank or a comment here: the file isn't the one the inputs measured.
    off = sum(1 for k in lines if not (0 < k <= len(gen.text)) or not gen.text[k - 1].strip()
              or gen.text[k - 1].strip().startswith("//"))
    totals = {"mismatch": off, "patterns": len(patterns), "classes": len(per_cls),
              "lines": sum(f["lines"] for f in per_cls.values()), "covered": sum(f["covered"] for f in per_cls.values()),
              "bc": sum(f["bc"] for f in per_cls.values()), "bt": sum(f["bt"] for f in per_cls.values()),
              "unreachable": sum(f["unreachable"] for f in per_cls.values()),
              "full": sum(1 for p in patterns if p["lines"] and p["covered"] == p["lines"] and p["bc"] == p["bt"]),
              "never_ran": sum(1 for p in patterns if not p["ran"])}
    if gen.shared:
        s, e = gen.shared
        got = [k for k in range(s, e + 1) if k in lines]
        totals["shared"] = {"lines": len(got), "covered": sum(1 for k in got if lines[k])}
    return {"totals": totals, "patterns": patterns}


def pct(a, b):
    return 100.0 * a / b if b else 100.0


def generated_lines(merged):
    """The merged lines and branches of Gitberth's RegexGenerator.g.cs (not a test project's), and the paths used."""
    paths = [p for p in merged.lines if p.endswith("RegexGenerator.g.cs") and ".Tests/" not in p
             and ".UiTests/" not in p and not p.startswith(("tests/", "/"))]
    if not paths:
        paths = [p for p in merged.lines if p.endswith("RegexGenerator.g.cs") and "Tests" not in p]
    lines, branches = {}, {}
    for p in paths:
        for n, h in merged.lines[p].items():
            lines[n] = lines.get(n, 0) + h
        for n, (c, t) in merged.branches[p].items():
            old = branches.get(n, (0, 0))
            branches[n] = (max(old[0], c), max(old[1], t))
    return lines, branches, paths


def count(n, what):
    return "" if not n else f"{n} {what}" if n == 1 else f"{n} {what}s"


def show(text, limit=120):
    s = "".join(c if c.isprintable() else "\\u%04x" % ord(c) for c in text)
    return s if len(s) <= limit else s[:limit - 3] + "..."


def text_report(result, top=12, everything=False):
    t = result["totals"]
    out = [f"Regular expressions: {t['patterns']} patterns ({t['classes']} compiled), lines "
           f"{t['covered']:,}/{t['lines']:,} ({pct(t['covered'], t['lines']):.1f}%), branches {t['bc']:,}/{t['bt']:,} "
           f"({pct(t['bc'], t['bt']):.1f}%); {t['full']} fully covered, {t['never_ran']} never ran"
           + (f"; {t['unreachable']} lines/branches not reachable, not counted" if t["unreachable"] else "")
           + (f"; {t['tables']} with tables of cases of their own, {t['still_to_write']} still to write"
              if "tables" in t else "")]
    if "shared" in t:
        out.append(f"  shared helpers: {t['shared']['covered']}/{t['shared']['lines']} lines")
    for p in result["patterns"]:
        full = p["covered"] == p["lines"] and p["bc"] == p["bt"]
        if full and not everything:
            continue
        state = ("full" if full else f"lines {pct(p['covered'], p['lines']):.0f}%, branches {pct(p['bc'], p['bt']):.0f}%")
        if not p["ran"]:
            state = ("never ran: nothing asked for it" if not p["called"] else
                     "never ran: asked for, but no input ever got as far as its match" if not p["searched"] else
                     "never ran: its search never found a place a match could start")
        out.append("")
        out.append(f"{p['name']}  {state}  ({p['covered']}/{p['lines']} lines, {p['bc']}/{p['bt']} branches)"
                   + (f"  {p['declared']}" if p["declared"] else ""))
        out.append(f"  {show(p['pattern'] or '', 200)}" + ("" if p["options"] in ("None", "") else f"  [{p['options']}]"))
        missing = [] if not p["ran"] else p["missing"] if top == 0 else p["missing"][:top]
        for m in missing:
            what = ", ".join(x for x in (count(m["lines"], "line"), count(m["branches"], "branch outcome")) if x)
            out.append(f"  - {m['part']}: {show(m['where'], 160)}  ({what})")
        if p["ran"] and len(p["missing"]) > len(missing):
            out.append(f"  - ... {len(p['missing']) - len(missing)} more")
    return "\n".join(out)


def for_run(generated_path, merged, tree=None):
    """A run's figures, from its RegexGenerator.g.cs and its merged coverage: (result, None) or (None, why not)."""
    try:
        with open(generated_path, encoding="utf-8-sig") as f:
            gen = Generated(f.read())
    except OSError:
        return None, "the run kept no RegexGenerator.g.cs (the unit run writes it: was it skipped?)"
    lines, branches, paths = generated_lines(merged)
    if not paths:
        return None, "the coverage has no lines of RegexGenerator.g.cs"
    if not gen.members:
        return None, "the kept RegexGenerator.g.cs has no [GeneratedRegex] members: it isn't the generator's file"
    result = analyze(gen, lines, branches, declarations(tree) if tree and os.path.isdir(tree) else None)
    count_tables(result, tree)
    if result["totals"]["mismatch"] > 10:
        return None, (f"{result['totals']['mismatch']} of the coverage's lines of RegexGenerator.g.cs fall on blank or "
                      "comment lines of the kept file: it isn't the file the measured build made")
    return result, None


def still_to_write(tree):
    """The patterns StillToWrite.txt lists (those that came before their tables of cases), or None without the file."""
    path = os.path.join(tree, "tests", "Gitberth.Tests", "Patterns", "StillToWrite.txt")
    try:
        with open(path, encoding="utf-8-sig") as f:
            return {line.split()[1] for line in f if line.strip() and not line.lstrip().startswith("#") and len(line.split()) > 1}
    except OSError:
        return None


def count_tables(result, tree):
    """Adds to the totals how many patterns have tables of cases of their own: all but the ones still to write."""
    listed = still_to_write(tree) if tree else None
    if listed is None:
        return
    names = {p["name"] for p in result["patterns"]}
    result["totals"]["still_to_write"] = len(names & listed)
    result["totals"]["tables"] = len(names - listed)


def summary_of(result):
    """The figures for results.json: the totals, and each pattern's own (its parts no input took stay in report.md)."""
    keep = ("name", "declared", "called", "ran", "lines", "covered", "bc", "bt")
    return {**result["totals"], "by_pattern": [{k: p[k] for k in keep} for p in result["patterns"]]}


def code_span(text):
    """Markdown inline code for any text: a fence longer than any run of backticks in it."""
    longest = max((len(m) for m in re.findall(r"`+", text)), default=0)
    fence = "`" * (longest + 1)
    pad = " " if text.startswith("`") or text.endswith("`") else ""
    return f"{fence}{pad}{text}{pad}{fence}"


def markdown(result, top=8):
    """report.md's lines for the regular expressions: the totals, the patterns that never ran, then the rest, least
    covered first, each with the parts of it no input took."""
    t = result["totals"]
    md = [f"{t['patterns']} patterns ({t['classes']} compiled: identical ones share a matcher): lines "
          f"**{pct(t['covered'], t['lines']):.1f}%** ({t['covered']:,} of {t['lines']:,}), branches "
          f"**{pct(t['bc'], t['bt']):.1f}%** ({t['bc']:,} of {t['bt']:,}); {t['full']} fully covered, "
          f"{t['never_ran']} never ran. Not in \"All counted\": this is the regex generator's code, measured on its "
          f"own. {t['unreachable']:,} of its lines and branch outcomes no input can reach (a timeout check with no "
          "timeout set; a start-anchored pattern's check of its own start; an optional part's jump back for a second "
          "pass; the match's check of what the search already found), so they aren't counted."
          + (f" {t['tables']} of the patterns have tables of cases of their own (tests/Gitberth.Tests/Patterns); "
             f"{t['still_to_write']} came before the tables and are still to write (StillToWrite.txt there)."
             if "tables" in t else ""), ""]
    never = [p for p in result["patterns"] if not p["ran"]]
    rest = [p for p in result["patterns"] if p["ran"] and not (p["covered"] == p["lines"] and p["bc"] == p["bt"])]
    if never:
        md += ["**Never ran**: no test or scenario got as far as these patterns' match.", "",
               "| Pattern | Declared | Why |", "|---|---|---|"]
        for p in never:
            why = ("nothing asked for it" if not p["called"] else "no input got as far as its match"
                   if not p["searched"] else "its search never found a place a match could start")
            md.append(f"| `{p['name']}` | {p['declared'] or ''} | {why} |")
        md.append("")
    if rest:
        md += ["**Partly covered**, least first: each pattern, then the parts of it no input took, as the generator "
               "names them (match: the pattern's own parts; search: finding where a match can start; scan: moving on "
               "after a start that failed). Its cases go in tests/Gitberth.Tests/Patterns (the README there says "
               "how).", ""]
        for p in rest:
            md.append(f"- `{p['name']}`" + (f" ({p['declared']})" if p["declared"] else "") +
                      f": lines {pct(p['covered'], p['lines']):.0f}% ({p['covered']}/{p['lines']}), branches "
                      f"{pct(p['bc'], p['bt']):.0f}% ({p['bc']}/{p['bt']})")
            md.append("  - pattern " + code_span(show(p["pattern"] or "", 200)) +
                      ("" if p["options"] in ("None", "") else f", {p['options']}"))
            for m in p["missing"][:top]:
                what = ", ".join(x for x in (count(m["lines"], "line"), count(m["branches"], "branch outcome")) if x)
                md.append(f"  - {m['part']}: {code_span(show(m['where'], 200))} ({what})")
            if len(p["missing"]) > top:
                md.append(f"  - ... and {len(p['missing']) - top} more")
        md.append("")
    return md


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("generated")
    ap.add_argument("inputs", nargs="+")
    ap.add_argument("--tree", default=os.path.dirname(os.path.dirname(HERE)))
    ap.add_argument("--only", nargs="+")
    ap.add_argument("--all", action="store_true")
    ap.add_argument("--top", type=int, default=12)
    ap.add_argument("--json")
    a = ap.parse_args(argv)
    with open(a.generated, encoding="utf-8-sig") as f:
        gen = Generated(f.read())
    merged = cov.Merged()
    for p in cov.inputs_of(a.inputs):
        merged.add(p)
    lines, branches, paths = generated_lines(merged)
    if not paths:
        raise SystemExit("regexcov: the inputs have no RegexGenerator.g.cs: were they measured with coverlet on "
                         "Gitberth's own assembly?")
    if len(paths) > 1:
        print(f"regexcov: {len(paths)} paths for the generated file, merged: " + ", ".join(paths), file=sys.stderr)
    result = analyze(gen, lines, branches, declarations(a.tree) if a.tree and os.path.isdir(a.tree) else None)
    count_tables(result, a.tree)
    if result["totals"]["mismatch"]:
        print(f"regexcov: {result['totals']['mismatch']} of the inputs' {len(lines)} lines fall on blank or comment "
              f"lines of {a.generated}: it isn't the file the measured build made, so these figures are wrong",
              file=sys.stderr)
    if a.only:
        result["patterns"] = [p for p in result["patterns"] if any(o in p["name"] for o in a.only)]
    print(text_report(result, a.top, a.all))
    if a.json:
        with open(a.json, "w", encoding="utf-8") as f:
            json.dump(result, f, indent=1)
    return 0


if __name__ == "__main__":
    sys.exit(main())
