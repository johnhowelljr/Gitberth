#!/usr/bin/env python3
"""A regression run's report, from its folder: report.md (everything another Claude instance needs to act on it),
summary.md (one screen) and results.json (what the next run compares with). tests/regression/regression.sh calls it at
the end of a run; run it again on any run's folder to rebuild them, for example after known-uncovered.json changed.

  build_report.py RUN_DIR [--tree DIR] [--known FILE] [--previous DIR | --no-compare]
  build_report.py known-entry FILE LINE "reason" [--tree DIR]

RUN_DIR is a run's folder (~/gitberth-reports/<stamp>). It reads RUN_DIR/raw: facts.txt and stages.txt (the run's
facts and stage times), main/ (the main run's tests/e2e/out: unit/unit.trx and unit/coverage.xml, each lane's
junit.xml, report.txt and coverage/), rerun/ (the failed scenarios' second run), logs/. The first build (--tree, the
tree the run tested) keeps what a rebuild needs in raw: the source files with uncovered lines (raw/src), the known
lines (raw/known-uncovered.json), the exclusions and the tree's facts; a rebuild without --tree reads those.

  --tree DIR      the repo tree the run tested (its sources, tests/coverage/known-uncovered.json and exclusions)
  --known FILE    the known lines to use instead (e.g. a newer tests/coverage/known-uncovered.json)
  --previous DIR  the run to compare with (default: the newest earlier run beside RUN_DIR with a results.json)
  --no-compare    no comparison

known-entry prints the known-uncovered.json entry for FILE (a path under src/Gitberth) at LINE, with as much context as
makes it unique, to paste into tests/coverage/known-uncovered.json.

Exit 0 when every test passed (a scenario that failed and then passed on its rerun is flaky, and counts as passed),
1 when a test failed or results are missing, 2 when the report couldn't be made. Standard library only (Python 3.8+).
"""
import datetime
import glob
import json
import os
import re
import shutil
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.join(REPO, "tests", "coverage"))
sys.dont_write_bytecode = True  # nothing written into the tree
import summary as cov  # noqa: E402  tests/coverage/summary.py: the same counting as the floors

CONTEXT = 2          # lines shown around an uncovered range
MAX_LINE = 220       # a source line is cut after this many characters
SCHEMA = 1


# ---- small helpers

def read(path, default=None):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return f.read()
    except OSError:
        return default


def norm(text):
    return " ".join(text.strip().split())


def minutes(seconds):
    if seconds is None:
        return "-"
    seconds = float(seconds)
    if seconds < 60:
        return f"{seconds:.0f} s"
    if seconds < 3600:
        return f"{seconds / 60:.1f} min"
    return f"{int(seconds // 3600)} h {int(seconds % 3600 // 60)} min"


def pct(covered, total):
    return 100.0 * covered / total if total else None


def fmt_pct(value):
    return "n/a" if value is None else f"{value:.2f}%"


def when(epoch):
    try:
        return datetime.datetime.fromtimestamp(int(epoch)).strftime("%Y-%m-%d %H:%M")
    except (TypeError, ValueError, OverflowError, OSError):
        return "?"


def cell(text):
    """Text for a Markdown table cell."""
    return str(text).replace("|", "\\|").replace("\n", " ")


def code(text, lang="text"):
    """A fenced block that its own text can't close."""
    fence = "```"
    while fence in text:
        fence += "`"
    return f"{fence}{lang}\n{text.rstrip()}\n{fence}"


def cut(text, lines=40, chars=4000):
    text = (text or "").strip("\n")
    out = text.split("\n")
    more = len(out) - lines
    text = "\n".join(out[:lines])
    if len(text) > chars:
        text = text[:chars] + " ..."
    if more > 0:
        text += f"\n... ({more} more lines)"
    return text


# ---- the run's own facts

def key_values(path):
    out = {}
    for line in (read(path, "") or "").splitlines():
        if "=" in line and not line.startswith("#"):
            k, v = line.split("=", 1)
            out[k.strip()] = v.strip()
    return out


def stages_of(path):
    out = []
    for line in (read(path, "") or "").splitlines():
        parts = line.split("\t")
        if len(parts) >= 3 and parts[1].isdigit():
            end = int(parts[2]) if parts[2].isdigit() else None
            rc = parts[3] if len(parts) > 3 else ""
            out.append({"name": parts[0], "start": int(parts[1]), "end": end, "rc": rc,
                        "note": parts[4] if len(parts) > 4 else ""})
    return out


def tree_facts(tree):
    """The tree's version and its newest file (the synced copy keeps the files' times)."""
    version = None
    m = re.search(r"<Version>([^<]+)</Version>", read(os.path.join(tree, "src", "Gitberth", "Gitberth.csproj"), "") or "")
    if m:
        version = m.group(1).strip()
    newest, newest_t, count = None, 0, 0
    skip = {"bin", "obj", "out", "__pycache__", ".pytest_cache", ".git", "node_modules"}
    for d, dirs, names in os.walk(tree):
        dirs[:] = [x for x in dirs if x not in skip]
        for n in names:
            p = os.path.join(d, n)
            try:
                t = os.stat(p).st_mtime
            except OSError:
                continue
            count += 1
            if t > newest_t:
                newest, newest_t = os.path.relpath(p, tree).replace("\\", "/"), t
    return {"version": version, "newest_file": newest, "newest_time": int(newest_t), "files": count}


def mem_gb(text):
    m = re.match(r"\s*([\d.]+)\s*([KMGT]?i?B)", text or "")
    if not m:
        return 0.0
    scale = {"B": 1, "KB": 1e3, "MB": 1e6, "GB": 1e9, "TB": 1e12, "KIB": 2 ** 10, "MIB": 2 ** 20, "GIB": 2 ** 30,
             "TIB": 2 ** 40}.get(m.group(2).upper(), 1)
    return float(m.group(1)) * scale / 2 ** 30


