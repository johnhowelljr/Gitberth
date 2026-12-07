#!/bin/sh
# The disk space the regression runs use: measured, and given back (tests/regression/README.md, "Disk space").
# regression.sh calls it at the end of a run (prune, sizes), the launcher for -Clean (clean) and before its one-time
# set-up and before it makes Docker Desktop's disk anew (check). By hand, in the distro:
#   sh tests/regression/space.sh sizes [--record FILE]
#       the report folders' number and size, the caches', the tree copy's, the distro's used space and Docker's own
#   sh tests/regression/space.sh prune [--keep-reports N] [--run DIR] [--record FILE] [--dry-run]
#       the newest N report folders stay (5), and the run's own and the latest link's always; the older ones go
#   sh tests/regression/space.sh clean [--all] [--keep-reports N] [--record FILE] [--dry-run]
#       every rig down, and everything else of the framework's in Docker removed (its helper containers, volumes,
#       networks and images: the .NET SDK, docker:29-dind, Playwright's, python), then prune; --all: the caches, the
#       tree's copy and every report folder but the newest go too
#   sh tests/regression/space.sh check
#       for the launcher's one-time set-up, which stops Docker Desktop: docker=ok|unreachable, run=free|held (a
#       regression run, or a run.sh holding a rig), framework=<the framework's running containers>, others=<every
#       other container, running or not>, volumes=<every volume that isn't the framework's>, held=<what Docker holds
#       at all, the framework's included: empty when nothing (for making Docker Desktop's disk anew)>, a key=value a
#       line
# Options: --reports DIR (default ~/gitberth-reports, or GBR_REPORTS), --state DIR (~/gitberth-regression, or
# GBR_STATE), --record FILE (the figures appended to FILE as key=value lines: a run's raw/space.txt), --dry-run (say
# what would go; nothing changes, nothing is recorded).
# What is the framework's (tests/e2e/run.sh: everything it makes on a Docker host is named gitberth-e2e* or gbe2e-*,
# and labeled). Nothing else is ever touched:
#   containers  the rigs gitberth-e2e, gitberth-e2e-b and gitberth-e2e-c (label gbe2e.rig=1), the UI tests'
#               gbe2e-ui, -b and -c (gbe2e.ui=1), and the helpers labeled gbe2e.tool=1 (the SDK's, ReportGenerator's,
#               python's and chown's, which run.sh and regression.sh start with --rm); a rig in use and a running
#               helper are left alone
#   volumes     gitberth-e2e, -b and -c (the rigs' engines), gbe2e-nuget and gbe2e-tools (run.sh's caches when it runs
#               alone), and any labeled gbe2e.rig=1 or gbe2e.tool=1
#   networks    gbe2e-lan, gbe2e-lan-b and gbe2e-lan-c, and any labeled gbe2e.rig=1
#   images      E2E_SDK_IMAGE (mcr.microsoft.com/dotnet/sdk:10.0), E2E_DIND_IMAGE (docker:29-dind), E2E_PYTHON_IMAGE
#               (python:3.13-alpine) and the UI tests' (E2E_UI_IMAGE, or Playwright's .NET image as run.sh names it:
#               mcr.microsoft.com/playwright/dotnet:v<version>-noble), each kept while any container uses it
#   folders     REPORTS' report folders (<yyyy-MM-dd_HHmm> and <yyyy-MM-dd_HHmm>_<n>, each with a raw/ in it; never
#               the latest link's, never the run's own, nothing else in REPORTS, never an --out or -Out copy), and
#               STATE/cache, STATE/tree and STATE/sync.log
# Docker's build cache is none of the framework's (each rig builds inside its own engine, on its own volume): it stays.
# The figures (key=value, a later line wins; build_report.py makes the report's Space rows of them): prune writes
# reports.keep, reports.pruned, reports.pruned_kb and reports.pruned_names; sizes reports.dir, reports.count,
# reports.kb, cache.kb, tree.kb, distro.used_kb and docker.df; clean images.removed and images.kept. The launcher adds
# free_before.<drive>, free_after.<drive>, disk.<distro|docker>.*, trim.<distro|docker>, setup, renew and given_back.
# Exit 0 when it's done, 1 when something couldn't go (it says what, and "left: PATH" for files of root's it couldn't
# delete), 2 when it refused (a run holds the lock, or an option is wrong).
set -eu

