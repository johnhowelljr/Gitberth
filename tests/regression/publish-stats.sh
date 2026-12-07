#!/bin/sh
# Gitberth's test stats page (tests/regression/README.md, "The stats page"): a full regression run's numbers into the
# history on this machine, then the page made from it (STATS.md and stats.json, by stats.py) onto the repo's stats
# branch, over git and SSH. regression.sh runs it when a full run has its report (Run-Regression.cmd -NoPublish, or
# regression.sh --no-publish, leaves the page alone); by hand, for a run whose publish failed:
#   sh tests/regression/publish-stats.sh RUN_DIR [--if-full]
# Only a full run that finished, every suite with its results, adds a row: anything else is refused (--if-full:
# skipped, exit code 0).
# The settings: KEY=value lines in $GBR_STATS_CONF, else ~/.config/gitberth-regression/stats.conf, never committed.
# Without them the page is made in RUN_DIR/stats and nothing is published. The keys:
#   STATS_MODE        direct (git pushes from here), host (git pushes from another machine, over ssh) or off
#   STATS_REPO        the repo's git URL, as the machine that pushes knows it (git@github.com:OWNER/REPO.git, or an
#                     ssh alias of that machine's)
#   STATS_BRANCH      the page's branch (default stats): made, with no history of its own, by the first publish; one
#                     that holds anything else than the page is never written to
#   STATS_NAME, STATS_EMAIL   the commits' author
#   STATS_REPO_URL    the repo's web page, for the page's link; STATS_PAGE_URL, the page's, said when it's published
#   STATS_NEVER       an extended regular expression (case ignored) of words that must never be published
#   direct: STATS_KEY        the SSH key the push uses (default: ssh's own settings)
#   host:   STATS_HOST       USER@HOST; STATS_HOST_DIR, the page's repo there (default gitberth-stats, in its home;
#                            made by the first publish; nothing else there is touched, and only git runs)
#           STATS_SSH        the ssh command (default ssh; from WSL, ssh.exe uses a key of Windows'); STATS_SSH_KEY
# Before every push the page is checked: STATS_NEVER, paths and e-mail addresses, and a secret scan (gitleaks, in a
# container: the image goes again afterwards unless it was here before). Something found: nothing is pushed.
# The history: $GBR_STATS_HISTORY, else ~/.local/share/gitberth-regression/stats-history.json. The clean-ups leave it
# alone; lost, it comes back from the branch with the next publish, as does any row a failed publish left out.
# Exit 0 when the page is published (or there's nowhere to publish it), 1 when publishing failed, 2 on a wrong use.
set -eu

HERE=$(cd "$(dirname "$0")" && pwd)
STATS_PY=$HERE/stats.py
CONF=${GBR_STATS_CONF:-$HOME/.config/gitberth-regression/stats.conf}
HISTORY=${GBR_STATS_HISTORY:-$HOME/.local/share/gitberth-regression/stats-history.json}
CLONE=${GBR_STATS_CLONE:-$HOME/.cache/gitberth-regression/stats-repo}
GITLEAKS=${GBR_GITLEAKS_IMAGE:-zricethezav/gitleaks:v8.24.3}

say() { echo "[stats $(date +%H:%M:%S)] $*"; }
refuse() { echo "[stats] $*" >&2; exit 2; }
failed() { echo "[stats] $* The page isn't published this time: the next publish catches up." >&2; exit 1; }
usage() { sed -n '2,/^set -eu/p' "$0" | sed -e '$d' -e 's/^# \{0,1\}//'; }

RUN=""; IF_FULL=""
while [ $# -gt 0 ]; do
  case $1 in
    --if-full) IF_FULL=1; shift ;;
    help|-h|--help) usage; exit 0 ;;
    -*) refuse "unknown option $1 (publish-stats.sh --help)" ;;
    *) [ -z "$RUN" ] || refuse "one run's folder at a time"; RUN=$1; shift ;;
  esac
done
[ -n "$RUN" ] || refuse "which run? publish-stats.sh RUN_DIR (publish-stats.sh --help)"
[ -d "$RUN" ] || refuse "$RUN isn't a folder"
RUN=$(cd "$RUN" && pwd)

# py ARGS: Python 3 here, else in a python image with this folder, the run's and the history's at the same paths.
py() {
  if command -v python3 >/dev/null 2>&1; then python3 "$@"; return; fi
  hist=$(dirname "$HISTORY")
  docker run --rm --user "$(id -u):$(id -g)" -v "$HERE:$HERE:ro" -v "$RUN:$RUN" -v "$hist:$hist" \
    "${E2E_PYTHON_IMAGE:-python:3.13-alpine}" python3 "$@" </dev/null
}

# ---- a full run that finished, or no row

