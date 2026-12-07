#!/usr/bin/env python3
"""A regression run's plan: run.sh's plan of the scenario groups (impact.py's tab-separated plan), with what runs after
them added as a shared queue (the plan's lane 0), which each lane takes from when its own groups are done: the
template smoke in shares, the UI tests and the docs' screenshots as tests, the longest first. Then the plan in words.

  plan.py GROUPS_TSV|- --lanes N [--templates all|a,b] [--ui] [--shots all|a,b] [--out FILE] [--root DIR]

GROUPS_TSV is `run.sh plan ... --out FILE`'s file, or - when no scenario group runs (the plan is the queue alone).
--templates: the template smoke (every template, or those), in shares of about TEMPLATE_SHARE minutes by the
templates' weights (tests/e2e/impact.toml), at most two a lane, each with production timings. --ui: the UI tests (run.sh
ui). --shots: the docs' screenshots as tests (every picture, or those). --out: the plan run.sh run-plan runs; the words
go to standard output. Standard library only (Python 3.8+).
"""
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
CATALOG = "src/Gitberth/Templates/catalog"
SMOKE = "-k test_31_template_smoke"

# Minutes, to order the queue and to estimate, as measured on a PC with Docker Desktop (2026-12-06, coverage build): the
# template smoke's own (impact.toml's group 31, every template) is read from the map; a share of it adds a run's reset,
# the smoke's gallery and Postgres server, and the coverage's collection (1.7 min). The UI tests took 10.6 min with
# their set-up; the screenshots' set-up steps 10 min with the run's start, and a picture seconds (more if it waits).
TEMPLATE_SHARE = 7.0
SHARE_OVERHEAD = 2.0
UI_MINUTES = 11.0
SHOTS_SETUP_MINUTES = 10.5
SHOT_MINUTES = 0.15


def toml_table(text, header):
    """name = number lines of a [header] table (a tiny reader: impact.toml's tables of numbers)."""
    out, inside = {}, False
    for line in text.splitlines():
        s = line.split("#", 1)[0].strip()
        if s.startswith("["):
            inside = s == f"[{header}]"
            continue
        m = re.match(r'^"?([A-Za-z0-9_.+-]+)"?\s*=\s*([0-9.]+)\s*$', s) if inside else None
        if m:
            out[m.group(1)] = float(m.group(2))
    return out


def smoke_minutes(text):
    m = re.search(r'^"31"\s*=\s*\{[^}]*minutes\s*=\s*([0-9.]+)', text, re.M)
    return float(m.group(1)) if m else 40.0


def pictures(root):
    """How many pictures the screenshots' suite takes: test_shots.py's tests that aren't set-up steps."""
    with open(os.path.join(root, "tests", "e2e", "shots", "test_shots.py"), encoding="utf-8") as f:
        return len(re.findall(r"^def test_(?!step_)", f.read(), re.M))


def shares(ids, weights, lanes, total):
    """The templates in shares of about TEMPLATE_SHARE minutes each (at most two a lane), heaviest first into the
    lightest share; each share's minutes by its weight."""
    if not ids:
        return []
    all_w = sum(weights.get(t, 1.0) for t in ids) or 1.0
    n = max(1, min(len(ids), 2 * lanes if lanes > 1 else 1, round(total / TEMPLATE_SHARE)))
    bins = [[0.0, []] for _ in range(n)]
    for t in sorted(ids, key=lambda t: (-weights.get(t, 1.0), t)):
        b = min(range(n), key=lambda k: (bins[k][0], k))
        bins[b][0] += weights.get(t, 1.0)
        bins[b][1].append(t)
    return [(sorted(b[1]), total * b[0] / all_w) for b in bins if b[1]]


