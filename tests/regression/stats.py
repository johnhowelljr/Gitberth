#!/usr/bin/env python3
"""Gitberth's test stats page (tests/regression/README.md, "The stats page"): a row of numbers for every full
regression run, kept in a history file on the machine that runs them and published as a Markdown page, with its data,
on a branch of the repo of its own. Python 3's standard library only. Nothing here reaches the network:
publish-stats.sh does the publishing.

  stats.py row RUN_DIR                  the run's row, as JSON
  stats.py add HISTORY RUN_DIR          the run's row into HISTORY (made when it's missing; the same run's row is
                                        replaced)
  stats.py merge HISTORY OTHER          OTHER's rows that HISTORY lacks (OTHER: another history or a published
                                        stats.json; missing or empty is fine)
  stats.py page HISTORY OUT_DIR [--repo-url URL]
                                        OUT_DIR/STATS.md (the page) and OUT_DIR/stats.json (its data)
  stats.py message HISTORY [RUN_DIR]    the commit message for that run's row (the newest by default)
  stats.py missing RUN_DIR              the suites the run had that left no counts in its results.json, on one line
                                        (an empty line when there's none): such a run gets no row

A row is numbers only: when the run started (in UTC), the Gitberth version it tested, how long it took, each suite's
counts and the coverage by kind. No test names, failure messages, file names, host or user names, paths or time zone:
the history on this machine also keeps the run's stamp, mode and verdict, which aren't published.
"""
import datetime
import json
import math
import os
import sys
import tempfile

SCHEMA = 1

# The suites a run can have, in the page's order: results.json's key, the page's name, a short name for the history.
SUITES = [
    ("unit", "Unit tests (xUnit and bUnit)", "unit"),
    ("ui", "UI tests (Playwright for .NET)", "UI"),
    ("tooling", "Tooling tests", "tooling"),
    ("e2e", "End-to-end scenarios", "scenarios"),
    ("templates", "App template smoke", "templates"),
    ("shots", "Screenshot suite", "screenshots"),
]
# results.json's other names for a suite: the scenarios were "e2e" before the report listed every suite.
ALSO = {"e2e": ("scenarios",)}
# Coverage kinds: the row's key, results.json's kind, the page's name.
KINDS = [("all", "All counted", "All counted"), ("csharp", "C#", "C#"), ("ui", "UI", "UI (.razor)"), ("js", "JS", "JS")]
CHART_RUNS = 30   # the charts show the newest runs, up to this many; the table has every one
PUBLISHED = ("started", "when", "seconds", "version", "suites", "tests", "coverage")   # a published row's fields


def fail(message):
    print(f"stats.py: {message}", file=sys.stderr)
    sys.exit(2)


def read_json(path, default=None):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return default


def write_json(path, data):
    """Written whole or not at all."""
    folder = os.path.dirname(os.path.abspath(path))
    os.makedirs(folder, exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=folder, prefix=".stats-", suffix=".json")
    with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as f:
        json.dump(data, f, indent=1, ensure_ascii=False)
        f.write("\n")
    os.replace(tmp, path)


def num(value):
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def facts_of(run):
    facts = {}
    try:
        with open(os.path.join(run, "raw", "facts.txt"), encoding="utf-8") as f:
            for line in f:
                key, sep, value = line.rstrip("\n").partition("=")
                if sep:
                    facts[key] = value
    except OSError:
        pass
    return facts


def counts(c):
    """A suite's counts. Passed includes the flaky (they passed on their second try); anything that's none of passed,
    failed or skipped (an error) counts as failed."""
    total = num(c.get("total")) or 0
    flaky = num(c.get("flaky")) or 0
    passed = (num(c.get("passed")) or 0) + flaky
    skipped = num(c.get("skipped")) or 0
    failed = num(c.get("failed")) or 0
    failed += max(0, total - passed - skipped - failed)
    seconds = c.get("seconds")
    lanes = [v for v in c["lanes"].values() if isinstance(v, (int, float))] if isinstance(c.get("lanes"), dict) else []
    if lanes:
        seconds = max(lanes)   # its runs went side by side on the lanes: it took as long as its longest lane
    return {"total": passed + failed + skipped, "passed": passed, "failed": failed, "skipped": skipped,
            "flaky": flaky, "seconds": round(seconds) if isinstance(seconds, (int, float)) else None}