# A fact of the run's: raw/facts.txt, and raw/host-facts.txt, which a remote host's part writes (a stop there, say).
fact_of() { cat "$RUN/raw/facts.txt" "$RUN/raw/host-facts.txt" 2>/dev/null | sed -n "s/^$1=//p" | tr -d '\r' | tail -n 1; }
why_not_full() {
  skipped=$(fact_of skip | sed 's/^ *//')
  if [ ! -f "$RUN/raw/facts.txt" ]; then echo "it isn't a regression run's folder (no raw/facts.txt)"
  elif [ ! -f "$RUN/results.json" ]; then echo "it didn't get as far as its report (no results.json)"
  elif [ -n "$(fact_of aborted)" ]; then echo "it didn't finish: $(fact_of aborted)"
  elif [ "$(fact_of mode)" != full ]; then echo "it was a $(fact_of mode) run"
  elif [ -n "$(fact_of groups)" ]; then echo "it ran some groups only ($(fact_of groups))"
  elif [ -n "$(fact_of templates)" ] && [ "$(fact_of templates)" != all ]; then echo "it ran some templates only"
  elif [ -n "$(fact_of shots)" ] && [ "$(fact_of shots)" != all ]; then echo "it ran some screenshots only"
  elif [ "$(fact_of no_unit)" = 1 ]; then echo "it left the unit tests out"
  elif [ -n "$skipped" ]; then echo "it left suites out ($skipped)"
  elif ! missing=$(py "$STATS_PY" missing "$RUN"); then echo "its results.json couldn't be read (above)"
  elif [ -n "$missing" ]; then echo "some of its suites left no results ($missing)"
  fi
}
why=$(why_not_full)
if [ -n "$why" ]; then
  [ -z "$IF_FULL" ] || { say "no row for this run: the page has full runs only, and $why"; exit 0; }
  refuse "the page has full runs only, and $why"
fi

# ---- the row into the history (one publish at a time on this machine)

mkdir -p "$(dirname "$HISTORY")"
if command -v flock >/dev/null 2>&1; then
  exec 7>>"$HISTORY.lock"
  flock -w 600 7 || refuse "another publish holds $HISTORY.lock"
fi
py "$STATS_PY" add "$HISTORY" "$RUN" || refuse "the run's row couldn't be made (above)"
OUT=$RUN/stats

# ---- the settings

STATS_MODE=""; STATS_REPO=""; STATS_BRANCH=stats; STATS_NAME=""; STATS_EMAIL=""; STATS_REPO_URL=""; STATS_PAGE_URL=""
STATS_NEVER=""; STATS_KEY=""; STATS_HOST=""; STATS_HOST_DIR=gitberth-stats; STATS_SSH=ssh; STATS_SSH_KEY=""
if [ -f "$CONF" ]; then
  n=0
  while IFS= read -r line || [ -n "$line" ]; do
    n=$((n + 1))
    line=$(printf '%s' "$line" | tr -d '\r')
    case $line in ''|'#'*) continue ;; esac
    key=$(printf '%s' "${line%%=*}" | tr -d ' \t')
    value=${line#*=}
    [ "$key" != "$line" ] || refuse "$CONF, line $n: not KEY=value"
    case $value in \"*\") value=${value#\"}; value=${value%\"} ;; \'*\') value=${value#\'}; value=${value%\'} ;; esac
    case $key in
      STATS_MODE|STATS_REPO|STATS_BRANCH|STATS_NAME|STATS_EMAIL|STATS_REPO_URL|STATS_PAGE_URL|STATS_NEVER|STATS_KEY|\
      STATS_HOST|STATS_HOST_DIR|STATS_SSH|STATS_SSH_KEY)
        eval "$key=\$value" ;;
      *) refuse "$CONF, line $n: $key isn't a setting (publish-stats.sh --help)" ;;
    esac
  done <"$CONF"
  [ -n "$STATS_MODE" ] || refuse "$CONF has no STATS_MODE (direct, host or off)"
fi
case ${STATS_MODE:-off} in
  off)
    py "$STATS_PY" page "$HISTORY" "$OUT" ${STATS_REPO_URL:+--repo-url "$STATS_REPO_URL"} >/dev/null || refuse "the page couldn't be made (above)"
    if [ -f "$CONF" ]; then say "STATS_MODE=off: the page is in $OUT/STATS.md, not published"
    else say "no settings ($CONF): the page is in $OUT/STATS.md, not published (tests/regression/README.md, \"The stats page\")"; fi
    exit 0 ;;
  direct|host) ;;
  *) refuse "STATS_MODE is direct, host or off, not $STATS_MODE" ;;