SELF=$0
REPORTS=${GBR_REPORTS:-$HOME/gitberth-reports}
STATE=${GBR_STATE:-$HOME/gitberth-regression}
LOCK_DIR=${E2E_LOCK_DIR:-/tmp}
SDK_IMAGE=${E2E_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}
DIND_IMAGE=${E2E_DIND_IMAGE:-docker:29-dind}
PY_IMAGE=${E2E_PYTHON_IMAGE:-python:3.13-alpine}
UI_REPO=mcr.microsoft.com/playwright/dotnet
KEEP_REPORTS=5
RUN_DIR=""
RECORD=""
DRY=""
ALL=""
FAILED=""
LOCKED_HERE=""

say() { echo "[space] $*"; }
refuse() { echo "[space] $*" >&2; exit 2; }
problem() { echo "[space] $*" >&2; FAILED=1; }
usage() { sed -n '2,/^set -eu$/p' "$SELF" | sed -e '$d' -e 's/^# \{0,1\}//'; }

# record KEY VALUE: a figure, into --record's file (not in a dry run).
record() {
  if [ -z "$RECORD" ] || [ -n "$DRY" ]; then return 0; fi
  printf '%s=%s\n' "$1" "$(printf '%s' "$2" | tr '\n' ' ')" >>"$RECORD"
}

# kb PATH: its size in KB, as du counts it; 0 when it isn't there.
kb() {
  n=$(du -sk "$1" 2>/dev/null | awk 'NR == 1 { print $1 }') || true
  echo "${n:-0}"
}

# human KB: 1.4 GB, 980 MB, 12 KB (powers of 1024, as Windows shows them).
human() {
  awk -v k="${1:-0}" 'BEGIN {
    if (k >= 1048576) printf "%.1f GB", k / 1048576; else if (k >= 1024) printf "%.0f MB", k / 1024; else printf "%d KB", k }'
}

options() {
  while [ $# -gt 0 ]; do
    case $1 in
      --reports) [ $# -ge 2 ] || refuse "--reports needs a folder"; REPORTS=$2; shift 2 ;;
      --state) [ $# -ge 2 ] || refuse "--state needs a folder"; STATE=$2; shift 2 ;;
      --keep-reports)
        [ $# -ge 2 ] || refuse "--keep-reports needs a number"
        case $2 in ''|*[!0-9]*) refuse "--keep-reports takes a number from 1 up, not $2" ;; esac
        [ "$2" -ge 1 ] 2>/dev/null || refuse "--keep-reports takes a number from 1 up, not $2"
        KEEP_REPORTS=$2
        shift 2 ;;
      --run) [ $# -ge 2 ] || refuse "--run needs the run's folder"; RUN_DIR=$2; shift 2 ;;
      --record) [ $# -ge 2 ] || refuse "--record needs a file"; RECORD=$2; shift 2 ;;
      --all) ALL=1; shift ;;
      --dry-run) DRY=1; shift ;;
      *) refuse "unknown option $1 (space.sh --help)" ;;
    esac
  done
  REPORTS=${REPORTS%/}
  STATE=${STATE%/}
  [ -n "$REPORTS" ] || refuse "--reports can't be /"
  [ -n "$STATE" ] || refuse "--state can't be /"
}

# One run at a time: sync.sh and regression.sh hold STATE/.lock while a run goes. prune and clean take it too, and
# refuse while a run holds it; inside a run (GBR_LOCKED=1, as sync.sh and regression.sh export it) the run's own hold
# counts.
lock() {
  [ -z "$LOCKED_HERE" ] || return 0
  [ "${GBR_LOCKED:-}" != 1 ] || return 0
  command -v flock >/dev/null 2>&1 || return 0
  mkdir -p "$STATE"
  exec 6>>"$STATE/.lock"
  flock -n 6 || refuse "a regression run is under way on this machine (it holds $STATE/.lock); try again when it ends"
  LOCKED_HERE=1
}

# ---- report folders

# report_folders: REPORTS' report folders, oldest first, a name a line: <yyyy-MM-dd_HHmm> and <yyyy-MM-dd_HHmm>_<n>
# (regression.sh's names), each with a raw/ in it (a run makes that first). Never a link, never anything else.
report_folders() {
  [ -d "$REPORTS" ] || return 0
  for d in "$REPORTS"/*; do
    if [ ! -d "$d" ] || [ -L "$d" ] || [ ! -d "$d/raw" ]; then continue; fi
    n=${d##*/}
    case $n in
      [0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]_[0-9][0-9][0-9][0-9]) ;;
      [0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]_[0-9][0-9][0-9][0-9]_[1-9]*)
        case ${n#*_*_} in *[!0-9]*) continue ;; esac ;;
      *) continue ;;
    esac
    echo "$n"
  done | sort -t _ -k 1,1 -k 2,2 -k 3,3n
}

