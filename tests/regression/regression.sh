#!/bin/sh
# Gitberth's regression run: the tests, with coverage, then a report another Claude instance can act on
# (tests/regression/README.md). Nothing in it asks an AI anything. From Windows: tests\regression\Run-Regression.cmd,
# which syncs the tree into Ubuntu's own filesystem and runs this there; on a Linux Docker host, from the repo:
#   sh tests/regression/regression.sh [what] [options]
# What (everything with coverage):
#   (nothing)            every suite the repo has: the unit tests, every scenario group, the template smoke (every
#                        template, production timings), the UI tests (tests/Gitberth.UiTests), the docs' screenshots as
#                        tests (tests/e2e/shots) and the end-to-end tooling's own tests (tests/regression/tooling.py)
#   --quick              the unit tests only
#   --groups "NN ..."    those scenario groups, and the unit tests unless --no-unit (31 is the template smoke)
#   --templates [a,b]    with --groups: the template smoke too, every template or those; alone: only those templates
#   --ui, --tooling      with --groups: the UI tests, the tooling's tests too
#   --shots [a,b]        with --groups: the docs' screenshots too, every picture or those; alone: only those pictures
#   --skip a,b           leave suites out: unit, scenarios, templates, ui, shots, tooling (e.g. --skip templates,shots)
#   --no-unit            no unit tests (--skip unit)
#   --plan               say what would run, and touch nothing
# The scenario groups go first, split over the lanes; then each lane takes the next of the rest as it's free (the
# template smoke in shares, the UI tests, the screenshots).
# Options:
#   --lanes N            rigs side by side, 1 to 3 (default: 3 on a host with 12 CPUs and 24 GB for Docker, else 2)
#   --keep               leave the rigs up, and the images the run pulled; by default they're taken down at the end
#   --keep-cache         keep the cache for the next run, which then pulls and builds only what changed: each rig's
#                        engine keeps its images and build cache (its volume, emptied of containers and volumes) and the
#                        framework's images stay; by default nothing stays: the rigs' engines go whole at the end, and
#                        the images this run pulled
#   --cache-gb N         --keep-cache, and the most the rigs' kept engines may take in all (60), in GB as Windows counts
#                        them: one over its third goes whole at the end
#   --no-rerun           don't run the failed tests again
#   --reports DIR        where the report folders go (default ~/gitberth-reports): DIR/<yyyy-MM-dd_HHmm>, DIR/latest
#   --keep-reports N     the newest N report folders stay there (5): at the end the older ones are deleted (not with
#                        --keep; never the run's own, never an --out copy; tests/regression/space.sh prune)
#   --out DIR            a copy of the run's folder in DIR too
#   --target USER@HOST   the tests on that Docker host, over ssh (the report is made here); --ssh CMD (default ssh)
#                        and --key FILE for ssh
#   --down               take every rig down (a, b and c) and stop
#   --no-publish         leave the stats page alone (a full run puts its numbers there: README, "The stats page")
#   --publish-stats RUN  that finished full run onto the stats page again (its folder, or its name in the reports
#                        folder), and nothing else
# A failed scenario, template, UI test or screenshot runs once more, alone on one lane: one that passes then is flaky,
# one that fails again is real (unit and tooling tests aren't rerun).
# The report's folder: report.md (all of it), summary.md (one screen), index.html (line by line), raw/ (the inputs).
# Exit 0 only when every test passed (a flaky one counts as passed), 1 when a test failed or results are missing, 2
# when the run couldn't be made. Caches (NuGet, ReportGenerator) go to ~/gitberth-regression/cache. What the run takes
# on disk is in raw/space.txt and the report's Space rows (from Windows, the launcher adds C:'s free space and the
# virtual disks' sizes, and gives their freed space back: tests/regression/README.md, "Disk space").
# Variables: GBR_SOURCE, GBR_COMMAND and GBR_COMMIT describe the tree for the report (the launcher sets them); run.sh's
# own (E2E_SDK_IMAGE, E2E_DIND_IMAGE, E2E_UI_IMAGE, ...) pass through. The rigs' engines pull Docker Hub's images
# through Google's mirror of it (E2E_DIND_ARGS=--registry-mirror=https://mirror.gcr.io), so their pulls don't count
# against Docker Hub's anonymous limit (100 pulls an hour for this address); E2E_DIND_ARGS= (empty) pulls from Docker
# Hub itself. The report says how many of those pulls were left before and after the run.
# Most functions run through stage, runsh or a trap, which ShellCheck doesn't follow:
# shellcheck disable=SC2329
set -eu

HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(cd "$HERE/../.." && pwd)
SELF=$HERE/regression.sh
RUNSH=$ROOT/tests/e2e/run.sh
BUILDER=$HERE/build_report.py
OUT=$ROOT/tests/e2e/out
STATE=${GBR_STATE:-$HOME/gitberth-regression}
TAB=$(printf '\t')

say() { echo "[regression $(date +%H:%M:%S)] $*"; }
refuse() { echo "[regression] $*" >&2; exit 2; }
usage() { sed -n '2,/^# Most functions run/p' "$SELF" | sed -e '$d' -e 's/^# \{0,1\}//'; }

# ---- options

MODE=full; GROUPS_SEL=""; TEMPLATES=""; NO_UNIT=""; LANES=""; KEEP=""; RERUN=1; REPORTS=${GBR_REPORTS:-$HOME/gitberth-reports}
KEEP_CACHE=""; CACHE_GB=60
COPY_TO=""; TARGET=local; SSH=ssh; KEY=""; ACTION=run; REMOTE_PART=""; KEEP_REPORTS=5
NO_PUBLISH=""; PUBLISH_RUN=""
UI=""; SHOTS=""; TOOLING=""; SKIP=""; SUITES=""

