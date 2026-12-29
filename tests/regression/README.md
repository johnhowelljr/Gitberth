# Regression runs

One command runs every test the repo has, with coverage, and leaves a report: the unit tests, the end-to-end
scenarios in their rigs, every template's smoke, the UI tests, the docs' screenshots as tests and the end-to-end
tooling's own tests; every failed test run once more to tell flaky from real; and a Markdown report another Claude
instance can act on without opening anything else. Nothing in a run asks an AI anything, and nothing in it reaches a
real GitHub, GitLab, Cloudflare or Docker Hub search: the tests use their stand-ins (tests/e2e/README.md). Only image
pulls go out, anonymously.

## Running it

On Windows, with Docker Desktop running and its WSL integration on for the Ubuntu distro:

```bat
tests\regression\Run-Regression.cmd                              :: everything (about 75 minutes)
tests\regression\Run-Regression.cmd -Plan                        :: what everything would run, and the estimate; runs nothing
tests\regression\Run-Regression.cmd -Skip templates,shots        :: everything but those suites (about 55 minutes)
tests\regression\Run-Regression.cmd -Quick                       :: the unit tests alone (about 3 minutes)
tests\regression\Run-Regression.cmd -Groups "00 25" -Lanes 2     :: those groups, and the unit tests
tests\regression\Run-Regression.cmd -Groups "40 41" -NoUnit      :: those groups alone
tests\regression\Run-Regression.cmd -Groups "00" -Ui -Tooling -TemplateList "it-tools,memos" -ShotList "dashboard"
                                                                 :: a little of every suite (about 20 minutes)
tests\regression\Run-Regression.cmd -Down                        :: take every rig down, nothing else
tests\regression\Run-Regression.cmd -Clean                       :: everything of the framework's in Docker removed, old reports deleted, the space given back
tests\regression\Run-Regression.cmd -Clean -All                  :: that, and the caches, the tree's copy and every report but the newest
```

A double-click on `Run-Regression.cmd` runs everything, and its window stays open at the end. The options
(`Run-Regression.ps1`, Windows PowerShell 5.1; `Get-Help tests\regression\Run-Regression.ps1 -Detailed` lists them):