# give_back PATH: chown -R to this user in a container of one of the framework's images (as regression.sh's
# give_back_caches does); false when none of them is here, or Docker isn't reachable.
give_back() {
  [ "$(id -u)" != 0 ] || return 1
  for img in "$SDK_IMAGE" "$DIND_IMAGE" "$PY_IMAGE"; do
    docker image inspect "$img" >/dev/null 2>&1 || continue
    if docker run --rm --label gbe2e.tool=1 --entrypoint chown -v "$1:/gbr-give-back" "$img" \
      -R "$(id -u):$(id -g)" /gbr-give-back >/dev/null 2>&1; then
      return 0
    fi
  done
  return 1
}

# remove_path PATH: deleted. Files of root's that stay (a container wrote them, and a run that was killed couldn't give
# them back) are given back to this user and deleted again; what still stays is named on a "left: PATH" line (the
# launcher deletes it as the distro's root) and counts as a problem.
remove_path() {
  if [ ! -e "$1" ] && [ ! -L "$1" ]; then return 0; fi
  if [ -n "$DRY" ]; then say "would delete $1"; return 0; fi
  rm -rf -- "$1" 2>/dev/null || true
  if [ ! -e "$1" ] && [ ! -L "$1" ]; then return 0; fi
  if give_back "$1"; then rm -rf -- "$1" 2>/dev/null || true; fi
  if [ ! -e "$1" ] && [ ! -L "$1" ]; then return 0; fi
  problem "couldn't delete all of $1 (files of root's)"
  echo "left: $1"
  return 1
}

# prune: the newest KEEP_REPORTS report folders stay, and the run's own (--run) and the latest link's whatever their
# age; the older ones are deleted.
prune() {
  lock
  own=${RUN_DIR%/}
  own=${own##*/}
  latest=""
  if [ -L "$REPORTS/latest" ]; then
    latest=$(readlink "$REPORTS/latest") || true
    latest=${latest%/}
    latest=${latest##*/}
  fi
  names=$(report_folders)
  total=0
  [ -z "$names" ] || total=$(printf '%s\n' "$names" | wc -l | tr -d ' ')
  over=$((total - KEEP_REPORTS))
  pruned=0
  pruned_kb=0
  pruned_names=""
  if [ "$over" -gt 0 ]; then
    while IFS= read -r n; do
      [ -n "$n" ] || continue
      if [ "$n" = "$own" ] || [ "$n" = "$latest" ]; then continue; fi
      k=$(kb "$REPORTS/$n")
      if [ -n "$DRY" ]; then
        say "would delete the report folder $n ($(human "$k"))"
      elif remove_path "$REPORTS/$n"; then
        say "deleted the report folder $n ($(human "$k"))"
      else
        continue
      fi
      pruned=$((pruned + 1))
      pruned_kb=$((pruned_kb + k))
      pruned_names="$pruned_names${pruned_names:+ }$n"
    done <<EOF
$(printf '%s\n' "$names" | head -n "$over")
EOF
  fi
  if [ "$over" -le 0 ]; then
    say "report folders: $total; the newest $KEEP_REPORTS stay, so none goes"
  fi
  record reports.keep "$KEEP_REPORTS"
  record reports.pruned "$pruned"
  record reports.pruned_kb "$pruned_kb"
  record reports.pruned_names "$pruned_names"
}

# sizes: what the framework's folders take, the distro's used space and Docker's own.
sizes() {
  names=$(report_folders)
  count=0
  [ -z "$names" ] || count=$(printf '%s\n' "$names" | wc -l | tr -d ' ')
  rkb=$(kb "$REPORTS")
  ckb=$(kb "$STATE/cache")
  tkb=$(kb "$STATE/tree")
  used=$(df -Pk / 2>/dev/null | awk 'NR == 2 { print $3 }') || true
  ddf=$(docker system df --format '{{.Type}} {{.Size}}' 2>/dev/null | tr '\n' ',' | sed 's/,$//; s/,/, /g') || true
  say "report folders: $count, $(human "$rkb") ($REPORTS); caches $(human "$ckb"); the tree's copy $(human "$tkb")"
  record reports.dir "$REPORTS"
  record reports.count "$count"
  record reports.kb "$rkb"
  record cache.kb "$ckb"
  record tree.kb "$tkb"
  [ -z "$used" ] || record distro.used_kb "$used"
  [ -z "$ddf" ] || record docker.df "$ddf"
}

# ---- Docker

is_rig() { case $1 in gitberth-e2e|gitberth-e2e-b|gitberth-e2e-c) return 0 ;; esac; return 1; }

# is_framework NAME RIG_LABEL TOOL_LABEL UI_LABEL: a container of the framework's.
is_framework() {
  is_rig "$1" && return 0
  case $1 in gbe2e-ui|gbe2e-ui-b|gbe2e-ui-c) return 0 ;; esac
  [ "$2" = 1 ] || [ "$3" = 1 ] || [ "$4" = 1 ]
}

