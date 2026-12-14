#!/usr/bin/env python3
"""A regression run's report, from its folder: report.md (everything another Claude instance needs to act on it),
summary.md (one screen) and results.json (what the next run compares with). tests/regression/regression.sh calls it at
the end of a run; run it again on any run's folder to rebuild them, for example after known-uncovered.json changed.

  build_report.py RUN_DIR [--tree DIR] [--known FILE] [--previous DIR | --no-compare]
  build_report.py known-entry FILE LINE "reason" [--tree DIR]
  build_report.py space RUN_DIR

RUN_DIR is a run's folder (~/gitberth-reports/<stamp>). It reads RUN_DIR/raw: facts.txt and stages.txt (the run's
facts and stage times), main/ (the main run's tests/e2e/out: unit/unit.trx, unit/coverage.xml and
unit/RegexGenerator.g.cs; each lane run's junit.xml, report.txt and coverage/, which suite it was (suite.txt:
scenarios, templates, ui or shots), a template smoke's templates.json, the UI tests' ui.trx and setup/; tooling/),
rerun/ (the failed tests' second run), logs/. The first build (--tree, the tree the run tested) keeps what a rebuild
needs in raw: the source files with uncovered lines (raw/src), the known lines (raw/known-uncovered.json), the
exclusions and the tree's facts; a rebuild without --tree reads those.

  --tree DIR      the repo tree the run tested (its sources, tests/coverage/known-uncovered.json and exclusions)
  --known FILE    the known lines to use instead (e.g. a newer tests/coverage/known-uncovered.json)
  --previous DIR  the run to compare with (default: the newest earlier run beside RUN_DIR with a results.json)
  --no-compare    no comparison

known-entry prints the known-uncovered.json entry for FILE (a path under src/Gitberth) at LINE, with as much context as
makes it unique, to paste into tests/coverage/known-uncovered.json.

  build_report.py failed-ids DIR   (for regression.sh: a tests/e2e/out folder's failed tests, to run them again)

space puts the disk space rows in RUN_DIR's report.md (section 1) and summary.md again, from raw/space.txt: regression.sh
calls it once it has deleted the old report folders, and the launcher (Run-Regression.ps1) once it has given the space
back and added Windows' figures.

Exit 0 when every test passed (a test that failed and then passed on its rerun is flaky, and counts as passed), 1 when
a test failed or results are missing, 2 when the report couldn't be made. Standard library only (Python 3.8+).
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
import regexcov  # noqa: E402  tests/coverage/regexcov.py: the regular expressions, pattern by pattern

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
    # The run's own errors (a test host that crashed, a run aborted): its RunInfos marked Error, but for xUnit's line for
    # each failed test ("[xUnit.net 00:00:03.43]     Name [FAIL]"), which the test's own result says better.
    errors = [(x.findtext(TRX_NS + "Text") or "").strip() for x in root.iter(TRX_NS + "RunInfo")
              if (x.get("outcome") or "").lower() == "error"]
    errors = [e for e in errors if not re.match(r"^\[xUnit\.net [0-9:.]+\]\s+\S.*\[(FAIL|SKIP)\]$", e)]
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
            # The scenarios' "FAILED: <node ID> (call)", the screenshots' "FAILED: <name> (call): <message>".
            m = re.match(r"FAILED: (.+?) \((setup|call|teardown)\)(?:: (.*))?$", line)
            tid, phase = (m.group(1), m.group(2)) if m else (line[8:], "")
            block = []
            i += 1
            while i < len(lines) and not lines[i].startswith("FAILED: "):
                block.append(lines[i])
                i += 1
            msg, shots, log, part = ([m.group(3)] if m and m.group(3) else []), "", [], "msg"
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
UI_SETUP = "ui_setup.py"
# The part of the UI tests' set-up that isn't ui_setup.py's tests: the containers rig/inner.sh ui-setup starts by hand.
UI_SETUP_REST = UI_SETUP + "::postgres_samples_and_host_listeners"

# The suites besides the unit tests: each run in raw/main (and raw/rerun) is one suite's, as its suite.txt says.
SUITES = ("scenarios", "templates", "ui", "shots", "tooling")
TITLES = {"unit": "Unit (tests/Gitberth.Tests)", "scenarios": "Scenarios (tests/e2e/scenarios)",
          "templates": "Template smoke (test_31, each template)", "ui": "UI tests (tests/Gitberth.UiTests)",
          "shots": "Docs' screenshots (tests/e2e/shots)", "tooling": "Tooling (impact_test.py, stale_test.py)"}
WORDS = {"unit": "unit tests", "scenarios": "scenarios", "templates": "template smoke", "ui": "UI tests",
         "shots": "docs' screenshots", "tooling": "tooling tests"}
KIND = {"unit": "unit test", "scenarios": "scenario", "templates": "template", "ui": "UI test", "shots": "screenshot test",
        "tooling": "tooling test"}
PREFIX = {"unit": "unit::", "scenarios": "e2e::", "templates": "template::", "ui": "ui::", "shots": "shots::",
          "tooling": "tooling::"}


def name_of(s):
    """A suite's name: Unit, Scenarios, Template smoke, UI tests, Docs' screenshots, Tooling."""
    return TITLES[s].split(" (")[0]


def suite_of_key(key):
    """The suite of a results.json test key (unit::, e2e::, template:: ...)."""
    for s, p in PREFIX.items():
        if key.startswith(p):
            return s
    return "?"


def count_words(s, c, short=False):
    """A suite's counts in words."""
    if s == "unit":
        return f"{c['passed']} passed, {c['failed']} failed, {c['skipped']} skipped"
    words = (f"{c['passed']} passed, {c['failed']} failed (real), {c['flaky']} flaky"
             + ("" if short else " (passed on rerun)"))
    return words + ("" if s == "templates" else f", {c['skipped']} skipped")


def suite_of(d, name, tests):
    """A run's suite: its suite.txt (run.sh's run_item and regression.sh write it), else what its files say."""
    said = (read(os.path.join(d, "suite.txt"), "") or "").strip()
    if said in SUITES:
        return said
    if name == "tooling":
        return "tooling"
    if name.startswith("rerun-"):
        return {"rerun-templates": "templates", "rerun-ui": "ui", "rerun-shots": "shots"}.get(name, "scenarios")
    if os.path.isfile(os.path.join(d, "ui.trx")) or os.path.isdir(os.path.join(d, "setup")):
        return "ui"
    if os.path.isfile(os.path.join(d, "templates.json")) or (tests and all(t["id"] == TEMPLATE_SMOKE for t in tests)):
        return "templates"
    if tests and all(t["id"].startswith("test_shots.py::") for t in tests):
        return "shots"
    return "scenarios"


def ui_tests_of(d):
    """A UI tests' run: each test of its ui.trx (dotnet test's), and its set-up's: ui_setup.py's tests
    (setup/junit.xml: ui_setup.py::...), and the rest of rig/inner.sh ui-setup (UI_SETUP_REST: the containers it starts
    by hand), which only report.txt's "FAILED: ui_setup.py (setup)" line tells (run.sh ui writes it when ui-setup
    failed): failed when that line is there and none of ui_setup.py's tests failed, passed when it isn't."""
    tests, errors = [], []
    trx = os.path.join(d, "ui.trx")
    if os.path.isfile(trx):
        found, _, errors = parse_trx(trx)
        for t in found:
            tests.append({"id": t["id"], "group": unit_class(t["id"]).rsplit(".", 1)[-1], "outcome": t["outcome"],
                          "seconds": t["seconds"], "message": t["message"], "text": t["stack"]})
    setup = os.path.join(d, "setup", "junit.xml")
    own = []
    if os.path.isfile(setup):
        for t in parse_junit(setup):
            t["group"] = "set-up"
            own.append(t)
    tests += own
    rep = parse_report_txt(os.path.join(d, "report.txt"))
    if rep is not None and os.path.isdir(os.path.join(d, "setup")):
        rest = {"id": UI_SETUP_REST, "group": "set-up", "outcome": "passed", "seconds": 0.0, "message": "", "text": "",
                "lane_log": True}
        if UI_SETUP in rep["failed"]:
            if any(t["outcome"] == "failed" for t in own):
                rest = None
            else:
                rest["outcome"] = "failed"
                rest["message"] = (
                    "rig/inner.sh ui-setup failed" + (" after ui_setup.py's own test passed" if own else
                                                     ", and ui_setup.py left no results (setup/junit.xml)")
                    + ": Postgres, a sample's container, sample-index or the listeners on the host's ports 22 and 2375 "
                    "didn't start (the lane's log below says which: \"couldn't pull\", or docker run's error)")
        if rest:
            tests.append(rest)
    return tests, errors


