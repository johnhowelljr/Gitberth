#!/usr/bin/env python3
"""The end-to-end tooling's own tests, as one suite with results a report can read: the selector's
(tests/e2e/impact_test.py) and the docs' screenshots' stale check's (tests/e2e/shots/stale_test.py). They're Python's
unittest, take seconds, need Python 3.11 (tomllib) and git for some (those skip without it), and touch nothing but
temporary folders.

  tooling.py OUT_DIR [--tree DIR]

It writes OUT_DIR/junit.xml (each test's outcome and time, a failure's message and traceback) and OUT_DIR/report.txt
(a SUMMARY line, then a FAILED block for each failure), and prints unittest's own lines. What keeps the tests from
running (a Python without tomllib, a suite that can't be loaded) is a failed test of its own in both,
tooling.py::load (the suite), so the report counts it as a failure. Exit 0 when every test passed (skipped ones count
as passed), 1 when one failed, 2 when the suites couldn't be loaded. Standard library only.
"""
import os
import sys
import time
import traceback
import unittest
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True  # nothing written into the tree

# The suites: (folder under the tree, file pattern).
SUITES = [("tests/e2e", "impact_test.py"), ("tests/e2e/shots", "stale_test.py")]


class Recorder(unittest.TextTestResult):
    """unittest's own result, which also keeps each test's outcome, time and failure."""

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.records = []
        self._started = {}

    def startTest(self, test):
        self._started[test.id()] = time.monotonic()
        super().startTest(test)

    def _record(self, test, outcome, err=None, reason=""):
        took = time.monotonic() - self._started.get(test.id(), time.monotonic())
        message, text = reason, ""
        if err is not None:
            kind, value, tb = err
            message = f"{kind.__name__}: {value}"
            text = "".join(traceback.format_exception(kind, value, tb))
        self.records.append({"id": test.id(), "outcome": outcome, "seconds": took, "message": message, "text": text})

    def addSuccess(self, test):
        super().addSuccess(test)
        self._record(test, "passed")

    def addFailure(self, test, err):
        super().addFailure(test, err)
        self._record(test, "failed", err)

    def addError(self, test, err):
        super().addError(test, err)
        self._record(test, "failed", err)

    def addSkip(self, test, reason):
        super().addSkip(test, reason)
        self._record(test, "skipped", reason=reason)

    def addExpectedFailure(self, test, err):
        super().addExpectedFailure(test, err)
        self._record(test, "passed")

    def addUnexpectedSuccess(self, test):
        super().addUnexpectedSuccess(test)
        self._record(test, "failed", reason="an expected failure passed")

    def addSubTest(self, test, subtest, err):
        super().addSubTest(test, subtest, err)
        if err is not None:
            self._record(subtest, "failed", err)


def node(test_id):
    """unittest's id (impact_test.TestPlan.test_x, or a subtest's) as a classname and a name for junit.xml."""
    base, _, rest = test_id.partition(" ")
    parts = base.split(".")
    name = parts[-1] + (f" {rest}" if rest else "")
    return ".".join(parts[:-1]), name


def junit(records, path, seconds):
    suite = ET.Element("testsuite", name="tooling", tests=str(len(records)),
                       failures=str(sum(r["outcome"] == "failed" for r in records)),
                       skipped=str(sum(r["outcome"] == "skipped" for r in records)), time=f"{seconds:.3f}")
    for r in records:
        classname, name = node(r["id"])
        case = ET.SubElement(suite, "testcase", classname=classname, name=name, time=f"{r['seconds']:.3f}")
        if r["outcome"] == "failed":
            ET.SubElement(case, "failure", message=r["message"][:2000]).text = r["text"] or r["message"]
        elif r["outcome"] == "skipped":
            ET.SubElement(case, "skipped", message=r["message"][:2000])
    root = ET.Element("testsuites")
    root.append(suite)
    ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)


def main(argv):
    if not argv or argv[0] in ("-h", "--help"):
        print(__doc__.strip())
        return 0 if argv else 2
    out = argv[0]
    tree = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    if "--tree" in argv:
        tree = os.path.abspath(argv[argv.index("--tree") + 1])
    os.makedirs(out, exist_ok=True)
    started = time.monotonic()
    loader = unittest.TestLoader()
    # problems: (what couldn't be loaded, why), each a failed test tooling.py::load (what) in junit.xml and report.txt.
    suite, problems = unittest.TestSuite(), []
    if sys.version_info < (3, 11):
        problems.append(("Python", f"Python {sys.version.split()[0]} has no tomllib: the tooling's tests need Python "
                                   "3.11 or later (regression.sh runs them in a python image when python3 is older)"))
    else:
        for folder, pattern in SUITES:
            start = os.path.join(tree, folder)
            try:
                suite.addTests(loader.discover(start, pattern=pattern, top_level_dir=start))
            except Exception as e:  # noqa: BLE001 - said in the report, and the run fails
                problems.append((f"{folder}/{pattern}", f"{folder}/{pattern} couldn't be loaded: {e}"))
        # A file that doesn't import is a test of unittest's own (_FailedTest): it fails like any other.
    runner = unittest.TextTestRunner(stream=sys.stdout, verbosity=2, buffer=True, resultclass=Recorder)
    result = runner.run(suite)
    seconds = time.monotonic() - started
    ran = len(result.records)
    records = result.records + [{"id": f"tooling.load ({what})", "outcome": "failed", "seconds": 0.0, "message": why,
                                 "text": why} for what, why in problems]
    junit(records, os.path.join(out, "junit.xml"), seconds)
    counts = {k: sum(r["outcome"] == k for r in records) for k in ("passed", "failed", "skipped")}
    summary = ", ".join(f"{n} {k}" for k, n in counts.items() if n) or "no tests ran"
    lines = [f"SUMMARY: {summary} in {seconds:.0f}s"]
    for r in records:
        if r["outcome"] == "failed":
            classname, name = node(r["id"])
            lines.append(f"FAILED: {classname.split('.')[0]}.py::{'::'.join(classname.split('.')[1:] + [name])} (call)")
            lines += ["  " + x for x in (r["text"] or r["message"]).rstrip().splitlines()[-40:]]
    with open(os.path.join(out, "report.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")
    print(lines[0])
    if problems:
        for _, why in problems:
            print(f"[tooling] {why}", file=sys.stderr)
        return 2 if not ran else 1
    return 0 if counts["failed"] == 0 and records else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