def suites_of(results):
    listed = results.get("suites") if isinstance(results.get("suites"), dict) else {}
    out, seen = [], set()
    for key, name, short in SUITES:
        names = (key,) + ALSO.get(key, ())
        c = next((listed[k] for k in names if k in listed), None) or next((results[k] for k in names if k in results), None)
        if isinstance(c, dict) and "total" in c:
            out.append(dict(key=key, name=name, short=short, **counts(c)))
            seen.update(names)
    for key, c in listed.items():   # one this script doesn't know yet: under results.json's own name for it
        if key not in seen and isinstance(c, dict) and "total" in c:
            name = str(c.get("name") or key)
            out.append(dict(key=key, name=name, short=name, **counts(c)))
    return out


def missing_suites(run):
    """The suites the run had (facts.txt's suites=, results.json's suites) that left no counts, by their short names."""
    results = read_json(os.path.join(run, "results.json"))
    if not isinstance(results, dict):
        return []
    listed = results.get("suites") if isinstance(results.get("suites"), dict) else {}
    had = (facts_of(run).get("suites") or "").split() + list(listed)
    seen, out = set(), []
    for s in had:
        key, short = next(((k, sh) for k, _, sh in SUITES if s == k or s in ALSO.get(k, ())), (s, s))
        if key in seen:
            continue
        seen.add(key)
        names = (key,) + ALSO.get(key, ())
        c = next((listed[k] for k in names if k in listed), None) or next((results[k] for k in names if k in results), None)
        if not (isinstance(c, dict) and "total" in c):
            out.append(short)
    return out


def pct(part, whole):
    return round(100.0 * part / whole, 2) if whole else None


def coverage_of(results):
    kinds = (results.get("coverage") or {}).get("kinds") or {}
    every = kinds.get("All counted") or {}
    lines = num(every.get("lines")) or 0
    if not lines:
        return None
    out = {}
    for key, kind, _ in KINDS:
        k = kinds.get(kind) or {}
        out[key] = pct(num(k.get("covered")) or 0, num(k.get("lines")) or 0)
    out["branches"] = pct(num(every.get("bc")) or 0, num(every.get("bt")) or 0)
    out["lines"] = lines
    out["covered"] = num(every.get("covered")) or 0
    # The regular expressions: the generator's code, measured on its own (not in All counted). Counts only.
    rx = (results.get("coverage") or {}).get("regex") or {}
    if num(rx.get("lines")):
        out["regex"] = pct(num(rx.get("covered")) or 0, num(rx.get("lines")))
        out["regex_branches"] = pct(num(rx.get("bc")) or 0, num(rx.get("bt")) or 0)
        out["regex_patterns"] = num(rx.get("patterns")) or 0
        out["regex_full"] = num(rx.get("full")) or 0
        if num(rx.get("tables")) is not None:
            out["regex_tables"] = num(rx.get("tables"))
    return out


def utc(epoch):
    return datetime.datetime.fromtimestamp(epoch, datetime.timezone.utc)


def row_of(run):
    results = read_json(os.path.join(run, "results.json"))
    if not isinstance(results, dict):
        fail(f"{run} has no results.json: the run didn't get as far as its report")
    facts = facts_of(run)
    tree = read_json(os.path.join(run, "raw", "tree.json"), {}) or {}
    started, ended = num(facts.get("started")), num(facts.get("ended"))
    suites = suites_of(results)
    if not suites:
        fail(f"{run}: its results.json has no suite's counts")
    gone = missing_suites(run)
    if gone:
        fail(f"{run}: some of its suites left no results ({', '.join(gone)}): it isn't a whole run")
    return {
        "id": str(results.get("stamp") or os.path.basename(os.path.normpath(run))),
        "started": started,
        "when": utc(started).strftime("%Y-%m-%d %H:%M") if started else None,
        "seconds": ended - started if started and ended and ended >= started else None,
        "version": tree.get("version"),
        "mode": facts.get("mode"),
        "scope": results.get("scope"),
        "verdict": results.get("verdict"),
        "suites": suites,
        "tests": {k: sum(s[k] for s in suites) for k in ("total", "passed", "failed", "skipped", "flaky")},
        "coverage": coverage_of(results),
    }