| Option | What it does |
|---|---|
| (none) | every suite, with coverage: the unit tests, every scenario group, the template smoke (every template), the UI tests, the docs' screenshots and the tooling's tests |
| `-Skip a,b` | leave suites out: `unit`, `scenarios`, `templates`, `ui`, `shots`, `tooling` |
| `-Quick` | the unit tests with coverage, nothing else |
| `-Groups "NN ..."` | those scenario groups only (and the unit tests, unless `-NoUnit`); `12+slow` keeps a group's slow tests, `31` is the template smoke; add other suites with the options below |
| `-NoUnit` | no unit tests (`-Skip unit`) |
| `-Templates` | with `-Groups`: the template smoke too (every template; many GB of images, pulled again each run) |
| `-TemplateList "a,b"` | the template smoke for those templates only |
| `-Ui` | with `-Groups`: the UI tests too |
| `-Shots` | with `-Groups`: the docs' screenshots too, every picture |
| `-ShotList "a,b"` | the docs' screenshots for those pictures only (with every set-up step) |
| `-Tooling` | with `-Groups`: the tooling's tests too |
| `-Plan` | say what the run would do (the suites, each lane's groups, the queue after them, the estimate) and run nothing |
| `-Lanes N` | rigs side by side, 1 to 3; by default 3 on a Docker host with 12 CPUs and 24 GB, else 2 |
| `-Target user@host` | a Linux Docker host over SSH instead of Docker Desktop (this PC's ssh, keys and agent; `-Key FILE`), as `tests/e2e/remote.ps1` does; the report is still made here |
| `-Reports DIR` | where the report folders go, as the distro sees it (default `~/gitberth-reports`); with `-Clean`, the folder whose old reports go |
| `-KeepReports N` | how many report folders stay, the newest (5): at the end of a run (not with `-Keep`) and in `-Clean` the older ones are deleted ("Disk space", below) |
| `-Out DIR` | a copy of the report's folder in DIR (a Windows folder, say) |
| `-Keep` | leave the rigs up, and the images the run pulled; by default the run takes them down. Nothing is given back then: no report folder deleted, no disk trimmed |
| `-KeepCache` | keep the cache for the next run, which then starts sooner: each rig's engine keeps its images and build cache, and the framework's images stay ("Disk space", "The cache", below). By default nothing stays: at the end the rigs' engines go whole, and the images this run pulled |
| `-CacheGB N` | `-KeepCache`, and the most the rigs' kept engines may take in all, in GB as Windows counts them (60): each may take a third, and one over its share goes whole |
| `-NoRerun` | don't run failed tests again |
| `-NoOpen` | don't open report.md at the end |
| `-NoPublish` | leave the stats page alone: a full run puts its numbers there when it ends ("The stats page", below) |
| `-PublishStats STAMP` | no run: that finished full run onto the stats page again, by its folder's name or its path |
| `-Clean` | no run: everything of the framework's in Docker Desktop removed, the report folders but the newest `-KeepReports` deleted, the space given back to Windows, with the one-time set-up the first time and a new disk for Docker Desktop when its filesystem's records take 4 GB or more, each after asking ("Disk space", below); it refuses while a run goes |
| `-All` | with `-Clean`: the caches and the tree's copy go too, and every report folder but the newest |
| `-Distro NAME` | another WSL distro than Ubuntu |

It prints its progress as it goes (each stage, the unit tests' and each lane's output) and ends with the report's
path. Its exit code is 0 only when every test passed (a test that failed and then passed on its rerun is flaky, and
counts as passed), 1 when a test failed or results are missing, and 2 when the run couldn't be made. Stopped (Ctrl-C,
or its window closed), it still takes its rigs down and writes the report of what it has, marked as stopped.

How long it takes on a PC with Docker Desktop (14 CPUs and 31 GB for its VM), from nothing (every rig and image made
afresh, as the default teardown leaves it): the rigs' start about 6 minutes, with the unit tests (3 minutes) beside
it; the scenario groups 31 to 40 minutes a lane on 3 lanes (the unit tests and every group took 47 minutes in all);
the UI tests 11 minutes with their set-up; the docs' screenshots 10 minutes of set-up steps, then seconds a picture
(about 17 minutes for all 44); the template smoke about half a minute a small template (it-tools, memos; the big
ones, such as nextcloud or jellyfin, take longer), and under 2 minutes a share for its fresh Gitberth; the tooling's
tests 3 seconds; a rerun of failed UI tests about 5 minutes, with their set-up. From those, a whole run takes about
75 minutes on 3 lanes, and about 55 without the template smoke and the screenshots (an estimate: a whole run hasn't
been timed yet). `-Plan`'s figure is longer, about 90 minutes: its minutes for the scenario groups are
`impact.toml`'s, which came out about 1.5 times what the lanes took. After a run with `-KeepCache` ("The cache",
below) the rigs start sooner, in about 20 seconds each, and pull only what changed, through Docker Hub's mirror
(below).

**Lanes.** Each lane is a rig of its own: a Docker engine, Gitberth, the stand-ins, a browser and the apps it deploys.
On that PC three lanes ran the same groups in the same time as two (within 10%) and as steady, using 3 CPU cores and
5 GB typically and at most 13 cores and 8.5 GB (while the three rigs built their images at once): so the default is 3
where Docker has 12 CPUs and 24 GB, else 2. The report gives each run's figures ("Rigs' use").

**The queue.** The scenario groups are split over the lanes first (`run.sh plan`); what runs after them is a queue
(`plan.py`), the longest first, which each lane takes from as soon as its own groups are done: the docs' screenshots,
the UI tests, and the template smoke in shares of about seven minutes (by the templates' weights in
`tests/e2e/impact.toml`), at most two shares a lane. So a lane that finishes early takes more, and the run ends
about when its busiest lane does. A lane runs one thing at a time: each queued run starts from a fresh Gitberth in its
rig (the screenshots remake the rig's network as the docs' example LAN, and the next run there makes it again).