options() {
  while [ $# -gt 0 ]; do
    case $1 in
      --quick) MODE=quick; shift ;;
      --groups)
        [ $# -ge 2 ] || refuse "--groups needs the groups, e.g. --groups \"00 25\""
        MODE=groups; GROUPS_SEL=$(echo "$2" | tr ',' ' '); shift 2 ;;
      --templates)
        if [ $# -ge 2 ] && [ "${2#-}" = "$2" ]; then TEMPLATES=$2; shift 2; else TEMPLATES=all; shift; fi ;;
      --shots)
        if [ $# -ge 2 ] && [ "${2#-}" = "$2" ]; then SHOTS=$2; shift 2; else SHOTS=all; shift; fi ;;
      --ui) UI=1; shift ;;
      --tooling) TOOLING=1; shift ;;
      --skip) [ $# -ge 2 ] || refuse "--skip needs suites, e.g. --skip templates,shots"; SKIP="$SKIP $(echo "$2" | tr ',' ' ')"; shift 2 ;;
      --plan) ACTION=plan; shift ;;
      --no-unit) NO_UNIT=1; shift ;;
      --lanes) [ $# -ge 2 ] || refuse "--lanes needs 1, 2 or 3"; LANES=$2; shift 2 ;;
      --keep) KEEP=1; shift ;;
      --keep-cache) KEEP_CACHE=1; shift ;;
      --cache-gb) [ $# -ge 2 ] || refuse "--cache-gb needs a number of GB"; KEEP_CACHE=1; CACHE_GB=$2; shift 2 ;;
      --no-rerun) RERUN=""; shift ;;
      --reports) [ $# -ge 2 ] || refuse "--reports needs a folder"; REPORTS=$2; shift 2 ;;
      --keep-reports) [ $# -ge 2 ] || refuse "--keep-reports needs a number"; KEEP_REPORTS=$2; shift 2 ;;
      --out) [ $# -ge 2 ] || refuse "--out needs a folder"; COPY_TO=$2; shift 2 ;;
      --target) [ $# -ge 2 ] || refuse "--target needs local or USER@HOST"; TARGET=$2; shift 2 ;;
      --ssh) [ $# -ge 2 ] || refuse "--ssh needs a command"; SSH=$2; shift 2 ;;
      --key) [ $# -ge 2 ] || refuse "--key needs a file"; KEY=$2; shift 2 ;;
      --down) ACTION=down; shift ;;
      --no-publish) NO_PUBLISH=1; shift ;;
      --publish-stats)
        [ $# -ge 2 ] || refuse "--publish-stats needs a run's folder, or its name in the reports folder"
        ACTION=publish; PUBLISH_RUN=$2; shift 2 ;;
      --remote-part) REMOTE_PART=1; shift ;;
      help|-h|--help) usage; exit 0 ;;
      *) refuse "unknown option $1 (regression.sh --help)" ;;
    esac
  done
  case ${LANES:-auto} in auto|1|2|3) ;; *) refuse "--lanes is 1, 2 or 3" ;; esac
  case $CACHE_GB in ''|*[!0-9]*) refuse "--cache-gb takes a number of GB from 1 up, not $CACHE_GB" ;; esac
  [ "$CACHE_GB" -ge 1 ] 2>/dev/null || refuse "--cache-gb takes a number of GB from 1 up, not $CACHE_GB"
  case $KEEP_REPORTS in ''|*[!0-9]*) refuse "--keep-reports takes a number from 1 up, not $KEEP_REPORTS" ;; esac
  [ "$KEEP_REPORTS" -ge 1 ] 2>/dev/null || refuse "--keep-reports takes a number from 1 up, not $KEEP_REPORTS"
  case $TEMPLATES in ''|all) ;; *) echo "$TEMPLATES" | grep -Eq '^[a-z0-9-]+(,[a-z0-9-]+)*$' || refuse "--templates takes a,b (template ids)" ;; esac
  case $SHOTS in ''|all) ;; *) echo "$SHOTS" | grep -Eq '^[a-z0-9-]+(,[a-z0-9-]+)*$' || refuse "--shots takes a,b (picture names)" ;; esac
  for s in $SKIP; do
    case $s in unit|scenarios|templates|ui|shots|tooling) ;; *) refuse "--skip takes unit, scenarios, templates, ui, shots and tooling, not $s" ;; esac
  done
  groups=""
  for g in $GROUPS_SEL; do
    case $g in
      31) [ -n "$TEMPLATES" ] || TEMPLATES=all ;;   # the template smoke: its own suite
      [0-9][0-9]|[0-9][0-9]+slow|@*) groups="$groups $g" ;;
      *) refuse "--groups takes group numbers like \"00 25\" (or 12+slow, @alias), not $g" ;;
    esac
  done
  GROUPS_SEL=${groups# }
  if [ "$MODE" = quick ]; then
    [ -z "$GROUPS_SEL$TEMPLATES$SHOTS$UI$TOOLING" ] || refuse "--quick is the unit tests alone: leave out --groups, --templates, --shots, --ui and --tooling"
    [ -z "$NO_UNIT" ] || refuse "--quick is the unit tests: --no-unit leaves nothing"
  fi
  [ "$MODE" != groups ] || [ -n "$GROUPS_SEL$TEMPLATES" ] || refuse "--groups needs at least one group"
  case $TARGET in local) ;; *@*) ;; *) refuse "--target is local or USER@HOST, not $TARGET" ;; esac
  # The suites: everything by default, the unit tests alone with --quick, the groups and what's added with --groups;
  # then --skip and --no-unit.
  case $MODE in
    quick) SUITES=unit ;;
    groups)
      SUITES="unit${GROUPS_SEL:+ scenarios}${TEMPLATES:+ templates}${UI:+ ui}${SHOTS:+ shots}${TOOLING:+ tooling}" ;;
    *)
      SUITES="unit scenarios templates ui shots tooling"
      [ -n "$TEMPLATES" ] || TEMPLATES=all
      [ -n "$SHOTS" ] || SHOTS=all ;;
  esac
  [ -z "$NO_UNIT" ] || SKIP="$SKIP unit"
  kept=""
  for s in $SUITES; do case " $SKIP " in *" $s "*) ;; *) kept="$kept $s" ;; esac; done
  SUITES=${kept# }
  [ -n "$SUITES" ] || refuse "--skip leaves nothing to run"
  case " $SUITES " in *" unit "*) NO_UNIT="" ;; *) NO_UNIT=1 ;; esac
  has templates || TEMPLATES=""
  has shots || SHOTS=""
  if has ui; then UI=1; else UI=""; fi
  if has tooling; then TOOLING=1; else TOOLING=""; fi
  if [ "$MODE" = groups ]; then TIER=groups; else TIER=full; fi
}