# -- the history: {"schema": 1, "runs": [rows, newest first]}

def key_of(row):
    return str(row.get("started") or row.get("id"))


def load(path):
    data = read_json(path)
    runs = data.get("runs") if isinstance(data, dict) else None
    if runs is None and os.path.exists(path) and os.path.getsize(path) > 0:
        fail(f"{path} isn't a stats history (no runs in it)")
    return [r for r in (runs or []) if isinstance(r, dict) and r.get("suites")]


def ordered(runs):
    return sorted(runs, key=lambda r: (r.get("started") or 0, r.get("id") or ""), reverse=True)


def save(path, runs):
    write_json(path, {"schema": SCHEMA, "runs": ordered(runs)})


def add(path, run):
    new = row_of(run)
    runs = [r for r in load(path) if key_of(r) != key_of(new)] + [new]
    save(path, runs)
    print(f"stats: the run of {new.get('when') or new['id']} UTC is in the history ({len(runs)} run(s))")


def merge(path, other):
    mine = load(path)
    keys = {key_of(r) for r in mine}
    theirs = load(other) if os.path.exists(other) and os.path.getsize(other) > 0 else []
    extra = [r for r in theirs if key_of(r) not in keys]
    if extra or not os.path.exists(path):
        save(path, mine + extra)
    print(f"stats: {len(extra)} run(s) added from {os.path.basename(other)}" if extra else "stats: nothing to add")


# -- the page

def thousands(n):
    return "-" if n is None else f"{n:,}"


def percent(p):
    return "-" if p is None else f"{p:.2f}%"


def took(seconds):
    if seconds is None:
        return "-"
    seconds = int(seconds)
    if seconds < 60:
        return f"{seconds} s"
    mins = round(seconds / 60)
    if mins < 60:
        return f"{mins} min"
    return f"{mins // 60} h" + (f" {mins % 60} min" if mins % 60 else "")


def nice_top(value):
    """The axis's top for bars: the next round number above the highest bar, with a little room."""
    if value <= 0:
        return 1
    power = 10 ** math.floor(math.log10(value))
    for step in (1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10):
        if step * power >= value * 1.05:
            return step * power
    return 10 * power


def suites_text(suites):
    keys = {s["key"] for s in suites}
    if all(key in keys for key, _, _ in SUITES):
        known = {key for key, _, _ in SUITES}
        return ", ".join(["every suite"] + [s["short"] for s in suites if s["key"] not in known])
    return ", ".join(s["short"] for s in suites)


def cell(text):
    return str(text).replace("|", "\\|").replace("\n", " ")


def label(row, with_time):
    started = row.get("started")
    if not started:
        return row.get("id", "?")
    t = utc(started)
    text = f"{t:%b} {t.day}"
    return f"{text} {t:%H:%M}" if with_time else text


def chart(title, axis, kind, labels, values, low, high):
    names = ", ".join(json.dumps(x) for x in labels)
    numbers = ", ".join(f"{v:g}" for v in values)
    return ["```mermaid", "xychart-beta", f"    title {json.dumps(title)}", f"    x-axis [{names}]",
            f"    y-axis {json.dumps(axis)} {low:g} --> {high:g}", f"    {kind} [{numbers}]", "```", ""]