# rig_busy RIG: true while something runs in it that a run.sh started (as tests/e2e/run.sh's rig_busy): a scenario
# runner, or rig/inner.sh at work.
rig_busy() {
  [ "$(docker container inspect -f '{{.State.Running}}' "$1" 2>/dev/null || true)" = true ] || return 1
  [ -z "$(docker exec "$1" docker ps -q --filter name=gbe2e-runner 2>/dev/null || true)" ] || return 0
  docker exec "$1" ps -o args 2>/dev/null | grep -q '[r]ig/inner\.sh'
}

# down_rig RIG LAN UI: the rig, its volume, its network and the UI tests' container on it removed as `run.sh down`
# removes them, holding the rig's lock meanwhile (run.sh's hold: LOCK_DIR/gbe2e-lock-<rig>); a rig another run holds,
# or runs scenarios in, is left alone.
down_rig() {
  have=""
  if docker container inspect "$1" >/dev/null 2>&1; then have=1; fi
  if docker container inspect "$3" >/dev/null 2>&1; then have=1; fi
  if docker volume inspect "$1" >/dev/null 2>&1; then have=1; fi
  if docker network inspect "$2" >/dev/null 2>&1; then have=1; fi
  [ -n "$have" ] || return 0
  if command -v flock >/dev/null 2>&1; then
    exec 7>>"$LOCK_DIR/gbe2e-lock-$1"
    if ! flock -n 7; then
      exec 7>&-
      problem "left alone: the rig $1 is in use (a run.sh holds $LOCK_DIR/gbe2e-lock-$1)"
      return 0
    fi
  fi
  if rig_busy "$1"; then
    exec 7>&-
    problem "left alone: the rig $1 is running scenarios"
    return 0
  fi
  if [ -n "$DRY" ]; then
    say "would remove the rig $1, its volume, its network $2 and the UI tests' container $3"
  else
    docker rm -fv "$3" >/dev/null 2>&1 || true
    docker rm -fv "$1" >/dev/null 2>&1 || true
    docker volume rm "$1" >/dev/null 2>&1 || true
    docker network rm "$2" >/dev/null 2>&1 || true
    if docker container inspect "$1" >/dev/null 2>&1 || docker container inspect "$3" >/dev/null 2>&1 \
      || docker volume inspect "$1" >/dev/null 2>&1 || docker network inspect "$2" >/dev/null 2>&1; then
      problem "couldn't remove all of the rig $1 (its container, the UI tests' $3, its volume $1 or its network $2)"
    else
      say "removed the rig $1, its volume and its network $2"
    fi
  fi
  exec 7>&-
}

# The helpers run with --rm, so a stopped one is a leftover (one that never started, or a stopped run's); a running one
# belongs to a run.sh that holds no lock (run.sh unit, report, ui, or the selector), and is left alone.
clean_helpers() {
  list=$( {
    docker ps -a --filter label=gbe2e.tool=1 --format '{{.ID}} {{.Names}} {{.State}}' 2>/dev/null || true
    docker ps -a --filter label=gbe2e.ui=1 --format '{{.ID}} {{.Names}} {{.State}}' 2>/dev/null || true
  } | sort -u)
  while read -r id name state; do
    [ -n "$id" ] || continue
    if [ "$state" = running ]; then
      problem "left alone: the helper container $name is running (a run.sh of its own)"
    elif [ -n "$DRY" ]; then
      say "would remove the helper container $name ($state)"
    elif docker rm -fv "$id" >/dev/null 2>&1; then
      say "removed the helper container $name ($state)"
    else
      problem "couldn't remove the helper container $name"
    fi
  done <<EOF
$list
EOF
}

