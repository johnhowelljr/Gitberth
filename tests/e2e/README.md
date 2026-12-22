# End-to-end tests

The unit tests use stand-ins inside the test process. These tests run the real Gitberth image, built from this tree, in
a Docker engine of its own, against stand-ins for GitHub (git and its API), GitLab (git and its API) and Cloudflare (its
API and cloudflared). A browser drives the UI, and each scenario checks what really happened: containers, images,
volumes and environments in the engine, and the calls the stand-ins recorded.

Gitberth and the scenario runner never reach the real GitHub, GitLab or Cloudflare: those names (gitlab.com, and
gitlab.e2e.test for a self-managed GitLab) lead to the stand-ins, whose test CA they trust. For Gitberth, so do Docker
Hub's search and tags API (`hub.docker.com`, `index.docker.io`) and a registry of one's own (`registry.e2e.test`):
New app's image search and the tag picker never reach the real Docker Hub. Docker Hub's registry itself
(`registry-1.docker.io`, `auth.docker.io`) isn't redirected, so New app's read of a Docker Hub image's config before
its pull goes to the real one, as it always has. The rig's engine itself resolves names as usual, though. So image pulls
go to the real registries (Docker Hub, and ghcr.io for the uv image in Gitberth's Python Dockerfiles), and a build step
or an app that fetched something from github.com would reach the real one. The test app does neither, and an app a
scenario deploys mustn't either.

## Running it

Everything here runs on your own machines: a Linux Docker host that allows privileged containers, or a Windows PC that
reaches one over SSH (`remote.ps1`, below). Nothing runs on GitHub.

**A regression run** is all of it in one command, with coverage and a report to hand to Claude: the unit tests, every
scenario group, every template's smoke, the UI tests (tests/Gitberth.UiTests), the docs' screenshots as tests and the
tooling's own tests. `tests\regression\Run-Regression.cmd` on a Windows PC with Docker Desktop (it runs in WSL's
Ubuntu), or `sh tests/regression/regression.sh` on a Linux Docker host. See "Regression runs" below.