esac
[ -n "$STATS_REPO" ] || refuse "$CONF has no STATS_REPO"
[ -n "$STATS_NAME" ] && [ -n "$STATS_EMAIL" ] || refuse "$CONF needs STATS_NAME and STATS_EMAIL (the commits' author)"
printf '%s' "$STATS_BRANCH" | grep -Eq '^[A-Za-z0-9][A-Za-z0-9._/-]*$' || refuse "STATS_BRANCH isn't a branch name"
case $STATS_BRANCH in main|master|next|develop|gh-pages) refuse "STATS_BRANCH is $STATS_BRANCH: the page has a branch of its own" ;; esac
[ "$STATS_MODE" = direct ] || [ -n "$STATS_HOST" ] || refuse "STATS_MODE=host needs STATS_HOST (USER@HOST)"

# In the run's folder: py's python image, when there's no python3 here, sees that one (not /tmp).
WORK=$(mktemp -d "$RUN/.publish.XXXXXX")
trap 'rm -rf "$WORK"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# ---- git, here or on the host: a script for sh -s, its values first, its body in braces (read whole before it runs)

q() { printf "'%s'" "$(printf '%s' "$1" | sed "s/'/'\\\\''/g")"; }
values() {
  if [ "$STATS_MODE" = direct ]; then d=$CLONE; else d=$STATS_HOST_DIR; fi
  echo "DIR=$(q "$d"); REPO=$(q "$STATS_REPO"); BRANCH=$(q "$STATS_BRANCH")"
}
# The branch's tip: TIP (none when there's no branch yet); exit code 1 when the repo can't be reached. A script's text:
# it expands where it runs.
# shellcheck disable=SC2016
TIP_PART='
  if [ ! -e "$DIR" ]; then git init -q --bare "$DIR"; fi
  cd "$DIR"
  if git remote get-url origin >/dev/null 2>&1; then git remote set-url origin "$REPO"; else git remote add origin "$REPO"; fi
  rc=0
  git ls-remote --exit-code --heads origin "refs/heads/$BRANCH" </dev/null >/dev/null || rc=$?
  TIP=none
  if [ "$rc" = 0 ]; then
    git fetch -q --depth 1 origin "refs/heads/$BRANCH" </dev/null
    TIP=$(git rev-parse FETCH_HEAD)
    # Nothing but the page on it, or it is another branch.
    other=$(git ls-tree --name-only "$TIP" | grep -v -x -e STATS.md -e stats.json || true)
    [ -z "$other" ] || { echo "==foreign"; exit 1; }
  elif [ "$rc" != 2 ]; then
    echo "==unreachable"; exit 1
  fi'
fetch_script() {
  values
  echo "{"
  echo "set -eu"
  echo "$TIP_PART"
  cat <<'EOF'
  echo "==tip $TIP"
  if [ "$TIP" != none ]; then echo "==stats.json"; git show "$TIP:stats.json" 2>/dev/null || true; fi
}
EOF
}
push_script() {
  values
  echo "EXPECT=$(q "$1"); NAME=$(q "$STATS_NAME"); EMAIL=$(q "$STATS_EMAIL"); MSG=$(q "$2")"
  echo "MD=$(q "$(base64 <"$OUT/STATS.md")")"
  echo "JS=$(q "$(base64 <"$OUT/stats.json")")"
  echo "{"
  echo "set -eu"
  echo "$TIP_PART"
  cat <<'EOF'
  [ "$TIP" = "$EXPECT" ] || { echo "==moved"; exit 3; }
  md=$(printf '%s\n' "$MD" | base64 -d | git hash-object -w --stdin)
  js=$(printf '%s\n' "$JS" | base64 -d | git hash-object -w --stdin)
  tree=$(printf '100644 blob %s\tSTATS.md\n100644 blob %s\tstats.json\n' "$md" "$js" | git mktree)
  if [ "$TIP" != none ] && [ "$(git rev-parse "$TIP^{tree}")" = "$tree" ]; then echo "==same"; exit 0; fi
  if [ "$TIP" = none ]; then set --; else set -- -p "$TIP"; fi
  # In UTC: a commit keeps its time zone, and the page keeps none.
  commit=$(TZ=UTC git -c user.name="$NAME" -c user.email="$EMAIL" commit-tree "$tree" "$@" -m "$MSG")
  git push -q origin "$commit:refs/heads/$BRANCH" </dev/null || { echo "==rejected"; exit 3; }
  echo "==pushed $commit"
}
EOF
}