def failed_ids(folder):
    """The failed tests of a tests/e2e/out folder, for their rerun: the scenarios' node IDs, the template smoke's failed
    templates (* when they're not known), the failed UI tests (* for all of them: their set-up failed) and, for each
    rig that took the docs' screenshots, the failed pictures (- when only set-up steps failed, * for all of them)."""
    ids, templates, ui, shots = [], [], [], {}
    for run in lane_runs(folder, "main"):
        rep = run["report"] or {"failed": {}}
        failed = {t["id"]: t for t in run["tests"] if t["outcome"] == "failed"}
        for tid in rep["failed"]:
            failed.setdefault(tid, {"id": tid, "message": "", "text": ""})
        broken = bool(failed) or not run["junit"]
        suite = run["suite"]
        if suite == "templates":
            rows = run.get("templates")
            if rows is not None:
                done = {r["template"] for r in rows}
                bad = [r["template"] for r in rows if r["outcome"] != "passed"]
                bad += [t for t in run.get("planned") or [] if t not in done]
            elif broken:
                text = "\n".join((rep["failed"].get(tid) or {}).get("message", "") + "\n" + t.get("text", "")
                                 for tid, t in failed.items())
                bad = re.findall(r"^(?:E\s+)?([a-z0-9][a-z0-9-]*): FAILED", text, re.M) or run.get("planned") or ["*"]
            else:
                bad = []
            templates += [x for x in bad if x not in templates]
        elif suite == "ui":
            if not run["junit"] or any(tid.startswith(UI_SETUP) for tid in failed):
                ui = ["*"]
            elif ui != ["*"]:
                ui += [tid for tid in failed if tid not in ui]
        elif suite == "shots":
            names = shots.setdefault(run["lane"], [])
            if not run["junit"]:
                names[:] = ["*"]
            for tid in failed:
                name = tid.split("::")[-1]
                name = name[len("test_"):] if name.startswith("test_") else name
                if not name.startswith("step_") and "*" not in names and name not in names:
                    names.append(name)
            if broken and not names:
                names.append("-")
        elif suite == "scenarios":
            for tid in failed:
                if tid == TEMPLATE_SMOKE:
                    templates += [x for x in (run.get("planned") or ["*"]) if x not in templates]
                elif tid not in ids:
                    ids.append(tid)
    if "*" in templates:
        templates = ["*"]
    shots = {k: (["*"] if "*" in v else v) for k, v in shots.items() if v}
    return ids, templates, ui, shots


def lane_runs(folder, phase):
    """Each lane's runs in a tests/e2e/out folder (a, b, c, a-2 ..., tooling, rerun ...): their suite, tests and
    report; a template smoke's run its templates' results too (templates.json) and what it was to smoke (plan-line.txt)."""
    runs = []
    if not os.path.isdir(folder):
        return runs
    for name in sorted(os.listdir(folder)):
        d = os.path.join(folder, name)
        if not os.path.isdir(d) or name in ("unit", "coverage"):
            continue
        junit = os.path.join(d, "junit.xml")
        run = {"name": name, "lane": name.split("-")[0], "phase": phase, "dir": d, "junit": os.path.isfile(junit),
               "tests": [], "report": parse_report_txt(os.path.join(d, "report.txt")), "error": None,
               "errors": [], "templates": None, "planned": None}
        ui_like = os.path.isfile(os.path.join(d, "ui.trx")) or os.path.isdir(os.path.join(d, "setup"))
        try:
            if ui_like and not run["junit"]:
                run["tests"], run["errors"] = ui_tests_of(d)
                run["junit"] = os.path.isfile(os.path.join(d, "ui.trx"))
            elif run["junit"]:
                run["tests"] = parse_junit(junit)
        except ET.ParseError as e:
            run["error"] = f"its results can't be read: {e}"
        run["suite"] = suite_of(d, name, run["tests"])
        said = read(os.path.join(d, "plan-line.txt"))
        run["plan_line"] = plan_key(said.rstrip("\r\n").split("\t")) if said is not None else None
        line = (said or "").strip().split("\t")
        if len(line) >= 2 and line[1] not in ("", "-"):
            run["planned"] = line[1].split(",")
        tj = os.path.join(d, "templates.json")
        if os.path.isfile(tj):
            try:
                run["templates"] = json.loads(read(tj, "") or "{}").get("templates") or []
            except ValueError as e:
                run["error"] = f"its templates.json can't be read: {e}"
        for t in run["tests"]:
            t["run"] = name
        run["seconds"] = sum(t["seconds"] for t in run["tests"])
        # Its whole time, set-up included (run.sh's took.txt: exit code and seconds), else its tests' own; and its exit
        # code (None when it has no took.txt: a rerun's run, or an older run's).
        took = (read(os.path.join(d, "took.txt"), "") or "").split()
        run["time"] = int(took[1]) if len(took) >= 2 and took[1].isdigit() else run["seconds"]
        run["rc"] = int(took[0]) if took and re.fullmatch(r"-?\d+", took[0]) else None
        runs.append(run)
    return runs


def plan_key(fields):
    """A plan line's run (raw/plan.tsv's fields after the lane, or a run's plan-line.txt), as one key to match them
    with: its timings, its templates (- for none) and its arguments."""
    fields = list(fields) + ["", "", ""]
    return fields[0].strip(), fields[1].strip() or "-", "\t".join(fields[2:]).strip()


def plan_suite(args):
    """The suite a plan line's arguments run, as run.sh's run_item tells it."""
    if args == "@ui" or args.startswith("@ui "):
        return "ui"
    if args == "@shots" or args.startswith("@shots "):
        return "shots"
    return "templates" if "test_31_template_smoke" in args else "scenarios"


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
            text = read(source_file(self.tree, path))
            if text is not None:
                dest = os.path.join(self.snap, path)
                os.makedirs(os.path.dirname(dest), exist_ok=True)
                with open(dest, "w", encoding="utf-8", newline="\n") as f:
                    f.write(text)
        self.cache[path] = None if text is None else text.split("\n")
        return self.cache[path]


def source_file(tree, path):
    """A measured file's source in the tree: the agent's (Gitberth.Agent/…) under src/Gitberth.Agent, the rest under src/Gitberth."""
    if path.startswith("Gitberth.Agent/"):
        return os.path.join(tree, "src", path)
    return os.path.join(tree, "src", "Gitberth", path)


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


# ---- disk space: raw/space.txt (key=value, a later line wins). tests/regression/space.sh writes what the framework's
# folders take at the end of a run (and how many old report folders went); the launcher adds Windows' figures once it
# has given the space back: each drive's free space before the run and after the clean-up (free_before.C,
# free_after.C), each virtual disk's size on disk and length before and after (disk.distro.*, disk.docker.*), the trims
# and the one-time set-up. Every line these rows take carries SPACE_MARK, so `build_report.py space RUN_DIR` can put
# them in again in place.

SPACE_MARK = "<!-- space -->"


def size_text(n):
    """Bytes as text, in powers of 1024 as Windows shows them: 412.3 GB, 980 MB, 12 KB."""
    n = float(n)
    sign = "-" if n < 0 else ""
    n = abs(n)
    if n >= 1 << 30:
        return f"{sign}{n / (1 << 30):.1f} GB"
    if n >= 1 << 20:
        return f"{sign}{n / (1 << 20):.0f} MB"
    return f"{sign}{n / 1024:.0f} KB"


def space_int(s, key):
    v = (s.get(key) or "").strip()
    return int(v) if v.isdigit() else None


def space_change(before, after):
    return ("+" if after >= before else "-") + size_text(abs(after - before))


