#!/bin/sh
# Gitberth's regression run: the tests, with coverage, then a report another Claude instance can act on
# (tests/regression/README.md). Nothing in it asks an AI anything. From Windows: tests\regression\Run-Regression.cmd,
# which syncs the tree into Ubuntu's own filesystem and runs this there; on a Linux Docker host, from the repo:
#   sh tests/regression/regression.sh [what] [options]
# What (everything with coverage):
#   (nothing)            the unit tests and every scenario group (run.sh full)
#   --quick              the unit tests only
#   --groups "NN ..."    those scenario groups, and the unit tests unless --no-unit
#   --templates [a,b]    the template smoke too: every template, or those
#   --no-unit            no unit tests
# Options:
#   --lanes N            rigs side by side, 1 to 3 (default: 3 on a host with 12 CPUs and 24 GB for Docker, else 2)
#   --keep               leave the rigs up, and the images the run pulled; by default they're taken down at the end
#   --no-rerun           don't run the failed scenarios again
#   --reports DIR        where the report folders go (default ~/gitberth-reports): DIR/<yyyy-MM-dd_HHmm>, DIR/latest
#   --out DIR            a copy of the run's folder in DIR too
#   --target USER@HOST   the tests on that Docker host, over ssh (the report is made here); --ssh CMD (default ssh)
#                        and --key FILE for ssh
#   --down               take every rig down (a, b and c) and stop
# A failed scenario runs once more, alone on one lane: one that passes then is flaky, one that fails again is real.
# The report's folder: report.md (all of it), summary.md (one screen), index.html (line by line), raw/ (the inputs).
# Exit 0 only when every test passed (a flaky one counts as passed), 1 when a test failed or results are missing, 2
# when the run couldn't be made. Caches (NuGet, ReportGenerator) go to ~/gitberth-regression/cache.
# Variables: GBR_SOURCE, GBR_COMMAND and GBR_COMMIT describe the tree for the report (the launcher sets them); run.sh's
# own (E2E_SDK_IMAGE, E2E_DIND_IMAGE, ...) pass through.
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
COPY_TO=""; TARGET=local; SSH=ssh; KEY=""; ACTION=run; REMOTE_PART=""

options() {
  while [ $# -gt 0 ]; do
    case $1 in
      --quick) MODE=quick; shift ;;
      --groups)
        [ $# -ge 2 ] || refuse "--groups needs the groups, e.g. --groups \"00 25\""
        MODE=groups; GROUPS_SEL=$(echo "$2" | tr ',' ' '); shift 2 ;;
      --templates)
        if [ $# -ge 2 ] && [ "${2#-}" = "$2" ]; then TEMPLATES=$2; shift 2; else TEMPLATES=all; shift; fi ;;
      --no-unit) NO_UNIT=1; shift ;;
      --lanes) [ $# -ge 2 ] || refuse "--lanes needs 1, 2 or 3"; LANES=$2; shift 2 ;;
      --keep) KEEP=1; shift ;;
      --no-rerun) RERUN=""; shift ;;
      --reports) [ $# -ge 2 ] || refuse "--reports needs a folder"; REPORTS=$2; shift 2 ;;
      --out) [ $# -ge 2 ] || refuse "--out needs a folder"; COPY_TO=$2; shift 2 ;;
      --target) [ $# -ge 2 ] || refuse "--target needs local or USER@HOST"; TARGET=$2; shift 2 ;;
      --ssh) [ $# -ge 2 ] || refuse "--ssh needs a command"; SSH=$2; shift 2 ;;
      --key) [ $# -ge 2 ] || refuse "--key needs a file"; KEY=$2; shift 2 ;;
      --down) ACTION=down; shift ;;
      --remote-part) REMOTE_PART=1; shift ;;
      help|-h|--help) usage; exit 0 ;;
      *) refuse "unknown option $1 (regression.sh --help)" ;;
    esac
  done
  case ${LANES:-auto} in auto|1|2|3) ;; *) refuse "--lanes is 1, 2 or 3" ;; esac
  case $TEMPLATES in ''|all) ;; *) echo "$TEMPLATES" | grep -Eq '^[a-z0-9-]+(,[a-z0-9-]+)*$' || refuse "--templates takes a,b (template ids)" ;; esac
  for g in $GROUPS_SEL; do
    case $g in [0-9][0-9]|[0-9][0-9]+slow|@*) ;; *) refuse "--groups takes group numbers like \"00 25\" (or 12+slow, @alias), not $g" ;; esac
  done
  if [ "$MODE" = quick ]; then
    [ -z "$GROUPS_SEL" ] || refuse "--quick is the unit tests alone: leave out --groups"
    [ -z "$TEMPLATES" ] || refuse "--quick is the unit tests alone: leave out --templates"
    [ -z "$NO_UNIT" ] || refuse "--quick is the unit tests: --no-unit leaves nothing"
  fi
  [ "$MODE" != groups ] || [ -n "$GROUPS_SEL" ] || refuse "--groups needs at least one group"
  case $TARGET in local) ;; *@*) ;; *) refuse "--target is local or USER@HOST, not $TARGET" ;; esac
  if [ "$MODE" = full ] && [ -n "$TEMPLATES" ]; then TIER=release; elif [ "$MODE" = groups ]; then TIER=groups; else TIER=full; fi
}