# git_run SCRIPT OUTPUT: the script, here (direct) or on the host; its exit code is returned.
git_run() {
  script=$1; output=$2; rc=0
  if [ "$STATS_MODE" = direct ]; then
    (
      ssh_cmd="ssh -o BatchMode=yes -o ConnectTimeout=20"
      [ -z "$STATS_KEY" ] || ssh_cmd="$ssh_cmd -o IdentitiesOnly=yes -i $(q "$STATS_KEY")"
      GIT_SSH_COMMAND=$ssh_cmd
      export GIT_SSH_COMMAND
      mkdir -p "$(dirname "$CLONE")"
      sh -s <"$script" >"$output"
    ) || rc=$?
  else
    set -- -o BatchMode=yes -o ConnectTimeout=20
    [ -z "$STATS_SSH_KEY" ] || set -- "$@" -o IdentitiesOnly=yes -i "$STATS_SSH_KEY"
    "$STATS_SSH" "$@" "$STATS_HOST" sh -s <"$script" >"$output" || rc=$?
  fi
  # Windows' ssh can end its lines with CR.
  if tr -d '\r' <"$output" >"$output.lf" 2>/dev/null; then mv "$output.lf" "$output"; fi
  return "$rc"
}
where() { if [ "$STATS_MODE" = direct ]; then echo "$STATS_REPO"; else echo "$STATS_REPO, through $STATS_HOST"; fi; }

# ---- the checks: nothing is pushed that they don't pass

check_page() {
  for f in "$OUT/STATS.md" "$OUT/stats.json"; do
    if [ -n "$STATS_NEVER" ]; then
      rc=0
      grep -Eiq -e "$STATS_NEVER" "$f" || rc=$?
      case $rc in
        0) failed "$(basename "$f") has a word of STATS_NEVER in it." ;;
        1) ;;
        *) refuse "STATS_NEVER isn't a regular expression grep -E takes" ;;
      esac
    fi
    if grep -Eq -e '/home/|/root/|/mnt/[a-z]/|/Users/|\\Users\\|[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}' "$f"; then
      failed "$(basename "$f") has a path or an e-mail address in it."
    fi
  done
  had=""
  ! docker image inspect "$GITLEAKS" >/dev/null 2>&1 || had=1
  rc=0
  docker run --rm -v "$OUT:/scan:ro" "$GITLEAKS" dir /scan --no-banner --redact --exit-code 1 \
    >"$WORK/gitleaks.txt" 2>&1 </dev/null || rc=$?
  [ -n "$had" ] || docker image rm "$GITLEAKS" >/dev/null 2>&1 || true
  case $rc in
    0) say "checked: no secret, no word of STATS_NEVER, no path or address" ;;
    1) sed 's/^/  /' "$WORK/gitleaks.txt" >&2; failed "the secret scan (gitleaks) found something in the page (above)." ;;
    *) sed 's/^/  /' "$WORK/gitleaks.txt" >&2; failed "the secret scan (gitleaks, in Docker) couldn't run (above)." ;;
  esac
}

# ---- fetch, merge, make, check, push; again once if the branch moved meanwhile

MESSAGE=$(py "$STATS_PY" message "$HISTORY" "$RUN") || refuse "the commit message couldn't be made (above)"
try=1
while :; do
  fetch_script >"$WORK/fetch.sh"
  rc=0
  git_run "$WORK/fetch.sh" "$WORK/fetch.out" || rc=$?
  if grep -qx '==foreign' "$WORK/fetch.out"; then
    refuse "$STATS_BRANCH in $(where) holds more than the page: it isn't the page's branch (STATS_BRANCH)"
  fi
  [ "$rc" = 0 ] || failed "$(where) couldn't be reached (above)."
  tip=$(sed -n 's/^==tip //p' "$WORK/fetch.out")
  [ -n "$tip" ] || failed "$(where) didn't answer as expected."
  sed -n '/^==stats.json$/,$p' "$WORK/fetch.out" | sed 1d >"$WORK/published.json"
  py "$STATS_PY" merge "$HISTORY" "$WORK/published.json" || refuse "the published stats.json couldn't be read (above)"
  py "$STATS_PY" page "$HISTORY" "$OUT" ${STATS_REPO_URL:+--repo-url "$STATS_REPO_URL"} || refuse "the page couldn't be made (above)"
  check_page
  push_script "$tip" "$MESSAGE" >"$WORK/push.sh"
  rc=0
  git_run "$WORK/push.sh" "$WORK/push.out" || rc=$?
  if [ "$rc" = 0 ] && grep -qx '==same' "$WORK/push.out"; then
    say "the page on $STATS_BRANCH is the same already: nothing to push"
    exit 0
  fi
  pushed=$(sed -n 's/^==pushed //p' "$WORK/push.out")
  if [ "$rc" = 0 ] && [ -n "$pushed" ]; then
    say "published to $STATS_BRANCH ($(printf '%.7s' "$pushed")): ${STATS_PAGE_URL:-$(where)}"
    exit 0
  fi
  if [ "$rc" = 3 ] && [ "$try" = 1 ]; then
    say "$STATS_BRANCH moved meanwhile, or the push was turned down: once more"
    try=2
    continue
  fi
  failed "the push to $(where) failed (above)."
done