def charts(runs):
    shown = list(reversed(runs[:CHART_RUNS]))   # oldest first, left to right
    if len(shown) < 2:
        return ["The charts start with the second full run.", ""]
    days = [label(r, False) for r in shown]
    labels = [label(r, len(set(days)) < len(days)) for r in shown]
    out = []
    covered = [(i, r["coverage"]["all"]) for i, r in enumerate(shown) if r.get("coverage") and r["coverage"].get("all") is not None]
    if len(covered) >= 2:
        values = [v for _, v in covered]
        low = max(0, math.floor(min(values) - 0.5))
        out += chart("Line coverage, all counted (%)", "Percent", "line", [labels[i] for i, _ in covered], values, low, 100)
    rx = [(i, r["coverage"]["regex"]) for i, r in enumerate(shown) if (r.get("coverage") or {}).get("regex") is not None]
    if len(rx) >= 2:
        values = [v for _, v in rx]
        low = max(0, math.floor(min(values) - 0.5))
        out += chart("Line coverage, regular expressions (%)", "Percent", "line", [labels[i] for i, _ in rx], values, low, 100)
    totals =[r["tests"]["total"] for r in shown]
    out += chart("Tests run", "Tests", "bar", labels, totals, 0, nice_top(max(totals)))
    failed = [r["tests"]["failed"] for r in shown]
    out += chart("Tests failed", "Tests", "bar", labels, failed, 0, max(5, nice_top(max(failed))))
    if len(runs) > CHART_RUNS:
        out += [f"The charts show the newest {CHART_RUNS} runs; the table below has all {len(runs)}.", ""]
    return out


def verdict_text(row):
    failed = row["tests"]["failed"]
    return "**all passed**" if not failed else f"**{failed:,} failed**"


def page(runs, repo_url):
    out = []
    w = out.append
    w("# Gitberth test stats")
    w("")
    name = f"[Gitberth]({repo_url})" if repo_url else "Gitberth"
    w(f"Every full regression run of {name}, with coverage, on the maintainer's own machine: how many tests each suite "
      "ran, passed, failed and skipped, and how much of the code they covered. Each run adds its row when it ends; "
      "the data is in [stats.json](stats.json).")
    w("")
    if not runs:
        w("No full run yet.")
        return "\n".join(out) + "\n"
    last = runs[0]
    t = last["tests"]
    w("## Latest run")
    w("")
    bits = [f"**{last.get('when') or last.get('id')} UTC**"]
    if last.get("version"):
        bits.append(f"Gitberth {last['version']}")
    bits.append(f"took {took(last.get('seconds'))}")
    bits.append(verdict_text(last))
    w(" · ".join(bits))
    w("")
    w("| Suite | Tests | Passed | Failed | Skipped | Time |")
    w("|---|--:|--:|--:|--:|--:|")
    for s in last["suites"]:
        w(f"| {cell(s['name'])} | {thousands(s['total'])} | {thousands(s['passed'])} | {thousands(s['failed'])} | "
          f"{thousands(s['skipped'])} | {took(s.get('seconds'))} |")
    if len(last["suites"]) > 1:
        w(f"| **All** | **{thousands(t['total'])}** | **{thousands(t['passed'])}** | **{thousands(t['failed'])}** | "
          f"{thousands(t['skipped'])} | {took(last.get('seconds'))} |")
    w("")
    if t["flaky"]:
        w(f"Passed includes {t['flaky']:,} flaky test(s): they failed once and passed on their second try.")
        w("")
    c = last.get("coverage")
    if c:
        w("| Coverage | Lines covered |")
        w("|---|--:|")
        for key, _, kind in KINDS:
            if c.get(key) is not None:
                w(f"| {'**' + kind + '**' if key == 'all' else kind} | {'**' + percent(c[key]) + '**' if key == 'all' else percent(c[key])} |")
        if c.get("branches") is not None:
            w(f"| Branches (all counted) | {percent(c['branches'])} |")
        if c.get("regex") is not None:
            w(f"| Regular expressions | {percent(c['regex'])} |")
            w(f"| Regular expressions, branches | {percent(c.get('regex_branches'))} |")
        w("")
        w(f"Lines: {thousands(c['covered'])} of {thousands(c['lines'])} covered. All counted is Gitberth's hand-written "
          "C#, its UI components and its own JavaScript; generated code isn't counted.")
        if c.get("regex") is not None:
            w(f"The regular expressions are measured on their own: each of Gitberth's {thousands(c.get('regex_patterns') or 0)} "
              f"patterns is compiled by .NET into code of its own, and that code shows which parts of the pattern the tests "
              f"took. {thousands(c.get('regex_full') or 0)} of them are fully covered"
              + (f"; {thousands(c['regex_tables'])} have tables of cases of their own, which test the pattern itself."
                 if c.get("regex_tables") is not None else "."))
        w("")
    w("## Over time")
    w("")
    out += charts(runs)
    w("## Every full run")
    w("")
    w("Newest first.")
    w("")
    w("| When (UTC) | Version | Tests | Passed | Failed | Flaky | Skipped | Coverage | C# | UI | JS | Branches | Regex | Took | Suites |")
    w("|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|---|")
    for r in runs:
        t = r["tests"]
        c = r.get("coverage") or {}
        w(f"| {cell(r.get('when') or r.get('id') or '-')} | {cell(r.get('version') or '-')} | {thousands(t['total'])} | {thousands(t['passed'])} | "
          f"{thousands(t['failed'])} | {thousands(t['flaky'])} | {thousands(t['skipped'])} | {percent(c.get('all'))} | "
          f"{percent(c.get('csharp'))} | {percent(c.get('ui'))} | {percent(c.get('js'))} | {percent(c.get('branches'))} | "
          f"{percent(c.get('regex'))} | {took(r.get('seconds'))} | {cell(suites_text(r['suites']))} |")
    w("")
    w("Numbers only: each run's failures, and the lines it didn't cover, are in its own report, which stays on the "
      "machine that ran it.")
    return "\n".join(out) + "\n"