# The framework's other volumes: run.sh's caches when it runs alone, and any labeled. The rigs' own are down_rig's.
clean_volumes() {
  list=$(
    printf '%s\n' gbe2e-nuget gbe2e-tools
    docker volume ls -q --filter label=gbe2e.rig=1 2>/dev/null || true
    docker volume ls -q --filter label=gbe2e.tool=1 2>/dev/null || true
  )
  while IFS= read -r v; do
    [ -n "$v" ] || continue
    if is_rig "$v"; then continue; fi
    docker volume inspect "$v" >/dev/null 2>&1 || continue
    if [ -n "$DRY" ]; then
      say "would remove the volume $v"
    elif docker volume rm "$v" >/dev/null 2>&1; then
      say "removed the volume $v"
    else
      problem "kept the volume $v: a container uses it (docker ps -a --filter volume=$v)"
    fi
  done <<EOF
$(printf '%s\n' "$list" | sort -u)
EOF
}

# The framework's other networks: any labeled. The rigs' own are down_rig's.
clean_networks() {
  list=$(docker network ls --filter label=gbe2e.rig=1 --format '{{.Name}}' 2>/dev/null) || true
  while IFS= read -r n; do
    [ -n "$n" ] || continue
    case $n in gbe2e-lan|gbe2e-lan-b|gbe2e-lan-c) continue ;; esac
    if [ -n "$DRY" ]; then
      say "would remove the network $n"
    elif docker network rm "$n" >/dev/null 2>&1; then
      say "removed the network $n"
    else
      problem "kept the network $n: a container is on it"
    fi
  done <<EOF
$list
EOF
}

# framework_images: the framework's images this Docker has, a name a line: the SDK, the rigs' engine, python, and the
# UI tests' (E2E_UI_IMAGE, and every Playwright .NET image run.sh names v<version>-noble, an older version's too).
framework_images() {
  for img in "$SDK_IMAGE" "$DIND_IMAGE" "$PY_IMAGE" ${E2E_UI_IMAGE:+"$E2E_UI_IMAGE"}; do
    if docker image inspect "$img" >/dev/null 2>&1; then echo "$img"; fi
  done
  docker image ls --format '{{.Repository}}:{{.Tag}}' "$UI_REPO" 2>/dev/null \
    | grep -E '^mcr\.microsoft\.com/playwright/dotnet:v[0-9][0-9.]*-noble$' || true
}

# The framework's images, each only while no container uses it (docker image rm, never -f).
clean_images() {
  removed=""
  kept=""
  list=$(framework_images | awk '!seen[$0]++')
  while IFS= read -r img; do
    [ -n "$img" ] || continue
    bytes=$(docker image inspect -f '{{.Size}}' "$img" 2>/dev/null) || true
    case $bytes in ''|*[!0-9]*) bytes=0 ;; esac
    users=$(docker ps -a --filter "ancestor=$img" --format '{{.Names}}' 2>/dev/null | tr '\n' ' ') || true
    if [ -n "$users" ]; then
      say "kept the image $img: containers use it (${users% })"
      kept="$kept${kept:+ }$img"
    elif [ -n "$DRY" ]; then
      say "would remove the image $img ($(human $((bytes / 1024))))"
    elif docker image rm "$img" >/dev/null 2>&1; then
      say "removed the image $img ($(human $((bytes / 1024))))"
      removed="$removed${removed:+ }$img"
    else
      problem "couldn't remove the image $img (docker image rm $img says why)"
    fi
  done <<EOF
$list
EOF
  record images.removed "$removed"
  record images.kept "$kept"
}

# clean: everything of the framework's in Docker, then the old report folders (--all: every one but the newest, and
# the caches and the tree's copy). The folders go before the images: files of root's in them are given back in one.
clean() {
  lock
  [ -z "$DRY" ] || say "a dry run: nothing changes"
  docker_ok=""
  if docker info >/dev/null 2>&1; then
    docker_ok=1
  else
    problem "Docker isn't reachable here (docker info failed): its part waits for the next -Clean"
  fi
  if [ -n "$docker_ok" ]; then
    down_rig gitberth-e2e gbe2e-lan gbe2e-ui
    down_rig gitberth-e2e-b gbe2e-lan-b gbe2e-ui-b
    down_rig gitberth-e2e-c gbe2e-lan-c gbe2e-ui-c
    clean_helpers
    clean_volumes
    clean_networks
  fi
  [ -z "$ALL" ] || KEEP_REPORTS=1
  prune
  if [ -n "$ALL" ]; then
    for p in "$STATE/cache" "$STATE/tree" "$STATE/sync.log"; do
      if [ ! -e "$p" ]; then continue; fi
      k=$(kb "$p")
      if remove_path "$p" && [ -z "$DRY" ]; then say "deleted $p ($(human "$k"))"; fi
    done
  fi
  if [ -n "$docker_ok" ]; then
    clean_images
    say "Docker's build cache: none of it is the framework's (each rig builds inside its own engine, whose volume went with it)"
  fi
  sizes
}