# The options as words for a remote shell, quoted.
quote() { printf "'%s'" "$(printf '%s' "$1" | sed "s/'/'\\\\''/g")"; }
remote_options() {
  o=""
  case $MODE in quick) o="--quick" ;; groups) o="--groups $(quote "$GROUPS_SEL")" ;; esac
  [ -z "$TEMPLATES" ] || { if [ "$TEMPLATES" = all ]; then o="$o --templates"; else o="$o --templates $(quote "$TEMPLATES")"; fi; }
  [ -z "$NO_UNIT" ] || o="$o --no-unit"
  [ -z "$LANES" ] || o="$o --lanes $LANES"
  [ -z "$KEEP" ] || o="$o --keep"
  [ -n "$RERUN" ] || o="$o --no-rerun"
  echo "$o"
}

# ---- helpers

# py ARGS: Python 3 here, else in a python image with the tree and the run's folder at the same paths.
py() {
  if command -v python3 >/dev/null 2>&1; then python3 "$@"; return; fi
  docker run --rm --user "$(id -u):$(id -g)" -v "$ROOT:$ROOT" -v "$RUN:$RUN" -w "$ROOT" \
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

# runsh LOG ARGS...: run.sh ARGS, in a process group of its own (when it's stopped it stops its whole group, which
# mustn't be this script's), its output on the console and in LOG. Its exit code is returned.
runsh() {
  log=$1
  shift
  rm -f "$RAW/.runsh-pid" "$RAW/.runsh-rc"
  if command -v setsid >/dev/null 2>&1; then set -- setsid sh "$RUNSH" "$@"; else set -- sh "$RUNSH" "$@"; fi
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
  if [ "$MODE" = quick ]; then
    stage "unit tests" runsh "$RAW/logs/main.log" unit --coverage || true
  else
    stage "plan" make_plan || { fact aborted "the plan couldn't be made (raw/plan.txt)"; return 2; }
    set -- run-plan "$RAW/plan.tsv" --coverage
    [ -z "$NO_UNIT" ] || set -- "$@" --no-unit
    sample_stats </dev/null >/dev/null 2>&1 &
    stats_pid=$!
    stage "unit tests and scenarios" runsh "$RAW/logs/main.log" "$@" || true
    kill "$stats_pid" 2>/dev/null || true
  fi
  collect main
  if [ "$MODE" != quick ] && [ -n "$RERUN" ]; then
    stage "rerun of the failed scenarios" rerun || true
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

make_plan() {
  set -- plan "$TIER" --lanes "$LANES" --out "$RAW/plan.tsv"
  if [ "$TIER" = groups ]; then
    # Group numbers, one word each.
    # shellcheck disable=SC2086
    set -- "$@" $GROUPS_SEL
    [ -z "$TEMPLATES" ] || set -- "$@" 31
  fi
  case $TEMPLATES in ''|all) ;; *) set -- "$@" --templates "$TEMPLATES" ;; esac
  rc=0
  sh "$RUNSH" "$@" >"$RAW/plan.txt" 2>&1 </dev/null || rc=$?
  cat "$RAW/plan.txt"
  return "$rc"
}