# has <suite>: this run runs it.
has() { case " $SUITES " in *" $1 "*) return 0 ;; *) return 1 ;; esac; }

# The options as words for a remote shell, quoted: the suites as this run has them.
quote() { printf "'%s'" "$(printf '%s' "$1" | sed "s/'/'\\\\''/g")"; }
remote_options() {
  o=""
  case $MODE in
    quick) o="--quick" ;;
    groups)
      o="--groups $(quote "${GROUPS_SEL:-31}")"
      if ! has unit; then o="$o --no-unit"; fi
      if has ui; then o="$o --ui"; fi
      if has tooling; then o="$o --tooling"; fi ;;
    *)
      skip=""
      for s in unit scenarios templates ui shots tooling; do has "$s" || skip="$skip,$s"; done
      [ -z "$skip" ] || o="--skip ${skip#,}" ;;
  esac
  if [ -n "$TEMPLATES" ] && { [ "$MODE" = groups ] || [ "$TEMPLATES" != all ]; }; then
    if [ "$TEMPLATES" = all ]; then o="$o --templates"; else o="$o --templates $(quote "$TEMPLATES")"; fi
  fi
  if [ -n "$SHOTS" ] && { [ "$MODE" = groups ] || [ "$SHOTS" != all ]; }; then
    if [ "$SHOTS" = all ]; then o="$o --shots"; else o="$o --shots $(quote "$SHOTS")"; fi
  fi
  [ -z "$LANES" ] || o="$o --lanes $LANES"
  [ -z "$KEEP" ] || o="$o --keep"
  [ -n "$RERUN" ] || o="$o --no-rerun"
  # The rigs' cache is the remote host's: kept there as here, or not at all.
  [ -z "$KEEP_CACHE" ] || o="$o --cache-gb $CACHE_GB"
  echo "$o"
}

# ---- helpers

# py ARGS: Python 3 here, else in a python image with the tree and the run's folder at the same paths (py_image).
py() {
  if command -v python3 >/dev/null 2>&1; then python3 "$@"; return; fi
  py_image "$@"
}

# py311 ARGS: as py, for what needs Python 3.11 or later (tomllib: the tooling's tests): this host's python3 only when
# it has tomllib (Ubuntu 22.04's is 3.10), else the python image.
py311() {
  if command -v python3 >/dev/null 2>&1 && python3 -c 'import tomllib' >/dev/null 2>&1; then python3 "$@"; return; fi
  py_image "$@"
}

py_image() {
  docker run --rm --label gbe2e.tool=1 --user "$(id -u):$(id -g)" -v "$ROOT:$ROOT" -v "$RUN:$RUN" -w "$ROOT" \
    "${E2E_PYTHON_IMAGE:-python:3.13-alpine}" python3 "$@" </dev/null
}

# fact KEY VALUE: a line of raw/facts.txt (a remote host's part writes raw/host-facts.txt: its folder comes back here).
fact() { printf '%s=%s\n' "$1" "$(printf '%s' "$2" | tr '\n' ' ')" >>"$RAW/${FACTS:-facts.txt}"; }

# stage NAME COMMAND...: a step of the run, timed into raw/stages.txt; its exit code is returned.
stage() {
  name=$1
  shift
  started=$(date +%s)
  say "== $name"
  stage_rc=0
  "$@" || stage_rc=$?
  ended=$(date +%s)
  printf '%s\t%s\t%s\t%s\n' "$name" "$started" "$ended" "$stage_rc" >>"$RAW/stages.txt"
  took=$(awk -v s=$((ended - started)) 'BEGIN { printf "%.1f", s / 60 }')
  say "== $name: done in $took min$([ "$stage_rc" = 0 ] || echo ", exit code $stage_rc")"
  return "$stage_rc"
}

# runsh LOG ARGS...: run.sh ARGS (or GBR_SCRIPT's, e.g. shots/run.sh), in a process group of its own (when it's stopped
# it stops its whole group, which mustn't be this script's), its output on the console and in LOG. Its exit code is
# returned.
runsh() {
  log=$1
  shift
  script=${GBR_SCRIPT:-$RUNSH}
  rm -f "$RAW/.runsh-pid" "$RAW/.runsh-rc"
  if command -v setsid >/dev/null 2>&1; then set -- setsid sh "$script" "$@"; else set -- sh "$script" "$@"; fi
  ( "$@" </dev/null & echo $! >"$RAW/.runsh-pid"; rc=0; wait $! || rc=$?; echo "$rc" >"$RAW/.runsh-rc" ) 2>&1 \
    | (trap '' INT TERM HUP; exec tee -a "$log") &
  wait $! || true
  rc=$(cat "$RAW/.runsh-rc" 2>/dev/null || echo 1)
  rm -f "$RAW/.runsh-pid" "$RAW/.runsh-rc"
  return "$rc"
}

# Stopped (Ctrl-C, or the window closed): run.sh's group stopped, the rigs taken down (unless --keep), and the report
# of what there is.
STOPPING=""
on_signal() {
  [ -z "$STOPPING" ] || exit "$1"
  STOPPING=1
  # Whatever happens to the console from here on, the rigs still go and the report is still made.
  set +e
  trap '' INT TERM HUP PIPE
  say "stopped: ending run.sh, then the rigs and the report"
  pid=$(cat "$RAW/.runsh-pid" 2>/dev/null || true)
  # run.sh's whole group (dash takes -PID without --), else run.sh, which stops its group itself.
  if [ -n "$pid" ]; then kill -TERM "-$pid" 2>/dev/null || kill -TERM "$pid" 2>/dev/null || true; sleep 3; fi
  [ -z "${stats_pid:-}" ] || kill "$stats_pid" 2>/dev/null || true
  fact aborted "stopped by a signal (Ctrl-C, or the window closed)"
  # What the stopped run.sh left running carries on without it (the scenarios in the rigs, the unit tests' container):
  # without --keep, its rigs and containers go at once.
  [ -n "$KEEP" ] || teardown force || true
  [ -n "$KEEP" ] || docker_after
  # A remote host's part: the caller makes the report of what it brings back.
  [ -z "$REMOTE_PART" ] || exit "$1"
  finish "$1"
}