# check: may the launcher's one-time set-up stop Docker Desktop now? It may only when no run goes, and Docker has no
# container but the framework's stopped ones and no volume but the framework's. Read-only: the locks are only tried.
check() {
  run=free
  if command -v flock >/dev/null 2>&1; then
    for f in "$STATE/.lock" "$LOCK_DIR/gbe2e-lock-gitberth-e2e" "$LOCK_DIR/gbe2e-lock-gitberth-e2e-b" \
      "$LOCK_DIR/gbe2e-lock-gitberth-e2e-c"; do
      [ -e "$f" ] || continue
      flock -n "$f" true 2>/dev/null || run=held
    done
  fi
  if ! list=$(docker ps -a --format '{{.Names}}|{{.State}}|{{.Label "gbe2e.rig"}}|{{.Label "gbe2e.tool"}}|{{.Label "gbe2e.ui"}}' 2>/dev/null); then
    echo "docker=unreachable"
    echo "run=$run"
    return 0
  fi
  framework=""
  others=""
  while IFS='|' read -r name state rig tool ui; do
    [ -n "$name" ] || continue
    if is_framework "$name" "$rig" "$tool" "$ui"; then
      [ "$state" != running ] || framework="$framework${framework:+,}$name"
    else
      others="$others${others:+,}$name"
    fi
  done <<EOF
$list
EOF
  vols=$(docker volume ls --format '{{.Name}}|{{.Label "gbe2e.rig"}}|{{.Label "gbe2e.tool"}}' 2>/dev/null) || true
  volumes=""
  while IFS='|' read -r name rig tool; do
    [ -n "$name" ] || continue
    case $name in gitberth-e2e|gitberth-e2e-b|gitberth-e2e-c|gbe2e-nuget|gbe2e-tools) continue ;; esac
    [ "$rig" = 1 ] || [ "$tool" = 1 ] || volumes="$volumes${volumes:+,}$name"
  done <<EOF
$vols
EOF
  # For making Docker Desktop's disk anew (the launcher's -Clean, after asking): what Docker holds at all, the
  # framework's included. Empty only when it holds nothing: no container, image, volume, network of its own or build
  # cache, and no swarm (its state lives in the disk too); a count or a state that can't be read counts as held.
  held=""
  for what in "container(s)|docker ps -aq" "image(s)|docker images -aq" "volume(s)|docker volume ls -q" \
    "network(s) of its own|docker network ls -q --filter type=custom"; do
    label=${what%%|*}
    # The command's words split on purpose.
    # shellcheck disable=SC2086
    if out=$(${what#*|} 2>/dev/null); then
      n=$(printf '%s\n' "$out" | sed '/^$/d' | wc -l | tr -d ' ')
    else
      n="?"
    fi
    [ "$n" = 0 ] || held="$held${held:+, }$n $label"
  done
  if out=$(docker system df --format '{{.Type}}|{{.TotalCount}}' 2>/dev/null); then
    n=$(printf '%s\n' "$out" | sed -n 's/^Build Cache|//p')
  else
    n="?"
  fi
  [ "${n:-0}" = 0 ] || held="$held${held:+, }build cache ($n)"
  swarm=$(docker info --format '{{.Swarm.LocalNodeState}}' 2>/dev/null || echo "?")
  [ "$swarm" = inactive ] || held="$held${held:+, }a swarm (${swarm:-?})"
  echo "docker=ok"
  echo "run=$run"
  echo "framework=$framework"
  echo "others=$others"
  echo "volumes=$volumes"
  echo "held=$held"
}

# ---- main

[ $# -ge 1 ] || { usage; exit 2; }
cmd=$1
shift
case $cmd in help|-h|--help) usage; exit 0 ;; esac
options "$@"
case $cmd in
  sizes) sizes ;;
  prune) prune ;;
  clean) clean ;;
  check) check ;;
  *) refuse "unknown command $cmd (space.sh --help)" ;;
esac
[ -z "$FAILED" ] || exit 1