def stats_peaks(path):
    """raw/logs/stats.tsv (each rig's docker stats while the scenarios ran): each rig's peak CPU (cores) and memory
    (GB), and the peak of their sums at one moment."""
    per = defaultdict(lambda: [0.0, 0.0])
    at = defaultdict(lambda: [0.0, 0.0])
    for line in (read(path, "") or "").splitlines():
        parts = line.split("\t")
        if len(parts) < 4:
            continue
        try:
            cpu = float(parts[2].strip().rstrip("%")) / 100
        except ValueError:
            continue
        mem = mem_gb(parts[3].split("/")[0])
        rig = parts[1].strip()
        per[rig][0] = max(per[rig][0], cpu)
        per[rig][1] = max(per[rig][1], mem)
        at[parts[0]][0] += cpu
        at[parts[0]][1] += mem
    if not per:
        return None
    cpus = sorted(c for c, _ in at.values())
    mems = sorted(m for _, m in at.values())
    return {"rigs": dict(per), "cpu": cpus[-1], "mem": mems[-1], "cpu_median": cpus[len(cpus) // 2],
            "mem_median": mems[len(mems) // 2], "samples": len(at)}


# ---- unit tests: TRX

TRX_NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"


def duration(text):
    m = re.match(r"(\d+):(\d+):(\d+(?:\.\d+)?)", text or "")
    return int(m.group(1)) * 3600 + int(m.group(2)) * 60 + float(m.group(3)) if m else 0.0


def parse_trx(path):
    root = ET.parse(path).getroot()
    tests = []
    for r in root.iter(TRX_NS + "UnitTestResult"):
        outcome = (r.get("outcome") or "").lower()
        outcome = {"passed": "passed", "failed": "failed", "notexecuted": "skipped", "error": "failed",
                   "timeout": "failed", "aborted": "failed"}.get(outcome, outcome or "unknown")
        message = stack = ""
        info = r.find(f"{TRX_NS}Output/{TRX_NS}ErrorInfo")
        if info is not None:
            message = (info.findtext(TRX_NS + "Message") or "").strip()
            stack = (info.findtext(TRX_NS + "StackTrace") or "").strip()
        name = r.get("testName") or "?"
        tests.append({"id": name, "outcome": outcome, "seconds": duration(r.get("duration")), "message": message,
                      "stack": stack})
    if not tests and root.tag != TRX_NS + "TestRun":
        raise ET.ParseError("not a TRX file")
    # The run's own errors (a test host that crashed, a run aborted): its RunInfos marked Error.
    errors = [(x.findtext(TRX_NS + "Text") or "").strip() for x in root.iter(TRX_NS + "RunInfo")
              if (x.get("outcome") or "").lower() == "error"]
    summary = root.find(TRX_NS + "ResultSummary")
    if summary is not None and (summary.get("outcome") or "").lower() in ("aborted", "error", "timeout"):
        errors.insert(0, f"the test run ended {summary.get('outcome')}")
    tests_errors = [e for e in errors if e]
    times = root.find(TRX_NS + "Times")
    span = None
    if times is not None:
        try:
            a = datetime.datetime.fromisoformat(times.get("start")[:26] + times.get("start")[-6:])
            b = datetime.datetime.fromisoformat(times.get("finish")[:26] + times.get("finish")[-6:])
            span = (b - a).total_seconds()
        except (TypeError, ValueError):
            span = None
    return tests, span, tests_errors


def unit_class(test_id):
    name = test_id.split("(", 1)[0]
    return name.rsplit(".", 1)[0] if "." in name else name


def short_stack(stack, lines=12):
    """A .NET stack's frames in Gitberth's code first (the test's own and the app's), the framework's left out."""
    frames = [x.rstrip() for x in stack.splitlines() if x.strip()]
    mine = [x for x in frames if "Gitberth" in x]
    chosen = mine or frames
    out = chosen[:lines]
    if len(chosen) > lines:
        out.append(f"   ... ({len(chosen) - lines} more frames)")
    return "\n".join(out)


# ---- scenarios: junit.xml and report.txt

def node_id(classname, name):
    parts = (classname or "").split(".")
    if not parts or not parts[0]:
        return name
    return "::".join([parts[0] + ".py"] + parts[1:] + [name])


def group_of(test_id):
    m = re.match(r"test_(\d+)_", test_id)
    return m.group(1) if m else "?"


RANK = {"passed": 0, "skipped": 1, "failed": 2}


def parse_junit(path):
    root = ET.parse(path).getroot()
    found = {}
    for tc in root.iter("testcase"):
        tid = node_id(tc.get("classname"), tc.get("name"))
        outcome, message, text = "passed", "", ""
        for child in tc:
            if child.tag in ("failure", "error"):
                outcome, message, text = "failed", child.get("message") or "", child.text or ""
                if child.tag == "error":
                    message = message or "error"
                break
            if child.tag == "skipped":
                outcome, message = "skipped", child.get("message") or ""
        try:
            secs = float(tc.get("time") or 0)
        except ValueError:
            secs = 0.0
        t = {"id": tid, "group": group_of(tid), "outcome": outcome, "seconds": secs, "message": message, "text": text}
        old = found.get(tid)
        if old is None or RANK[outcome] > RANK[old["outcome"]]:
            if old is not None:
                t["seconds"] = max(t["seconds"], old["seconds"])
            found[tid] = t
    return list(found.values())


def parse_report_txt(path):
    """conftest.py's report: the SUMMARY line, NOTE and UNROUTED lines, and each FAILED block (its message,
    screenshots and Gitberth's log)."""
    text = read(path)
    out = {"summary": None, "unrouted": None, "notes": [], "failed": {}}
    if text is None:
        return None
    lines = text.splitlines()
    i = 0
    while i < len(lines):
        line = lines[i]
        if line.startswith("SUMMARY: "):
            out["summary"] = line[9:]
        elif line.startswith("UNROUTED "):
            out["unrouted"] = line
        elif line.startswith("NOTE: "):
            out["notes"].append(line[6:])
        elif line.startswith("FAILED: "):
            m = re.match(r"FAILED: (.+?) \((setup|call|teardown)\)$", line)
            tid, phase = (m.group(1), m.group(2)) if m else (line[8:], "")
            block = []
            i += 1
            while i < len(lines) and not lines[i].startswith("FAILED: "):
                block.append(lines[i])
                i += 1
            msg, shots, log, part = [], "", [], "msg"
            for b in block:
                if b.startswith("  screenshots: "):
                    shots = b[15:]
                    part = "shots"
                elif b.startswith("  Gitberth's log during it:"):
                    part = "log"
                elif part == "msg":
                    msg.append(b[2:] if b.startswith("  ") else b)
                elif part == "log":
                    log.append(b[4:] if b.startswith("    ") else b)
            entry = out["failed"].setdefault(tid, {"when": phase, "message": "\n".join(msg).strip(), "shots": shots,
                                                   "log": "\n".join(log).strip()})
            if phase and phase not in entry["when"]:
                entry["when"] += f", {phase}"
            continue
        i += 1
    return out


TEMPLATE_SMOKE = "test_31_template_smoke.py::test_31_template_smoke"


def failed_ids(folder):
    """The failed scenarios of a tests/e2e/out folder, for their rerun: (node IDs, the template smoke's failed
    templates). The template smoke is one test over every template: only its failed templates run again."""
    ids, templates = [], []
    for run in lane_runs(folder, "main"):
        rep = run["report"] or {"failed": {}}
        failed = {t["id"]: t for t in run["tests"] if t["outcome"] == "failed"}
        for tid in rep["failed"]:
            failed.setdefault(tid, {"id": tid, "message": "", "text": ""})
        for tid, t in failed.items():
            if tid == TEMPLATE_SMOKE:
                text = (rep["failed"].get(tid) or {}).get("message", "") + "\n" + t.get("text", "")
                found = re.findall(r"^(?:E\s+)?([a-z0-9][a-z0-9-]*): FAILED", text, re.M)
                templates += [x for x in (found or ["*"]) if x not in templates]
            elif tid not in ids:
                ids.append(tid)
    if "*" in templates:
        templates = ["*"]
    return ids, templates


def lane_runs(folder, phase):
    """Each lane's runs in a tests/e2e/out folder (a, b, c, a-2 ..., rerun ...): their tests and report."""
    runs = []
    if not os.path.isdir(folder):
        return runs
    for name in sorted(os.listdir(folder)):
        d = os.path.join(folder, name)
        if not os.path.isdir(d) or name in ("unit", "coverage"):
            continue
        junit = os.path.join(d, "junit.xml")
        run = {"name": name, "lane": name.split("-")[0], "phase": phase, "dir": d, "junit": os.path.isfile(junit),
               "tests": [], "report": parse_report_txt(os.path.join(d, "report.txt")), "error": None}
        if run["junit"]:
            try:
                run["tests"] = parse_junit(junit)
            except ET.ParseError as e:
                run["error"] = f"its junit.xml can't be read: {e}"
        for t in run["tests"]:
            t["run"] = name
        run["seconds"] = sum(t["seconds"] for t in run["tests"])
        runs.append(run)
    return runs


def summary_block(log_text):
    """run.sh's E2E SUMMARY block, as it printed it."""
    if not log_text:
        return None
    m = re.search(r"===== E2E SUMMARY =====\n(.*?)===== END OF SUMMARY =====", log_text, re.S)
    if not m:
        return None
    return "\n".join(re.sub(r"^\[[a-z0-9-]+\] ", "", x) for x in m.group(1).rstrip().split("\n"))


def short_trace(text, lines=25):
    """pytest's --tb=short text, the frames in the scenarios first: the site-packages' own frames left out."""
    out, skipping = [], False
    for line in (text or "").rstrip().split("\n"):
        if re.match(r"^/usr/|^/opt/|.*site-packages|.*dist-packages", line):
            skipping = True
            continue
        if skipping and line.startswith("    ") and not line.startswith("E "):
            continue
        skipping = False
        out.append(line)
    if len(out) > lines:
        out = out[:lines] + [f"... ({len(out) - lines} more lines)"]
    return "\n".join(out)


# ---- coverage

def coverage_inputs(raw):
    files = []
    for pattern in ("main/unit/coverage.xml", "main/*/coverage/server.xml", "main/*/coverage/js.xml",
                    "rerun/*/coverage/server.xml", "rerun/*/coverage/js.xml"):
        files += sorted(glob.glob(os.path.join(raw, pattern)))
    return files


class Sources:
    """A run's source files, as the run tested them: raw/src when the first build kept them, else the tree's."""

    def __init__(self, raw, tree):
        self.snap = os.path.join(raw, "src")
        self.tree = tree
        self.cache = {}

    def lines(self, path):
        if path in self.cache:
            return self.cache[path]
        text = read(os.path.join(self.snap, path))
        if text is None and self.tree:
            text = read(os.path.join(self.tree, "src", "Gitberth", path))
            if text is not None:
                dest = os.path.join(self.snap, path)
                os.makedirs(os.path.dirname(dest), exist_ok=True)
                with open(dest, "w", encoding="utf-8", newline="\n") as f:
                    f.write(text)
        self.cache[path] = None if text is None else text.split("\n")
        return self.cache[path]


def known_matches(entries, lines, uncovered):
    """{line: entry} for the uncovered lines an entry of the file matches: its text, and its context (the non-blank
    lines just above it, nearest last) when it has one."""
    if not entries or lines is None:
        return {}
    pos, texts = {}, []
    for i, line in enumerate(lines):
        t = norm(line)
        if t:
            pos[i + 1] = len(texts)
            texts.append(t)
    out = {}
    for n in uncovered:
        p = pos.get(n)
        if p is None:
            continue
        for e in entries:
            if e.get("text") != texts[p]:
                continue
            ctx = e.get("context") or []
            if ctx and texts[max(0, p - len(ctx)):p] != ctx:
                continue
            out[n] = e
            break
    return out


def blocks(nums, total):
    """Uncovered lines grouped into blocks whose context windows don't touch: [(first, last, lines)]."""
    out = []
    for n in sorted(nums):
        if out and n - out[-1][1] <= 2 * CONTEXT + 1:
            out[-1][1] = n
            out[-1][2].append(n)
        else:
            out.append([n, n, [n]])
    return [(max(1, a - CONTEXT), min(total, b + CONTEXT), ns) for a, b, ns in out]


def unique_context(lines, n):
    """The fewest non-blank lines above line n that make (context, text) unique in the file."""
    text = norm(lines[n - 1])
    texts, pos = [], {}
    for i, line in enumerate(lines):
        t = norm(line)
        if t:
            pos[i + 1] = len(texts)
            texts.append(t)
    p = pos[n]
    for k in range(0, 15):
        ctx = texts[max(0, p - k):p]
        hits = sum(1 for q, t in enumerate(texts) if t == text and texts[max(0, q - k):q] == ctx)
        if hits == 1:
            return text, ctx
    return text, texts[max(0, p - 15):p]


# ---- comparison

def previous_run(run_dir):
    parent = os.path.dirname(os.path.abspath(run_dir))
    me = os.path.basename(os.path.abspath(run_dir))
    best = None
    for name in sorted(os.listdir(parent)):
        p = os.path.join(parent, name)
        if name >= me or name == "latest" or os.path.islink(p) or not os.path.isfile(os.path.join(p, "results.json")):
            continue
        best = p
    return best


# ---- the report

class Report:
    def __init__(self, run_dir, tree=None, known_file=None, previous=None, compare=True):
        self.dir = os.path.abspath(run_dir)
        self.raw = os.path.join(self.dir, "raw")
        self.tree = os.path.abspath(tree) if tree else None
        self.facts = key_values(os.path.join(self.raw, "facts.txt"))
        # A remote run: what its host said about itself.
        self.facts.update(key_values(os.path.join(self.raw, "host-facts.txt")))
        self.stages = stages_of(os.path.join(self.raw, "stages.txt"))
        self.known_file = known_file
        self.previous_dir = previous if previous else (previous_run(self.dir) if compare else None)
        self.compare = compare
        self.problems = []      # why the run failed
        self.warnings = []      # what's missing or odd, but no test failed for it

    def rel(self, path):
        """A path inside the run's folder relative to it, with forward slashes."""
        if not path:
            return "?"
        p = os.path.abspath(path)
        if p.startswith(self.dir + os.sep):
            p = os.path.relpath(p, self.dir)
        return p.replace("\\", "/")

    # -- what the first build keeps

    def snapshot(self):
        os.makedirs(self.raw, exist_ok=True)
        tf = os.path.join(self.raw, "tree.json")
        if self.tree and not os.path.isfile(tf):
            with open(tf, "w", encoding="utf-8") as f:
                json.dump(tree_facts(self.tree), f, indent=1)
        kf = os.path.join(self.raw, "known-uncovered.json")
        if self.tree and not os.path.isfile(kf):
            src = os.path.join(self.tree, "tests", "coverage", "known-uncovered.json")
            if os.path.isfile(src):
                shutil.copyfile(src, kf)
        ef = os.path.join(self.raw, "exclusions.json")
        if self.tree and not os.path.isfile(ef):
            with open(ef, "w", encoding="utf-8") as f:
                json.dump(cov.exclusions(self.tree), f, indent=1)
        self.tree_info = json.loads(read(tf, "{}") or "{}")
        self.exclusions = json.loads(read(ef, "[]") or "[]")
        known_path = self.known_file or (os.path.join(self.tree, "tests", "coverage", "known-uncovered.json")
                                         if self.tree and not os.path.isfile(kf) else kf)
        self.known_source = known_path
        try:
            self.known = json.loads(read(known_path, "") or '{"entries": []}').get("entries", [])
        except ValueError as e:
            self.known = []
            self.warnings.append(f"the known lines ({known_path}) can't be read: {e}")

    # -- results

    def load_results(self):
        mode = self.facts.get("mode", "?")
        self.mode = mode
        main = os.path.join(self.raw, "main")
        if self.facts.get("aborted"):
            self.problems.append(f"the run stopped early: {self.facts['aborted']}")
        # Unit tests
        self.unit = None
        self.unit_expected = mode == "quick" or self.facts.get("no_unit") != "1"
        trx = os.path.join(main, "unit", "unit.trx")
        if os.path.isfile(trx):
            try:
                tests, span, errors = parse_trx(trx)
                self.unit = {"tests": tests, "span": span}
                for e in errors[:5]:
                    self.problems.append("unit tests: " + cut(e, 6, 600).replace("\n", " "))
            except ET.ParseError as e:
                self.problems.append(f"unit tests: unit.trx can't be read ({e})")
        elif self.unit_expected and not self.facts.get("aborted"):
            self.problems.append("unit tests: no results (no raw/main/unit/unit.trx): the build or the run failed; "
                                 "see the unit tests' log below")
        # Scenarios
        self.main_runs = lane_runs(main, "main")
        self.rerun_runs = lane_runs(os.path.join(self.raw, "rerun"), "rerun")
        self.main_log = read(os.path.join(self.raw, "logs", "main.log"), "") or ""
        self.rerun_log = read(os.path.join(self.raw, "logs", "rerun.log"), "") or ""
        self.e2e_expected = mode in ("groups", "full", "release")
        self.e2e_block = summary_block(self.main_log)
        for line in (self.e2e_block or "").splitlines():
            if "didn't come up" in line:
                self.problems.append(f"scenarios: {line.strip()}")
        for run in self.main_runs + self.rerun_runs:
            what = "rerun" if run["phase"] == "rerun" else f"lane run {run['name']}"
            if run["error"]:
                self.problems.append(f"scenarios: {what}: {run['error']}")
            elif not run["junit"]:
                self.problems.append(f"scenarios: {what} left no junit.xml: pytest never ran or stopped early (see its "
                                     f"log below)")
            rep = run["report"]
            if rep and rep.get("unrouted"):
                self.problems.append(f"scenarios: {what}: calls found no stand-in route, which fails the run: "
                                     f"{rep['unrouted'][:300]}")
        if self.e2e_expected and not self.main_runs and not self.facts.get("aborted"):
            self.problems.append("scenarios: no lane ran (see the run's log)")
        # Each scenario's outcome: the main run's, then the rerun's for those that failed.
        self.e2e = {}
        for run in self.main_runs:
            for t in run["tests"]:
                old = self.e2e.get(t["id"])
                if old is None or RANK[t["outcome"]] > RANK[old["outcome"]]:
                    self.e2e[t["id"]] = dict(t)
        self.rerun = {}
        for run in self.rerun_runs:
            for t in run["tests"]:
                self.rerun[t["id"]] = t
        self.rerun_ids = [x.strip() for x in (read(os.path.join(self.raw, "rerun.txt"), "") or "").splitlines()
                          if x.strip() and not x.startswith("#")]
        self.flaky, self.real = [], []
        for tid, t in sorted(self.e2e.items()):
            if t["outcome"] != "failed":
                t["final"] = t["outcome"]
                continue
            again = self.rerun.get(tid)
            if again is not None and again["outcome"] == "passed":
                t["final"] = "flaky"
                self.flaky.append(tid)
            else:
                t["final"] = "failed"
                t["again"] = again
                self.real.append(tid)
        if self.real:
            self.problems.append(f"scenarios: {len(self.real)} failed twice (real)" if all(
                self.e2e[x].get("again") for x in self.real) else f"scenarios: {len(self.real)} failed (real)")
        if self.unit:
            failed = [t for t in self.unit["tests"] if t["outcome"] == "failed"]
            if failed:
                self.problems.append(f"unit tests: {len(failed)} failed")

    def details_of(self, tid):
        """report.txt's block for a failed scenario: its message, screenshots and Gitberth's log, from any run."""
        for run in self.main_runs:
            rep = run["report"] or {}
            if tid in rep.get("failed", {}):
                return run, rep["failed"][tid]
        return None, None

    def message_of(self, tid, t):
        """A failed scenario's error: report.txt's (whole), else junit.xml's (pytest cuts long ones)."""
        _, rep = self.details_of(tid)
        return ((rep or {}).get("message") or t.get("message") or "").strip() or "(no message)"

    # -- coverage

    def load_coverage(self):
        self.cov_inputs = coverage_inputs(self.raw)
        self.cov = None
        if not self.cov_inputs:
            self.warnings.append("coverage: no Cobertura file in raw/ (no unit coverage.xml, no lane's server.xml or "
                                 "js.xml)")
            return
        m = cov.Merged()
        for f in self.cov_inputs:
            try:
                m.add(f)
            except (ET.ParseError, OSError) as e:
                self.warnings.append(f"coverage: {os.path.relpath(f, self.dir)} can't be read ({e})")
        self.cov = m
        if self.e2e_expected:
            for run in self.main_runs + self.rerun_runs:
                for name in ("server.xml", "js.xml"):
                    if run["junit"] and not os.path.isfile(os.path.join(run["dir"], "coverage", name)):
                        self.warnings.append(f"coverage: {run['phase']}/{run['name']} has no coverage/{name}: its "
                                             f"lines aren't in the figures")
        src = Sources(self.raw, self.tree)
        by_file = defaultdict(list)
        for e in self.known:
            if e.get("file"):
                by_file[e["file"]].append(e)
        self.files = {}
        kinds = {k: {"lines": 0, "covered": 0, "bc": 0, "bt": 0, "known": 0} for k in (*cov.KINDS, cov.ALL)}
        areas = defaultdict(lambda: {"lines": 0, "covered": 0, "known": 0})
        matched = set()
        for path, lines in m.lines.items():
            k = cov.kind(path)
            if k is None:
                continue
            total = len(lines)
            missing = sorted(n for n, h in lines.items() if not h)
            bc = sum(c for c, _ in m.branches[path].values())
            bt = sum(t for _, t in m.branches[path].values())
            text = src.lines(path) if missing else None
            known = known_matches(by_file.get(path), text, missing) if missing else {}
            for e in known.values():
                matched.add(id(e))
            for key in (k, cov.ALL):
                f = kinds[key]
                f["lines"] += total
                f["covered"] += total - len(missing)
                f["bc"] += bc
                f["bt"] += bt
                f["known"] += len(known)
            a = areas[(k, cov.area(path))]
            a["lines"] += total
            a["covered"] += total - len(missing)
            a["known"] += len(known)
            self.files[path] = {"kind": k, "lines": total, "covered": total - len(missing), "missing": missing,
                                "known": known, "bc": bc, "bt": bt, "text": text}
        self.kinds = kinds
        self.areas = areas
        self.unmatched_known = [e for e in self.known if id(e) not in matched]
        self.stale = m.stale()
        for path, f in self.files.items():
            if f["missing"] and f["text"] is None:
                self.warnings.append(f"coverage: the source of {path} isn't here, so its uncovered lines are listed "
                                     f"without their code")

    # -- comparison

    def load_previous(self):
        self.prev = None
        if not self.previous_dir:
            return
        try:
            self.prev = json.loads(read(os.path.join(self.previous_dir, "results.json"), "") or "null")
        except ValueError as e:
            self.warnings.append(f"the previous run's results.json can't be read: {e}")

    # -- results.json

    def results(self):
        tests = {}
        if self.unit:
            for t in self.unit["tests"]:
                tests["unit::" + t["id"]] = t["outcome"]
        for tid, t in self.e2e.items():
            tests["e2e::" + tid] = t.get("final", t["outcome"])
        files = {}
        if self.cov:
            for path, f in self.files.items():
                todo = [n for n in f["missing"] if n not in f["known"]]
                files[path] = [f["lines"], f["covered"], len(f["known"]), cov.ranges(todo)]
        return {
            "schema": SCHEMA,
            "stamp": os.path.basename(self.dir),
            "scope": self.scope(),
            "verdict": "failed" if self.problems else "passed",
            "problems": self.problems,
            "unit": self.unit_counts(),
            "e2e": self.e2e_counts(),
            "coverage": None if not self.cov else {
                "kinds": {k: v for k, v in self.kinds.items()},
                "files": files,
            },
            "tests": tests,
        }

    def unit_counts(self):
        if not self.unit:
            return None
        c = defaultdict(int)
        for t in self.unit["tests"]:
            c[t["outcome"]] += 1
        return {"total": len(self.unit["tests"]), "passed": c["passed"], "failed": c["failed"], "skipped": c["skipped"],
                "seconds": self.unit["span"] if self.unit["span"] is not None else sum(t["seconds"] for t in self.unit["tests"])}

    def e2e_counts(self):
        if not self.e2e and not self.main_runs:
            return None
        c = defaultdict(int)
        for t in self.e2e.values():
            c[t.get("final", t["outcome"])] += 1
        lanes = defaultdict(float)
        for run in self.main_runs:
            lanes[run["lane"]] += run["seconds"]
        return {"total": len(self.e2e), "passed": c["passed"], "failed": c["failed"], "flaky": c["flaky"],
                "skipped": c["skipped"], "lanes": dict(lanes), "rerun": len(self.rerun_ids)}

    def scope(self):
        mode = self.mode
        if mode == "quick":
            return "quick: the unit tests"
        unit = "" if self.facts.get("no_unit") == "1" else "the unit tests and "
        lanes = self.facts.get("lanes", "?")
        templates = self.facts.get("templates", "")
        t = ""
        if templates:
            t = ", the template smoke" + ("" if templates == "all" else f" ({templates})")
        if mode == "groups":
            return f"groups {self.facts.get('groups', '?')}: {unit}those scenario groups{t}, on {lanes} lane(s)"
        if mode == "full":
            return f"full: {unit}every scenario group{t}, on {lanes} lane(s)"
        if mode == "release":
            return f"full: {unit}every scenario group and the template smoke, on {lanes} lane(s)"
        return mode

    # -- writing

    def write(self):
        self.snapshot()
        self.load_results()
        self.load_coverage()
        self.load_previous()
        md = self.report_md()
        with open(os.path.join(self.dir, "report.md"), "w", encoding="utf-8", newline="\n") as f:
            f.write(md)
        with open(os.path.join(self.dir, "summary.md"), "w", encoding="utf-8", newline="\n") as f:
            f.write(self.summary_md())
        with open(os.path.join(self.dir, "results.json"), "w", encoding="utf-8", newline="\n") as f:
            json.dump(self.results(), f, indent=1, ensure_ascii=False)
            f.write("\n")
        html = os.path.join(self.dir, "html", "index.html")
        if os.path.isfile(html):
            with open(os.path.join(self.dir, "index.html"), "w", encoding="utf-8", newline="\n") as f:
                f.write('<!DOCTYPE html>\n<html><head><meta charset="utf-8"><title>Gitberth coverage</title>\n'
                        '<meta http-equiv="refresh" content="0; url=html/index.html"></head>\n'
                        '<body><p>The line-by-line coverage report is <a href="html/index.html">html/index.html</a> '
                        '(ReportGenerator).</p></body></html>\n')
        return 1 if self.problems else 0

    # -- report.md

    def headline(self):
        if self.problems:
            return "FAILED"
        return "PASSED" + (" (with flaky scenarios)" if self.flaky else "")

    def coverage_line(self):
        if not self.cov:
            return "coverage: none measured"
        a = self.kinds[cov.ALL]
        parts = [f"{k} {fmt_pct(pct(self.kinds[k]['covered'], self.kinds[k]['lines']))}" for k in cov.KINDS
                 if self.kinds[k]["lines"]]
        unc = a["lines"] - a["covered"]
        return (f"coverage {fmt_pct(pct(a['covered'], a['lines']))} of lines ({', '.join(parts)}); {unc} uncovered: "
                f"{unc - a['known']} to cover, {a['known']} known (no action)")

    def report_md(self):
        out = []
        w = out.append
        stamp = os.path.basename(self.dir)
        w(f"# Gitberth regression report, {stamp}")
        w("")
        w(f"**{self.headline()}.** {self.verdict_text()}")
        w("")
        w("This file is the whole report: what ran, every failure with its error and Gitberth's log, the coverage by "
          "kind, area and file, and every uncovered line with its code. Lines known to be unreachable are listed apart "
          "(section 7) and need no test. To raise the coverage, write tests for the lines in section 6, as section 9 "
          "says; to fix failures, start with section 3.")
        w("")
        w("Contents: 1 Run facts, 2 Results, 3 Failures, 4 Flaky scenarios, 5 Coverage, 6 Uncovered lines to cover, "
          "7 Known, no action, 8 Compared with the previous run, 9 How to add tests here, 10 This run's files.")
        w("")
        self.md_facts(w)
        self.md_results(w)
        self.md_failures(w)
        self.md_flaky(w)
        self.md_coverage(w)
        self.md_uncovered(w)
        self.md_known(w)
        self.md_compare(w)
        self.md_howto(w)
        self.md_files(w)
        return "\n".join(out).rstrip() + "\n"

    def verdict_text(self):
        bits = []
        u = self.unit_counts()
        if u:
            bits.append(f"Unit: {u['passed']} passed, {u['failed']} failed, {u['skipped']} skipped.")
        elif self.unit_expected:
            bits.append("Unit: no results.")
        e = self.e2e_counts()
        if e:
            bits.append(f"Scenarios: {e['passed']} passed, {e['failed']} failed (real), {e['flaky']} flaky (passed on "
                        f"rerun), {e['skipped']} skipped.")
        bits.append(self.coverage_line()[0].upper() + self.coverage_line()[1:] + ".")
        if self.problems:
            bits.append("Why it failed: " + "; ".join(self.problems) + ".")
        return " ".join(bits)

    def md_facts(self, w):
        f, t = self.facts, getattr(self, "tree_info", {}) or {}
        w("## 1. Run facts")
        w("")
        w("| | |")
        w("|---|---|")
        started, ended = f.get("started"), f.get("ended")
        total = int(ended) - int(started) if started and ended and started.isdigit() and ended.isdigit() else None
        w(f"| Date | {when(started)} to {when(ended)} ({minutes(total)}) |")
        w(f"| Scope | {cell(self.scope())} |")
        if f.get("command"):
            w(f"| Command | `{cell(f['command'])}` |")
        version = t.get("version") or "?"
        newest = t.get("newest_file")
        tree_text = f"Gitberth {version}"
        if f.get("commit"):
            tree_text += f", commit {f['commit']}"
        if newest:
            tree_text += f"; newest changed file: {newest} ({when(t.get('newest_time'))})"
        w(f"| Tree | {cell(tree_text)} |")
        if f.get("source"):
            w(f"| Source | {cell(f['source'])} (synced to {cell(f.get('tree', '?'))}) |")
        w(f"| Host | {cell(f.get('host', '?'))} |")
        if f.get("docker"):
            w(f"| Docker | {cell(f['docker'])} |")
        if f.get("disk"):
            w(f"| Disk | {cell(f['disk'])} |")
        peaks = stats_peaks(os.path.join(self.raw, "logs", "stats.tsv"))
        if peaks:
            rigs = ", ".join(f"{r}: {c:.1f} cores, {m:.1f} GB" for r, (c, m) in sorted(peaks["rigs"].items()))
            w(f"| Rigs' use | at most {peaks['cpu']:.1f} CPU cores and {peaks['mem']:.1f} GB of memory at once (building "
              f"their images), typically {peaks['cpu_median']:.1f} cores and {peaks['mem_median']:.1f} GB (the median); "
              f"each rig's peak: {rigs} (docker stats every 20 s, {peaks['samples']} samples) |")
        left = (read(os.path.join(self.raw, "docker-after.txt"), "") or "").strip()
        if left:
            w(f"| Docker after the run | {cell('; '.join(left.splitlines()))} |")
        if self.stages:
            parts = []
            for s in self.stages:
                secs = (s["end"] - s["start"]) if s["end"] else None
                rc = f", exit {s['rc']}" if s["rc"] not in ("", "0") else ""
                parts.append(f"{s['name']} {minutes(secs)}{rc}")
            w(f"| Stages | {cell('; '.join(parts))} |")
        w("")

    def md_results(self, w):
        w("## 2. Results")
        w("")
        w("| Suite | Passed | Failed | Flaky | Skipped | Time |")
        w("|---|---:|---:|---:|---:|---|")
        u = self.unit_counts()
        if u:
            w(f"| Unit (tests/Gitberth.Tests) | {u['passed']} | {u['failed']} | - | {u['skipped']} | {minutes(u['seconds'])} |")
        elif self.unit_expected:
            w("| Unit (tests/Gitberth.Tests) | - | - | - | - | no results |")
        else:
            w("| Unit (tests/Gitberth.Tests) | not run (-NoUnit) | | | | |")
        e = self.e2e_counts()
        if e:
            lanes = ", ".join(f"lane {k} {minutes(v)}" for k, v in sorted(e["lanes"].items()))
            w(f"| Scenarios (tests/e2e/scenarios) | {e['passed']} | {e['failed']} | {e['flaky']} | {e['skipped']} | "
              f"{lanes or '-'} |")
        elif self.e2e_expected:
            w("| Scenarios (tests/e2e/scenarios) | - | - | - | - | no results |")
        else:
            w("| Scenarios (tests/e2e/scenarios) | not run (-Quick) | | | | |")
        w("")
        if self.e2e:
            groups = defaultdict(lambda: {"passed": 0, "failed": 0, "flaky": 0, "skipped": 0, "seconds": 0.0, "runs": set(),
                                          "file": ""})
            for t in self.e2e.values():
                g = groups[t["group"]]
                g[t.get("final", t["outcome"])] += 1
                g["seconds"] += t["seconds"]
                g["runs"].add(t["run"])
                g["file"] = t["id"].split("::")[0]
            w("Each scenario group (main run; a flaky test failed there and passed on its rerun):")
            w("")
            w("| Group | File | Lane | Passed | Failed | Flaky | Skipped | Time |")
            w("|---|---|---|---:|---:|---:|---:|---|")
            for gid in sorted(groups, key=lambda x: (x == "?", x)):
                g = groups[gid]
                w(f"| {gid} | {g['file']} | {', '.join(sorted(g['runs']))} | {g['passed']} | {g['failed']} | "
                  f"{g['flaky']} | {g['skipped']} | {minutes(g['seconds'])} |")
            w("")
        slow_unit = sorted(self.unit["tests"], key=lambda t: -t["seconds"])[:12] if self.unit else []
        slow_e2e = sorted(self.e2e.values(), key=lambda t: -t["seconds"])[:12]
        if slow_unit or slow_e2e:
            w("The slowest tests:")
            w("")
            w("| Suite | Test | Time |")
            w("|---|---|---|")
            for t in slow_e2e:
                w(f"| scenario | `{cell(t['id'])}` | {minutes(t['seconds'])} |")
            for t in slow_unit:
                w(f"| unit | `{cell(t['id'])}` | {t['seconds']:.1f} s |")
            w("")
        if self.e2e_block:
            w("run.sh's own summary of the main run:")
            w("")
            w(code(self.e2e_block))
            w("")

    def md_failures(self, w):
        w("## 3. Failures")
        w("")
        unit_failed = [t for t in self.unit["tests"] if t["outcome"] == "failed"] if self.unit else []
        n = 0
        if not unit_failed and not self.real and not self.problems:
            w("None: every test passed" + (" (flaky scenarios are in section 4)." if self.flaky else "."))
            w("")
            return
        for p in self.problems:
            w(f"- {p}")
        w("")
        for t in unit_failed:
            n += 1
            w(f"### 3.{n} Unit: `{t['id']}`")
            w("")
            w(f"Class `{unit_class(t['id'])}`, {t['seconds']:.1f} s. Failed (unit tests aren't rerun).")
            w("")
            w(code(cut(t["message"]), "text"))
            w("")
            if t["stack"]:
                w("Top of its stack:")
                w("")
                w(code(short_stack(t["stack"])))
                w("")
        for tid in self.real:
            n += 1
            t = self.e2e[tid]
            again = t.get("again")
            run, rep = self.details_of(tid)
            state = "failed twice (real)" if again else (
                "failed; not rerun (real)" if tid not in self.rerun_ids else "failed; its rerun has no result for it (real)")
            w(f"### 3.{n} Scenario: `{tid}`")
            w("")
            w(f"Group {t['group']}, lane run {t['run']}, {minutes(t['seconds'])}: **{state}**.")
            w("")
            w("The error:")
            w("")
            w(code(cut(self.message_of(tid, t), 30)))
            w("")
            trace = short_trace(t["text"])
            if trace:
                w("Top of its stack (pytest's short traceback; the libraries' frames left out):")
                w("")
                w(code(trace))
                w("")
            if rep and rep.get("log"):
                w(f"Gitberth's log during it (its warnings and errors, then its last lines; failed in: {rep['when']}):")
                w("")
                w(code(cut(rep["log"], 80, 8000)))
                w("")
            if rep and rep.get("shots"):
                shots = [s.split(" -> ")[-1] for s in rep["shots"].split("; ")]
                w("Screenshots: " + ", ".join(f"raw/main/{run['name']}/{s}" for s in shots if s))
                w("")
            if again:
                same = norm(again["message"]) == norm(t["message"])
                w("Its rerun failed " + ("the same way." if same else "with:"))
                w("")
                if not same:
                    w(code(cut(again["message"] or "(no message)", 20)))
                    w("")
        # A run that stopped early, lane runs and unit runs without results: the logs' tails.
        if self.facts.get("aborted"):
            n += 1
            w(f"### 3.{n} The run stopped early")
            w("")
            console = read(os.path.join(self.raw, "logs", "console.log"), "") or ""
            w(code("\n".join(console.splitlines()[-40:]) or "(no console log)"))
            w("")
        elif self.unit_expected and not self.unit:
            n += 1
            w(f"### 3.{n} The unit tests left no results")
            w("")
            w(code(self.log_excerpt("unit")))
            w("")
        for run in self.main_runs + self.rerun_runs:
            if not run["junit"]:
                n += 1
                w(f"### 3.{n} Lane run {run['name']} ({run['phase']}) left no junit.xml")
                w("")
                w(code(self.log_excerpt(run["name"], self.rerun_log if run["phase"] == "rerun" else self.main_log)))
                w("")

    def log_excerpt(self, prefix, text=None, lines=60):
        text = self.main_log if text is None else text
        mine = [x for x in text.splitlines() if x.startswith(f"[{prefix}] ")]
        if not mine:
            mine = text.splitlines()
        errors = [x for x in mine if re.search(r"error|failed|Error|FAILED", x)]
        chosen = (errors[-30:] + ["...", "its last lines:"] + mine[-25:]) if errors else mine[-lines:]
        return "\n".join(chosen) or "(nothing in the log)"

    def md_flaky(self, w):
        w("## 4. Flaky scenarios")
        w("")
        if not self.flaky:
            w("None." if self.e2e else "None: no scenario ran.")
            w("")
            return
        w("These failed in the main run and passed when run again alone on one lane. They count as passed, but each is "
          "flaky: say so, and make it steady (what it waits on, or what an earlier test leaves behind).")
        w("")
        for tid in self.flaky:
            t = self.e2e[tid]
            first = self.message_of(tid, t).split("\n")[0][:300]
            w(f"- `{tid}` (group {t['group']}, lane run {t['run']}): passed on rerun (flaky). Its first failure: "
              f"{cell(first)}")
        w("")

    def md_coverage(self, w):
        w("## 5. Coverage")
        w("")
        if not self.cov:
            w("None measured: " + "; ".join(x for x in self.warnings if x.startswith("coverage")))
            w("")
            return
        w("What counts: hand-written C# under src/Gitberth (not Data/Migrations, not obj/), every .razor component, and "
          "Gitberth's own scripts (wwwroot/js/gitberth.js, help.js, tips.js, workbench.js). A line is covered when the "
          "unit tests or any scenario reached it" + (" (the reruns too)" if self.rerun_runs else "") + ". Inputs: "
          + ", ".join(f"`{self.rel(x)}`" for x in self.cov_inputs) + ".")
        w("")
        w("| Kind | Lines | Covered | Uncovered | To cover | Known | Line % | Branches | Branch % |")
        w("|---|---:|---:|---:|---:|---:|---:|---:|---:|")
        for k in (*cov.KINDS, cov.ALL):
            f = self.kinds[k]
            unc = f["lines"] - f["covered"]
            label = {"UI": "UI (.razor)"}.get(k, k)
            w(f"| {label} | {f['lines']} | {f['covered']} | {unc} | {unc - f['known']} | {f['known']} | "
              f"{fmt_pct(pct(f['covered'], f['lines']))} | {f['bt']} | {fmt_pct(pct(f['bc'], f['bt']))} |")
        w("")
        w("By area (top folder), most to cover first:")
        w("")
        w("| Kind | Area | Lines | Line % | To cover | Known |")
        w("|---|---|---:|---:|---:|---:|")
        rows = sorted(self.areas.items(), key=lambda kv: (-(kv[1]["lines"] - kv[1]["covered"] - kv[1]["known"]),
                                                         -(kv[1]["lines"] - kv[1]["covered"]), kv[0]))
        for (k, a), f in rows:
            unc = f["lines"] - f["covered"]
            if unc == 0:
                continue
            w(f"| {k} | {a} | {f['lines']} | {fmt_pct(pct(f['covered'], f['lines']))} | {unc - f['known']} | {f['known']} |")
        full = sum(1 for _, f in self.areas.items() if f["lines"] == f["covered"])
        w("")
        w(f"({full} more areas are fully covered.)")
        w("")
        files = [(p, f) for p, f in self.files.items() if f["missing"]]
        files.sort(key=lambda pf: (-(len(pf[1]["missing"]) - len(pf[1]["known"])), -len(pf[1]["missing"]), pf[0]))
        w(f"Every file with uncovered lines ({len(files)}), most to cover first:")
        w("")
        w("| File | Kind | Lines | Line % | Branch % | To cover | Known | Lines to cover |")
        w("|---|---|---:|---:|---:|---:|---:|---|")
        for path, f in files:
            todo = [n for n in f["missing"] if n not in f["known"]]
            w(f"| `{path}` | {f['kind']} | {f['lines']} | {fmt_pct(pct(f['covered'], f['lines']))} | "
              f"{fmt_pct(pct(f['bc'], f['bt']))} | {len(todo)} | {len(f['known'])} | {cell(cov.ranges(todo)) or '-'} |")
        w("")
        if self.exclusions:
            w(f"Exclusions in the source ({len(self.exclusions)}; their lines aren't counted):")
            w("")
            for path, line, what, why in self.exclusions:
                w(f"- `{path}:{line}` {cell(what)}: {cell(why.replace(chr(92) + chr(34), chr(34)))}")
            w("")
        if self.stale:
            w(f"Files whose lines differ between the inputs ({len(self.stale)}): an input comes from another version of "
              f"them, so their figures are off: " + ", ".join(f"`{p}`" for p, _ in self.stale[:30]))
            w("")
        cw = [x for x in self.warnings if x.startswith("coverage")]
        if cw:
            w("Coverage warnings:")
            w("")
            for x in cw:
                w(f"- {x}")
            w("")

    def md_uncovered(self, w):
        w("## 6. Uncovered lines to cover")
        w("")
        if not self.cov:
            w("No coverage was measured.")
            w("")
            return
        files = [(p, f) for p, f in self.files.items() if any(n not in f["known"] for n in f["missing"])]
        if not files:
            w("None: every counted line is covered, or known (section 7).")
            w("")
            return
        files.sort(key=lambda pf: pf[0])
        total = sum(len([n for n in f["missing"] if n not in f["known"]]) for _, f in files)
        w(f"{total} lines in {len(files)} files, each range with {CONTEXT} lines of context; `>>` marks an uncovered "
          f"line. Paths are under src/Gitberth. A line inside a range a test runs through can still be uncovered when "
          f"its own statement never ran (a catch, an arm of a switch, a lambda).")
        w("")
        for path, f in files:
            todo = [n for n in f["missing"] if n not in f["known"]]
            w(f"### {path}")
            w("")
            w(f"{f['kind']}, {f['covered']} of {f['lines']} lines covered; to cover: {cov.ranges(todo)}"
              + (f" ({len(f['known'])} more known: section 7)" if f["known"] else ""))
            w("")
            text = f["text"]
            if text is None:
                w("(its source isn't here)")
                w("")
                continue
            body = []
            for i, (a, b, ns) in enumerate(blocks(todo, len(text))):
                if i:
                    body.append("     ...")
                for n in range(a, b + 1):
                    line = text[n - 1].rstrip("\r") if n <= len(text) else ""
                    if len(line) > MAX_LINE:
                        line = line[:MAX_LINE] + " ..."
                    mark = ">>" if n in ns else "  "
                    body.append(f"{mark}{n:6}  {line}")
            lang = {"UI": "razor", "JS": "js"}.get(f["kind"], "csharp")
            w(code("\n".join(body), lang))
            w("")

    def md_known(self, w):
        w("## 7. Known, no action")
        w("")
        w(f"Uncovered lines that tests/coverage/known-uncovered.json lists as unreachable, each with why (from "
          f"`{self.rel(self.known_source)}`). No test is needed; an entry goes when its code changes or a test reaches "
          "it.")
        w("")
        if not self.cov:
            w("No coverage was measured.")
            w("")
            return
        rows = []
        for path, f in sorted(self.files.items()):
            by_reason = {}
            for n in sorted(f["known"]):
                e = f["known"][n]
                by_reason.setdefault(e.get("reason", ""), []).append((n, e))
            for reason, items in by_reason.items():
                rows.append((path, [n for n, _ in items], " / ".join(e.get("text", "") for _, e in items), reason))
        if not rows:
            w("None this run.")
        else:
            total = sum(len(r[1]) for r in rows)
            w(f"{total} lines:")
            w("")
            w("| File | Lines | Code | Why |")
            w("|---|---|---|---|")
            for path, ns, text, reason in rows:
                text = text if len(text) <= 100 else text[:100] + " ..."
                w(f"| `{path}` | {cov.ranges(ns)} | `{cell(text)}` | {cell(reason)} |")
        w("")
        if self.unmatched_known:
            w(f"Entries that matched no uncovered line this run ({len(self.unmatched_known)}): covered now (by this run's "
              "tests), or their code changed. When their code changed, update or remove them:")
            w("")
            for e in self.unmatched_known:
                w(f"- `{e.get('file')}`: `{cell(e.get('text', ''))[:90]}` ({cell(e.get('listed', ''))})")
            w("")

    def md_compare(self, w):
        w("## 8. Compared with the previous run")
        w("")
        if not self.compare:
            w("Not compared (--no-compare).")
            w("")
            return
        if not self.prev:
            w("No earlier run in " + os.path.dirname(self.dir) + " has a results.json: this is the first.")
            w("")
            return
        p = self.prev
        w(f"The previous run: {p.get('stamp')} ({p.get('scope')}), {p.get('verdict', '?').upper()}.")
        if p.get("scope") != self.scope():
            w(f"Its scope differs from this run's ({self.scope()}), so the coverage figures measure different test sets; "
              f"rebuild with --previous DIR to compare with another run.")
        w("")
        pc, nc = (p.get("coverage") or {}).get("kinds"), (self.kinds if self.cov else None)
        if pc and nc:
            w("| Kind | Then | Now | Change | Uncovered then | Uncovered now |")
            w("|---|---:|---:|---:|---:|---:|")
            for k in (*cov.KINDS, cov.ALL):
                a, b = pc.get(k), nc.get(k)
                if not a or not b:
                    continue
                pa, pb = pct(a["covered"], a["lines"]), pct(b["covered"], b["lines"])
                change = "n/a" if pa is None or pb is None else f"{pb - pa:+.2f} pts"
                label = {"UI": "UI (.razor)"}.get(k, k)
                w(f"| {label} | {fmt_pct(pa)} | {fmt_pct(pb)} | {change} | {a['lines'] - a['covered']} | "
                  f"{b['lines'] - b['covered']} |")
            w("")
            then = (p.get("coverage") or {}).get("files") or {}
            worse, better = [], []
            for path, f in self.files.items():
                now_todo = len([n for n in f["missing"] if n not in f["known"]])
                old = then.get(path)
                old_todo = (old[0] - old[1] - old[2]) if old else None
                if old_todo is None:
                    continue
                if now_todo > old_todo:
                    worse.append((now_todo - old_todo, path))
                elif now_todo < old_todo:
                    better.append((old_todo - now_todo, path))
            for path, old in then.items():
                if path not in self.files and old[0] - old[1] - old[2] > 0:
                    better.append((old[0] - old[1] - old[2], path + " (not in this run)"))
            if worse:
                w("Files with more lines to cover than then: " + ", ".join(
                    f"`{p}` (+{n})" for n, p in sorted(worse, reverse=True)[:40]))
                w("")
            if better:
                w("Files with fewer lines to cover than then: " + ", ".join(
                    f"`{p}` (-{n})" for n, p in sorted(better, reverse=True)[:40]))
                w("")
        elif nc and not pc:
            w("The previous run measured no coverage.")
            w("")
        now = self.results()["tests"]
        before = p.get("tests") or {}
        newly_failing = sorted(t for t, o in now.items() if o == "failed" and before.get(t) in ("passed", "flaky"))
        newly_passing = sorted(t for t, o in now.items() if o == "passed" and before.get(t) == "failed")
        still_failing = sorted(t for t, o in now.items() if o == "failed" and before.get(t) == "failed")
        newly_flaky = sorted(t for t, o in now.items() if o == "flaky" and before.get(t) != "flaky")
        added = sum(1 for t in now if t not in before)
        gone = sum(1 for t in before if t not in now)
        w(f"Tests: {len(newly_failing)} newly failing, {len(newly_passing)} newly passing, {len(still_failing)} failing "
          f"in both, {len(newly_flaky)} newly flaky; {added} not in the previous run, {gone} of its tests not in this one.")
        w("")
        for title, items in (("Newly failing", newly_failing), ("Newly passing", newly_passing),
                             ("Failing in both", still_failing), ("Newly flaky", newly_flaky)):
            if items:
                w(f"{title}:")
                w("")
                for t in items[:60]:
                    w(f"- `{t}`")
                if len(items) > 60:
                    w(f"- ... and {len(items) - 60} more")
                w("")

    def md_howto(self, w):
        w("## 9. How to add tests here")
        w("")
        w("""- **Unit tests** (C#): `tests/Gitberth.Tests`, xUnit 2. One class per subject, `<Subject>Tests.cs`; a follow-up for
  coverage goes in `<Subject>LeftoversTests.cs` or `<Subject>MoreTests.cs` beside it. Test names are sentences that say
  the behavior, words joined by underscores: `A_new_sign_in_is_verified_with_the_registry_before_its_saved`. Services
  come from `AppsRig` (a real host's containers and /proc files from `Fixtures/`, a SQLite database), the network from
  `FakeHttp` (GitHub, Cloudflare and the registries answer as the test says, 404 otherwise), Git from `TempRepo`.
- **Pages and components** (.razor): bUnit, in `<Page>ComponentTests.cs`, through `tests/Gitberth.Tests/PageRig.cs`:
  `await using var page = new PageRig();`, then `var cut = page.Show<SettingsPage>();` renders it with every service
  Program.cs registers; drive it as a person would: `await page.PressAsync(() => PageRig.Button(cut, "Save"));`,
  `await page.TypeAsync(() => cut.Find("input"), "text");`, `PageRig.Settle(cut);` to let it finish; then check
  `page.Snacks`, `page.Said` and the markup. Change what the services see through `page.Rig` (Engine, Settings),
  `page.Http` and `page.Proc`. Press the visible control; don't call the component's methods.
- **Scenarios** (end to end): `tests/e2e/scenarios/test_NN_<topic>.py`, pytest + Playwright, in the rig; fixtures in
  `conftest.py` and `scenarios/e2e/` (`gitberth`, `github`, `gitlab`, `cloudflare`, `dockerhub`, `standins`, `engine`,
  `page`, `apps`; tests/e2e/README.md, "Writing a scenario"). Names are sentences: `test_<what_happens>`. A new file
  needs its group in `tests/e2e/impact.toml` (`python3 tests/e2e/impact.py check`). JS (wwwroot/js) is covered only by
  scenarios: Chromium's coverage of every page they open.
- **Never a real service.** Unit tests stay in the process (the fakes above). Scenarios reach GitHub, GitLab,
  Cloudflare, Docker Hub's search, Bitbucket and the notification services only as the rig's stand-ins
  (tests/e2e/standins), whose names the rig resolves for Gitberth and the runner; only image pulls go out.
- **Lines no test can reach**: delete dead code; exclude code that can't run under test with its reason
  (`[ExcludeFromCodeCoverage(Justification = "...")]`, or JS's `// coverage-exclude-next-line: why`); list a line that's
  reachable in principle but not by a test (a race, a compiler artifact, root-only) in
  `tests/coverage/known-uncovered.json`: `python3 tests/regression/build_report.py known-entry FILE LINE "why"` prints
  its entry.
- **Running some of it** (from the repo, on this PC):
  - the unit suite: `tests\\regression\\Run-Regression.cmd -Quick`; some unit tests, measured, in Ubuntu or on a Linux
    Docker host: `sh tests/e2e/run.sh unit --coverage --filter "FullyQualifiedName~SharedVariables"`;
  - one scenario group or a few: `tests\\regression\\Run-Regression.cmd -Groups "50" -NoUnit`;
    `sh tests/e2e/run.sh groups 50 --coverage --lanes 1`; one test: `sh tests/e2e/run.sh test -k <part of its name>`;
  - is a file covered now: `python3 tests/coverage/summary.py <this run>/raw --files SharedVariablesCard.razor --show`
    (add the new run's raw/ to merge its lines).""")
        w("")

    def md_files(self, w):
        w("## 10. This run's files")
        w("")
        w("""- `report.md`: this report; `summary.md`: one screen of it; `results.json`: the figures the next run compares with.
- `index.html`: ReportGenerator's line-by-line coverage report (it opens `html/index.html`).
- `raw/main/`: the main run's outputs: `unit/unit.trx` (each unit test's result) and `unit/coverage.xml`; each lane
  run's `junit.xml`, `report.txt` (failures with Gitberth's log), screenshots of failed scenarios' pages, and
  `coverage/` (`server.xml`, `js.xml`, `lifetimes.txt`).
- `raw/rerun/`: the failed scenarios' second run, the same way; `raw/rerun.txt` lists them.
- `raw/logs/`: `console.log` (everything the run printed), `main.log`, `rerun.log`; `raw/facts.txt`, `raw/stages.txt`.
- `raw/src/`, `raw/known-uncovered.json`, `raw/exclusions.json`, `raw/tree.json`: what a rebuild of this report needs
  (`python3 tests/regression/build_report.py <this folder>`).""")
        w("")

    # -- summary.md

    def summary_md(self):
        out = []
        w = out.append
        stamp = os.path.basename(self.dir)
        f = self.facts
        started, ended = f.get("started"), f.get("ended")
        total = int(ended) - int(started) if started and ended and started.isdigit() and ended.isdigit() else None
        w(f"# Gitberth regression {stamp}: {self.headline()}")
        w("")
        w(f"- Scope: {self.scope()}; {minutes(total)}; Gitberth {(getattr(self, 'tree_info', {}) or {}).get('version', '?')}")
        u = self.unit_counts()
        if u:
            w(f"- Unit: {u['passed']} passed, {u['failed']} failed, {u['skipped']} skipped ({minutes(u['seconds'])})")
        elif self.unit_expected:
            w("- Unit: no results")
        e = self.e2e_counts()
        if e:
            w(f"- Scenarios: {e['passed']} passed, {e['failed']} failed (real), {e['flaky']} flaky, {e['skipped']} skipped "
              f"({', '.join(f'lane {k} {minutes(v)}' for k, v in sorted(e['lanes'].items()))})")
        if self.cov:
            a = self.kinds[cov.ALL]
            parts = ", ".join(f"{k} {fmt_pct(pct(self.kinds[k]['covered'], self.kinds[k]['lines']))}" for k in cov.KINDS
                              if self.kinds[k]["lines"])
            unc = a["lines"] - a["covered"]
            w(f"- Coverage: {fmt_pct(pct(a['covered'], a['lines']))} of {a['lines']} lines ({parts}); uncovered {unc}: "
              f"{unc - a['known']} to cover, {a['known']} known")
        else:
            w("- Coverage: none measured")
        if self.prev:
            p = self.prev
            bits = []
            pk = (p.get("coverage") or {}).get("kinds") or {}
            if self.cov and pk.get(cov.ALL):
                pa = pct(pk[cov.ALL]["covered"], pk[cov.ALL]["lines"])
                pb = pct(self.kinds[cov.ALL]["covered"], self.kinds[cov.ALL]["lines"])
                if pa is not None and pb is not None:
                    bits.append(f"coverage {pb - pa:+.2f} pts")
            now, before = self.results()["tests"], p.get("tests") or {}
            nf = sum(1 for t, o in now.items() if o == "failed" and before.get(t) in ("passed", "flaky"))
            np_ = sum(1 for t, o in now.items() if o == "passed" and before.get(t) == "failed")
            bits.append(f"{nf} newly failing, {np_} newly passing")
            same = "" if p.get("scope") == self.scope() else " (another scope)"
            w(f"- Since {p.get('stamp')}{same}: {'; '.join(bits)}")
        if self.problems:
            w("- Why it failed: " + "; ".join(self.problems))
        names = []
        if self.unit:
            names += [f"unit `{t['id']}`" for t in self.unit["tests"] if t["outcome"] == "failed"]
        names += [f"scenario `{t}`" for t in self.real]
        if names:
            w("- Failed: " + ", ".join(names[:10]) + (f", and {len(names) - 10} more" if len(names) > 10 else ""))
        if self.flaky:
            w("- Flaky (passed on rerun): " + ", ".join(f"`{t}`" for t in self.flaky[:10])
              + (f", and {len(self.flaky) - 10} more" if len(self.flaky) > 10 else ""))
        w("")
        w("The full report: report.md (hand it to Claude to fix failures or write tests for the uncovered lines)"
          + ("; line by line: index.html." if os.path.isfile(os.path.join(self.dir, "html", "index.html")) else "."))
        return "\n".join(out) + "\n"


# ---- known-entry

def known_entry(argv):
    tree = REPO
    if "--tree" in argv:
        i = argv.index("--tree")
        tree = argv[i + 1]
        argv = argv[:i] + argv[i + 2:]
    if len(argv) != 3:
        print('usage: build_report.py known-entry FILE LINE "reason" [--tree DIR]', file=sys.stderr)
        return 2
    path, line, reason = argv
    path = path.replace("\\", "/")
    i = path.find("src/Gitberth/")
    if i >= 0:
        path = path[i + len("src/Gitberth/"):]
    text = read(os.path.join(tree, "src", "Gitberth", path))
    if text is None:
        print(f"no such file: src/Gitberth/{path} under {tree}", file=sys.stderr)
        return 2
    lines = text.split("\n")
    n = int(line)
    if not 1 <= n <= len(lines) or not norm(lines[n - 1]):
        print(f"line {n} of {path} is blank or past the end", file=sys.stderr)
        return 2
    t, ctx = unique_context(lines, n)
    e = {"file": path, "text": t}
    if ctx:
        e["context"] = ctx
    e["reason"] = reason
    e["listed"] = f"{datetime.date.today().isoformat()}, line {n}"
    print(json.dumps(e, ensure_ascii=False))
    return 0


def main(argv):
    if argv and argv[0] == "known-entry":
        return known_entry(argv[1:])
    if argv and argv[0] == "failed-ids":
        # For regression.sh: a tests/e2e/out folder's failed scenarios, one per line ("test<TAB><node ID>"), and the
        # template smoke's failed templates ("templates<TAB>a,b", or * for all of them again).
        if len(argv) != 2 or not os.path.isdir(argv[1]):
            print("usage: build_report.py failed-ids DIR", file=sys.stderr)
            return 2
        ids, templates = failed_ids(argv[1])
        for tid in ids:
            print(f"test\t{tid}")
        if templates:
            print("templates\t" + ",".join(templates))
        return 0
    if not argv or argv[0] in ("-h", "--help"):
        print(__doc__.strip())
        return 0 if argv else 2
    run_dir, tree, known, previous, compare = None, None, None, None, True
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ("--tree", "--known", "--previous"):
            if i + 1 >= len(argv):
                print(f"{a} needs a value", file=sys.stderr)
                return 2
            v = argv[i + 1]
            if a == "--tree":
                tree = v
            elif a == "--known":
                known = v
            else:
                previous = v
            i += 2
        elif a == "--no-compare":
            compare = False
            i += 1
        elif a.startswith("-"):
            print(f"unknown option {a}", file=sys.stderr)
            return 2
        else:
            run_dir = a
            i += 1
    if not run_dir or not os.path.isdir(run_dir):
        print(f"no such run folder: {run_dir}", file=sys.stderr)
        return 2
    report = Report(run_dir, tree, known, previous, compare)
    rc = report.write()
    print(f"[report] {os.path.join(report.dir, 'report.md')}: {report.headline()}")
    return rc


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except KeyboardInterrupt:
        sys.exit(130)
