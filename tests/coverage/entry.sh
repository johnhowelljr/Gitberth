#!/bin/sh
# The coverage build's entry (tests/coverage/Dockerfile). The instrumented Gitberth.dll writes its counts when its process
# ends, to /coverage/current/Gitberth_<id> (fixed when it was instrumented). So every start gets a folder of its own
# under /coverage/hits, which the rig mounts from outside the container (tests/coverage/compose.coverage.yml): a stop, a
# restart, a restore's restart or the self-update's swap each leave their own counts there. Then Gitberth starts as the
# image's own entry starts it, as PID 1, so docker stop reaches it. It prints nothing: a version check reads the last line.
dir=/coverage/hits/$(date -u +%Y%m%d-%H%M%S)-$(cut -c1-8 /proc/sys/kernel/random/uuid)
if mkdir -p "$dir" 2>/dev/null; then
  rm -rf /coverage/current
  ln -s "$dir" /coverage/current
fi
exec dotnet Gitberth.dll "$@"
