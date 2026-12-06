# Regression runs

One command runs the tests with coverage and leaves a report: the unit tests, the end-to-end scenarios in their rigs,
coverage on both sides, every failed scenario run once more to tell flaky from real, and a Markdown report another
Claude instance can act on without opening anything else. Nothing in a run asks an AI anything, and nothing in it
reaches a real GitHub, GitLab, Cloudflare or Docker Hub search: the tests use their stand-ins (tests/e2e/README.md).

## Running it

On Windows, with Docker Desktop running and its WSL integration on for the Ubuntu distro:

```bat
tests\regression\Run-Regression.cmd                              :: everything: the unit tests and every scenario group
tests\regression\Run-Regression.cmd -Quick                       :: the unit tests alone (about 3 minutes)
tests\regression\Run-Regression.cmd -Groups "00 25" -Lanes 2     :: those groups, and the unit tests
tests\regression\Run-Regression.cmd -Groups "40 41" -NoUnit      :: those groups alone
tests\regression\Run-Regression.cmd -Templates                   :: everything, and every template's smoke
tests\regression\Run-Regression.cmd -Down                        :: take every rig down, nothing else
```

A double-click on `Run-Regression.cmd` runs everything, and its window stays open at the end. The options
(`Run-Regression.ps1`, Windows PowerShell 5.1; `Get-Help tests\regression\Run-Regression.ps1 -Detailed` lists them):

| Option | What it does |
|---|---|
| (none) | the unit tests and every scenario group (`run.sh full`), with coverage |
| `-Quick` | the unit tests with coverage, nothing else |
| `-Groups "NN ..."` | those scenario groups (and the unit tests, unless `-NoUnit`); `12+slow` keeps a group's slow tests |
| `-NoUnit` | no unit tests |
| `-Templates` | the template smoke too (every template; many GB of images the first time); `-TemplateList "memos,miniflux"` for some |
| `-Lanes N` | rigs side by side, 1 to 3; by default 3 on a Docker host with 12 CPUs and 24 GB, else 2 |
| `-Target user@host` | a Linux Docker host over SSH instead of Docker Desktop (this PC's ssh, keys and agent; `-Key FILE`), as `tests/e2e/remote.ps1` does; the report is still made here |
| `-Out DIR` | a copy of the report's folder in DIR (a Windows folder, say) |
| `-Keep` | leave the rigs up, and the images the run pulled; by default the run takes them down |
| `-NoRerun` | don't run failed scenarios again |
| `-NoOpen` | don't open report.md at the end |
| `-Distro NAME` | another WSL distro than Ubuntu |

It prints its progress as it goes (each stage, the unit tests' and each lane's output) and ends with the report's
path. Its exit code is 0 only when every test passed (a scenario that failed and then passed on its rerun is flaky,
and counts as passed), 1 when a test failed or results are missing, and 2 when the run couldn't be made. Stopped
(Ctrl-C, or its window closed), it still takes its rigs down and writes the report of what it has, marked as stopped.

How long it takes on a PC with Docker Desktop (14 CPUs and 31 GB for its VM), from nothing (every rig and image made
afresh, as the default teardown leaves it): `-Quick` 3 minutes; `-Groups "00 25" -Lanes 2` 9 minutes, about 6 of
them the unit tests beside the rigs' setup; six short groups on three lanes 10 minutes. The whole suite is about
2.5 hours of scenarios in all, so about an hour on three lanes.

**Lanes.** Each lane is a rig of its own: a Docker engine, Gitberth, the stand-ins, a browser and the apps it deploys.
On that PC three lanes ran the same groups in the same time as two (within 10%) and as steady, using 3 CPU cores and
5 GB typically and at most 13 cores and 8.5 GB (while the three rigs built their images at once): so the default is 3
where Docker has 12 CPUs and 24 GB, else 2. The report gives each run's figures ("Rigs' use").

On a Linux Docker host, the same run without the launcher, from the repo: `sh tests/regression/regression.sh
[--quick] [--groups "00 25"] [--no-unit] [--templates [a,b]] [--lanes N] [--keep] [--no-rerun] [--out DIR]`
(`--help` lists the rest). It needs `python3` and `docker`, and run.sh's needs (tests/e2e/README.md).

## Where everything is

Everything a run reads and writes is in the distro's own filesystem (ext4), never under `/mnt/c`, so it's fast:

- `~/gitberth-regression/tree`: a copy of the tree. A run starts by bringing it up to date with rsync (only the
  files that changed since the last run are copied, deleted ones are deleted; build output and the like stay behind,
  as `.gitignore` has them). It's the only step that reads the Windows tree, and nothing is written there.
- `~/gitberth-regression/cache`: NuGet's packages (the unit tests' restore) and ReportGenerator, kept between runs.
- `~/gitberth-reports/<yyyy-MM-dd_HHmm>/`: each run's report folder, and `~/gitberth-reports/latest`, a link to the
  newest. From Windows: `\\wsl.localhost\Ubuntu\home\<user>\gitberth-reports\<stamp>\report.md`, which the launcher
  prints and opens. Only `-Out` copies a report to Windows. Reports are never committed: test results and coverage
  stay on the machine that made them.
