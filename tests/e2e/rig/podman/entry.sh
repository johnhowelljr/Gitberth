#!/bin/sh
# Podman's API service as the rig's engine, on Docker's socket path; the arguments the rig hands dockerd
# (E2E_DIND_ARGS) don't apply and are left out.
# On cgroup v2 a cgroup with processes in it can't hand controllers to its children: this container's own processes
# move to a child first (as the docker:dind image does), so Podman can give each container its own limits and stats.
if [ -f /sys/fs/cgroup/cgroup.controllers ]; then
  mkdir -p /sys/fs/cgroup/init
  xargs -rn1 < /sys/fs/cgroup/cgroup.procs > /sys/fs/cgroup/init/cgroup.procs 2>/dev/null || :
  sed -e 's/ / +/g' -e 's/^/+/' < /sys/fs/cgroup/cgroup.controllers > /sys/fs/cgroup/cgroup.subtree_control 2>/dev/null || :
fi
mkdir -p /var/run
rm -f /var/run/docker.sock
exec podman system service --time=0 unix:///var/run/docker.sock