# lanes_auto: what fits this Docker host: 3 lanes with 12 CPUs and 24 GB, else 2 (each lane is a rig: its own engine,
# Gitberth, a browser and the apps it deploys).
lanes_auto() {
  cpus=$(docker info --format '{{.NCPU}}' 2>/dev/null || echo 0)
  mem=$(docker info --format '{{.MemTotal}}' 2>/dev/null || echo 0)
  gb=$(awk -v m="$mem" 'BEGIN { printf "%d", m / 1073741824 }')
  if [ "$cpus" -ge 12 ] && [ "$gb" -ge 24 ]; then echo 3; else echo 2; fi
}

host_facts() {
  if grep -qi microsoft /proc/version 2>/dev/null; then
    fact host "this PC: WSL2 ${WSL_DISTRO_NAME:-Linux} ($(uname -r)), user $(id -un)"
  else
    fact host "$(uname -n): $(uname -sr), user $(id -un)"
  fi
  info=$(docker info --format '{{.ServerVersion}}|{{.OperatingSystem}}|{{.NCPU}}|{{.MemTotal}}|{{.CgroupVersion}}' 2>/dev/null || true)
  fact docker "$(echo "$info" | awk -F'|' 'NF >= 5 {
    printf "engine %s (%s), %s CPUs, %.1f GB of memory, cgroup v%s", $1, $2, $3, $4 / 1073741824, $5 }')"
}

# hub_left: Docker Hub's anonymous pulls left for this address in its window, "91 of 100 per 3600 s" (a HEAD of its
# test repository, which isn't counted as a pull); nothing when it can't be read.
hub_left() {
  command -v curl >/dev/null 2>&1 || return 0
  t=$(curl -fsS -m 15 "https://auth.docker.io/token?service=registry.docker.io&scope=repository:ratelimitpreview/test:pull" \
    2>/dev/null | sed -n 's/.*"token": *"\([^"]*\)".*/\1/p')
  [ -n "$t" ] || return 0
  h=$(curl -fsS -m 15 --head -H "Authorization: Bearer $t" https://registry-1.docker.io/v2/ratelimitpreview/test/manifests/latest \
    2>/dev/null | tr -d '\r' | tr '[:upper:]' '[:lower:]')
  limit=$(echo "$h" | sed -n 's/^ratelimit-limit: *\([0-9]*\).*/\1/p')
  window=$(echo "$h" | sed -n 's/^ratelimit-limit: *[0-9]*;w=\([0-9]*\).*/\1/p')
  left=$(echo "$h" | sed -n 's/^ratelimit-remaining: *\([0-9]*\).*/\1/p')
  [ -z "$left" ] || echo "$left of ${limit:-?}${window:+ per $window s}"
}

