#!/bin/sh
# The server's Cobertura, made by coverlet itself (tests/coverage/coverlet/Coverlet.proj, CovReport) in the tool image
# (tests/coverage/Dockerfile's tool stage, gitberth:e2e-covtool in the rig):
#   report.sh STATE HITS_PATH COUNTS OUT
#     STATE      the instrumenter's state, state.xml.gz, from the image that ran
#     HITS_PATH  hits-path.txt from the same image: where that build writes its counts
#     COUNTS     the counts, summed over Gitberth's lifetimes (hits.py sum)
#     OUT        the Cobertura file to write
# coverlet reads the counts where the build wrote them, deletes them and the state, and puts back a backup of the module
# it instrumented: so it all happens on copies, in a throwaway container, and any file stands in for the backup.
set -eu
[ $# -eq 4 ] || { echo "usage: report.sh STATE HITS_PATH COUNTS OUT" >&2; exit 2; }
hits=$(cat "$2")
work=$(mktemp -d)
gzip -dc "$1" >"$work/state.xml"
mkdir -p "$(dirname "$hits")" "$work/tmp" /app
cp "$3" "$hits"
cp "$3" "$work/tmp/$(basename "$hits").dll"
TMPDIR="$work/tmp/" dotnet msbuild /cov-tool/Coverlet.proj -t:CovReport -m:1 -nodeReuse:false -nologo -v:m \
  -p:State="$work/state.xml" -p:Out="$4"
rm -rf "$work"
