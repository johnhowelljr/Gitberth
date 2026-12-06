#!/bin/sh
# The launcher's step in Ubuntu (Run-Regression.ps1 puts this file in ~/gitberth-regression and runs it there): one
# regression run at a time on this machine, the Windows tree copied into Ubuntu's own filesystem, then the run itself
# from that copy (tests/regression/regression.sh), which holds the lock until it ends.
#   sync.sh SRC [regression.sh's options]
# SRC is the tree as WSL sees it (/mnt/c/...). The copy, ~/gitberth-regression/tree, is kept between runs: each run
# copies only what changed since (rsync, by size and time) and deletes what's gone. Build output, an earlier run's
# tests/e2e/out and the like stay behind, as .gitignore has them; the sample apps' own bin/ scripts come along. Shell
# scripts get Unix line endings in the copy, so a checkout with Windows ones runs as well.
set -eu
[ $# -ge 1 ] || { echo "usage: sync.sh SRC [regression.sh's options]" >&2; exit 2; }
SRC=${1%/}
shift
STATE=${GBR_STATE:-$HOME/gitberth-regression}
TREE=$STATE/tree

[ -f "$SRC/tests/regression/regression.sh" ] || { echo "[regression] $SRC isn't Gitberth's tree (it has no tests/regression/regression.sh)" >&2; exit 2; }
command -v rsync >/dev/null 2>&1 || { echo "[regression] rsync is missing in this distro: sudo apt install rsync" >&2; exit 2; }
mkdir -p "$TREE"
exec 6>>"$STATE/.lock"
if command -v flock >/dev/null 2>&1 && ! flock -n 6; then
  echo "[regression] another regression run is under way on this machine (it holds $STATE/.lock); try again when it ends" >&2
  exit 2
fi

started=$(date +%s)
echo "[regression] copying the tree into Ubuntu's filesystem: $TREE (only what changed)"
rsync -rltp --chmod=D755,F644 --delete --stats \
  --filter='+ /tests/samples/*/bin/' --filter='- bin/' --filter='- obj/' --filter='- .git/' --filter='- .vs/' \
  --filter='- .vscode/' --filter='- .idea/' --filter='- TestResults/' --filter='- App_Data/' --filter='- __pycache__/' \
  --filter='- .pytest_cache/' --filter='- /tests/e2e/out/' --filter='- *.user' --filter='- .env' --filter='- *.db' \
  --filter='- *.db-shm' --filter='- *.db-wal' "$SRC/" "$TREE/" >"$STATE/sync.log" 2>&1 \
  || { cat "$STATE/sync.log" >&2; echo "[regression] copying the tree failed (above)" >&2; exit 2; }
changed=$(sed -n 's/^Number of regular files transferred: //p' "$STATE/sync.log" | tr -d ',')
deleted=$(sed -n 's/^Number of deleted files: \([0-9,]*\).*/\1/p' "$STATE/sync.log" | tr -d ',')
# Unix line endings for what sh runs: the scripts, and the sample apps' bin/ scripts. Not the unit tests' fixtures:
# some have Windows line endings on purpose (a pasted docker run command).
cr=$(printf '\r')
find "$TREE" -path "$TREE/tests/Gitberth.Tests" -prune -o -type f \( -name '*.sh' -o -path "$TREE/tests/samples/*/bin/*" \) \
  -exec grep -l "$cr" {} + 2>/dev/null | while IFS= read -r f; do tr -d "$cr" <"$f" >"$f.lf" && mv "$f.lf" "$f"; done || true
echo "[regression] the copy is up to date: ${changed:-?} file(s) copied, ${deleted:-0} deleted, in $(($(date +%s) - started)) s"

GBR_SOURCE=${GBR_SOURCE:-$SRC}
GBR_LOCKED=1
export GBR_SOURCE GBR_LOCKED
exec sh "$TREE/tests/regression/regression.sh" "$@"