# The SDK image a coverage run compiles Gitberth with (run.sh's cov_sdk: E2E_SDK_IMAGE by its digest), for run.sh's
# runs and the rerun alike.
cov_sdk() {
  img=${E2E_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
  docker image inspect "$img" >/dev/null 2>&1 || docker pull -q "$img" >/dev/null || return 1
  digest=$(docker image inspect -f '{{range .RepoDigests}}{{println .}}{{end}}' "$img" | grep -F "${img%:*}@" | head -n 1 || true)
  echo "${digest:-$img}"
}

# ---- the tests (here, or the host's part of a remote run)

images_of() { docker image ls --no-trunc --format '{{.ID}} {{.Repository}}:{{.Tag}}' 2>/dev/null | sort; }

# While the scenarios run: each rig's CPU and memory every 20 s, into raw/logs/stats.tsv (the report gives the peaks:
# what a lane costs this host).
sample_stats() {
  while :; do
    now=$(date +%s)
    docker stats --no-stream --format '{{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}' 2>/dev/null | grep '^gitberth-e2e' \
      | sed "s/^/$now$TAB/" >>"$RAW/logs/stats.tsv" || true
    sleep 20
  done
}

run_tests() {
  mkdir -p "$CACHE/nuget" "$CACHE/tools"
  E2E_NUGET_VOLUME=$CACHE/nuget
  E2E_TOOLS_VOLUME=$CACHE/tools
  export E2E_NUGET_VOLUME E2E_TOOLS_VOLUME
  images_of >"$RAW/images-before.txt"
  rm -rf "$OUT"
  if ! stage "the SDK image" prepare_sdk; then
    fact aborted "the SDK image (${E2E_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}) couldn't be pulled"
    return 2
  fi
  if has tooling; then
    stage "tooling tests" tooling_tests || true
  fi
  if [ "$SUITES" = unit ] || [ "$SUITES" = "unit tooling" ]; then
    stage "unit tests" runsh "$RAW/logs/main.log" unit --coverage || true
  elif [ "$SUITES" != tooling ]; then
    stage "plan" make_plan || { fact aborted "the plan couldn't be made (raw/plan.txt)"; return 2; }
    set -- run-plan "$RAW/plan.tsv" --coverage
    [ -z "$NO_UNIT" ] || set -- "$@" --no-unit
    sample_stats </dev/null >/dev/null 2>&1 &
    stats_pid=$!
    stage "the tests ($(echo "${SUITES% tooling}" | sed 's/ /, /g'))" runsh "$RAW/logs/main.log" "$@" || true
    kill "$stats_pid" 2>/dev/null || true
  fi
  collect main
  if [ "$MODE" != quick ] && [ -n "$RERUN" ] && [ -f "$RAW/plan.tsv" ]; then
    stage "rerun of the failed tests" rerun || true
  fi
  if [ -d "$RAW/rerun" ]; then
    stage "coverage report" runsh "$RAW/logs/report.log" report "$RAW" || true
    if [ -d "$OUT/coverage" ]; then rm -rf "$RUN/html"; mv "$OUT/coverage" "$RUN/html"; fi
    rm -rf "$OUT"
  fi
  [ ! -f "$RUN/html/summary.txt" ] || cp "$RUN/html/summary.txt" "$RAW/coverage-summary.txt"
}

prepare_sdk() {
  E2E_COV_SDK=$(cov_sdk) || return 1
  export E2E_COV_SDK
  say "SDK: $E2E_COV_SDK"
}

# tooling_tests: the end-to-end tooling's own tests (tests/regression/tooling.py), into tests/e2e/out/tooling (with
# suite.txt and took.txt, as run.sh's runs have them).
tooling_tests() {
  mkdir -p "$OUT/tooling"
  echo tooling >"$OUT/tooling/suite.txt"
  t0=$(date +%s); trc=0
  py311 "$HERE/tooling.py" "$OUT/tooling" --tree "$ROOT" >"$RAW/logs/tooling.log" 2>&1 </dev/null || trc=$?
  echo "$trc $(($(date +%s) - t0))" >"$OUT/tooling/took.txt"
  tail -n 1 "$RAW/logs/tooling.log"
}

# make_plan [plan.tsv plan.txt]: run.sh's plan of the scenario groups (full, or --groups'), then the rest of the suites
# as a queue the lanes take from (plan.py): raw/plan.tsv and raw/plan.txt by default.
make_plan() {
  tsv=${1:-$RAW/plan.tsv}
  txt=${2:-$RAW/plan.txt}
  groups_tsv=-
  rc=0
  : >"$txt"
  if has scenarios; then
    groups_tsv=$tsv.groups
    set -- plan "$TIER" --lanes "$LANES" --out "$groups_tsv"
    # Group numbers, one word each.
    # shellcheck disable=SC2086
    [ "$TIER" != groups ] || set -- "$@" $GROUPS_SEL
    sh "$RUNSH" "$@" >"$txt" 2>&1 </dev/null || rc=$?
  fi
  if [ "$rc" = 0 ]; then
    set -- "$groups_tsv" --lanes "$LANES" --root "$ROOT" --out "$tsv"
    [ -z "$TEMPLATES" ] || set -- "$@" --templates "$TEMPLATES"
    [ -z "$UI" ] || set -- "$@" --ui
    [ -z "$SHOTS" ] || set -- "$@" --shots "$SHOTS"
    py "$HERE/plan.py" "$@" >>"$txt" 2>&1 </dev/null || rc=$?
  fi
  rm -f "$tsv.groups"
  cat "$txt"
  return "$rc"
}

# collect main|rerun: tests/e2e/out into raw/<what>, its merged coverage report into html/.
collect() {
  if [ -d "$OUT/coverage" ]; then rm -rf "$RUN/html"; mv "$OUT/coverage" "$RUN/html"; fi
  rm -rf "${RAW:?}/$1"
  if [ -d "$OUT" ]; then mv "$OUT" "$RAW/$1"; else mkdir -p "$RAW/$1"; fi
}

# The failed tests, once more, each suite's alone on one rig (with coverage): the scenarios, the template smoke's failed
# templates (with its production timings) and the failed UI tests on the first rig, the failed screenshots (with every
# set-up step) on the rig that took them, whose network is the screenshots' LAN.
rerun() {
  py "$BUILDER" failed-ids "$RAW/main" >"$RAW/failed.txt" || { say "couldn't read the failures (above)"; return 1; }
  set --
  while IFS="$TAB" read -r what value _; do [ "$what" != test ] || set -- "$@" "$value"; done <"$RAW/failed.txt"
  templates=$(sed -n "s/^templates$TAB//p" "$RAW/failed.txt")
  ui=$(sed -n "s/^ui$TAB//p" "$RAW/failed.txt")
  shots_rig=$(sed -n "s/^shots${TAB}\([abc]\)${TAB}.*/\1/p" "$RAW/failed.txt")
  shots=$(sed -n "s/^shots${TAB}[abc]${TAB}//p" "$RAW/failed.txt")
  if [ $# = 0 ] && [ -z "$templates$ui$shots" ]; then
    say "no test failed: nothing to run again"
    return 0
  fi
  { for t in "$@"; do echo "$t"; done
    [ -z "$templates" ] || echo "test_31_template_smoke.py::test_31_template_smoke"
    [ -z "$ui" ] || echo "ui: $ui"
    [ -z "$shots" ] || echo "shots: $shots"
  } >"$RAW/rerun.txt"
  say "running the failed tests again: $(tr '\n' ' ' <"$RAW/rerun.txt")"
  rc=0
  if [ $# -gt 0 ]; then
    E2E_COVERAGE=1 E2E_OUT_NAME=rerun runsh "$RAW/logs/rerun.log" test -v "$@" || rc=$?
    [ ! -d "$OUT/rerun" ] || echo scenarios >"$OUT/rerun/suite.txt"
  fi
  if [ -n "$templates" ]; then
    [ "$templates" != "*" ] || templates=$([ "$TEMPLATES" = all ] && echo "" || echo "$TEMPLATES")
    E2E_COVERAGE=1 E2E_TIMINGS=production E2E_TEMPLATES=$templates E2E_OUT_NAME=rerun-templates \
      runsh "$RAW/logs/rerun.log" test -v -k test_31_template_smoke || rc=$?
    [ ! -d "$OUT/rerun-templates" ] || echo templates >"$OUT/rerun-templates/suite.txt"
  fi
  if [ -n "$ui" ]; then
    [ "$ui" != "*" ] || ui=""
    E2E_COVERAGE=1 E2E_OUT_NAME=rerun-ui runsh "$RAW/logs/rerun.log" ui ${ui:+"$ui"} || rc=$?
    [ ! -d "$OUT/rerun-ui" ] || echo ui >"$OUT/rerun-ui/suite.txt"
  fi
  if [ -n "$shots" ]; then
    # Every set-up step runs again, and the failed pictures (-: only steps failed; *: the run left no results).
    case $shots in -) set -- --test -k step ;; '*') set -- --test ;; *) set -- --test "$shots" ;; esac
    GBR_SCRIPT=$ROOT/tests/e2e/shots/run.sh E2E_COVERAGE=1 E2E_INSTANCE=$([ "$shots_rig" = a ] || echo "$shots_rig") \
      E2E_OUT_NAME=rerun-shots runsh "$RAW/logs/rerun.log" "$@" || rc=$?
    [ ! -d "$OUT/rerun-shots" ] || echo shots >"$OUT/rerun-shots/suite.txt"
  fi
  rm -rf "$OUT/coverage"
  collect rerun
  return "$rc"
}