**Docker Hub.** Its anonymous pulls are limited per address (100 an hour when this was written), and a whole run pulls
far more than that: every template's images, the scenarios' apps and three rigs' base images. So the rigs' engines
pull Docker Hub's images through Google's mirror of it (`E2E_DIND_ARGS=--registry-mirror=https://mirror.gcr.io`),
which doesn't count; the report says how many of Docker Hub's pulls were left at the start and at the end. Gitberth
itself still reads some images' details from Docker Hub's registry (before an install pulls them, and for update
checks), which counts a little. To pull from Docker Hub itself, set `E2E_DIND_ARGS=` (empty) in the distro.

On a Linux Docker host, the same run without the launcher, from the repo: `sh tests/regression/regression.sh
[--quick] [--groups "00 25"] [--skip a,b] [--no-unit] [--templates [a,b]] [--ui] [--shots [a,b]] [--tooling]
[--plan] [--lanes N] [--keep] [--no-rerun] [--reports DIR] [--keep-reports N] [--out DIR]` (`--help` lists the
rest). It needs `python3`, `curl` and `docker`, and run.sh's needs (tests/e2e/README.md). There, `sh
tests/regression/space.sh clean [--all]` is `-Clean` without the Windows part ("Disk space", below).

## Where everything is

Everything a run reads and writes is in the distro's own filesystem (ext4), never under `/mnt/c`, so it's fast:

- `~/gitberth-regression/tree`: a copy of the tree. A run starts by bringing it up to date with rsync (only the
  files that changed since the last run are copied, deleted ones are deleted; build output and the like stay behind,
  as `.gitignore` has them). It's the only step that reads the Windows tree, and nothing is written there.
- `~/gitberth-regression/cache`: NuGet's packages (the unit tests' and the UI tests' restore) and ReportGenerator,
  kept between runs.
- `~/gitberth-regression/sync.sh` and `space.sh`: the launcher's copies, which it runs from there; `space-setup.txt`:
  how the one-time set-up went; `clean-space.txt`: the last `-Clean`'s figures.
- `~/gitberth-reports/<yyyy-MM-dd_HHmm>/`: each run's report folder, and `~/gitberth-reports/latest`, a link to the
  newest. From Windows: `\\wsl.localhost\Ubuntu\home\<user>\gitberth-reports\<stamp>\report.md`, which the launcher
  prints and opens. Only `-Out` copies a report to Windows. Reports are never committed: a run's details stay on the
  machine that made it, and only a full run's summary numbers are published, on the stats page (below). The newest 5
  stay: a run deletes the older ones at its end (`-KeepReports`).
- Docker Desktop's own disk holds the rigs while they run (their engines' volumes, `gitberth-e2e`, `-b`, `-c`, with
  the images the scenarios and the templates pull inside them), the .NET SDK image and Playwright's .NET image
  (`mcr.microsoft.com/playwright/dotnet`, for the UI tests). At the end the run takes the rigs down whole (containers,
  volumes and networks) and removes the images it pulled, unless `-Keep`; with `-KeepCache` each engine's volume stays,
  emptied of all but its images and build cache (the cache, below), and so do the images. The report says what's left
  (`raw/docker-after.txt`) and how much disk the run's folder, the tree's copy and the caches take. A report folder is
  230 to 350 MB, most of it the line-by-line HTML (`html/`, about 190 MB) and the coverage files (one with the UI
  tests, the screenshots and templates is nearer 400 MB). The tree's copy is about 40 MB, the caches about 1.3 GB
  (785 MB of it Playwright's NuGet package, which the UI tests restore).

## Disk space

A run's data lives in two virtual disks, files on C: (in `%LOCALAPPDATA%`): Ubuntu's (`ext4.vhdx`: the tree's copy,
the caches, the reports) and Docker Desktop's (`Docker\wsl\disk\docker_data.vhdx`: the images, and the rigs while
they run). Such a file grows as the disk inside fills, and by itself never shrinks: what a run deletes is free again
inside it, for the next run, but Windows doesn't get it back. A whole run pulls many GB (every template's images), so
Docker Desktop's file would stay at the biggest a run ever made it.

So at the end of each run (not with `-Keep`), besides what it took down in Docker (all of it):

- the report folders but the newest 5 are deleted (`-KeepReports N`: N stay). Never the run's own, never the one
  `latest` points to, never an `-Out` copy, and nothing else in the reports folder: only `<yyyy-MM-dd_HHmm>` folders
  with a `raw/` in them.
- Both disks are trimmed (`fstrim`, run as each distro's own root, which needs no rights on Windows): what was deleted
  in them goes back to Windows at once, as they're sparse (the one-time set-up, below).
- The window, `summary.md` and report.md's run facts say what was given back and what's left: C:'s free space before
  the run and after the clean-up, each disk's size on disk (what the file takes on C:) and how much it holds, the
  report folders and the caches. `raw/space.txt` has the figures.

**The cache.** A run keeps nothing in Docker by default. With `-KeepCache`, what a next run would pull and build again
stays: each rig's own engine keeps its images and build cache (its volume, `gitberth-e2e`, `-b` or `-c`, emptied of
the run's containers, volumes and networks; `run.sh down --keep-images`), and the framework's images on Docker Desktop
stay too (the .NET SDK, Playwright's, python and docker:29-dind). That's about 13 GB a rig after a whole run. The next
run's rigs start from them: their pulls only check for newer layers, each build in a rig checks its base images for
newer ones (`--pull`, as a new engine would pull them), and Gitberth's build only redoes what changed. Each rig's
engine may keep a third of `-CacheGB` (60 GB in all by default, as Windows counts them); one over its share, or one
whose engine didn't answer at the end (what it keeps can't be counted), goes whole, and the next run on that rig
starts afresh. A run stopped part-way takes its rigs down whole, the cache in them too, and so does a run without
`-KeepCache`, on the rigs it uses; the framework's images an earlier run kept stay then. `-Clean` removes all of it
any time. The window, `summary.md` and the report's Space rows say what a run keeps.

**The one-time set-up.** Once per PC, while a disk isn't sparse yet, it must be compacted (what's free in it now goes
back to Windows) and made sparse (what's freed later goes back at each trim): Ubuntu's with WSL's own `wsl --manage
Ubuntu --compact` and `--set-sparse true` (WSL says sparse disks are experimental still), Docker Desktop's with the
same two Windows calls on its file (`CompactVirtualDisk` and `FSCTL_SET_SPARSE`). Both files must be closed for it, so
it stops Docker Desktop (`docker desktop stop`) and WSL (`wsl --shutdown`), which closes everything else open in them:
terminals and editors on Ubuntu, anything running in it, a build or a pull. So a run never does it (nobody is there
to ask, and other work may be open beside it): while it's to do, the window, `summary.md` and the report say it's
pending. `Run-Regression.cmd -Clean` does it, after asking: it says what's open now (each WSL session and docker
command Windows shows, but Docker Desktop's own) and waits for a `y`; in a window that takes no input it doesn't ask,
and doesn't do it. It goes ahead only when it's safe, checked again after the answer: no regression run going (its
lock), no WSL distro running but Ubuntu and Docker Desktop's own, no container and no volume in Docker Desktop but the
framework's (none of them running), Docker Desktop's Kubernetes off, WSL 3.0.2 or later (`wsl --update`) and Docker
Desktop 4.37 or later (its `docker desktop` commands); otherwise it says why it waited. Then it stops them, does both
disks, starts Docker Desktop again and waits until `docker info` answers in Ubuntu before it goes on: half a minute on
the PC above. Leave its window open meanwhile; if it's closed anyway, a hidden watchdog the set-up started first
(a PowerShell of its own, waiting on the set-up's lock) starts Docker Desktop again, and the next launch of the
launcher counts the set-up as failed (the next `-Clean` asks again). If Docker Desktop doesn't come back with its disk
sparse, the disk is made whole again (not sparse) and Docker Desktop started once more. While it runs, another
launcher window refuses to start. No administrator rights: the files are the user's own, and Docker Desktop's CLI
stops and starts it as the user.

**A new disk for Docker Desktop.** A trim gives back what's free in a disk, but not what its filesystem keeps for its
own records, and a whole run leaves a lot of those on Docker Desktop's disk: its 1 TB ext4 has 16 GB of inode tables,
the rigs unpack millions of files that are written in them all over the disk, and no trim frees an inode table (nor
can a compaction; Windows refuses one on a sparse disk anyway). After the first whole run on the PC below, Docker
Desktop's disk took 14.2 GB on C: while Docker held nothing (its 1.4 GB was Docker Desktop's own ISO cache). Only a new
disk gives that back, and Docker Desktop makes one as it starts when its file isn't there (what its own Troubleshoot >
Clean / Purge data does). So when the disk takes at least 4 GB more on C: than it holds, a run's end says how much
`-Clean` would give back, and `-Clean` offers it, after its own removals: it says why, what stopping closes, and waits
for a `y`, as the set-up does. It goes ahead only when the set-up's checks pass and, besides, Docker holds nothing at
all (no container, image, volume, network of its own, build cache or swarm, the framework's included) and the disk's data
folder holds next to nothing (under 64 MB: something else lives there otherwise, such as a synchronized file share's
copy). Then it stops Docker Desktop and WSL, moves the disk's file aside (`docker_data.vhdx.gitberth-old`), starts
Docker Desktop, which makes a new disk, and deletes the old file once `docker info` answers on the new one; if Docker
Desktop doesn't come back with a new disk, the old one is put back. The new disk isn't sparse, so the one-time set-up
follows at once (a second stop). A window closed midway: the set-up's watchdog starts Docker Desktop again, and the
next launch deletes the old file once Docker Desktop runs on a new disk, or puts it back when there's none. On the PC
below it took 0.6 minutes with Docker Desktop stopped, and the disk went from 14.2 GB on C: to 1.4 GB: C: had 300.9 GB
free after it, 0.6 GB more than before the whole run.

**`-Clean`.** `Run-Regression.cmd -Clean` runs no test. It refuses while a run holds the lock (exit code 2), then
takes every rig down and removes every container, volume, network and image of the framework's, deletes the report
folders but the newest 5 (`-KeepReports`), trims both disks (with a new disk for Docker Desktop, and the one-time
set-up, when they're to do and the answer is yes), and says what was given back. `-Clean -All` deletes the caches too
(the next run downloads its NuGet packages again), the tree's copy (the next run copies the whole tree) and every
report folder but the newest: everything the framework put on the PC. On a Linux Docker host, `sh
tests/regression/space.sh clean [--all]` does the same in Docker and the folders (there's no virtual disk to trim
there); `--dry-run` says what would go.

**What's the framework's.** Nothing else is ever removed. `tests/e2e/run.sh` names what it makes in Docker
`gitberth-e2e*` or `gbe2e-*` and labels it: `gbe2e.rig=1` on a rig's container, volume and network, `gbe2e.tool=1`
on a helper container (the SDK's, ReportGenerator's, python's, the UI tests'), `gbe2e.ui=1` on the UI tests'
container too. Its images are the .NET SDK's (`mcr.microsoft.com/dotnet/sdk:10.0`), the rigs' engine
(`docker:29-dind`), `python:3.13-alpine` and Playwright's .NET image (`mcr.microsoft.com/playwright/dotnet:v<version>-noble`),
or what `E2E_SDK_IMAGE`, `E2E_DIND_IMAGE`, `E2E_PYTHON_IMAGE` and `E2E_UI_IMAGE` name, each removed only while no
container uses it. Docker Desktop's build cache is none of it (each rig builds inside its own engine, whose volume
goes with the rig). Its folders are `~/gitberth-regression` and the reports folder. A rig a run is using, and a
running helper container, are left alone.

On the PC above (Docker Desktop 4.101, WSL 3.0.5), Docker Desktop's disk took 38.5 GB on C: while it held 1.8 GB,
and Ubuntu's 4.8 GB. The one-time set-up brought them to 3.1 GB and 4.1 GB: 35.9 GB more free on C:. The next run
(one scenario group) grew Docker Desktop's disk to 11.8 GB on C: while it ran, and its end gave 7.3 GB of that back; `-Clean` then gave back 1.1 GB (docker:29-dind's
image), and `-Clean -All` 1.7 GB (the caches, the tree's copy, two old report folders). A disk takes more on C: than
what it holds (Docker Desktop's 3.2 GB for 1.4 GB at the end): its filesystem's own records, such as its journal,
aren't counted in what it holds.

## What a run does

1. The launcher copies the tree into Ubuntu (`sync.sh`; one run at a time: a lock in `~/gitberth-regression`).
2. `regression.sh` takes the .NET SDK image (pinned by its digest, for the unit tests and the rigs' coverage build
   alike) and runs the tooling's tests (`tooling.py`: `tests/e2e/impact_test.py` and `tests/e2e/shots/stale_test.py`,
   Python's unittest, seconds; they need Python 3.11, so with an older `python3` they run in the python image, and
   what keeps them from loading is a failed test, `tooling.py::load`).
3. The plan: `run.sh plan` splits the scenario groups over the lanes, and `plan.py` adds the rest as the queue (the
   plan's lane 0): the screenshots, the UI tests, the template shares. `run.sh run-plan --coverage` runs it: the unit
   tests beside the rigs' setup, then the lanes side by side. Each rig is its own Docker engine (Docker in Docker) with
   Gitberth's coverage build, the stand-ins and a browser (tests/e2e/README.md, "How it works").
   - The template smoke (scenario 31, production timings): each template of the share installed from its page,
     deployed, answering its health path on its LAN port, and deleted with its volumes; each template's result is kept
     (`templates.json`).
   - The UI tests (`run.sh ui`): the rig is first given what they look at (the Git apps orb and kanban, pinned, on
     ports 3000 and 3001; a Postgres on the shared network; a container for each sample; listeners on the host's ports
     22 and 2375), then `dotnet test tests/Gitberth.UiTests` runs in Playwright's .NET image on the rig's LAN, against
     its Gitberth.
   - The docs' screenshots (`shots/run.sh --test`): every set-up step and picture as a test, pass or fail; the
     pictures aren't kept, and nothing is copied into docs/.
4. Each test that failed (not a unit or tooling test) runs once more, alone, each suite's on one rig: one that passes
   then is **flaky**, one that fails again is **real**. Coverage counts both runs.
5. The merged coverage report: ReportGenerator's line-by-line HTML (`run.sh report`), and `build_report.py`'s report.
6. The rigs come down, the caches are given back to the user (the containers write them as root), and the images the
   run pulled go.
7. The report folders but the newest 5 go; then the launcher gives the space back to Windows (both disks trimmed; while
   the one-time set-up is to do, it says so: `-Clean` does it) and puts the figures in the report ("Disk space",
   above).

## The report

The run's folder:

- **`report.md`**: everything, for a person or for Claude:
  1. run facts: the date, the tree's version and its newest changed file, the command, the host, Docker Hub's pulls
     left at the start and the end, the time of each stage, the rigs' peak CPU and memory, the disk the run uses, and
     the disk space (C:'s free space before the run and after the clean-up, the virtual disks, the reports and caches,
     what was given back);
  2. results: each suite's passed, failed, flaky and skipped counts and time (a suite that didn't run says why), each
     scenario group's, each template's (passed or failed and why, the slowest first), each UI test class's, the
     slowest tests, and run.sh's own summary;
  3. failures: each with its error, the top of its stack, Gitberth's log during it, its screenshots, and how its rerun
     went (unit tests, scenarios, templates, UI tests and their set-up, screenshots, tooling), and each run that left
     no results with its log;
  4. flaky tests, of every suite;
  5. coverage: lines and branches by kind (C#, UI `.razor`, JS, all counted), by area, and every file with uncovered
     lines; the exclusions in the source;
  6. every uncovered line range with its code, two lines of context on each side, numbered;
  7. the lines known to be unreachable, apart: "known, no action" (below);
  8. the comparison with the previous run in the reports folder: coverage up or down by kind and by file, tests newly
     failing, newly passing and newly flaky; a suite only one of the two runs ran is named, not compared;
  9. how to add tests here: where unit, bUnit (`PageRig`), scenario, UI, template, screenshot and tooling tests go,
     how they're named, the stand-ins rule, and how to run one group, one suite or a filter;
  10. the folder's files;
  11. the regular expressions, pattern by pattern: each `[GeneratedRegex]`'s lines and branches, the ones that
      never ran, and each one's parts no test took, as the generator names them ("1st capture group > Match with 2
      alternative expressions > Branch 1"); counted apart from the rest (tests/e2e/README.md, "What counts").
- **`summary.md`**: one screen: the verdict, a line for each suite, coverage, the comparison, what failed and what was
  flaky.
- **`index.html`**: ReportGenerator's line-by-line coverage report (it opens `html/index.html`).
- **`results.json`**: the figures the next run compares with.
- **`raw/`**: the inputs: `main/` (the unit tests' `unit.trx`, `coverage.xml` and `RegexGenerator.g.cs`; each lane run's folder with its
  `junit.xml`, `report.txt`, screenshots, `coverage/`, `suite.txt`, `plan-line.txt` and `took.txt`, a template share's
  `templates.json`, the UI tests' `ui.trx`, `ui.log` and `setup/`; `tooling/`), `rerun/`, `plan.tsv` and `plan.txt`,
  `logs/` (`console.log` has everything the run printed), `facts.txt`, `stages.txt`, `space.txt` (the disk space
  figures), and what a rebuild needs (`src/`, `known-uncovered.json`, `exclusions.json`, `tree.json`).

**Handing it to Claude.** The report is made to be read whole: "Read `\\wsl.localhost\Ubuntu\home\<user>\gitberth-reports\latest\report.md`
and write tests for the uncovered lines in Components/Shared", or "fix the real failures in it". It names each file
and line, shows the code, and says where tests go and how to run them; nothing else needs opening. For a large report
(a `-Quick` run lists every line the scenarios would have covered), point at the sections or files to work on.

**Rebuilding it.** `python3 tests/regression/build_report.py ~/gitberth-reports/<stamp>` makes report.md,
summary.md and results.json again from the folder, for example with `--known FILE` (a newer known list), `--previous
DIR` (another run to compare with) or `--no-compare`. It's Python 3's standard library only.

## The stats page

Each full run that gets as far as its report adds a row to [the test stats page](https://github.com/johnhowelljr/Gitberth/blob/stats/STATS.md),
which the repo's README links to: when it ran (in UTC), the version it tested, how long it took, each suite's tests,
passed, failed, skipped and flaky, and the coverage by kind, with charts over time. A full run is one with no option
that leaves something out (no `-Quick`, `-Groups`, `-Skip`, `-NoUnit`, `-TemplateList` or `-ShotList`), in which every
suite left its results (a run whose UI tests' lane never started adds no row, say), and only numbers are published:
no test names, failures, files, hosts, users, paths or time zone. `publish-stats.sh` does it at the end of the run;
`-NoPublish` leaves the page alone.

- The page is `STATS.md`, with its data in `stats.json`, on the repo's `stats` branch: a branch with nothing else on it
  and no history in common with `main`, so a push there starts no workflow. `stats.py` makes both.
- The history, every full run's row, is `~/.local/share/gitberth-regression/stats-history.json`. The clean-ups leave
  it alone; lost, the next publish brings its rows back from the branch, as it does any row a failed publish left out.
- Publishing takes settings, in `~/.config/gitberth-regression/stats.conf`, which are never committed
  (`sh tests/regression/publish-stats.sh --help` lists them): git over SSH, from here with a key that can push to the
  repo (`STATS_MODE=direct`), or through another machine that can (`STATS_MODE=host`, the way this repo's page is
  published). Without them a run makes the page in its own folder (`stats/STATS.md`) and publishes nothing.
- Before each push the page is checked for the words in the settings' `STATS_NEVER`, for paths and e-mail addresses,
  and for secrets (gitleaks, in a container, removed again afterwards); with anything found, nothing is pushed. A
  publish that fails changes nothing on the branch: it says why, and the next one catches up.
- `-PublishStats STAMP` publishes a finished full run again, by its folder's name (`2026-12-06_1408`) or its path:
  after a publish that failed, say. On a Linux host: `sh tests/regression/publish-stats.sh ~/gitberth-reports/STAMP`.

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