def space_rows(s, when="before the run"):
    """Section 1's rows about disk space, as (label, text), from raw/space.txt's figures (s)."""
    rows = []
    drives = sorted({k.split(".", 1)[1] for k in s if k.startswith(("free_before.", "free_after."))},
                    key=lambda d: (d != "C", d))
    for d in drives:
        before, after = space_int(s, f"free_before.{d}"), space_int(s, f"free_after.{d}")
        if after is None:
            continue
        if before is None:
            rows.append((f"Space on {d}:", f"{size_text(after)} free after the clean-up"))
        else:
            rows.append((f"Space on {d}:", f"{size_text(before)} free {when}, {size_text(after)} after the clean-up "
                                           f"({space_change(before, after)})"))
    disks = []
    for i in ("distro", "docker"):
        name, now = s.get(f"disk.{i}.name"), space_int(s, f"disk.{i}.ondisk_after")
        if not name or now is None:
            continue
        was, length = space_int(s, f"disk.{i}.ondisk_before"), space_int(s, f"disk.{i}.length_after")
        used = space_int(s, "distro.used_kb" if i == "distro" else "disk.docker.used_kb")
        extra = []
        if used is not None:
            extra.append(f"holds {size_text(used * 1024)}")
        if was is not None:
            extra.append(f"{size_text(was)} {when}")
        if length is not None and length - now >= 1 << 30:
            extra.append(f"its length {size_text(length)}")
        disks.append(f"{name} {size_text(now)} on {s.get(f'disk.{i}.drive', '?')}"
                     + (f" ({'; '.join(extra)})" if extra else "")
                     + (", sparse" if s.get(f"disk.{i}.sparse") == "1" else ", not sparse yet"))
    if disks:
        rows.append(("Virtual disks", "; ".join(disks) + " (size on disk: what each file takes on the drive)"))
    count = space_int(s, "reports.count")
    if count is not None:
        text = f"{count} report folder{'' if count == 1 else 's'}, {size_text((space_int(s, 'reports.kb') or 0) * 1024)}"
        if s.get("reports.dir"):
            text += f" in {s['reports.dir']}"
        keep, pruned = space_int(s, "reports.keep"), space_int(s, "reports.pruned") or 0
        if keep is not None:
            text += f" (the newest {keep} stay"
            if pruned:
                text += (f"; {pruned} older one{'' if pruned == 1 else 's'} deleted, "
                         f"{size_text((space_int(s, 'reports.pruned_kb') or 0) * 1024)}")
            text += ")"
        if space_int(s, "cache.kb") is not None:
            text += f"; caches {size_text(space_int(s, 'cache.kb') * 1024)}"
        if space_int(s, "tree.kb") is not None:
            text += f"; the tree's copy {size_text(space_int(s, 'tree.kb') * 1024)}"
        rows.append(("Reports and caches", text))
    back = []
    if s.get("given_back"):
        back.append(f"nothing given back: {s['given_back']}")
    trimmed = {True: [], False: []}
    for i in ("distro", "docker"):
        t = s.get(f"trim.{i}")
        if t == "ok":
            trimmed[s.get(f"disk.{i}.sparse") == "1"].append(s.get(f"disk.{i}.name", i))
        elif t:
            back.append(f"{s.get(f'disk.{i}.name', i)} not trimmed: {t}")
    if trimmed[True]:
        back.append(f"{' and '.join(trimmed[True])} trimmed: what was deleted in "
                    f"{'them' if len(trimmed[True]) > 1 else 'it'} went back to Windows")
    if trimmed[False]:
        back.append(f"{' and '.join(trimmed[False])} trimmed, but not sparse yet: Windows gets that space back after "
                    "the one-time set-up (Run-Regression.cmd -Clean)")
    if s.get("images.removed"):
        back.append(f"images removed: {s['images.removed']}")
    if s.get("setup") and not s["setup"].startswith("not needed"):
        back.append(f"one-time set-up: {s['setup']}")
    renew = s.get("renew") or ""
    if renew and not renew.startswith("pending"):
        back.append(f"a new disk for Docker Desktop: {renew}")
    if back:
        rows.append(("Space given back", "; ".join(back)))
    # Not given back yet: what -Clean would give back with a new disk for Docker Desktop.
    if renew.startswith("pending"):
        rows.append(("Space -Clean can give back", f"a new disk for Docker Desktop: {renew}"))
    if (cache := cache_text(s)):
        rows.append(("Kept for the next run", cache))
    return rows


def cache_text(s):
    """What the run kept for the next one (regression.sh keep_cache: rigcache.* in raw/space.txt), or "" when nothing
    (--no-cache, --keep, a run from before the cache)."""
    kept = {k[len("rigcache.kept."):]: space_int(s, k) or 0 for k in s if k.startswith("rigcache.kept.")}
    dropped = {k[len("rigcache.dropped."):]: space_int(s, k) or 0 for k in s if k.startswith("rigcache.dropped.")}
    if not kept and not dropped:
        return ""
    parts = []
    if kept:
        parts.append("the rigs' images and build cache, " + ", ".join(f"{v} {size_text(b)}" for v, b in sorted(kept.items()))
                     + f" ({size_text(sum(kept.values()))} in all), and the framework's images")
    for v, b in sorted(dropped.items()):
        parts.append(f"{v} went whole ({size_text(b)}, over its share)")
    cap = space_int(s, "rigcache.cap_gb")
    return "; ".join(parts) + (f"; {cap} GB at most" if cap else "") + "; -Clean gives it back (-NoCache keeps none from a run)"


def space_line(s, when="before the run"):
    """summary.md's line about disk space ("" when raw/space.txt has nothing)."""
    bits = [f"{label[len('Space on '):]} {text}" for label, text in space_rows(s, when) if label.startswith("Space on ")]
    disks = []
    for i in ("distro", "docker"):
        name, now = s.get(f"disk.{i}.name"), space_int(s, f"disk.{i}.ondisk_after")
        if name and now is not None:
            was = space_int(s, f"disk.{i}.ondisk_before")
            disks.append(f"{name} {size_text(now)}" + (f" (was {size_text(was)})" if was is not None else ""))
    if disks:
        bits.append("on disk: " + ", ".join(disks))
    count = space_int(s, "reports.count")
    if count is not None:
        pruned = space_int(s, "reports.pruned") or 0
        bits.append(f"{count} report folder{'' if count == 1 else 's'} "
                    f"({size_text((space_int(s, 'reports.kb') or 0) * 1024)}"
                    + (f"; {pruned} older deleted, {size_text((space_int(s, 'reports.pruned_kb') or 0) * 1024)})"
                       if pruned else ")"))
    if space_int(s, "cache.kb") is not None:
        bits.append(f"caches {size_text(space_int(s, 'cache.kb') * 1024)}")
    kept = sum(space_int(s, k) or 0 for k in s if k.startswith("rigcache.kept."))
    if kept:
        bits.append(f"kept for the next run {size_text(kept)} of the rigs' images")
    if s.get("given_back"):
        bits.append(f"nothing given back ({s['given_back']})")
    setup = s.get("setup") or ""
    if setup and not setup.startswith("not needed"):
        bits.append(f"one-time set-up {setup}")
    if s.get("renew"):
        bits.append(f"a new disk for Docker Desktop {s['renew']}")
    return f"- Space: {'; '.join(bits)} {SPACE_MARK}" if bits else ""


def space_table_rows(s):
    return [f"| {label} {SPACE_MARK} | {cell(text)} |" for label, text in space_rows(s)]


def splice_space(lines, new, anchor):
    """lines with the marked ones replaced by new, where the first of them was; with none marked, new goes at
    anchor(lines). None when there's neither."""
    at = next((i for i, line in enumerate(lines) if SPACE_MARK in line), None)
    if at is not None:
        lines = [line for line in lines if SPACE_MARK not in line]
    else:
        at = anchor(lines)
        if at is None:
            return None
    return lines[:at] + new + lines[at:]


def facts_anchor(lines):
    """Where section 1's space rows go: before its Stages row, else at the end of its table."""
    try:
        start = lines.index("## 1. Run facts")
    except ValueError:
        return None
    end = next((i for i in range(start + 1, len(lines)) if lines[i].startswith("## ")), len(lines))
    for i in range(start, end):
        if lines[i].startswith("| Stages |"):
            return i
    table = False
    for i in range(start, end):
        if lines[i].startswith("|"):
            table = True
        elif table:
            return i
    return None


def summary_anchor(lines):
    """Where summary.md's space line goes: at the end of its list, before "The full report"."""
    for i, line in enumerate(lines):
        if line.startswith("The full report"):
            return i - 1 if i and not lines[i - 1].strip() else i
    return None