- Docker Desktop's own disk holds the rigs while they run (their engines' volumes, `gitberth-e2e`, `-b`, `-c`) and
  the .NET SDK image. At the end the run takes the rigs down (containers, volumes and networks) and removes the
  images it pulled, unless `-Keep`; the report says what's left (`raw/docker-after.txt`) and how much disk the run's
  folder, the tree's copy and the caches take. A report folder is 230 to 350 MB, most of it the line-by-line HTML
  (`html/`, about 190 MB) and the coverage files: delete old ones from `~/gitberth-reports` when they're no longer
  wanted. The tree's copy is about 40 MB, the caches about 500 MB.

## What a run does

1. The launcher copies the tree into Ubuntu (`sync.sh`; one run at a time: a lock in `~/gitberth-regression`).
2. `regression.sh` takes the .NET SDK image (pinned by its digest, for the unit tests and the rigs' coverage build
   alike), makes the plan (`run.sh plan`) and runs it with coverage (`run.sh run-plan --coverage`): the unit tests
   beside the rigs' setup, then the lanes side by side. Each rig is its own Docker engine (Docker in Docker) with
   Gitberth's coverage build, the stand-ins and a browser (tests/e2e/README.md, "How it works").
3. Each scenario that failed runs once more, alone, on the first rig: one that passes then is **flaky**, one that fails
   again is **real**. The template smoke's failed templates run again the same way. Coverage counts both runs.
4. The merged coverage report: ReportGenerator's line-by-line HTML (`run.sh report`), and `build_report.py`'s report.
5. The rigs come down, the caches are given back to the user (the containers write them as root), and the images the
   run pulled go.

## The report

The run's folder:

- **`report.md`**: everything, for a person or for Claude:
  1. run facts: the date, the tree's version and its newest changed file, the command, the host, the time of each
     stage, the rigs' peak CPU and memory, the disk the run uses;
  2. results: each suite's and each scenario group's passed, failed, flaky and skipped counts and time, the slowest
     tests, and run.sh's own summary;
  3. failures: each with its error, the top of its stack, Gitberth's log during it, its screenshots, and how its rerun
     went;
  4. flaky scenarios;
  5. coverage: lines and branches by kind (C#, UI `.razor`, JS, all counted), by area, and every file with uncovered
     lines; the exclusions in the source;
  6. every uncovered line range with its code, two lines of context on each side, numbered;
  7. the lines known to be unreachable, apart: "known, no action" (below);
  8. the comparison with the previous run in the reports folder: coverage up or down by kind and by file, tests newly
     failing, newly passing and newly flaky;
  9. how to add tests here: where unit, bUnit (`PageRig`) and scenario tests go, how they're named, the stand-ins
     rule, and how to run one group or a filter;
  10. the folder's files.
- **`summary.md`**: one screen: the verdict, the headline numbers and the comparison.
- **`index.html`**: ReportGenerator's line-by-line coverage report (it opens `html/index.html`).
- **`results.json`**: the figures the next run compares with.
- **`raw/`**: the inputs: `main/` (the unit tests' `unit.trx` and `coverage.xml`; each lane run's `junit.xml`,
  `report.txt`, screenshots and `coverage/`), `rerun/`, `logs/` (`console.log` has everything the run printed),
  `facts.txt`, `stages.txt`, and what a rebuild needs (`src/`, `known-uncovered.json`, `exclusions.json`, `tree.json`).

**Handing it to Claude.** The report is made to be read whole: "Read `\\wsl.localhost\Ubuntu\home\<user>\gitberth-reports\latest\report.md`
and write tests for the uncovered lines in Components/Shared", or "fix the real failures in it". It names each file
and line, shows the code, and says where tests go and how to run them; nothing else needs opening. For a large report
(a `-Quick` run lists every line the scenarios would have covered), point at the sections or files to work on.

**Rebuilding it.** `python3 tests/regression/build_report.py ~/gitberth-reports/<stamp>` makes report.md,
summary.md and results.json again from the folder, for example with `--known FILE` (a newer known list), `--previous
DIR` (another run to compare with) or `--no-compare`. It's Python 3's standard library only.

## Known, no action

`tests/coverage/known-uncovered.json` lists the lines no test can reach, each with why: compiler artifacts, loop ends
no path takes, races no test can time, what root on Linux can't fail at. The report lists an uncovered line that
matches an entry under "Known, no action" instead of asking for a test. An entry matches by the line's text (and the
non-blank lines just above it, when the text alone isn't unique in its file), not by its number, so it survives lines
added above it. The report also lists entries that matched nothing (covered now, or changed): update or remove them.
The file stays on the machine that keeps it, as the coverage floors do: `.gitignore` leaves it out, so no coverage
detail is published. Without it, the report lists those lines with the rest.

To add one: `python3 tests/regression/build_report.py known-entry Components/Pages/AppPage.razor 485 "why"` prints
the entry, with as much context as makes it unique; paste it into the file's `entries`. Dead code is deleted instead,
and code that can't run under test at all is excluded where it is (`[ExcludeFromCodeCoverage(Justification = ...)]`, or
JS's `// coverage-exclude-next-line: why`; tests/e2e/README.md, "Coverage").