# teardown [force]: the rigs this run used (and the first, which the rerun uses) taken down (run.sh down), the caches
# given back to this user. Nothing stays by default: the rigs' volumes go, and the images the run pulled. With
# --keep-cache each rig's engine keeps its images and build cache for the next run (run.sh down --keep-images: its
# volume stays, emptied of containers and volumes) within --cache-gb (keep_cache), as do the framework's images.
# force, after a stop: what the stopped run.sh started and that carries on without it goes first (the unit tests' or
# the report's container), and each rig is removed whole as run.sh down removes it, even while its scenarios still
# run.
teardown() {
  case $MODE in quick) rigs="" ;; *) rigs=$(case ${LANES:-2} in 1) echo a ;; 2) echo "a b" ;; *) echo "a b c" ;; esac) ;; esac
  if [ "${1:-}" = force ]; then
    # The unit tests', the report's and the UI tests' containers: the framework's helpers (run.sh labels them), not
    # whatever else runs the same images.
    ids=$( { docker ps -aq --filter label=gbe2e.tool=1; docker ps -aq --filter label=gbe2e.ui; } 2>/dev/null | sort -u || true)
    # The IDs, one word each.
    # shellcheck disable=SC2086
    [ -z "$ids" ] || docker rm -fv $ids >/dev/null 2>&1 || true
  fi
  cached=""
  for l in $rigs; do
    i=$([ "$l" = a ] || echo "$l")
    if [ "${1:-}" = force ]; then
      s=${i:+-$i}
      docker rm -fv "gitberth-e2e$s" >/dev/null 2>&1 || true
      docker volume rm "gitberth-e2e$s" >/dev/null 2>&1 || true
      docker network rm "gbe2e-lan$s" >/dev/null 2>&1 || true
      say "removed gitberth-e2e$s, its volume and its network gbe2e-lan$s"
    elif [ -z "$KEEP_CACHE" ]; then
      E2E_INSTANCE=$i sh "$RUNSH" down </dev/null || say "rig $l couldn't be taken down (above)"
    else
      out=$(E2E_INSTANCE=$i sh "$RUNSH" down --keep-images </dev/null) || say "rig $l couldn't be taken down (above)"
      printf '%s\n' "$out" | grep -v '^kept=' || true
      # A rig this run didn't start says nothing kept: its volume (an earlier run's cache) stays, as capped then.
      b=$(printf '%s\n' "$out" | sed -n 's/^kept=//p' | tail -n 1)
      [ -z "$b" ] || cached="$cached gitberth-e2e${i:+-$i}:$b"
    fi
  done
  give_back_caches
  images_of >"$RAW/images-after.txt"
  if [ "${1:-}" != force ] && [ -n "$KEEP_CACHE" ]; then
    keep_cache "$cached"
    return 0
  fi
  sdk_repo=${E2E_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
  ui_repo=${E2E_UI_IMAGE:-mcr.microsoft.com/playwright/dotnet:x}
  # Images the run pulled: in the list now, not before, and one of run.sh's own (the UI tests' Playwright too). An
  # empty list before (no images at all, after a -Clean) counts; no list (the run stopped before it) removes nothing.
  [ -f "$RAW/images-before.txt" ] || return 0
  awk 'FILENAME == ARGV[1] { before[$1] = 1; next } !($1 in before) { print }' "$RAW/images-before.txt" "$RAW/images-after.txt" \
    | while read -r id name; do
        case $name in
          "${sdk_repo%:*}":*|"${sdk_repo%:*}@"*|"${ui_repo%:*}":*|python:3.13-alpine|"${E2E_DIND_IMAGE:-docker:29-dind}")
            docker image rm "$id" >/dev/null 2>&1 && say "removed the image $name (this run pulled it)" || true ;;
        esac
      done
}

# keep_cache "VOLUME:BYTES ...": the rigs' engines this run kept for the next one, each with what its images and build
# cache take. Each may take a third of --cache-gb (three rigs at most), so all of them together stay within it: one over
# its share goes whole (the next run on that rig pulls and builds afresh). GB as Windows and the report count them
# (powers of 1024), so a share and what's kept read in the same unit. What stays, and what went, recorded in
# raw/space.txt for the report's Space rows (rigcache.*).
keep_cache() {
  share=$((CACHE_GB * 1073741824 / 3))
  for k in $1; do
    v=${k%%:*}
    b=${k#*:}
    case $b in ''|*[!0-9]*) b=0 ;; esac
    if [ "$b" -gt "$share" ]; then
      docker volume rm "$v" >/dev/null 2>&1 || true
      say "the cache: $v took $((b / 1048576)) MB, over its share of $((share / 1048576)) MB, so it went whole"
      echo "rigcache.dropped.$v=$b" >>"$RAW/space.txt"
    else
      say "the cache: $v keeps $((b / 1048576)) MB of images and build cache for the next run"
      echo "rigcache.kept.$v=$b" >>"$RAW/space.txt"
    fi
  done
  echo "rigcache.cap_gb=$CACHE_GB" >>"$RAW/space.txt"
}

# Files the containers wrote into the caches are root's: given back to this user, so they can be deleted.
give_back_caches() {
  [ "$(id -u)" != 0 ] || return 0
  [ -d "$CACHE" ] || return 0
  img=${E2E_COV_SDK:-}
  [ -n "$img" ] && docker image inspect "$img" >/dev/null 2>&1 || img=${E2E_DIND_IMAGE:-docker:29-dind}
  docker image inspect "$img" >/dev/null 2>&1 || return 0
  docker run --rm --label gbe2e.tool=1 --entrypoint chown -v "$CACHE:/cache" "$img" -R "$(id -u):$(id -g)" /cache \
    >/dev/null 2>&1 || true
}