def refresh_space(run_dir):
    """`build_report.py space RUN_DIR`: the space rows in report.md and summary.md made again from raw/space.txt."""
    run_dir = os.path.abspath(run_dir)
    s = key_values(os.path.join(run_dir, "raw", "space.txt"))
    line = space_line(s)
    done = []
    for name, new, anchor in (("report.md", space_table_rows(s), facts_anchor),
                              ("summary.md", [line] if line else [], summary_anchor)):
        path = os.path.join(run_dir, name)
        text = read(path)
        if text is None:
            continue
        lines = splice_space(text.split("\n"), new, anchor)
        if lines is None:
            print(f"[report] {name} has no place for the space rows", file=sys.stderr)
            continue
        with open(path, "w", encoding="utf-8", newline="\n") as f:
            f.write("\n".join(lines))
        done.append(name)
    print(f"[report] the space figures in {run_dir}: {', '.join(done) or 'no file'}")
    return 0 if done else 2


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
        # The suites this run was to run (an older run's facts have none: its mode says).
        said = self.facts.get("suites")
        if said:
            self.suites = said.split()
        else:
            self.suites = ["unit"] if mode == "quick" else (["unit"] if self.facts.get("no_unit") != "1" else []) + \
                ["scenarios"] + (["templates"] if self.facts.get("templates") else [])
        # Unit tests
        self.unit = None
        self.unit_expected = "unit" in self.suites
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
        # Every run of the main run and the rerun, by suite: the scenarios' as main_runs and rerun_runs.
        all_main = lane_runs(main, "main")
        all_rerun = lane_runs(os.path.join(self.raw, "rerun"), "rerun")
        self.main_runs = [r for r in all_main if r["suite"] == "scenarios"]
        self.rerun_runs = [r for r in all_rerun if r["suite"] == "scenarios"]
        self.all_runs = all_main + all_rerun
        self.main_log = read(os.path.join(self.raw, "logs", "main.log"), "") or ""
        self.rerun_log = read(os.path.join(self.raw, "logs", "rerun.log"), "") or ""
        self.e2e_expected = "scenarios" in self.suites
        self.e2e_block = summary_block(self.main_log)
        for line in (self.e2e_block or "").splitlines():
            if "didn't come up" in line:
                self.problems.append(f"lanes: {line.strip()}")
        for run in all_main + all_rerun:
            what = f"{WORDS[run['suite']]}: " + ("rerun" if run["phase"] == "rerun" else f"lane run {run['name']}")
            if run["error"]:
                self.problems.append(f"{what}: {run['error']}")
            elif not run["junit"]:
                self.problems.append(f"{what} left no results (no junit.xml or ui.trx): it never ran or stopped early "
                                     f"(see its log below)")
            for e in run.get("errors", [])[:3]:
                self.problems.append(f"{what}: " + cut(e, 6, 600).replace("\n", " "))
            rep = run["report"]
            if rep and rep.get("unrouted"):
                self.problems.append(f"{what}: calls found no stand-in route, which fails the run: {rep['unrouted'][:300]}")
            # A run that failed (its exit code, took.txt) with results in which nothing failed: what made it fail is
            # only in its log (an error after its tests, a part of its set-up that isn't a test).
            failed_here = any(t["outcome"] == "failed" for t in run["tests"]) or bool((rep or {}).get("failed"))
            run["rc_problem"] = (run["rc"] not in (None, 0) and run["junit"] and not run["error"]
                                 and not run.get("errors") and not failed_here and not (rep and rep.get("unrouted")))
            if run["rc_problem"]:
                self.problems.append(f"{what} ended with exit code {run['rc']}, but none of its tests failed (see its log "
                                     f"below)")
        self.unstarted = self.plan_backstop(all_main)
        named = {u["suite"] for u in self.unstarted}
        if self.e2e_expected and not self.main_runs and not self.facts.get("aborted") and "scenarios" not in named:
            self.problems.append("scenarios: no lane ran (see the run's log)")
        # The other suites, each like the scenarios: a test that failed and passed on its rerun is flaky.
        self.other = {}
        for s in ("ui", "shots", "tooling"):
            mine = [r for r in all_main if r["suite"] == s]
            again = [r for r in all_rerun if r["suite"] == s]
            self.other[s] = self.suite_results(mine, again)
            if s in self.suites and not mine and not self.facts.get("aborted") and s not in named:
                self.problems.append(f"{WORDS[s]}: no results (they didn't run; see the run's log)")
            # The UI tests' set-up (ui_setup.py: the apps they look at) is said apart from the tests.
            setup = [t for t in self.other[s]["real"] if t.startswith(UI_SETUP)]
            real = [t for t in self.other[s]["real"] if t not in setup]
            if setup:
                first = (self.other[s]["tests"][setup[0]].get("message") or "(no message)").split("\n")[0][:300]
                self.problems.append(f"{WORDS[s]}: their set-up failed" + (" twice" if again else "") + f": {first}")
            if real:
                self.problems.append(f"{WORDS[s]}: {len(real)} failed" + (" twice (real)" if again else " (real)"))
        self.load_templates([r for r in all_main if r["suite"] == "templates"],
                            [r for r in all_rerun if r["suite"] == "templates"])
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

    @staticmethod
    def suite_results(main_runs, rerun_runs):
        """One suite's tests (the main run's outcome of each, its final one after the rerun), the flaky and the real
        failures."""
        tests, again = {}, {}
        for run in main_runs:
            for t in run["tests"]:
                old = tests.get(t["id"])
                if old is None or RANK[t["outcome"]] > RANK[old["outcome"]]:
                    tests[t["id"]] = dict(t)
        for run in rerun_runs:
            for t in run["tests"]:
                again[t["id"]] = t
        flaky, real = [], []
        for tid, t in sorted(tests.items()):
            if t["outcome"] != "failed":
                t["final"] = t["outcome"]
                continue
            a = again.get(tid)
            if a is not None and a["outcome"] == "passed":
                t["final"] = "flaky"
                flaky.append(tid)
            else:
                t["final"] = "failed"
                t["again"] = a
                real.append(tid)
        return {"tests": tests, "flaky": flaky, "real": real, "runs": main_runs, "reruns": rerun_runs,
                "seconds": sum(r["time"] for r in main_runs)}

    def plan_backstop(self, all_main):
        """raw/plan.tsv's runs that left nothing in raw/main: each is a problem. run.sh's run_item makes each run's folder,
        with its plan line (plan-line.txt), even when the run died before its results came out, so a run missing here
        never started (its lane's rig didn't come up, or the lanes stopped). Only when the main run's folders have
        plan-line.txt (an older run's don't) and the run wasn't stopped. Returns the missing runs (suite, lane,
        templates, arguments)."""
        if self.facts.get("aborted") or not any(r["plan_line"] is not None for r in all_main):
            return []
        text = read(os.path.join(self.raw, "plan.tsv"))
        if text is None:
            return []
        have = defaultdict(int)
        for r in all_main:
            if r["plan_line"] is not None:
                have[r["plan_line"]] += 1
        missing = []
        for line in text.splitlines():
            fields = line.split("\t")
            if line.startswith("#") or len(fields) < 3:
                continue
            key = plan_key(fields[1:])
            if have[key] > 0:
                have[key] -= 1
                continue
            timings, templates, args = key
            suite = plan_suite(args)
            lane = fields[0].strip()
            missing.append({"suite": suite, "lane": lane, "templates": [] if templates == "-" else templates.split(","),
                            "args": args})
            what = (args or "every scenario") + ("" if templates == "-" else f" ({templates})")
            where = "the queue after the lanes' own runs" if lane == "0" else f"lane {lane}'s own runs"
            self.problems.append(f"{WORDS[suite]}: the plan's run `{cut(what, 1, 300)}` ({where}) never started: "
                                 "raw/main has no folder for it (see the run's log)")
        return missing

    def load_templates(self, main_runs, rerun_runs):
        """The template smoke: each template's result (its run's templates.json; one its run didn't reach failed, and
        one whose run never started), then the rerun's for those that failed. A run that failed with no template's result
        is a problem of its own."""
        self.tpl_runs, self.tpl_reruns = main_runs, rerun_runs
        rows = {}
        for run in main_runs:
            got = {r["template"]: dict(r, run=run["name"]) for r in run.get("templates") or []}
            rows.update(got)
            for t in run.get("planned") or []:
                if t not in got:
                    rows[t] = {"template": t, "outcome": "failed", "seconds": 0, "run": run["name"],
                               "result": "not reached: its run ended before it (see the run's log)"}
            smoke = [t for t in run["tests"] if t["id"] == TEMPLATE_SMOKE]
            if not got and smoke and smoke[0]["outcome"] == "failed":
                self.problems.append(f"template smoke: run {run['name']} failed before any template: "
                                     f"{cut(smoke[0]['message'] or '(no message)', 3, 400)}")
        for u in getattr(self, "unstarted", []):
            for t in u["templates"] if u["suite"] == "templates" else []:
                rows.setdefault(t, {"template": t, "outcome": "failed", "seconds": 0, "run": "-",
                                    "result": "not reached: its run never started (see the run's log)"})
        again = {}
        for run in rerun_runs:
            for r in run.get("templates") or []:
                again[r["template"]] = dict(r, run=run["name"])
        self.tpl_flaky, self.tpl_real = [], []
        for t, r in sorted(rows.items()):
            if r["outcome"] == "passed":
                r["final"] = "passed"
                continue
            a = r["again"] = again.get(t)
            if a is not None and a["outcome"] == "passed":
                r["final"] = "flaky"
                self.tpl_flaky.append(t)
            else:
                r["final"] = "failed"
                self.tpl_real.append(t)
        self.templates = rows
        if "templates" in self.suites and not main_runs and not self.facts.get("aborted") and \
                not any(u["suite"] == "templates" for u in getattr(self, "unstarted", [])):
            self.problems.append("template smoke: no results (it didn't run; see the run's log)")
        if self.tpl_real:
            self.problems.append(f"template smoke: {len(self.tpl_real)} template(s) failed" +
                                 (" twice (real)" if rerun_runs else " (real)"))

    def template_counts(self):
        if not self.templates and not self.tpl_runs:
            return None
        c = defaultdict(int)
        for r in self.templates.values():
            c[r["final"]] += 1
        lanes = defaultdict(float)   # its shares go side by side on the lanes
        for run in self.tpl_runs:
            lanes[run["lane"]] += run["time"]
        return {"total": len(self.templates), "passed": c["passed"], "failed": c["failed"], "flaky": c["flaky"],
                "skipped": 0, "seconds": sum(r["time"] for r in self.tpl_runs), "lanes": dict(lanes)}

    def other_counts(self, s):
        """The UI tests', the screenshots' or the tooling's counts (the UI tests' set-up isn't one of the tests)."""
        o = self.other.get(s)
        if not o or (not o["tests"] and not o["runs"]):
            return None
        c = defaultdict(int)
        n = 0
        for tid, t in o["tests"].items():
            if not tid.startswith(UI_SETUP):
                c[t["final"]] += 1
                n += 1
        return {"total": n, "passed": c["passed"], "failed": c["failed"], "flaky": c["flaky"],
                "skipped": c["skipped"], "seconds": o["seconds"]}

    def counts_of(self, s):
        """Any suite's counts: total, passed, failed, flaky, skipped, seconds (None when it has no results)."""
        if s == "unit":
            u = self.unit_counts()
            return dict(u, flaky=0) if u else None
        if s == "scenarios":
            e = self.e2e_counts()
            return dict(e, seconds=sum(e["lanes"].values())) if e else None
        if s == "templates":
            return self.template_counts()
        return self.other_counts(s)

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
        self.regex = None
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
        # Every run in a rig measures Gitberth (server.xml) and the pages it opened with Playwright for Python (js.xml;
        # the UI tests' own pages, Playwright for .NET's, aren't measured).
        for run in self.all_runs:
            if run["suite"] == "tooling":
                continue
            for name in ("server.xml", "js.xml"):
                if run["junit"] and not os.path.isfile(os.path.join(run["dir"], "coverage", name)):
                    self.warnings.append(f"coverage: {run['phase']}/{run['name']} ({WORDS[run['suite']]}) has no "
                                         f"coverage/{name}: its lines aren't in the figures")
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
        # The regular expressions, measured on their own: the generator's code, pattern by pattern (not in "All counted").
        self.regex, why = regexcov.for_run(os.path.join(self.raw, "main", "unit", "RegexGenerator.g.cs"), m, self.tree)
        if why:
            self.warnings.append("coverage: regular expressions: " + why)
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
        for tid, r in self.templates.items():
            tests["template::" + tid] = r["final"]
        for s, o in self.other.items():
            for tid, t in o["tests"].items():
                tests[PREFIX[s] + tid] = t["final"]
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
            "suites": {s: self.counts_of(s) for s in ("unit",) + SUITES if s in self.suites or self.counts_of(s)},
            "coverage": None if not self.cov else {
                "kinds": {k: v for k, v in self.kinds.items()},
                "files": files,
                "regex": regexcov.summary_of(self.regex) if self.regex else None,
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
            lanes[run["lane"]] += run["time"]
        return {"total": len(self.e2e), "passed": c["passed"], "failed": c["failed"], "flaky": c["flaky"],
                "skipped": c["skipped"], "lanes": dict(lanes), "rerun": len(self.rerun_ids)}

    def scope(self):
        mode = self.mode
        if mode == "quick":
            return "quick: the unit tests"
        lanes = self.facts.get("lanes", "?")
        templates, shots = self.facts.get("templates", ""), self.facts.get("shots", "")
        parts = []
        for s in ("unit",) + SUITES:
            if s not in self.suites:
                continue
            if s == "scenarios":
                parts.append("every scenario group" if mode != "groups" else f"groups {self.facts.get('groups', '?')}")
            elif s == "templates":
                parts.append("the template smoke" + ("" if templates in ("", "all") else f" ({templates})"))
            elif s == "shots":
                parts.append("the docs' screenshots" + ("" if shots in ("", "all") else f" ({shots})"))
            else:
                parts.append("the " + WORDS[s])
        what = ", ".join(parts[:-1]) + (" and " if len(parts) > 1 else "") + parts[-1] if parts else "nothing"
        everything = all(s in self.suites for s in ("unit",) + SUITES) and templates in ("", "all") and \
            shots in ("", "all") and mode != "groups"
        label = "everything" if everything else ("groups" if mode == "groups" else mode)
        return f"{label}: {what}, on {lanes} lane(s)"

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

    def all_flaky(self):
        """Every flaky test, as (suite, id)."""
        out = [("scenarios", t) for t in self.flaky] + [("templates", t) for t in self.tpl_flaky]
        for s, o in self.other.items():
            out += [(s, t) for t in o["flaky"]]
        return out

    def headline(self):
        if self.problems:
            return "FAILED"
        return "PASSED" + (" (with flaky tests)" if self.all_flaky() else "")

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
        w("Contents: 1 Run facts, 2 Results, 3 Failures, 4 Flaky tests, 5 Coverage, 6 Uncovered lines to cover, "
          "7 Known, no action, 8 Compared with the previous run, 9 How to add tests here, 10 This run's files, "
          "11 Regular expressions, pattern by pattern.")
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
        self.md_regex(w)
        return "\n".join(out).rstrip() + "\n"

    def verdict_text(self):
        bits = []
        for s in ("unit",) + SUITES:
            c = self.counts_of(s)
            if c:
                bits.append(f"{name_of(s)}: {count_words(s, c)}.")
            elif s in self.suites:
                bits.append(f"{name_of(s)}: no results.")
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
        if f.get("mirror") or f.get("hub_before") or f.get("hub_after"):
            mirror = f.get("mirror", "?")
            how = ("Docker Hub itself" if mirror.startswith("none") else
                   mirror.replace("--registry-mirror=", "its mirror ") if "registry-mirror" in mirror else mirror)
            w(f"| Docker Hub | the rigs' engines pulled its images from {cell(how)}; its anonymous pulls left for this "
              f"address: {cell(f.get('hub_before') or '?')} at the start, {cell(f.get('hub_after') or '?')} at the end |")
        left = (read(os.path.join(self.raw, "docker-after.txt"), "") or "").strip()
        if left:
            w(f"| Docker after the run | {cell('; '.join(left.splitlines()))} |")
        for row in space_table_rows(key_values(os.path.join(self.raw, "space.txt"))):
            w(row)
        if self.stages:
            parts = []
            for s in self.stages:
                secs = (s["end"] - s["start"]) if s["end"] else None
                rc = f", exit {s['rc']}" if s["rc"] not in ("", "0") else ""
                parts.append(f"{s['name']} {minutes(secs)}{rc}")
            w(f"| Stages | {cell('; '.join(parts))} |")
        w("")

    def runs_of(self, s):
        """A suite's runs in the main run."""
        if s == "scenarios":
            return self.main_runs
        if s == "templates":
            return self.tpl_runs
        o = self.other.get(s)
        return o["runs"] if o else []

    def time_of(self, s, c):
        """A suite's time: the unit tests', each lane's scenarios', the others' runs' (from start to end)."""
        if s == "unit":
            return minutes(c["seconds"])
        if s == "scenarios":
            return ", ".join(f"lane {k} {minutes(v)}" for k, v in sorted(c["lanes"].items())) or "-"
        runs = self.runs_of(s)
        if len(runs) > 1:
            return (f"{minutes(c['seconds'])} in {len(runs)} runs ("
                    + ", ".join(f"{r['name']} {minutes(r['time'])}" for r in runs) + ")")
        return minutes(c["seconds"]) + (f" (run {runs[0]['name']})" if runs else "")

    def not_run(self, s):
        """Why a suite didn't run."""
        if self.mode == "quick":
            return "not run (-Quick)"
        if s == "unit" and self.facts.get("no_unit") == "1":
            return "not run (-NoUnit)"
        if s in self.facts.get("skip", "").split():
            return "not run (-Skip)"
        return "not run (not asked for)" if self.facts.get("suites") else "not run"

    def md_results(self, w):
        w("## 2. Results")
        w("")
        w("Each suite (a flaky test failed in the main run and passed when it ran again, and counts as passed; the "
          "template smoke counts templates; a run's time is from its start to its end, its set-up included):")
        w("")
        w("| Suite | Passed | Failed | Flaky | Skipped | Time |")
        w("|---|---:|---:|---:|---:|---|")
        for s in ("unit",) + SUITES:
            c = self.counts_of(s)
            if c:
                flaky = "-" if s == "unit" else c["flaky"]
                skipped = "-" if s == "templates" else c["skipped"]
                w(f"| {TITLES[s]} | {c['passed']} | {c['failed']} | {flaky} | {skipped} | {cell(self.time_of(s, c))} |")
            elif s in self.suites:
                w(f"| {TITLES[s]} | - | - | - | - | no results |")
            else:
                w(f"| {TITLES[s]} | {self.not_run(s)} | | | | |")
        w("")
        setup = [t for t in self.other["ui"]["tests"].values() if t["id"].startswith(UI_SETUP)]
        if setup:
            # Its worst part says how it went: ui_setup.py's tests, then the containers rig/inner.sh starts by hand.
            final = next((x for x in ("failed", "flaky", "skipped") if any(t["final"] == x for t in setup)), "passed")
            state = {"passed": "passed", "flaky": "failed, then passed on the rerun", "failed": "**failed** (section 3)"}
            w(f"The UI tests' set-up (tests/e2e/scenarios/ui_setup.py, then the rig's containers; run {setup[0]['run']}): "
              f"{state.get(final, final)}, in {minutes(sum(t['seconds'] for t in setup))}.")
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
        if self.templates:
            w("Each template of the template smoke, the slowest first (its install, first deploy, answer on its LAN port "
              "and delete; one that failed and then passed when it ran again is flaky):")
            w("")
            w("| Template | Result | Time | Run | What happened |")
            w("|---|---|---:|---|---|")
            state = {"passed": "passed", "flaky": "flaky (passed on rerun)", "failed": "**failed**"}
            for tid, r in sorted(self.templates.items(), key=lambda x: (-x[1]["seconds"], x[0])):
                what = r.get("result") or ""
                again = r.get("again")
                if again is not None:
                    what += f"; its rerun: {again.get('result') or again['outcome']}"
                elif r["final"] == "failed":
                    what += "; not rerun"
                w(f"| {tid} | {state[r['final']]} | {minutes(r['seconds'])} | {r['run']} | {cell(cut(what, 3, 400))} |")
            w("")
        ui = [t for t in self.other["ui"]["tests"].values() if not t["id"].startswith(UI_SETUP)]
        if ui:
            classes = defaultdict(lambda: {"passed": 0, "failed": 0, "flaky": 0, "skipped": 0, "seconds": 0.0})
            for t in ui:
                g = classes[t["group"]]
                g[t["final"]] += 1
                g["seconds"] += t["seconds"]
            w("Each UI test class (tests/Gitberth.UiTests; the time is its tests' own):")
            w("")
            w("| Class | Passed | Failed | Flaky | Skipped | Time |")
            w("|---|---:|---:|---:|---:|---|")
            for name in sorted(classes):
                g = classes[name]
                w(f"| {name} | {g['passed']} | {g['failed']} | {g['flaky']} | {g['skipped']} | {minutes(g['seconds'])} |")
            w("")
        for run in self.other["shots"]["runs"]:
            text = read(os.path.join(run["dir"], "report.txt"), "") or ""
            made = re.search(r"^PICTURES: (\d+)", text, re.M)
            if made:
                w(f"The docs' screenshots, run {run['name']}: {made.group(1)} picture(s) taken (as tests: none kept).")
                w("")
        slow = [("scenario", t) for t in sorted(self.e2e.values(), key=lambda t: -t["seconds"])[:12]]
        for s in ("ui", "shots"):
            mine = [t for t in self.other[s]["tests"].values() if not t["id"].startswith(UI_SETUP)]
            slow += [(KIND[s], t) for t in sorted(mine, key=lambda t: -t["seconds"])[:6]]
        slow += [("unit", t) for t in (sorted(self.unit["tests"], key=lambda t: -t["seconds"])[:12] if self.unit else [])]
        if slow:
            w("The slowest tests:")
            w("")
            w("| Suite | Test | Time |")
            w("|---|---|---|")
            for kind, t in slow:
                took = f"{t['seconds']:.1f} s" if kind == "unit" else minutes(t["seconds"])
                w(f"| {kind} | `{cell(t['id'])}` | {took} |")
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
            w("None: every test passed" + (" (flaky ones are in section 4)." if self.all_flaky() else "."))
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
        # The template smoke: each failed template, then Gitberth's log of each run that had one.
        logs = []
        for tid in self.tpl_real:
            n += 1
            r = self.templates[tid]
            again = r.get("again")
            state = "failed twice (real)" if again else "failed; not rerun (real)"
            w(f"### 3.{n} Template: `{tid}`")
            w("")
            w(f"Template smoke run {r['run']}, {minutes(r['seconds'])}: **{state}**. What went wrong:")
            w("")
            w(code(cut(r.get("result") or "(no result)", 30)))
            w("")
            if again:
                w("Its rerun (run " + again.get("run", "?") + "):")
                w("")
                w(code(cut(again.get("result") or again["outcome"], 20)))
                w("")
            if r["run"] not in logs:
                logs.append(r["run"])
        for name in logs:
            run = next((x for x in self.tpl_runs if x["name"] == name), None)
            entry = ((run or {}).get("report") or {"failed": {}})["failed"].get(TEMPLATE_SMOKE) or {}
            if entry.get("log"):
                w(f"Gitberth's log during template smoke run {name} (its warnings and errors, then its last lines):")
                w("")
                w(code(cut(entry["log"], 80, 8000)))
                w("")
        # The UI tests, the screenshots and the tooling's tests.
        for s in ("ui", "shots", "tooling"):
            o = self.other[s]
            for tid in o["real"]:
                n += 1
                t = o["tests"][tid]
                again = t.get("again")
                rerun = s != "tooling"
                state = "failed twice (real)" if again else ("failed; not rerun (real)" if rerun else
                                                            "failed (the tooling's tests aren't rerun)")
                setup = tid.startswith(UI_SETUP)
                w(f"### 3.{n} " + ("The UI tests' set-up" if setup else KIND[s][0].upper() + KIND[s][1:]) + f": `{tid}`")
                w("")
                lead = f"Class {t['group']}, run {t['run']}" if s == "ui" and not setup else f"Run {t['run']}"
                w(f"{lead}, {minutes(t['seconds'])}: **{state}**.")
                w("")
                w("The error:")
                w("")
                w(code(cut(t.get("message") or "(no message)", 30)))
                w("")
                trace = short_stack(t["text"]) if s == "ui" and not setup else short_trace(t["text"])
                if trace and trace.strip() != (t.get("message") or "").strip():
                    w("Top of its stack:")
                    w("")
                    w(code(trace))
                    w("")
                run = next((x for x in o["runs"] if x["name"] == t["run"]), None)
                if run and setup and t.get("lane_log"):
                    w(f"Lane {run['lane']}'s log (its errors, then its last lines):")
                    w("")
                    w(code(self.log_excerpt(run["lane"])))
                    w("")
                elif run and setup:
                    rep = parse_report_txt(os.path.join(run["dir"], "setup", "report.txt")) or {"failed": {}}
                    entry = next(iter(rep["failed"].values()), {})
                    if entry.get("log"):
                        w("Gitberth's log during the set-up (its warnings and errors, then its last lines):")
                        w("")
                        w(code(cut(entry["log"], 80, 8000)))
                        w("")
                if run and s == "shots":
                    name = tid.split("::")[-1]
                    pics = sorted(f for f in os.listdir(run["dir"]) if f.startswith(f"failed-{name}-") and f.endswith(".png"))
                    if pics:
                        w("What the pages showed: " + ", ".join(f"raw/main/{run['name']}/{p}" for p in pics))
                        w("")
                if again:
                    same = norm(again.get("message") or "") == norm(t.get("message") or "")
                    w("Its rerun failed " + ("the same way." if same else "with:"))
                    w("")
                    if not same:
                        w(code(cut(again.get("message") or "(no message)", 20)))
                        w("")
        # A run that stopped early, runs without results: the logs' tails.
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
        for run in self.all_runs:
            if not run["junit"] or run.get("rc_problem"):
                n += 1
                what = "ui.trx" if run["suite"] == "ui" else "junit.xml"
                if run["junit"]:
                    w(f"### 3.{n} {name_of(run['suite'])}: run {run['name']} ({run['phase']}) ended with exit code "
                      f"{run['rc']}, but none of its tests failed")
                else:
                    w(f"### 3.{n} {name_of(run['suite'])}: run {run['name']} ({run['phase']}) left no {what}")
                w("")
                own = read(os.path.join(run["dir"], "ui.log"))
                if run["suite"] == "tooling":
                    own = read(os.path.join(self.raw, "logs", "tooling.log"))
                text = own if own is not None else (self.rerun_log if run["phase"] == "rerun" else self.main_log)
                w(code(self.log_excerpt(None if own is not None else run["lane"], text)))
                w("")

    def log_excerpt(self, prefix, text=None, lines=60):
        """A log's errors and last lines: those of a lane's ([a] ...) when prefix names it."""
        text = self.main_log if text is None else text
        mine = [x for x in text.splitlines() if x.startswith(f"[{prefix}] ")] if prefix else []
        if not mine:
            mine = text.splitlines()
        errors = [x for x in mine if re.search(r"error|failed|Error|FAILED", x)]
        chosen = (errors[-30:] + ["...", "its last lines:"] + mine[-25:]) if errors else mine[-lines:]
        return "\n".join(chosen) or "(nothing in the log)"

    def md_flaky(self, w):
        w("## 4. Flaky tests")
        w("")
        flaky = self.all_flaky()
        if not flaky:
            ran = self.e2e or self.templates or any(o["tests"] for o in self.other.values())
            w("None." if ran else "None: no test that's run again when it fails ran (the unit tests aren't).")
            w("")
            return
        w("These failed in the main run and passed when they ran again alone on one lane. They count as passed, but each "
          "is flaky: say so, and make it steady (what it waits on, or what an earlier test leaves behind).")
        w("")
        for s, tid in flaky:
            if s == "scenarios":
                t = self.e2e[tid]
                first = self.message_of(tid, t).split("\n")[0][:300]
                w(f"- scenario `{tid}` (group {t['group']}, lane run {t['run']}): passed on rerun. Its first failure: "
                  f"{cell(first)}")
            elif s == "templates":
                r = self.templates[tid]
                w(f"- template `{tid}` (template smoke run {r['run']}): passed on rerun. Its first failure: "
                  f"{cell(cut(r.get('result') or '(no result)', 1, 300))}")
            else:
                t = self.other[s]["tests"][tid]
                first = (t.get("message") or "(no message)").split("\n")[0][:300]
                w(f"- {KIND[s]} `{tid}` (run {t['run']}): passed on rerun. Its first failure: {cell(first)}")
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
          "unit tests or any run in a rig reached it (the scenarios, the template smoke, the UI tests and the docs' "
          "screenshots measure the rig's Gitberth; the pages Playwright for Python opened measure the JS, the UI tests' "
          "own pages don't)" + (" (the reruns too)" if any(r["phase"] == "rerun" for r in self.all_runs) else "")
          + ". Inputs: "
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
        if self.regex:
            t = self.regex["totals"]
            w(f"Regular expressions, counted on their own (section 11): lines {fmt_pct(pct(t['covered'], t['lines']))}, "
              f"branches {fmt_pct(pct(t['bc'], t['bt']))}; {t['full']} of {t['patterns']} patterns fully covered, "
              f"{t['never_ran']} never ran.")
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
        # The suites both runs have are compared; one only this run has is new, one only the previous had wasn't run.
        order = {s: i for i, s in enumerate(("unit",) + SUITES)}
        now_s, before_s = {suite_of_key(t) for t in now}, {suite_of_key(t) for t in before}
        both = now_s & before_s
        newly_failing = sorted(t for t, o in now.items() if o == "failed" and before.get(t) in ("passed", "flaky"))
        newly_passing = sorted(t for t, o in now.items() if o == "passed" and before.get(t) == "failed")
        still_failing = sorted(t for t, o in now.items() if o == "failed" and before.get(t) == "failed")
        newly_flaky = sorted(t for t, o in now.items() if o == "flaky" and before.get(t) != "flaky"
                             and suite_of_key(t) in both)
        added = sum(1 for t in now if t not in before and suite_of_key(t) in both)
        gone = sum(1 for t in before if t not in now and suite_of_key(t) in both)
        w(f"Tests: {len(newly_failing)} newly failing, {len(newly_passing)} newly passing, {len(still_failing)} failing "
          f"in both, {len(newly_flaky)} newly flaky; in the suites both runs ran, {added} not in the previous run and "
          f"{gone} of its tests not in this one.")
        w("")

        def listed(suites, tests):
            return ", ".join(f"{name_of(s) if s in TITLES else s} ({sum(1 for t in tests if suite_of_key(t) == s)} tests)"
                             for s in sorted(suites, key=lambda s: order.get(s, 99)))
        if now_s - before_s:
            w(f"New in this run (the previous run didn't run them, so they aren't compared): {listed(now_s - before_s, now)}.")
            w("")
        if before_s - now_s:
            w(f"The previous run's, not run this time: {listed(before_s - now_s, before)}.")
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
- **UI tests** (C#, Playwright for .NET): `tests/Gitberth.UiTests`, xUnit, a class per page (`<Page>PageTests.cs`), each
  test signing in through `GitberthBrowser` (GITBERTH_UI_URL and GITBERTH_UI_PASSWORD; without them every test skips).
  A run's rig is set up for them first (`run.sh ui`): `tests/e2e/scenarios/ui_setup.py` makes the Git apps orb and
  kanban (ports 3000 and 3001, pinned, kanban with variables) through the stand-ins, and `tests/e2e/rig/inner.sh`'s
  `ui_setup` adds Postgres ("Existing", on the network gitberth), a container for each `tests/samples` folder
  (`sample-<name>`, ports 9100 up) and listeners on the host's ports 22 and 2375. What a new test looks at goes there
  too; a test that changes things checks GITBERTH_UI_MUTATE (the rig sets it). Run them on a rig:
  `sh tests/e2e/run.sh ui` (all) or `sh tests/e2e/run.sh ui "FullyQualifiedName~NetworkPage"`.
- **Templates**: a new template (`src/Gitberth/Templates/catalog/<id>.yaml`) is in the template smoke with the rest
  (test_31: install, first deploy, an answer on its LAN port, delete). Give a slow one a weight in
  `tests/e2e/impact.toml`'s `[templates.weight]` (its minutes against the others'), which splits the smoke into even
  shares. One template: `E2E_TEMPLATES=<id> E2E_TIMINGS=production sh tests/e2e/run.sh test -k test_31_template_smoke`.
- **Docs' screenshots**: `tests/e2e/shots/test_shots.py`, a test per picture (`test_<name>`) after the set-up steps
  (`test_step_NN_*`). A regression run takes every picture as a test and keeps none; a few of them as tests:
  `sh tests/e2e/shots/run.sh --test dashboard,settings`.
- **Tooling tests** (Python's unittest, beside the tool): `tests/e2e/impact_test.py` (the scenario selector),
  `tests/e2e/shots/stale_test.py` (the pictures' stale check); `python3 tests/regression/tooling.py /tmp/tooling` runs
  them (Python 3.11 or later); a new file of them goes in tooling.py's SUITES.
- **Never a real service.** Unit tests stay in the process (the fakes above). Scenarios reach GitHub, GitLab,
  Cloudflare, Docker Hub's search, Bitbucket and the notification services only as the rig's stand-ins
  (tests/e2e/standins), whose names the rig resolves for Gitberth and the runner; only image pulls go out.
- **Regular expressions**: each `[GeneratedRegex]` has a table of cases in `tests/Gitberth.Tests/Patterns` (its README
  says how: what it must match, with its groups, and the near-misses it must reject). Section 11 lists each pattern's
  parts no test took; `python3 tests/coverage/regexcov.py <this run>/raw/main/unit/RegexGenerator.g.cs <this run>/raw
  --only <its name>` shows one pattern's.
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
  - one suite of a whole run: `tests\\regression\\Run-Regression.cmd -Skip unit,scenarios,templates,shots,tooling`
    (the UI tests alone), or `-Groups "00" -Ui -Tooling -TemplateList it-tools -ShotList dashboard` for a few of each;
  - is a file covered now: `python3 tests/coverage/summary.py <this run>/raw --files SharedVariablesCard.razor --show`
    (add the new run's raw/ to merge its lines).""")
        w("")

    def md_regex(self, w):
        w("## 11. Regular expressions, pattern by pattern")
        w("")
        if not self.regex:
            w("None measured: " + ("; ".join(x for x in self.warnings if "regular expressions" in x) or "no coverage"))
            w("")
            return
        for line in regexcov.markdown(self.regex):
            w(line)

    def md_files(self, w):
        w("## 10. This run's files")
        w("")
        w("""- `report.md`: this report; `summary.md`: one screen of it; `results.json`: the figures the next run compares with.
- `index.html`: ReportGenerator's line-by-line coverage report (it opens `html/index.html`).
- `raw/main/`: the main run's outputs: `unit/unit.trx` (each unit test's result), `unit/coverage.xml` and
  `unit/RegexGenerator.g.cs` (the regular expressions as compiled, for section 11); each lane run's folder (`a`,
  `b-2`, ...) with `junit.xml`, `report.txt` (failures with Gitberth's log), screenshots of failed tests' pages,
  `coverage/` (`server.xml`, `js.xml`, `lifetimes.txt`), `suite.txt` (scenarios, templates, ui or shots),
  `plan-line.txt` (its line of the plan) and `took.txt` (its exit code and seconds). A template smoke's run has
  `templates.json` (each template's result); a UI tests' run `ui.trx` (each test's result), `ui.log` (dotnet test's
  output) and `setup/` (its set-up's junit.xml and report.txt); `tooling/` is the tooling's tests' (`junit.xml`,
  `report.txt`).
- `raw/rerun/`: the failed tests' second run, the same way: `rerun` (scenarios), `rerun-templates`, `rerun-ui`,
  `rerun-shots`; `raw/failed.txt` and `raw/rerun.txt` list them.
- `raw/plan.tsv` (the plan run.sh ran: each lane's scenario groups, then the queue as lane 0) and `raw/plan.txt` (it
  in words).
- `raw/logs/`: `console.log` (everything the run printed), `main.log`, `rerun.log`, `tooling.log`, `stats.tsv`;
  `raw/facts.txt`, `raw/stages.txt`.
- `raw/space.txt`: the disk space figures (section 1's Space rows): what the framework's folders take and the old
  report folders deleted; from Windows, C:'s free space and each virtual disk's size on disk before the run and after
  the clean-up, the trims and the one-time set-up.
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
        for s in ("unit",) + SUITES:
            c = self.counts_of(s)
            if c:
                w(f"- {name_of(s)}: {count_words(s, c, short=True)}; {self.time_of(s, c)}")
            elif s in self.suites:
                w(f"- {name_of(s)}: no results")
        if self.cov:
            a = self.kinds[cov.ALL]
            parts = ", ".join(f"{k} {fmt_pct(pct(self.kinds[k]['covered'], self.kinds[k]['lines']))}" for k in cov.KINDS
                              if self.kinds[k]["lines"])
            unc = a["lines"] - a["covered"]
            w(f"- Coverage: {fmt_pct(pct(a['covered'], a['lines']))} of {a['lines']} lines ({parts}); uncovered {unc}: "
              f"{unc - a['known']} to cover, {a['known']} known")
        else:
            w("- Coverage: none measured")
        if self.regex:
            t = self.regex["totals"]
            w(f"- Regular expressions: lines {fmt_pct(pct(t['covered'], t['lines']))}, branches "
              f"{fmt_pct(pct(t['bc'], t['bt']))}; {t['full']} of {t['patterns']} patterns fully covered"
              + (f", {t['tables']} with tables of cases of their own" if "tables" in t else ""))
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
        names += [f"template `{t}`" for t in self.tpl_real]
        for s in ("ui", "shots", "tooling"):
            names += [f"{KIND[s]} `{t}`" for t in self.other[s]["real"]]
        if names:
            w("- Failed: " + ", ".join(names[:10]) + (f", and {len(names) - 10} more" if len(names) > 10 else ""))
        flaky = self.all_flaky()
        if flaky:
            w("- Flaky (passed on rerun): " + ", ".join(f"{KIND[s]} `{t}`" for s, t in flaky[:10])
              + (f", and {len(flaky) - 10} more" if len(flaky) > 10 else ""))
        if self.facts.get("hub_before") or self.facts.get("hub_after"):
            w(f"- Docker Hub's anonymous pulls left: {self.facts.get('hub_before') or '?'} at the start, "
              f"{self.facts.get('hub_after') or '?'} at the end")
        line = space_line(key_values(os.path.join(self.raw, "space.txt")))
        if line:
            w(line)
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
    text = read(source_file(tree, path))
    if text is None:
        print(f"no such file: {source_file('', path).lstrip('/')} under {tree}", file=sys.stderr)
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
    if argv and argv[0] == "space":
        if len(argv) != 2 or not os.path.isdir(argv[1]):
            print("usage: build_report.py space RUN_DIR", file=sys.stderr)
            return 2
        return refresh_space(argv[1])
    if argv and argv[0] == "failed-ids":
        # For regression.sh: a tests/e2e/out folder's failed scenarios, one per line ("test<TAB><node ID>"), the
        # template smoke's failed templates ("templates<TAB>a,b", or * for all of them again), the UI tests' as dotnet
        # test's filter ("ui<TAB>FullyQualifiedName=...|...", or * for all of them) and the docs' screenshots' for
        # each rig that took them ("shots<TAB><rig><TAB>a,b", - for the set-up steps alone, * for all of them).
        if len(argv) != 2 or not os.path.isdir(argv[1]):
            print("usage: build_report.py failed-ids DIR", file=sys.stderr)
            return 2
        ids, templates, ui, shots = failed_ids(argv[1])
        for tid in ids:
            print(f"test\t{tid}")
        if templates:
            print("templates\t" + ",".join(templates))
        if ui:
            # A test's name without a theory's arguments: dotnet test's FullyQualifiedName.
            names = list(dict.fromkeys(t.split("(", 1)[0] for t in ui))
            print("ui\t" + ("*" if ui == ["*"] else "|".join(f"FullyQualifiedName={t}" for t in names)))
        for rig, names in sorted(shots.items())[:1]:
            print(f"shots\t{rig}\t" + ",".join(names))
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