def main(argv):
    if not argv or argv[0] in ("-h", "--help"):
        print(__doc__.strip())
        return 0 if argv else 2
    groups_tsv, lanes, templates, ui, shots, out, root = argv[0], 1, "", False, "", None, REPO
    i = 1
    while i < len(argv):
        a = argv[i]
        if a in ("--lanes", "--templates", "--shots", "--out", "--root"):
            if i + 1 >= len(argv):
                print(f"plan.py: {a} needs a value", file=sys.stderr)
                return 2
            v = argv[i + 1]
            if a == "--lanes":
                lanes = int(v)
            elif a == "--templates":
                templates = v
            elif a == "--shots":
                shots = v
            elif a == "--out":
                out = v
            else:
                root = v
            i += 2
        elif a == "--ui":
            ui = True
            i += 1
        else:
            print(f"plan.py: unknown option {a}", file=sys.stderr)
            return 2
    if lanes not in (1, 2, 3):
        print("plan.py: --lanes is 1, 2 or 3", file=sys.stderr)
        return 2
    for value, what in ((templates, "--templates"), (shots, "--shots")):
        if value and value != "all" and not re.match(r"^[a-z0-9-]+(,[a-z0-9-]+)*$", value):
            print(f"plan.py: {what} takes all or a,b", file=sys.stderr)
            return 2

    # The scenario groups' plan, as run.sh made it.
    head, lines = [], []
    if groups_tsv != "-":
        with open(groups_tsv, encoding="utf-8") as f:
            for line in f.read().splitlines():
                (head if line.startswith("#") else lines).append(line)
    title = next((h[len("# tier "):] for h in head if h.startswith("# tier ")), "")

    # The queue, longest first.
    queue = []   # (minutes, timings, templates, args, words)
    text = open(os.path.join(root, "tests", "e2e", "impact.toml"), encoding="utf-8").read()
    if templates:
        catalog = sorted(f[:-5] for f in os.listdir(os.path.join(root, CATALOG)) if f.endswith(".yaml"))
        ids = catalog if templates == "all" else [t for t in templates.split(",")]
        unknown = [t for t in ids if t not in catalog]
        if unknown:
            print(f"plan.py: no such template: {', '.join(unknown)} (src/Gitberth/Templates/catalog)", file=sys.stderr)
            return 2
        weights = toml_table(text, "templates.weight")
        every = smoke_minutes(text)
        all_w = sum(weights.get(t, 1.0) for t in catalog) or 1.0
        total = every * sum(weights.get(t, 1.0) for t in ids) / all_w
        for share, minutes in shares(ids, weights, lanes, total):
            queue.append((minutes + SHARE_OVERHEAD, "production", ",".join(share), SMOKE,
                          f"the template smoke: {len(share)} template(s): {', '.join(share)}"))
    if ui:
        queue.append((UI_MINUTES, "test", "-", "@ui", "the UI tests (tests/Gitberth.UiTests), after their set-up"))
    if shots:
        n = pictures(root) if shots == "all" else len(shots.split(","))
        queue.append((SHOTS_SETUP_MINUTES + n * SHOT_MINUTES, "production", "-",
                      "@shots" + ("" if shots == "all" else f" {shots}"),
                      "the docs' screenshots as tests (tests/e2e/shots)" + ("" if shots == "all" else f": {shots}")))
    queue.sort(key=lambda q: -q[0])

    # The lanes: the groups' own (impact.py's estimate for each, from its title line), then, as run.sh run-plan does,
    # one more for each queued run, as many as asked for. Each queued run goes to the lane that's free first.
    own = sorted({int(x.split("\t", 1)[0]) for x in lines})
    estimate = re.search(r"lanes ([0-9.]+(?: \+ [0-9.]+)*) min", title)
    minutes = [float(v) for v in estimate.group(1).split(" + ")] if estimate else []
    loads = {k: (minutes[k - 1] if k - 1 < len(minutes) else 0.0) for k in own}
    extra = len(queue)
    for k in range(1, lanes + 1):
        if extra <= 0:
            break
        if k not in loads:
            loads[k] = 0.0
            extra -= 1
    for q in queue:
        k = min(loads, key=lambda k: (loads[k], k))
        loads[k] += q[0]
    wall = max(loads.values()) if loads else 0.0

    tsv = [f"# tier {title or 'the queue alone'}; queue {len(queue)} run(s); estimate about {wall:.0f} min for the lanes",
           f"# lanes {max([lanes] + own)}"]
    tsv += [h for h in head if not h.startswith("# tier ") and not h.startswith("# lanes ")]
    tsv += lines
    tsv += [f"0\t{q[1]}\t{q[2]}\t{q[3]}" for q in queue]
    if out:
        with open(out, "w", encoding="utf-8", newline="\n") as f:
            f.write("\n".join(tsv) + "\n")
    print(f"the queue, after each lane's own groups ({len(queue)} run(s), longest first; any lane takes the next):")
    for n, q in enumerate(queue, start=1):
        print(f"  {n}. {q[4]} (about {q[0]:.0f} min, {q[1]} timings)")
    if not queue:
        print("  (nothing)")
    print(f"lanes used: {len(loads)}; the groups and the queue: about {wall:.0f} min "
          f"({', '.join(f'lane {k} {v:.0f}' for k, v in sorted(loads.items())) or 'nothing to run'})")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