def write_page(path, out_dir, repo_url):
    runs = ordered(load(path))
    os.makedirs(out_dir, exist_ok=True)
    with open(os.path.join(out_dir, "STATS.md"), "w", encoding="utf-8", newline="\n") as f:
        f.write(page(runs, repo_url))
    # Only what the page shows: the rows' published fields, newest first. Rebuilt from the same history, the files come
    # out the same.
    rows = [{k: r[k] for k in PUBLISHED if k in r} for r in runs]
    write_json(os.path.join(out_dir, "stats.json"), {"schema": SCHEMA, "runs": rows})
    print(f"stats: the page has {len(runs)} run(s): {os.path.join(out_dir, 'STATS.md')}")


def message(path, run):
    runs = ordered(load(path))
    wanted = key_of(row_of(run)) if run else None
    row = next((r for r in runs if not wanted or key_of(r) == wanted), None)
    if row is None:
        fail(f"the run in {run} isn't in {path}" if run else f"{path} has no run")
    t = row["tests"]
    text = f"Full regression {row.get('when') or row.get('id')} UTC: {t['passed']:,} of {t['total']:,} passed"
    if t["failed"]:
        text += f", {t['failed']:,} failed"
    c = row.get("coverage") or {}
    if c.get("all") is not None:
        text += f", {c['all']:.2f}% covered"
    print(text)


def main(argv):
    if len(argv) < 2 or argv[1] in ("-h", "--help", "help"):
        print(__doc__.strip())
        return 0 if len(argv) >= 2 else 2
    what, rest = argv[1], argv[2:]
    if what == "row" and len(rest) == 1:
        print(json.dumps(row_of(rest[0]), indent=1, ensure_ascii=False))
    elif what == "add" and len(rest) == 2:
        add(rest[0], rest[1])
    elif what == "merge" and len(rest) == 2:
        merge(rest[0], rest[1])
    elif what == "page" and len(rest) in (2, 4) and (len(rest) == 2 or rest[2] == "--repo-url"):
        write_page(rest[0], rest[1], rest[3] if len(rest) == 4 else None)
    elif what == "message" and len(rest) in (1, 2):
        message(rest[0], rest[1] if len(rest) == 2 else None)
    elif what == "missing" and len(rest) == 1:
        print(", ".join(missing_suites(rest[0])))
    else:
        fail(f"wrong use: {' '.join(argv[1:])} (stats.py --help)")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