# collect main|rerun: tests/e2e/out into raw/<what>, its merged coverage report into html/.
collect() {
  if [ -d "$OUT/coverage" ]; then rm -rf "$RUN/html"; mv "$OUT/coverage" "$RUN/html"; fi
  rm -rf "${RAW:?}/$1"
  if [ -d "$OUT" ]; then mv "$OUT" "$RAW/$1"; else mkdir -p "$RAW/$1"; fi
}

# The failed scenarios, once more, alone on the first rig (with coverage): the template smoke's failed templates with
# its production timings, the rest with the rig's.
rerun() {
  py "$BUILDER" failed-ids "$RAW/main" >"$RAW/failed.txt" || { say "couldn't read the failures (above)"; return 1; }
  set --
  while IFS="$TAB" read -r what value; do [ "$what" != test ] || set -- "$@" "$value"; done <"$RAW/failed.txt"
  templates=$(sed -n "s/^templates$TAB//p" "$RAW/failed.txt")
  if [ $# = 0 ] && [ -z "$templates" ]; then
    say "no scenario failed: nothing to run again"
    return 0
  fi
  { for t in "$@"; do echo "$t"; done; [ -z "$templates" ] || echo "test_31_template_smoke.py::test_31_template_smoke"; } \
    >"$RAW/rerun.txt"
  say "running $(wc -l <"$RAW/rerun.txt" | tr -d ' ') failed scenario(s) again on the first rig: $(tr '\n' ' ' <"$RAW/rerun.txt")"
  rc=0
  if [ $# -gt 0 ]; then
    E2E_COVERAGE=1 E2E_OUT_NAME=rerun runsh "$RAW/logs/rerun.log" test -v "$@" || rc=$?
  fi
  if [ -n "$templates" ]; then
    [ "$templates" != "*" ] || templates=$([ "$TEMPLATES" = all ] && echo "" || echo "$TEMPLATES")
    E2E_COVERAGE=1 E2E_TIMINGS=production E2E_TEMPLATES=$templates E2E_OUT_NAME=rerun-templates \
      runsh "$RAW/logs/rerun.log" test -v -k test_31_template_smoke || rc=$?
  fi
  rm -rf "$OUT/coverage"
  collect rerun
  return "$rc"
}

# teardown [force]: the rigs this run used (and the first, which the rerun uses) taken down (run.sh down), the caches
# given back to this user, the images the run pulled removed. force, after a stop: what the stopped run.sh started and
# that carries on without it goes first (the unit tests' or the report's container), and each rig is removed as run.sh
# down removes it, even while its scenarios still run.
teardown() {
  case $MODE in quick) rigs="" ;; *) rigs=$(case ${LANES:-2} in 1) echo a ;; 2) echo "a b" ;; *) echo "a b c" ;; esac) ;; esac
  if [ "${1:-}" = force ] && [ -n "${E2E_COV_SDK:-}" ]; then
    ids=$(docker ps -q --filter "ancestor=$E2E_COV_SDK" 2>/dev/null || true)
    # The IDs, one word each.
    # shellcheck disable=SC2086
    [ -z "$ids" ] || docker rm -fv $ids >/dev/null 2>&1 || true
  fi
  for l in $rigs; do
    i=$([ "$l" = a ] || echo "$l")
    if [ "${1:-}" = force ]; then
      s=${i:+-$i}
      docker rm -fv "gitberth-e2e$s" >/dev/null 2>&1 || true
      docker volume rm "gitberth-e2e$s" >/dev/null 2>&1 || true
      docker network rm "gbe2e-lan$s" >/dev/null 2>&1 || true
      say "removed gitberth-e2e$s, its volume and its network gbe2e-lan$s"
    else
      E2E_INSTANCE=$i sh "$RUNSH" down </dev/null || say "rig $l couldn't be taken down (above)"
    fi
  done
  give_back_caches
  sdk_repo=${E2E_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
  images_of >"$RAW/images-after.txt"
  # Images the run pulled: in the list now, not before, and one of run.sh's own.
  awk 'NR == FNR { before[$1] = 1; next } !($1 in before) { print }' "$RAW/images-before.txt" "$RAW/images-after.txt" \
    | while read -r id name; do
        case $name in
          "${sdk_repo%:*}":*|"${sdk_repo%:*}@"*|python:3.13-alpine|"${E2E_DIND_IMAGE:-docker:29-dind}")
            docker image rm "$id" >/dev/null 2>&1 && say "removed the image $name (this run pulled it)" || true ;;
        esac
      done
}