docker_after() {
  {
    docker ps -a --filter name=gitberth-e2e --format 'container {{.Names}} ({{.Status}})' 2>/dev/null
    docker ps -a --filter name=gbe2e --format 'container {{.Names}} ({{.Status}})' 2>/dev/null
    docker ps -a --filter label=gbe2e.tool=1 --format 'container {{.Names}} ({{.Status}})' 2>/dev/null
    docker network ls --format '{{.Name}}' 2>/dev/null | grep '^gbe2e' | sed 's/^/network /'
    docker volume ls --format '{{.Name}}' 2>/dev/null | grep -E '^(gitberth-e2e|gbe2e-)' | sed 's/^/volume /'
  } | sort -u >"$RAW/docker-after.txt" || true
  [ -s "$RAW/docker-after.txt" ] || echo "nothing of the rigs' is left (no gitberth-e2e or gbe2e- container, network or volume)" \
    >"$RAW/docker-after.txt"
  images=$(docker image ls --format '{{.Repository}}:{{.Tag}} {{.Size}}' 2>/dev/null \
    | grep -E '^(mcr.microsoft.com/dotnet/sdk|mcr.microsoft.com/playwright/dotnet|docker|python):' \
    | tr '\n' ',' | sed 's/,$//; s/,/, /g')
  [ -z "$images" ] || echo "images kept: $images" >>"$RAW/docker-after.txt"
}

# ---- a remote run: the tree there, its tests there, the run's folder back here

ssh_() {
  set -- -o ConnectTimeout=20 -o ServerAliveInterval=30 "$TARGET" "$@"
  [ -z "$KEY" ] || set -- -i "$KEY" "$@"
  "$SSH" "$@"
}

run_remote() {
  rdir=gitberth-regression-$(basename "$RUN")
  say "uploading the tree to $TARGET:~/$rdir"
  tar -C "$ROOT" --exclude=./tests/e2e/out --exclude=./.git -czf - . \
    | ssh_ "rm -rf \"\$HOME/$rdir\" && mkdir -p \"\$HOME/$rdir/tree\" && tar -xzf - -C \"\$HOME/$rdir/tree\"" \
    || { fact aborted "the tree couldn't be uploaded to $TARGET"; return 2; }
  rc=0
  ssh_ "cd \"\$HOME/$rdir/tree\" && GBR_RUN_DIR=\"\$HOME/$rdir/run\" GBR_LOCKED= \
    sh tests/regression/regression.sh --remote-part $(remote_options)" </dev/null || rc=$?
  say "bringing the run's folder back from $TARGET"
  if ! ssh_ "cd \"\$HOME/$rdir/run\" && tar -czf - ." | tar -xzf - -C "$RUN"; then
    fact aborted "the run's folder couldn't be brought back from $TARGET"
    rc=2
  fi
  ssh_ "rm -rf \"\$HOME/$rdir\"" </dev/null || true
  return "$rc"
}

# ---- the end: the report, the latest link, the old reports, a copy

# space_figures: the report folders but the newest --keep-reports deleted (not with --keep: nothing is given back
# then), what the framework's folders take recorded in raw/space.txt (tests/regression/space.sh), and the report's
# Space rows made of them. After the report and the latest link, so the comparison with the previous run is made
# first. From Windows, the launcher then adds C:'s free space and the virtual disks' sizes, once it has given their
# freed space back, and makes the rows again.
space_figures() {
  if [ -z "$KEEP" ]; then
    sh "$HERE/space.sh" prune --reports "$REPORTS" --state "$STATE" --keep-reports "$KEEP_REPORTS" --run "$RUN" \
      --record "$RAW/space.txt" || say "not every old report folder could be deleted (above)"
  else
    echo "given_back=--keep (the rigs and the images the run pulled stay; no report folder is deleted)" >>"$RAW/space.txt"
  fi
  sh "$HERE/space.sh" sizes --reports "$REPORTS" --state "$STATE" --record "$RAW/space.txt" || true
  [ ! -f "$RUN/report.md" ] || py "$BUILDER" space "$RUN" >/dev/null || true
}

finish() {
  fact ended "$(date +%s)"
  fact hub_after "$(hub_left)"
  size() { du -sh "$1" 2>/dev/null | cut -f1; }
  dockerdisk=$(docker system df --format '{{.Type}} {{.Size}}' 2>/dev/null | tr '\n' ',' | sed 's/,$//; s/,/, /g')
  fact disk "this run's folder $(size "$RUN"); the tree's copy $(size "$ROOT"); caches $(size "$CACHE") ($CACHE); Docker's own disk: $dockerdisk"
  rc=0
  py "$BUILDER" "$RUN" --tree "$ROOT" || rc=$?
  ln -sfn "$(basename "$RUN")" "$REPORTS/latest" 2>/dev/null || true
  space_figures
  if [ -n "$COPY_TO" ]; then
    if mkdir -p "$COPY_TO" && cp -R "$RUN" "$COPY_TO/"; then say "copied to $COPY_TO/$(basename "$RUN")"; else say "couldn't copy it to $COPY_TO"; fi
  fi
  [ -f "$RUN/summary.md" ] && cat "$RUN/summary.md"
  say "report: $RUN/report.md"
  # A full run that got this far puts its numbers on the stats page (README, "The stats page"); anything else doesn't.
  if [ -z "$NO_PUBLISH" ] && [ -f "$RUN/results.json" ]; then
    sh "$HERE/publish-stats.sh" "$RUN" --if-full || say "the stats page isn't updated this time (above)"
  fi
  case $rc in 0|1) ;; *) say "the report couldn't be made (above)"; rc=2 ;; esac
  [ -z "$1" ] || [ "$1" = 0 ] || rc=$1
  rm -f "$RAW/.runsh-pid" "$RAW/.runsh-rc"
  exit "$rc"
}

# ---- main

options "$@"
CACHE=$STATE/cache
# The rigs' engines pull Docker Hub's images through its mirror unless E2E_DIND_ARGS says otherwise (empty: Docker Hub).
if [ -z "${E2E_DIND_ARGS+set}" ]; then E2E_DIND_ARGS=--registry-mirror=https://mirror.gcr.io; fi
export E2E_DIND_ARGS