**Testing a change takes 10 minutes in all**: the unit tests, the rigs' setup, and the scenario tests the change
touches. **The whole suite is on demand**, before a release: about an hour on two lanes (`run.sh full --lanes 2`; with
every template's smoke, `release`). Coverage is on demand too (see "Coverage" below).

On the Docker host:

```sh
sh tests/e2e/run.sh impact --base origin/next --lanes 2   # the default way to test a change: 10 minutes in all
sh tests/e2e/run.sh plan --base origin/next --lanes 2     # what that would run, and why; touches nothing
sh tests/e2e/run.sh smoke --lanes 2                       # the smoke (6 tests)
sh tests/e2e/run.sh groups 29 12+slow @t28-paste          # the groups and aliases named (impact.toml)
sh tests/e2e/run.sh groups 31 --templates memos,miniflux  # the template smoke, for those templates only
sh tests/e2e/run.sh wide | full | release --lanes 2       # the hub set; every group (slow tests too); full + every template
sh tests/e2e/run.sh run-plan plan.tsv                     # a plan made elsewhere (impact.py plan --format tsv)
sh tests/e2e/run.sh coverage --lanes 2                    # the whole suite measured, the floors checked (see Coverage)
sh tests/e2e/run.sh groups 40 44 --coverage               # any command above, measured
sh tests/e2e/run.sh unit [--coverage [--filter EXPR] [--merge DIR]]   # the unit tests, in mcr.microsoft.com/dotnet/sdk:10.0
sh tests/e2e/run.sh report DIR                            # the merged coverage report of the Cobertura files under DIR
sh tests/e2e/run.sh test [pytest args]                    # one rig, pytest as given (no args: every group but 31)
sh tests/e2e/run.sh ui ["FullyQualifiedName~NetworkPage"] # one rig set up for the UI tests, then them (or those)
sh tests/e2e/shots/run.sh --test [dashboard,settings]     # the docs' screenshots as tests (pictures not kept)
sh tests/e2e/run.sh up | down | status                    # start or update the rig; remove everything it made
sh tests/e2e/run.sh logs [gitberth|standin|cloudflared|<container>] [lines]
sh tests/e2e/run.sh password                              # the rig's admin password, for its UI on port 18092
sh tests/e2e/run.sh help
```

From Windows, `tests/e2e/remote.ps1` runs any of these on the Docker host over SSH: it uploads the tree (with the
sample apps' own `bin/` scripts) to a folder of its own there, runs the command, brings the host's `tests/e2e/out` back
into this tree's (replacing it), opens the coverage report when the run made one, and removes the folder. The rigs stay
up for the next run, until `-Down`:

```powershell
powershell -File tests\e2e\remote.ps1 -DockerHost root@dockerhost unit --coverage          # a minute or two
powershell -File tests\e2e\remote.ps1 -DockerHost root@dockerhost coverage --lanes 2       # the whole suite, measured
powershell -File tests\e2e\remote.ps1 -DockerHost root@dockerhost full --lanes 2           # the whole suite
powershell -File tests\e2e\remote.ps1 -DockerHost root@dockerhost -Down                    # take the rigs down
```

`-Key` names an SSH key (else ssh's own keys and agent), `-Env NAME=VALUE` passes a variable on (for example
`E2E_NUGET_VOLUME=dotnet-nuget`), `-WithGit` uploads `.git` for the commands that compare with git (`impact`, `plan
--base`), and `-NoOpen` leaves the report closed. The host needs `sh`, `tar` and `base64`, and its user Docker. A
checkout with Windows line endings is fine: the scripts' are put back to Unix ones on the host.

A bare `run.sh` is `run.sh impact` (its base defaults to `origin/main`). Every command but `plan`, `test`, `unit` and
the rig's own ends in `run-plan`: it prints the plan, runs the unit tests beside the rigs' `up` (a unit failure stops
the scenarios, but not in a coverage run), runs the lanes side by side, and ends with an `E2E SUMMARY` block and a
one-line `in short:`; a coverage run then adds its `COVERAGE` block. It exits 0 only when everything passed.

Options: `--base REF` (impact's base, with git) or `--base-tree DIR` (a copy of the base, for a copy of the tree
without git); `--lanes 1|2|3`; `--budget MIN` (impact's minutes in all, 10 by default; 0: no limit); `--no-unit`;
`--smoke` (add the smoke to groups); `--templates a,b`; `--timings test|production`; `--out FILE` (plan: keep the plan);
`--coverage` (measure it).

Variables: `E2E_KEEP=1` leaves the apps the scenarios made in place, so you can look at them afterwards.
`E2E_STDIN=1` (with `run.sh test`) hands what's piped into `run.sh` to the scenarios' runner as its stdin, read once into
its memory as `NAME=value` lines (`scenarios/e2e/given.py`): never a variable, a file or a command line. Scenario 51,
an app on a Proxmox server, runs only when it's given the test server that way (`PVE_ADDRESS=`, without the port when
it's 8006, `PVE_TOKEN_ID=` and `PVE_TOKEN_SECRET=`), and is skipped otherwise:
`E2E_STDIN=1 sh tests/e2e/run.sh test -k server_app`, with the three lines piped in from wherever you keep the token
(never a file in the tree). The scenario types the token into the rig's **Settings › Engines**, picks the storages
`local` and `local-lvm` and the bridge `vmbr0` (a fresh Proxmox VE's) and the numbers 9000-9099, so the server needs
Proxmox VE 9.1 or later, those, and DHCP on the bridge's network, and the Docker host must reach the server and that
network. What it makes there takes the container numbers 9000-9099 and names starting `gb-gbe2e-` (templates
`gitberth-gbe2e-`), and it deletes them, stopping the app first when something failed. Whatever a run cut short leaves
there is safe to remove by hand once the rig is down (`run.sh down`): while the rig's Gitberth runs, its keep-running
check can make an app it still has again.
`E2E_INSTANCE=b|c|p` picks the rig for one lane (`p`: the Podman rig, see "Lanes"). `E2E_TIMINGS`, `E2E_TEST_TIMINGS` and `E2E_TEMPLATES`: see
"Timings" below. `E2E_DIND_IMAGE` (`docker:29-dind`) and `E2E_DIND_ARGS` (dockerd's flags, for example
`--registry-mirror=https://mirror.gcr.io`, which a regression run sets: Docker Hub's pulls through it don't count
against its anonymous limit): a rig whose engine had others is started again, its volume kept. `E2E_NUGET_VOLUME` is
the unit tests' and the UI tests' NuGet cache (`gbe2e-nuget`; a host that has a warm one can name it). `E2E_UI_IMAGE`
is the UI tests' image (Playwright's .NET one, of the version the project uses). `E2E_SDK_IMAGE` and
`E2E_TOOLS_VOLUME`: see "Coverage".

A plan's lane 0 is a queue (`run-plan`): when a lane's own lines are done, it takes the queue's next line, until none is
left, so the lanes end about together. Its arguments are pytest's (a template smoke's share, say), `@ui [filter]` (the
UI tests: `run.sh ui`) or `@shots [a,b]` (the docs' screenshots as tests: `shots/run.sh --test`). A regression run's
plan has the scenario groups on lanes 1 to 3 and the rest in the queue (tests/regression/plan.py). Each run of a lane
leaves `suite.txt`, `plan-line.txt` and `took.txt` (its exit code and seconds) in its out folder, which is made for it
when the run died before its results came out: a regression report then names it as a run that left no results, and
the template smoke's share as templates not reached.

**The UI tests** (`tests/Gitberth.UiTests`, Playwright for .NET) were written against a long-lived install, and look
for what it had. `run.sh ui [filter]` gives a fresh rig that first (`rig/inner.sh ui-setup`): the Git apps orb and
kanban from the GitHub stand-in, pinned to the menu, on host ports 3000 and 3001, kanban with variables
(`scenarios/ui_setup.py`, through Gitberth's pages; not a scenario, so a run of the scenarios never collects it); a
Postgres named `postgres` on the shared network `gitberth`; `sample-index` on 9100 and a container for each folder of
`tests/samples` (but the Railpack ones) from 9101 up, all `busybox` answering HTTP; and listeners on the host's ports 22
and 2375, which the Network page names SSH and Docker's API. Then `dotnet test tests/Gitberth.UiTests` runs in
Playwright's .NET image on the rig's LAN against its Gitberth (`GITBERTH_UI_URL`, `GITBERTH_UI_PASSWORD`, and
`GITBERTH_UI_MUTATE=1`: the rig is thrown away, so the tests that change a sample run too). `ui.trx`, `ui.log` and a
`report.txt` go to `tests/e2e/out/ui` (the set-up's report to `setup/` there). What it started is removed at the
end (`ui-clean`), and at the rig's next reset.

The app templates' smoke, `run.sh release` or `run.sh groups 31 --templates memos,miniflux`, installs each template in
the gallery, waits for it to answer on its LAN port and deletes it. It always runs on its own (`-k
test_31_template_smoke`), with production timings, and on the first rig: it pulls every template's images (many GB the
first time), and they stay in that rig's engine, so the next run doesn't pull them again. A catalog change smokes just
its own templates. Each template's outcome, time and error go to `templates.json` in the run's out folder; a regression
run splits the templates into shares the lanes take from the queue.

The engine contract tests (Docker, Podman, a Proxmox test server and Gitberth's agent) are unit tests that run only
when they're given a real engine, outside the rigs: see CONTRIBUTING.md, "Engines and their contract tests".

## What a change runs

`tests/e2e/impact.py` reads the change and the map, `tests/e2e/impact.toml`, and picks a tier. The report names the
strongest that applies, with each file's reason:

| Tier | When | What runs |
|---|---|---|
| `none` | Every changed file maps to `@none`: unit tests, the e2e tooling, workflows (the docs are built into the image's Help: they run 34) | the unit tests only |
| `scenarios` | Only scenario files (`scenarios/test_*.py`) changed | their groups, and the groups that import a name they changed |
| `impact` | Product or rig files with specific rules | the unit tests, their groups, the smoke |
| `wide` | A hub file with no narrowing word, or a file only the catch-all matches | `@wide`: the smoke and 00 01 06 12 19 20 22 23 24 25, and any other groups selected |
| `full` | A package or target change in `Gitberth.csproj`, or asked for | every group, slow tests included; no template smoke |
| `release` | Asked for | `full`, then every template with production timings |
| `smoke`, `groups` | Asked for | the smoke, or the groups named |

**The 10-minute budget.** An impact pass (the default: a bare `run.sh`, `run.sh impact`, `e2e-run.ps1 -Tree`) fits
10 minutes in all: about 3.5 for the unit tests beside the rigs' setup, then both lanes. It fills them by priority:

1. the core smoke, `@core`: sign in, and one app from GitHub deployed and answering. Always in;
2. one test of each thing the change points at, most specific first: refine hits and changed scenario files, then
   rules in the map's order (single files before folders), `@wide` last;
3. the rest of those groups' tests. A group that doesn't fit whole is taken test by test (a test class whole), by
   node ID;
4. the rest of the smoke (`@smoke`, 6 tests: sign in and out, a pull request's preview, a domain's commit status, the
   audit log, MCP, an agent installing a template).

Whatever doesn't fit is listed in the report as **left for the full suite**, and the tier line says the budget cut
it; nothing is dropped silently. `--budget 0` (`-Budget 0`) keeps everything. `full` and `release` have no budget:
they're the whole suite, on demand.

**How the map decides.** For each changed file (both sides of a rename), the first rule whose globs match decides.
A rule with `refine` entries looks at each changed hunk: its changed lines, 3 lines around them, and the declaration it
sits in (the method, constructor or type in a `.cs` file; in `.razor` markup the nearest `id="..."`, in `@code` the
method; a `.py` def or class). When an entry's regex matches, only the matching entries' groups count; otherwise the
rule's own groups do. A changed scenario file runs its own group, plus each group that imports a name it changed
(a fixture that calls a changed helper counts as changed too). Slow tests (`@pytest.mark.slow`) stay out unless a
rule says `NN+slow` or names the test. `notes` name what no scenario reaches, such as the engine tests
(`GITBERTH_ENGINE_IT=1`) or the UI tests, and the report prints them.

**Keeping the map right.** `python3 tests/e2e/impact.py check` checks it against the tree (run it before you push):
a scenario file without its group, a test an alias names that doesn't exist, slow lists that don't
match the marks, a regex that doesn't compile. A new scenario file needs its group; moved code needs its globs. A file
only the catch-all matches runs `@wide` and the report warns: add a rule. The selector's own tests:
`python3 -m unittest discover -s tests/e2e -p impact_test.py`.

## Timings

Gitberth in the rig runs with shorter waits, `GITBERTH_TEST_TIMINGS`, whose list is in `rig/compose.e2e.yml`: a new
container's stay-up check (3 s instead of 15), the pull-request list (every 20 s instead of 5 min), restart schedules
(a schedule minute lasts 20 s, looked at every 2 s), the keep-running check (`keepEvery`: it looks every 3 s instead
of 30, brings an app back once it's been down 3 s, and looks first 3 s after start; the tries' 1, 5 and 15 minutes and
the 10 minutes up that clear them stay), and Docker Hub or a registry that couldn't be reached (`hubWait`: left alone
10 s instead of a minute, and one that asked Gitberth to wait held 10 s at most), and a deploy that waits for its
commit's checks (`checksEvery`: it reads them every 3 s instead of 25), and a rolling release's stages (`rolloutMinute`:
a stage's minute lasts 10 s). The log says which Gitberth has:
`[rig] Gitberth's test timings: ...`, or `none (production timings)`.

- `E2E_TIMINGS=production` (`--timings production`, `-Timings production`) runs with none: as an install runs.
  `E2E_TEST_TIMINGS`, when set, is passed on as the list itself.
- The template smoke always runs with production timings.
- The guard: only `rig/compose.e2e.yml` sets the variable (an install's compose file never passes it); unset, every wait
  is the production one; anything it doesn't understand, or a value that isn't shorter, stops Gitberth from starting.

The map's `minutes` are production timings'. With test timings, a plan estimates a group by its `test_minutes` when it
has them, else by its minutes times `[test_timings] factor` (0.5).

## Lanes

`--lanes 2` runs the first rig and `b` side by side (`--lanes 3` adds `c`), each with its own engine, volume and
Gitberth; the template smoke stays on the first rig (a regression run's shares go to any lane, from the queue). With
one lane, `E2E_INSTANCE=b` (or `c`) picks the rig:
`gitberth-e2e-b` on `gbe2e-lan-b` (192.168.71.0/24, UI on port 18093), or `gitberth-e2e-c` (192.168.72.0/24, port
18094). `run.sh down` with the same `E2E_INSTANCE` removes it.

`E2E_INSTANCE=p` is the Podman rig, for one lane only: `gitberth-e2e-p` on `gbe2e-lan-p` (192.168.73.0/24, port 18095),
whose engine is rootful Podman serving Docker's API on the socket path Docker's would have, with Docker's CLI and
Compose talking to it there (`rig/podman`, built on the host as `gbe2e-podman` when it's missing). Gitberth runs in it
as it would on a Podman host, and builds its image with Podman's own builder. For example,
`E2E_INSTANCE=p sh tests/e2e/run.sh smoke`. `--lanes` never takes it.

A rig is never shared: every run starts by resetting it. A run holds its rigs (a flock on `/tmp/gbe2e-lock-<rig>`,
which the runs it starts inherit through `E2E_LOCKED`), and also looks inside each rig for a run of an older `run.sh`.
A second run on a busy rig stops at once: `rig b (gitberth-e2e-b) is running scenarios; try again when it's done`.

## The full suite and the release suite

Both run on your own Docker host, on demand: `run.sh full --lanes 2` before a release (every group, slow tests too,
about an hour), and `run.sh release --lanes 2` when the templates changed (full, then every template's smoke with
production timings). From Windows, `remote.ps1 -DockerHost <user@host> full --lanes 2`. Each lane's outputs
(`junit.xml`, `report.txt`, screenshots) land in `tests/e2e/out/<lane>`, and the run ends with its `E2E SUMMARY`.
`impact.py` can still shard a plan (`--shards N --format matrix`) and turn failures into annotations (`impact.py
annotate`) for a CI of your own; nothing in the repo runs them. A regression run (below) is the release suite and
more: the UI tests, the docs' screenshots as tests and the tooling's tests too, with coverage.

## Coverage

How much of Gitberth the tests reach, line by line: the unit tests and the end-to-end scenarios together, measured on
your own Docker host and merged into one report. Like the full suite it's on demand.

**What counts:**

- **C#:** the hand-written code under `src/Gitberth`. Generated code isn't counted: the EF migrations
  (`Data/Migrations/**`) and everything under `obj/` (the regular expressions' generated code, for one).
- **Regular expressions**, apart: each `[GeneratedRegex]` is compiled into code of its own, which shows which parts of
  the pattern any test took. A regression run counts it pattern by pattern, not in "All counted"
  (`tests/coverage/regexcov.py`, from the `RegexGenerator.g.cs` the unit run writes out); the code the generator emits
  that no input can reach (a timeout check with no timeout set, a start-anchored pattern's check of its start, an
  optional part's jump back for a second pass, a check of what the search already found) isn't counted. Each pattern
  has its own cases too: `tests/Gitberth.Tests/Patterns` (its README).
- **UI:** every `.razor` component.
- **JS:** Gitberth's own scripts, `wwwroot/js/gitberth.js`, `help.js`, `tips.js` and `workbench.js` (not the vendored
  `wwwroot/lib`). A line counts when it holds code: not blank, not only a comment.

Tests and the sample apps aren't counted. A line is covered when the unit tests or any run in a rig reached it: the
scenarios, the template smoke, and in a regression run the UI tests and the docs' screenshots (their rig's Gitberth is
measured the same way; the UI tests' own pages, Playwright for .NET's, aren't in the JS figures).

**Running it:**

```sh
sh tests/e2e/run.sh coverage --lanes 2                   # the whole suite (full), measured; the floors checked
sh tests/e2e/run.sh coverage --lanes 2 --templates       # and every template's smoke (release); --templates a,b: those
sh tests/e2e/run.sh groups 40 44 --coverage --lanes 1     # any tier, measured: the report, no floors
sh tests/e2e/run.sh unit --coverage                       # the unit tests alone, measured (a couple of minutes)
sh tests/e2e/run.sh unit --coverage --filter "FullyQualifiedName~Health" --merge ../last-coverage
                                                          # some unit tests, plus an earlier run's scenarios: is it covered now?
```

From Windows, the same through `remote.ps1`, for example `remote.ps1 -DockerHost <user@host> coverage --lanes 2`: the
report comes back into `tests/e2e/out/coverage` and opens.

**How it's measured.** Both sides use coverlet (MIT), so their reports merge line by line:

- The unit tests run in Release, as the image is built, with coverlet's collector.
- In the rigs, Gitberth is a coverage build (`tests/coverage/Dockerfile`): the image as it ships, with its
  `Gitberth.dll` compiled by the same SDK image as the unit run (pinned by digest: `E2E_SDK_IMAGE`, the host's
  `mcr.microsoft.com/dotnet/sdk:10.0` by default) and instrumented by coverlet's MSBuild tasks
  (`tests/coverage/coverlet/Coverlet.proj`). It writes its counts as it stops, and every start writes into a folder of
  its own outside the container (`tests/coverage/entry.sh`, `compose.coverage.yml`, with two minutes to stop in). So a
  stop, a restart, a restore's restart and the self-update's swap each keep theirs: the self-update's new version is
  built `FROM gitberth:e2e`, the coverage build. A start that never stopped cleanly (killed) left none, and the run's
  `lifetimes.txt` says so.
- After a lane's scenarios, Gitberth is stopped; its starts' counts are added up (`tests/coverage/hits.py`) and
  coverlet writes the lane's `server.xml` (`report.sh`, in the rig's tool image `gitberth:e2e-covtool`).
- The browser takes Chromium's precise block coverage of every page `Gitberth.new_page` makes, from before its first
  navigation until it closes (`scenarios/e2e/jscov.py`); `tests/coverage/jscov.py` turns it into the lane's `js.xml`.
- The merged report is ReportGenerator's (Apache-2.0, a pinned version installed once into the volume
  `E2E_TOOLS_VOLUME`, `gbe2e-tools`), in the SDK image. Then `tests/coverage/summary.py` sums it up.

**Reading the report.** Everything lands in `tests/e2e/out` (never committed):

- `coverage/index.html`: ReportGenerator's report, line by line, every file with its covered and uncovered lines (it's
  large: a page per class, a couple of hundred MB);
- `coverage/summary.txt`: the headline by kind (C#, UI, JS, all counted), by area (top folder), the 30 files with the
  most uncovered lines, and every exclusion; the run prints its headline;
- each unit test's result: `unit/unit.trx` (its outcome and time, and a failure's message and stack);
- the inputs, for merging later: `unit/coverage.xml` and each lane's `<lane>/coverage/server.xml`, `js.xml` and
  `lifetimes.txt` (Gitberth's starts and what each left).

`summary.py` merges any set of these, for example after copying an earlier run's `tests/e2e/out` aside:

```sh
python3 tests/coverage/summary.py tests/e2e/out                                       # everything in a run's out
python3 tests/coverage/summary.py tests/e2e/out --files Health.razor Deploy/ --show   # those files' uncovered lines
```

It warns about files whose lines differ between its inputs: an input from another version of the file, whose counts
for it no longer apply.

**Floors.** `tests/coverage/floors.json` holds one floor per kind, and each counted file's lines as they were. `run.sh
coverage` fails when a kind falls under its floor, and says which, how far, and the files that lost covered lines.
Floors only go up: after a run that reached more, `python3 tests/coverage/summary.py tests/e2e/out --floors
tests/coverage/floors.json --raise` writes the new figures (it refuses while a kind is under). The file stays on the
machine that keeps it, like the reports: it's in `.gitignore`, and without it there's nothing to check yet.

**Exclusions.** A line no test can reach is deleted when it's dead code. Code that can't run under test is excluded
with its reason, and `summary.py` lists every exclusion:

- C#: `[ExcludeFromCodeCoverage(Justification = "why")]` on the method or class (in a `.razor` file, `@attribute`).
- JS: `// coverage-exclude-next-line: why`, or `// coverage-exclude-start: why` ... `// coverage-exclude-end`.

## Measuring

Every run writes `junit.xml` (each test's time, its fixtures included) to `tests/e2e/out/<a|b|c>/`, next to
`report.txt` and the screenshots; a lane's further runs go to `out/<lane>-2` and so on. `python3 tests/e2e/impact.py
minutes tests/e2e/out` sets the measured minutes next to the map's and prints the lines to paste into `impact.toml`:
`test_minutes` from a run with test timings (the default), `minutes` with `--timings production`. `impact.py report
DIR...` turns `junit.xml` files into one Markdown table.

The rig is quick to run again. Its engine's volume keeps base images and build caches, and `up` rebuilds and restarts
only what changed. So a change to Gitberth rebuilds Gitberth alone, and with no changes nothing restarts. `test` starts
every run from a fresh Gitberth with no apps and empty stand-ins.

Everything the rig makes on the host is named `gitberth-e2e` or `gbe2e-*`. It never touches anything else, and `down`
removes only those names. (The `docker:29-dind` image stays, since other things may use it.)

## Regression runs

`tests/regression` runs the tests with coverage and writes a report another Claude instance can act on, with no AI
involved while it runs (tests/regression/README.md has all of it):

```bat
tests\regression\Run-Regression.cmd                            :: Windows: every test the repo has
tests\regression\Run-Regression.cmd -Plan                      :: what that would run, and the estimate
tests\regression\Run-Regression.cmd -Skip templates,shots      :: all but those suites
tests\regression\Run-Regression.cmd -Quick                     :: the unit tests alone
tests\regression\Run-Regression.cmd -Groups "00 25" -Lanes 2   :: those groups and the unit tests
```

By default it runs every suite: the unit tests, every scenario group, every template's smoke, the UI tests, the docs'
screenshots as tests and the tooling's own tests (`impact_test.py`, `shots/stale_test.py`). The scenario groups are
split over the lanes; then each lane takes the rest from a queue as it's free (above). On a Windows PC it copies the
tree into WSL's Ubuntu (only what changed since the last run) and runs there against Docker Desktop, in Ubuntu's own
filesystem; `-Target user@host` runs on a Linux Docker host over SSH instead, and `sh
tests/regression/regression.sh` runs it on one directly. Each failed test (but a unit or tooling test) runs once more,
alone on one lane: the report marks it flaky (it passed then) or real (it failed twice). The report's folder, `~/gitberth-reports/<stamp>/` in
Ubuntu (`\\wsl.localhost\Ubuntu\home\<user>\gitberth-reports\<stamp>\` from Windows), holds `report.md` (results,
every failure with its error and Gitberth's log, coverage by kind, area and file, every uncovered line with its code,
the lines known to be unreachable apart, from `tests/coverage/known-uncovered.json`, the comparison with the previous
run, and how to add tests), `summary.md`, `index.html` (line by line) and the raw inputs. Reports are never committed.
The rigs are taken down at the end unless `-Keep`.

## The docs' screenshots

`tests/e2e/shots/` takes the pictures `docs/` shows. It's on demand only: never in an impact plan, the full suite or CI.
It takes only the pictures a change made stale, and keeps only those that look different.

```sh
sh tests/e2e/shots/run.sh                                     # the stale pictures, into docs/images (WebP)
sh tests/e2e/shots/run.sh --also dashboard,settings           # those too, stale or not
sh tests/e2e/shots/run.sh --all                               # every picture
sh tests/e2e/shots/run.sh -k "step or dashboard or settings"  # every set-up step, and the pictures named
sh tests/e2e/shots/run.sh --test [dashboard,settings]         # as tests: every picture (or those), none kept
```

`--test` is how a regression run takes them: each set-up step and picture is a test that passes or fails; no git is
needed, nothing is copied into `docs/images`, `taken.toml` stays as it is, the pictures aren't kept (a failed test's
screenshots are), and what the steps started by hand is removed at the end, so the rig can run other tests after it.
`E2E_OUT_NAME` names its out folder.

A picture is stale when a file it shows changed after the commit it was last taken from, or the shot that takes it
changed. `shots/pictures.toml` lists what each picture shows: its page or section, the components drawn in it, its
styles, and where its words come from when that isn't the component. Files every picture shows are under `all` (the
theme, the building blocks), and the sidebar and top bar under `window`, for the whole-window pictures.
`shots/taken.toml` says which commit each picture was last taken from. `shots/stale.py plan` lists the stale pictures
and why; with none, `run.sh` does nothing. It reads `test_shots.py` with `ast` to know which test takes each picture
and whether a shot, or a helper or constant it uses, changed. A change in another file the shots import, such as
`demo.py`, isn't seen: name the pictures it changes with `--also`.

The run takes every set-up step and the shots of the stale pictures. A picture is kept only when it looks different
from the one in `docs/images`: same size, with more than 0.002% of its pixels noticeably different. The pictures the
steps take on the way aren't kept. After the run, `taken.toml` says the pictures taken (kept or not) were taken from the
head commit. Commit it with the pictures. `run.sh` needs Python 3.11 or later and git: the tree's own checkout, or
`E2E_SHOTS_GIT` naming a clone and `E2E_SHOTS_HEAD` the commit the tree is. `shots/stale.py check` checks the map
against the tree, as CI does.

It runs `run.sh test` on rig c (`E2E_INSTANCE` picks another) made to look like the docs' example home server: host
name `homelab` (`E2E_HOSTNAME`), the LAN 192.168.50.0/24 with Gitberth at `http://192.168.50.10:8080`
(`E2E_LAN_SUBNET`, `E2E_LAN_GATEWAY`, `E2E_RIG_IP`), and Gitberth's image named `gitberth:local`
(`E2E_GITBERTH_IMAGE`), with an install's own waits (production timings) and the rig's own containers out of Gitberth's
pages (`E2E_HIDE_RIG=1`, under How it works). Its browser reaches Gitberth through a relay on the rig's engine
(`shots/relay.py`), so Gitberth sees it come from 192.168.50.10, and it can reach nothing else. Its steps set up the
docs' demo apps and settings through Gitberth's UI and the stand-ins (the example repos on github.com/you and
gitlab.com/you, example.com through Cloudflare, a Discord channel, and Docker Hub's louislam/uptime-kuma with `1` naming
the image Docker Hub gives it now: step 1 pulls it to read its digest, then removes it, so New app still pulls it). Each
shot then takes its picture in a 1440 × 900
window at twice the pixels, checks it shows none of the rig's addresses, ports or names and no API token or deploy
hook's secret, frames it (`shots/frame.py`) and saves it as WebP. The pictures and `report.txt` land in
`tests/e2e/out/shots`, and the apps stay in the rig to look at. From a PC, `e2e-run.ps1 -Tree <tree> -Shots` does all
of it on rig c and copies the pictures into the tree. A full run takes about 15 minutes (pytest about 14); a rig made
from nothing first builds its images, which can take half an hour more. The rig keeps that look, and the containers the
steps started by hand, until `run.sh down` (with the same `E2E_INSTANCE`): take it down before it runs scenarios again.

## How it works

```
host ── gbe2e-lan 192.168.70.0/24 ── gitberth-e2e (docker:29-dind, privileged, 192.168.70.10, UI on host port 18092)
                                       │  its own engine, volume gitberth-e2e for /var/lib/docker
                                       ├─ gbe2e-standin   10.89.0.2 on gbe2e: HTTPS 443 for github.com, api.github.com,
                                       │                  gitlab.e2e.test, gitlab.com, api.cloudflare.com,
                                       │                  hub.docker.com, index.docker.io, registry.e2e.test, and
                                       │                  Cloudflare's edge; control API on :8099
                                       ├─ gitberth        Gitberth, as docker-compose.yml starts it, plus rig/compose.e2e.yml
                                       ├─ cloudflare-tunnel  the fake cloudflared, on the host's network (edge port 7844)
                                       ├─ gbe2e-runner    pytest + Playwright, on gbe2e (only while tests run)
                                       └─ gb-*            the apps Gitberth deploys
```

- **`run.sh`** runs on the host. It starts the engine container, copies Gitberth's sources, the docs (built into its Help)
  and this folder into it, and runs **`rig/inner.sh`** there to build and start everything else.
- **Gitberth** is the image built from the repo's `Dockerfile`. It's started with `docker-compose.yml` plus
  `rig/compose.e2e.yml`, which adds only test settings:
  - `extra_hosts` send GitHub's, GitLab's and Cloudflare's names to the stand-in, and Docker Hub's search and tags API
    (`hub.docker.com`, `index.docker.io`) and `registry.e2e.test` too (not Docker Hub's registry);
  - `SSL_CERT_FILE` and `GIT_SSL_CAINFO` name a CA bundle made of the image's own CAs plus the rig's test CA;
  - Gitberth also joins the rig's network.

  Its admin password is made once per rig and only kept in the rig. Apps get `GITBERTH_PUBLIC_HOST=192.168.70.10`, so
  their LAN addresses are the engine container's.
- With `E2E_HIDE_RIG=1`, which only the docs' screenshots set, the rig's own network (`gbe2e`), stand-ins, fake
  cloudflared and runner carry Gitberth's helper label (`gitberth.helper=rig`): Gitberth leaves them out of its pages
  and its audit log, as it does its own short-lived helpers, still finds the fake cloudflared, and `reset` keeps them.
  Otherwise they carry `gbe2e.hidden=no`, which nothing reads, and Gitberth shows them like any other container.
- **`standins/`** hold the stand-ins (Python 3 standard library, plus git and openssl):
  - **The GitHub stand-in** serves bare repos over git's smart HTTP (`git http-backend`). Pull requests' heads are real
    `refs/pull/<n>/head` refs.
  - It answers the REST calls Gitberth makes: `/user`, repo variables, pulls, commit statuses, issue comments and repo
    hooks, with GitHub's shapes, status codes and pagination. Tokens act as fine-grained tokens: each permission is
    read and write, read-only or none, and a token may select only some repos. Any token still reads a public repo's
    public data (the repo, its pull requests, statuses and comments). Writes to such a repo, and its hooks and
    variables, get 403. A private repo the token doesn't select is a 404. A pull request's comments take either Issues
    or Pull requests, and one pull request reads with Contents too (its list only with Pull requests). Two hooks may
    share a URL only when no event is common to both. Comment and status IDs are past 2^31, as GitHub's are.
  - GitHub's primary rate limit holds: 60 requests an hour from an address without a token (or with one GitHub
    refuses), 5,000 for each user with one, counted down in the `x-ratelimit-*` headers. Past it comes GitHub's 403
    with `x-ratelimit-remaining: 0`, the window's reset time and the message naming the address or the user.
    `GET /rate_limit` doesn't count.
  - A push, a branch created or deleted, or a pull request opened, changed, closed or merged through the control API
    sends GitHub's delivery to each matching hook. The delivery is JSON in UTF-8 (unicode as it is, never escaped),
    signed (`X-Hub-Signature-256`) with the hook's secret, and goes where the hook's URL leads, as it would in real
    life (see "Deliveries" below).
  - Every call is recorded with the repo it's about, however it was answered: an injected failure, GitHub's 401 or
    404, a refused git request. A call no route answers gets GitHub's 404 (or Cloudflare's 7003, or GitLab's `{"error":
    "404 Not Found"}`), is logged as `no stand-in route`, and is marked `unrouted`: Gitberth would read that answer as a
    missing permission or "not set up", so a scenario during which Gitberth made one fails, and so does the run.
  - **The GitLab stand-in** (`gl.py`) is one GitLab answering as `https://gitlab.e2e.test` (a self-managed instance's
    address) and as `https://gitlab.com` (Gitberth's default instance); each answer names the host it was asked
    through. It answers what Gitberth calls of GitLab's REST API v4 (the GitLab contract): `/user` and
    `/personal_access_tokens/self`, projects (nested groups or a user's namespace; public, internal or private; by ID or
    URL-encoded path), branches, compare, merge requests from the same project or a fork, commit statuses, merge request
    notes, project hooks and CI/CD variables, with GitLab's shapes, its errors (401, 403 naming the scopes an endpoint
    takes, 404 Project Not Found, Grape's 400s, 409, 422) and offset paging (`X-Next-Page`, empty on the last page).
    - Tokens are personal, project or group access tokens with GitLab's scopes (`api`, `read_api`, `read_repository`,
      ...), an expiry date and revocation, sent as `PRIVATE-TOKEN`, `Authorization: Bearer` or `?private_token=`. They act
      as their user, whose role in the project or its groups (guest to owner) decides what it may do: a private project a
      user isn't in is a 404, a role too low a 403. A project or group token is a bot that's a member there; an "oauth"
      token gets 404 from `/personal_access_tokens/self`, as every token does on a GitLab older than 15.5
      (`gitlab.options(self_endpoint=False)`).
    - git over smart HTTP at `https://<host>/<path_with_namespace>.git`, with `oauth2:<token>` (or any username with an
      access token) as Basic credentials: no credentials for a private project is a 401, a token without a repository
      scope a 403, a user who isn't in it a 404. A merge request's head is `refs/merge-requests/<iid>/head` in its target
      project, a fork's commits fetched in.
    - Commit statuses follow GitLab's state machine: a pending or running status of the same name, ref and user moves
      on, and a move GitLab doesn't make (running to running) is its 400 `Cannot transition status ...`. GitLab adds its
      own system notes to a merge request (commits added, closed, merged, ...), and lists notes newest first. A hook's
      token is never shown, and is dropped when its URL changes without a new one; a hook URL on the local network
      (localhost, a private address, a name without a dot) is GitLab's 422 `Invalid url given`. A variable's key alone
      naming more than one environment scope is GitLab's 409.
    - GitLab.com's API rate limits hold (2,000 requests a minute for a user, 500 for an address without a token), with
      `RateLimit-*` headers on every answer; past them, or when a scenario asks (`gitlab.throttle()`), comes Rack::Attack's
      429: `Retry later`, `Retry-After` and `RateLimit-*`. An injected failure on a GitLab host without a body answers
      `{"message": "<status> <reason>"}` (a line of text for git).
    - A push, or a merge request opened, changed, closed, reopened, merged or approved through the control API, sends
      GitLab's Push Hook or Merge Request Hook to each hook that asked for it: JSON as Rails writes it, with
      `X-Gitlab-Event`, `X-Gitlab-Token` (the hook's token), `X-Gitlab-Event-UUID`, `X-Gitlab-Webhook-UUID`,
      `X-Gitlab-Instance` and `Idempotency-Key`. It goes where the hook's URL leads, as GitHub's deliveries do (see
      "Deliveries"), and GitLab waits 10 seconds for the answer. The stand-in sends each delivery once (GitLab's docs
      describe no automatic retry, but say to expect duplicates after a timeout: `resend_delivery` sends one again with
      its Idempotency-Key, as GitLab's Resend Request does), and it doesn't disable a failing hook as GitLab does after 4
      failures in a row.
    - Its calls are recorded as kind `gitlab` (the API) and `gitlab-git` (git), with the project they're about (`repo`:
      its path, also when asked for by ID) and the token they carried; a token sent in the query is `[FILTERED]` in the
      record's query. No token ever goes to the stand-ins' log.
  - **The Docker Hub stand-in** (`dh.py`) answers only what New app's image search and the tag picker call (design D3),
    from seeded repositories with real public names (nginx, postgres, redis, louislam/uptime-kuma, ...) and illustrative
    numbers:
    - `hub.docker.com`: Docker Hub's search (`/api/search/v4`: `query`, `from`, `size`, `type`; its badges, stars,
      pulls as a bucket and exactly, `updated_at`, architectures; the exact name first, then names that start with the
      query, then by pulls; `type=image` keeps the Hardened Image out) and its tags API
      (`/v2/namespaces/<ns>/repositories/<repo>/tags`: `page`, `page_size` up to 100, `ordering`, `name` as a
      substring), newest push first, each tag with its digest and platforms (BuildKit's attestations as
      `unknown/unknown`), gzipped when asked; a private or unknown repository is Docker Hub's 404. nginx has 130 tags
      (two pages), its 1.30.7 pushed last, a pre-release, a tag for arm64 alone, a Windows one and a signature;
    - `index.docker.io`: Docker Hub's basic search (`/v1/search`), official images marked only;
    - `registry.e2e.test`: a registry with Docker's token flow (a 401 naming `https://registry.e2e.test/token`; a
      token for a public repository to anyone, a private one's only with its seeded user), `tags/list` in lexical
      order, 5 to a page with a relative `Link`, and an image's index, manifest and config (`team/api` declares
      8080/tcp).

    Any other path on these hosts is no route (unrouted). Calls are recorded as kind `dockerhub` or `registry`, with
    the repository they're about. `dockerhub.answer(host, path, status=, retry_after=, reset_in=, remaining=,
    close=, times=)` makes the next calls answer a 429, a 5xx, low rate-limit headers or a dropped connection;
    `dockerhub.seed(...)` seeds or replaces a repository; `dockerhub.reset()` puts the default seed back (so does the
    rig's reset). Docker Hub's registry (`registry-1.docker.io`, `auth.docker.io`) isn't the stand-in's.
  - **The hosts' stand-in** (`hosts.py`) is every host Move in brings apps from, chosen by the name asked: Vercel
    (`api.vercel.com`), Netlify (`api.netlify.com`), Heroku (`api.heroku.com`), Render (`api.render.com`), Railway
    (`backboard.railway.com`) and Fly.io (`api.fly.io`, `api.machines.dev`). Each answers its own API's paths in its own
    shapes and paging, from what a scenario loaded (`hosts.load(name, state)`: the module's docstring says each host's
    shape); only a token loaded for that host gets in, any other is the host's 401. Its calls are recorded as kind
    `host-<name>`, failures are injected as for the others (in the host's own error shape, a 429 with `Retry-After`), and
    a path a host doesn't answer is no route (unrouted). Its self-test: `python3 -m unittest discover -s
    tests/e2e/standins -p hosts_test.py`.
  - **The Cloudflare stand-in** answers what `CloudflareApi.cs` calls in Cloudflare's envelope: token checks, zones,
    DNS records, the tunnel's configuration (each PUT bumps its version, which is kept across restarts), the Zero Trust
    organization, and Access applications. Its tokens have Cloudflare's permission groups. Access is two groups there:
    `access_apps` (Access: Apps and Policies) for the applications, and `access_org` (Access: Organizations, Identity
    Providers, and Groups) for the organization, which holds the team domain.
  - It's also **Cloudflare's edge**. A request to a host name (a webhook delivery, or a scenario's `visit`) gets through
    only when four things hold:
    1. The host's DNS record in one of the stand-in's active zones is proxied, and leads (directly or through CNAMEs)
       to `<tunnel>.cfargotunnel.com`.
    2. No self-hosted Access application covers the address, or the visitor signed in as an email it allows. Then
       Cloudflare adds the Access token cloudflared checks.
    3. A connector runs the tunnel. Otherwise the answer is 530, error 1033.
    4. The connector routes it.
  - **`cloudflared/`** is the fake cloudflared. Gitberth finds it as it finds a real one: the image name, `tunnel run
    --token`, and the network mode. It never contacts Cloudflare. It polls the stand-in for the tunnel's configuration
    and takes a new version as cloudflared does:
    - a version no newer than the one it runs is ignored;
    - one it can't decode, or whose ingress cloudflared would refuse, is logged as `ERR Failed to deserialize new
      configuration error=… version=N`, and the old one stays;
    - otherwise it logs `INF Updated to new configuration … version=N`, the line Gitberth's wait for the tunnel reads.

    Like cloudflared, it logs to stderr. `ingress.py` holds cloudflared's checks. Its edge port (7844) takes the
    tunnel's traffic from the stand-in and routes it by the ingress it runs, from its own network: `localhost` is the
    host it runs on, and names are its networks'. It applies the first rule whose hostname and path match. An
    `http_status` rule answers by itself. A rule with `originRequest.access` refuses a request without a valid Access
    token (403). An http(s) service gets the request with its Host header, and gives 502 when it can't be reached.
    Until it runs a configuration it answers 503. Off the host's network (`engine.recreate_fake_cloudflared(token,
    "gitberth")`), the stand-in joins the fake's network and the fake never joins the rig's, so it reaches only what a
    real one there would.
  - **`certs.py`** makes the test CA and the stand-ins' certificate the first time. Nothing secret is committed.
- **`apps/testapp`** is the template the scenarios' repos start from. It's a tiny Python server built from its own
  Dockerfile, which declares `VOLUME /data` and uses Gitberth's build-args marker. Its endpoints:
  - `/` shows its `marker.txt` and commit;
  - `/env` returns its environment;
  - `/build` shows what its build saw: Vercel variables in plain text, every other value only as a SHA-256;
  - `/file?path=` reads a file, and POST writes one;
  - `/cron` is what its `vercel.json` cron hits; each hit is logged to `/data/cron.log`.

  It listens on 8080, or on `PORT`. For another port, commit a Dockerfile with `EXPOSE <n>` and `ENV PORT=<n>`.
- **`scenarios/`** holds the pytest + Playwright scenarios, one file per scenario of the spec (`test_01_…`).
  `test_00_rig.py` checks the rig itself first:
  - pull requests from branches and forks, and merges;
  - the REST answers over TLS, GitHub's token and hook rules, and its rate limits;
  - injected failures, and Cloudflare's Access permissions;
  - calls found by their repo however they were answered, and calls without a route marked;
  - deliveries following DNS and the tunnel to Gitberth, signed over UTF-8, with GitHub's 10 seconds;
  - the fake cloudflared refusing a bad configuration, logging to stderr, and off the host's network;
  - Gitberth finding the fake cloudflared;
  - the GitLab stand-in (`TestGitLabStandIn`): its answer shapes and paging, tokens' scopes and users' roles, merge
    requests from branches and forks, statuses, notes, hooks and variables, git with `oauth2:<token>`, its deliveries
    and its 429s;
  - the Docker Hub stand-in and `registry.e2e.test` (`TestDockerHubStandIn`, `@t00-dockerhub`): the search's shapes
    and order, tag pages newest push first, the registry's token flow, `Link` paging, manifests and config, a private
    repository, and answers on demand.

  The shared fixtures are in `conftest.py`, and the helpers in `scenarios/e2e/`.
- The runner resolves GitHub's, GitLab's and Cloudflare's names to the stand-in and trusts the rig's CA, just as Gitberth
  does. So `github.rest(...)`, `gitlab.rest(...)` and `cloudflare.rest(...)` get the answers Gitberth gets. Docker Hub's
  names aren't the runner's to resolve: `dockerhub.rest(host, path)` goes to the stand-in's own name (`gbe2e-standin`,
  which its certificate covers) with the host in the `Host` header, and gets the same answers.

### Deliveries

A webhook delivery reaches Gitberth only the way it would in real life:

1. A proxied CNAME for the hook's host leads to the tunnel.
2. The first tunnel rule matching the host and path (`^/hooks/(github|gitlab|bitbucket|gitea/[a-z0-9]{6,32}|git/[a-z0-9]{6,32}/[A-Za-z0-9_-]{20,100}|deploy/[A-Za-z0-9_-]{20,100})$`,
   which every Git host's hooks and deploy hooks' calls take too) goes to Gitberth's service. With cloudflared on the host's
   network that's `http://localhost:8080`, Gitberth's published port.

Gitberth writes both itself once instant deploys have a host name. Until then, or when either is wrong (no record, a
missing or shadowed rule, a host that moved away), the delivery's record shows what happened instead:

- `error` (for example, "Couldn't resolve host") and no `status`; or
- the tunnel's answer, such as a 404 rule, 403 from Access, or 502 from an origin it couldn't reach.

GitHub waits 10 seconds for the answer, all told, through the tunnel or straight to Gitberth. Then it hangs up and
counts the delivery as failed: the record has no `status` and the error `timed out`, whatever the origin does after.

The record's `route` names the DNS chain, the Access application, the connector, and the rule and service cloudflared
used (`route["cloudflared"]`). Cloudflare passes the sender's address on as `CF-Connecting-IP`, and appends it to
`X-Forwarded-For`. A `CF-Connecting-IP` the sender sets itself never gets through.

Another service's hook goes where its own URL leads: nowhere, unless a scenario gives its host a DNS record. A hook
Gitberth wrongly took over (now with Gitberth's URL) is delivered to Gitberth, as GitHub would.

## Writing a scenario

The fixtures (see `conftest.py` and `scenarios/e2e/`):

| Fixture | What it gives |
|---|---|
| `gitberth` | Gitberth: `url()`, `new_page()`, `open(page, path)`, `sign_in`/`attempt_sign_in`/`sign_out`, `create_git_app(page, repo.url)`, `deploy`, `set_previews`, `delete_app`, `save_watch_interval`, `save_github_token`, `snackbar`, `confirm`, `banners`, `tabs`, `app_list_keys`, `app_list_total`, `dashboard_app_total`, `top_search`; waits: `wait_deploy(app_id, after=, statuses=)`, `wait_idle`, `wait_app`, `wait_preview`, `wait_no_preview`, `wait_answers(url, path)`; `lan_url(app_id)`, `deploy_log(id)`, `logs(since)`; `gitberth.db` reads its database (`app`, `deployments`, `last_deployment_id`, `previews`, `ports`, `web_port`, `volumes`, `env_vars`, `domains`, `activity`, `setting`, or `query(sql)`). |
| `github` | `token(login=, permissions=, repos=)` (a fine-grained token: `{"statuses": False}` or `"none"` takes a permission away, `"read"` makes it read-only), `change_token`, `rest(verb, path, token)`, `rate_limits()`, `reset_rate_limits()`, `create_repo(name, files=..., private=)` → a `Repo`: `commit`, `create_branch`, `delete_branch`, `fork`, `open_pull`, `update_pull`, `close_pull`, `merge_pull`, `set_variables`, `delete_comment`, `add_foreign_hook` (another service's), `add_pasted_hook` (Gitberth's, made by hand), `state`, `branch_sha`, `statuses`, `comments`, `hooks` (each with `made_by`: api, pasted or foreign), `deliveries`, `send_delivery(..., hook_id=, via_tunnel=, content_type=)`, `git_calls`, `ls_remotes`, `ls_remote_attempts`, `api_calls`, `wait_watcher_passes`, `wait_pulls_listed` (every one of these finds a call however it was answered). |
| `gitlab` | `token(username=, scopes=, expires_at=, kind=personal\|project\|group\|oauth, project=, group=, access_level=)`, `change_token`, `tokens`, `add_member(target, username, level)`, `rest(verb, path, token, how=header\|bearer\|query, host=)`, `options(self_endpoint=, webhook_timeout=, authenticated_limit=, unauthenticated_limit=)`, `reset_options`, `throttle(path, times=, retry_after=)` (a 429 on demand), `reset_rate_limits`, `calls`, `deliveries`, `create_project("group/sub/name", files=, visibility=)` → a `Project` (`url`, `clone_url`, `id`): `commit`, `create_branch`, `delete_branch`, `fork(namespace, owner)`, `open_mr(source_branch, source=<a fork>, draft=)`, `update_mr`, `close_mr`, `reopen_mr`, `merge_mr`, `approve_mr`, `unapprove_mr`, `add_note`, `delete_note`, `set_variables`/`set_variable`, `add_member`, `add_foreign_hook`, `add_pasted_hook`, `change(archived=, visibility=)`, `state`, `branch_sha`, `mr_refs`, `merge_requests`, `statuses`, `notes`, `hooks` (with their tokens), `variables`, `deliveries`, `send_delivery(event=push\|merge_request, token=, hook_id=, via_tunnel=)`, `resend_delivery(id)`, `git_calls`, `ls_remotes`, `ls_remote_attempts`, `api_calls`, `wait_watcher_passes`, `wait_mrs_listed`. `gl_token` is a token of e2e-bot with `api`; `e2e.gitlab.quote(path)` URL-encodes a project's path, `basic_auth(token)` is git's header. |
| `cloudflare` | `token(permissions)` (all of `Cloudflare.ALL` by default), `settings_token()` (exactly what Gitberth's Settings asks for: `Cloudflare.AS_SETTINGS_ASKS`), `change_token`, `rest(verb, path, token)`, `zone(name)`, `set_team(name)`, `tunnel()`, `ingress()`, `rules_for(host)`, `set_tunnel_config`, `connector()`, `wait_runs(version, network=)`, `visit(url, signed_in_as=)`, `dns_records`, `add_dns_record`, `delete_dns_record`, `access_apps`, `add_access_app`, `delete_access_app`, `options`, `cloudflared_token`. |
| `dockerhub` | The Docker Hub stand-in and `registry.e2e.test`: `seed(repository, tags, registry=, private=, user=, password=, config=, search=)` (tags with one digest name one image), `repo(repository)`, `answer(host, path, status=, retry_after=, reset_in=, remaining=, close=, times=)`, `answers()`, `clear_answers()`, `reset()` (the default seed again, no answers; call it in a `finally` after `seed` or `answer`), `calls(since, host=, path=, by_gitberth=)`, `rest(host, path, token=, basic=)`. |
| `hosts` | The hosts Move in brings apps from (`standins/hosts.py`: Vercel, Netlify, Heroku, Render, Railway, Fly.io): `load(name, state)` (what the host knows from now on, in its own shapes: its tokens, teams, projects or apps, variables, domains; the module's docstring says each host's), `state(name)`, `reset()` (every host empty), `calls(since, name=, path=, method=)` (Gitberth's calls to them, however they were answered). |
| `standins` | `seq()` (a marker), `calls(since, host=, method=, path=, kind=, repo=, unrouted=)`, `fail(path, status=, host=, rate_limit=, ...)` to inject a failure, `clear_failures()`. |
| `engine` | The rig's engine: `inspect`, `running`, `wait_running`, `wait_gone`, `containers`, `container_names`, `env`, `labels`, `image_of`, `mounts`, `host_ports`, `networks`, `address(name, network)`, `exec(name, *cmd, env=)`, `logs(name, since=, streams=)`, `images`, `image_labels`, `volumes`, `anonymous_volumes`, `recreate_fake_cloudflared(token, network)` (then `cloudflare.wait_runs(network=...)`). |
| `page`, `anon_page`, `new_page` | Browser pages (signed in, not signed in, or made on demand). `gitberth.errors(page)` lists the browser's errors on a page. |
| `apps` | `apps.track(app)`: the app is removed, with its images and volumes, when the scenario ends (unless `E2E_KEEP`). The scenario's injected failures are cleared first. |
| `uniq` | `uniq("bp")` → `bp-3fa9`: unique names, so scenarios never collide. |
| `scenario` | `scenario.seq` and `scenario.t0`: where this scenario started, for the stand-ins' calls and Gitberth's log. |
| `baseline` | The session's GitHub token (`baseline["token"]`) and watch interval (10 s). |

`e2e/github_reports.py` reads what GitHub heard from Gitberth about deploys: commit statuses (`statuses`, `wait_status`,
`status_writes`), pull request comments (`wait_comment`, `comment_writes`, `parse_comment`), and every request Gitberth
sent GitHub's API (`leaks` finds text that mustn't be there). It also turns Settings › GitHub integration's switches
(`set_github_switch`) and gives an app variables on its Environment tab (`set_variables`).

`e2e/edge.py` is Gitberth's edge as the scenarios see it. Every app's domains go through it, but an app without
vercel.json's rules gets there a few seconds after its first domain is added, and again after its down page: its server
goes into the edge first, and its route follows once the edge answers for it as the app does. `wait_through_edge(cloudflare, host)` waits for the host's
route to go to the edge and for cloudflared to run it, so a scenario that compares a domain's route before and after
something waits for that first. `sent_to_edge(visit)` says whether cloudflared sent a visit there; `through_edge`,
`edge_service`, `edge_port`, `edge_inspect` and `edge_config` (what it runs) are the rest.

Rules of thumb:

- Check the real effect first: the engine, the app's `/env` or `/build`, or the stand-ins' records. Check the page as
  well when the feature has a screen element.
- Every wait polls with a timeout (`e2e.wait.until`). When it gives up, it says what it saw last. Never sleep longer
  than needed.
- Assert what caused a timing, not how many seconds it took: a busy server (three rigs on one host) stretches seconds,
  never causes. Report the seconds (scenario 14's `report`). To show something happened at once, the scenario takes
  test_14's `slow_polls` fixture: `slow_polls(repo, standins)` sets the watcher to look once a minute and returns its
  look at the repo, and the check is that the effect came before the next poll was due (`at_once`); the interval goes
  back to 10 seconds after the scenario.
- To know the watcher has looked, use `repo.wait_watcher_passes(n, since=marker)`. It counts Gitberth's `ls-remote`s of
  the repo, failed ones too: a look refused at its first request (`GET …/info/refs`, answered 401, 404 or an injected
  failure) gets no further, and counts as one. A clone refused there would count as well. The rig's interval is 10
  seconds.
- Deliveries reach Gitberth only through the route Gitberth set up (see "Deliveries"). That's what proves instant
  deploys work. `send_delivery(via_tunnel=False)` goes straight to Gitberth's container, for checks of its endpoint
  alone: signatures, 405, the size limit, throttling.
- `send_delivery()` goes through Gitberth's own hook unless `hook_id` names another: the newest made through the API,
  else the newest pasted by hand, never another service's. With `url` and `secret` and no hook, it's JSON, as
  Gitberth's hooks are; `content_type="form"` sends form data instead.
- A delivery's sender (`CF-Connecting-IP`) is one of GitHub's hook addresses, and it changes from one second to the
  next. A throttling scenario passes `cf_connecting_ip=` to `send_delivery` for a sender of its own.
- After a change to the tunnel, `cloudflare.wait_runs()` waits for the fake cloudflared to run it, as Gitberth's own
  wait does.
- Scenarios about protection (8, 16, 17) save `cloudflare.settings_token()`, the token a user makes from what Settings
  lists. A token with more permissions hides what a real one would get.
- GitHub's rate limits: `standins.fail(path, host="api.github.com", rate_limit="primary")` or `"secondary"`. An injected
  failure without a body answers in the service's own shape, with the caller's own rate-limit headers (60 an hour
  without a token). The real limits hold too: a scenario that uses one up calls `github.reset_rate_limits()` after.
- GitLab's 429: `gitlab.throttle(path, times=1, retry_after=5)`, for the next calls whose path matches (git's too). A
  scenario that changes `gitlab.options(...)` puts them back with `gitlab.reset_options()` in a `finally`.
- Docker Hub that can't be reached: `dockerhub.answer(host, path, close=True, times=20)`, then `clear_answers()` once
  Gitberth has said so. .NET sends a request again by itself when a kept-alive connection is dropped before any answer,
  once for each such connection it holds, so a few dropped connections alone are not a host that can't be reached.
  Gitberth then leaves the host alone for the rig's `hubWait` (10 s): a scenario that makes it so waits that out before
  it ends (scenario 39's last one does). Answers and searches are kept 10 minutes by query and by repository: a
  scenario that needs a fresh answer uses a query or a repository no other scenario uses.
- A call Gitberth makes that no stand-in route answers fails the scenario (and the run): add the route to the stand-in,
  in GitHub's or Cloudflare's real shape. The scenarios' own `rest()` calls are left out, so a check may ask for a
  missing route on purpose.
- A scenario that changes a global setting (domains, tokens, instant deploys) puts it back in a `finally`. Its injected
  failures are cleared for it, before its apps are removed.
- A scenario that fails because of Gitberth itself stays failing. Report it with its evidence; never weaken the check.

- A new scenario file needs its group in `impact.toml`, and rules for the code it covers (`impact.py check` fails
  without the group).

A failing scenario's report carries its assertion and Gitberth's warnings and errors from its run. Screenshots of its
pages are saved in the rig at `/e2e/out`, and `run.sh test` copies them to `tests/e2e/out/<a|b|c>` with the report and
`junit.xml`. Before the selected tests run, every scenario file is collected: one that doesn't import stops the run
(`a scenario file doesn't import: ...`), since the others import each other's helpers.