# Files the containers wrote into the caches are root's: given back to this user, so they can be deleted.
give_back_caches() {
  [ "$(id -u)" != 0 ] || return 0
  [ -d "$CACHE" ] || return 0
  img=${E2E_COV_SDK:-}
  [ -n "$img" ] && docker image inspect "$img" >/dev/null 2>&1 || img=${E2E_DIND_IMAGE:-docker:29-dind}
  docker image inspect "$img" >/dev/null 2>&1 || return 0
  docker run --rm --entrypoint chown -v "$CACHE:/cache" "$img" -R "$(id -u):$(id -g)" /cache >/dev/null 2>&1 || true
}

docker_after() {
  {
    docker ps -a --filter name=gitberth-e2e --format 'container {{.Names}} ({{.Status}})' 2>/dev/null
    docker ps -a --filter name=gbe2e --format 'container {{.Names}} ({{.Status}})' 2>/dev/null
    docker network ls --format '{{.Name}}' 2>/dev/null | grep '^gbe2e' | sed 's/^/network /'
    docker volume ls --format '{{.Name}}' 2>/dev/null | grep -E '^(gitberth-e2e|gbe2e-)' | sed 's/^/volume /'
  } | sort -u >"$RAW/docker-after.txt" || true
  [ -s "$RAW/docker-after.txt" ] || echo "nothing of the rigs' is left (no gitberth-e2e or gbe2e- container, network or volume)" \
    >"$RAW/docker-after.txt"
  images=$(docker image ls --format '{{.Repository}}:{{.Tag}} {{.Size}}' 2>/dev/null | grep -E '^(mcr.microsoft.com/dotnet/sdk|docker|python):' \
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

# ---- the end: the report, the latest link, a copy

finish() {
  fact ended "$(date +%s)"
  size() { du -sh "$1" 2>/dev/null | cut -f1; }
  dockerdisk=$(docker system df --format '{{.Type}} {{.Size}}' 2>/dev/null | tr '\n' ',' | sed 's/,$//; s/,/, /g')
  fact disk "this run's folder $(size "$RUN"); the tree's copy $(size "$ROOT"); caches $(size "$CACHE") ($CACHE); Docker's own disk: $dockerdisk"
  rc=0
  py "$BUILDER" "$RUN" --tree "$ROOT" || rc=$?
  ln -sfn "$(basename "$RUN")" "$REPORTS/latest" 2>/dev/null || true
  if [ -n "$COPY_TO" ]; then
    if mkdir -p "$COPY_TO" && cp -R "$RUN" "$COPY_TO/"; then say "copied to $COPY_TO/$(basename "$RUN")"; else say "couldn't copy it to $COPY_TO"; fi
  fi
  [ -f "$RUN/summary.md" ] && cat "$RUN/summary.md"
  say "report: $RUN/report.md"
  case $rc in 0|1) ;; *) say "the report couldn't be made (above)"; rc=2 ;; esac
  [ -z "$1" ] || [ "$1" = 0 ] || rc=$1
  rm -f "$RAW/.runsh-pid" "$RAW/.runsh-rc"
  exit "$rc"
}

# ---- main

options "$@"
CACHE=$STATE/cache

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
fact groups "$GROUPS_SEL"
fact templates "$TEMPLATES"
fact no_unit "${NO_UNIT:-0}"
fact keep "${KEEP:-0}"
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
    what="tier $TIER$([ -z "$GROUPS_SEL" ] || echo ": $GROUPS_SEL")$([ -z "$TEMPLATES" ] || echo ", templates $TEMPLATES")"
    say "$what$([ -n "$NO_UNIT" ] || echo " and the unit tests"), with coverage, on $LANES lane(s)"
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