# --plan: what would run, from this tree; nothing is locked, written or started.
if [ "$ACTION" = plan ]; then
  RUN=$(mktemp -d "${TMPDIR:-/tmp}/gbr-plan.XXXXXX")
  trap 'rm -rf "$RUN"' EXIT
  if [ "$MODE" != quick ] && [ -z "$LANES" ]; then
    if docker info >/dev/null 2>&1; then LANES=$(lanes_auto); else LANES=2; fi
  fi
  echo "suites: $SUITES"
  has unit && echo "unit: dotnet test tests/Gitberth.Tests, with coverage, beside the rigs' start"
  has tooling && echo "tooling: tests/regression/tooling.py (tests/e2e/impact_test.py, tests/e2e/shots/stale_test.py), first"
  if [ "$SUITES" != unit ] && [ "$SUITES" != "unit tooling" ] && [ "$SUITES" != tooling ]; then
    echo "lanes: $LANES; the rigs' engines: ${E2E_DIND_ARGS:-Docker Hub itself}"
    make_plan "$RUN/plan.tsv" "$RUN/plan.txt" >/dev/null || { cat "$RUN/plan.txt"; exit 2; }
    cat "$RUN/plan.txt"
    echo "the plan run.sh run-plan gets:"
    sed 's/^/  /' "$RUN/plan.tsv"
  fi
  exit 0
fi

if [ "$ACTION" = publish ]; then
  case $PUBLISH_RUN in */*) ;; *) PUBLISH_RUN=$REPORTS/$PUBLISH_RUN ;; esac
  exec sh "$HERE/publish-stats.sh" "$PUBLISH_RUN"
fi

if [ "$ACTION" = down ]; then
  for i in "" b c; do
    if [ "$TARGET" = local ]; then
      E2E_INSTANCE=$i sh "$RUNSH" down || true
    else
      # run.sh itself, through ssh's input: down needs nothing else of the tree.
      ssh_ "E2E_INSTANCE=$i sh -s down" <"$RUNSH" || true
    fi
  done
  exit 0
fi

# The host's part of a remote run: the tests into GBR_RUN_DIR, no report (the caller makes it).
if [ -n "$REMOTE_PART" ]; then
  RUN=${GBR_RUN_DIR:?}
  RAW=$RUN/raw
  FACTS=host-facts.txt
  mkdir -p "$RAW/logs"
  host_facts
  if [ "$MODE" != quick ]; then
    [ -n "$LANES" ] || LANES=$(lanes_auto)
    fact lanes "$LANES"
  fi
  trap 'on_signal 130' INT
  trap 'on_signal 143' TERM
  trap 'on_signal 129' HUP
  run_tests || true
  [ -n "$KEEP" ] || stage "teardown" teardown || true
  docker_after
  exit 0
fi

# One run at a time on this machine: the launcher holds the lock already (GBR_LOCKED=1, its descriptor 6).
mkdir -p "$STATE"
if [ "${GBR_LOCKED:-}" != 1 ] && command -v flock >/dev/null 2>&1; then
  exec 6>>"$STATE/.lock"
  flock -n 6 || refuse "another regression run is under way on this machine (it holds $STATE/.lock); try again when it ends"
  GBR_LOCKED=1
  export GBR_LOCKED
fi

# Everything printed goes to the console and to the run's raw/logs/console.log: this script runs again under tee.
if [ -z "${GBR_RUN:-}" ]; then
  mkdir -p "$REPORTS" || refuse "can't make $REPORTS"
  stamp=$(date +%Y-%m-%d_%H%M)
  RUN=$REPORTS/$stamp
  n=2
  while [ -e "$RUN" ]; do RUN=$REPORTS/${stamp}_$n; n=$((n + 1)); done
  mkdir -p "$RUN/raw/logs"
  echo "$RUN" >"$STATE/last-run"
  # Stopped (Ctrl-C, the window closed), the run below takes its rigs down and makes its report: this half and the log
  # stay until it has.
  trap ':' INT TERM HUP
  { trap ':' INT TERM HUP; rc=0; GBR_RUN=$RUN sh "$SELF" "$@" || rc=$?; echo "$rc" >"$RUN/raw/.exit"; } 2>&1 \
    | (trap '' INT TERM HUP; exec tee -a "$RUN/raw/logs/console.log")
  rc=$(cat "$RUN/raw/.exit" 2>/dev/null || echo 2)
  rm -f "$RUN/raw/.exit"
  exit "$rc"
fi

RUN=$GBR_RUN
RAW=$RUN/raw
trap 'on_signal 130' INT
trap 'on_signal 143' TERM
trap 'on_signal 129' HUP
fact stamp "$(basename "$RUN")"
fact started "$(date +%s)"
fact mode "$MODE"
fact suites "$SUITES"
fact groups "$GROUPS_SEL"
fact templates "$TEMPLATES"
fact shots "$SHOTS"
fact skip "$SKIP"
fact no_unit "${NO_UNIT:-0}"
fact mirror "${E2E_DIND_ARGS:-none (Docker Hub itself)}"
fact hub_before "$(hub_left)"
fact keep "${KEEP:-0}"
fact cache "$([ -n "$KEEP_CACHE" ] && echo "on, $CACHE_GB GB at most" || echo "off")"
fact rerun "${RERUN:-0}"
fact target "$TARGET"
fact tree "$ROOT"
fact source "${GBR_SOURCE:-$ROOT}"
fact command "${GBR_COMMAND:-sh tests/regression/regression.sh $*}"
[ -z "${GBR_COMMIT:-}" ] || fact commit "$GBR_COMMIT"
say "a regression run into $RUN"

if [ "$TARGET" = local ]; then
  if ! docker info >/dev/null 2>&1; then
    fact aborted "Docker isn't reachable here (docker info failed): start Docker Desktop, and turn on its WSL integration for this distro"
    say "Docker isn't reachable: docker info failed"
    finish 2
  fi
  host_facts
  if [ "$MODE" = quick ]; then
    say "the unit tests, with coverage"
  else
    [ -n "$LANES" ] || LANES=$(lanes_auto)
    fact lanes "$LANES"
    say "suites: $SUITES$([ -z "$GROUPS_SEL" ] || echo "; groups $GROUPS_SEL")$([ -z "$TEMPLATES" ] || echo "; templates $TEMPLATES")$([ -z "$SHOTS" ] || echo "; pictures $SHOTS"); with coverage, on $LANES lane(s)"
  fi
  run_tests || true
  if [ -z "$KEEP" ]; then
    stage "teardown" teardown || true
  else
    say "--keep: the rigs stay up (regression.sh --down, or Run-Regression.cmd -Down, takes them down)"
  fi
  docker_after
else
  fact lanes "${LANES:-auto}"
  stage "remote run on $TARGET" run_remote || true
fi
finish ""
