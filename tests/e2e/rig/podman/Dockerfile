# The end-to-end rig's engine as rootful Podman (E2E_INSTANCE=p, tests/e2e/run.sh). Podman serves Docker's API on
# /var/run/docker.sock, where the rig's scripts and Gitberth's own container look for Docker's, and Docker's CLI and
# Compose talk to it there. Its storage lives under /var/lib/docker, the rig's engine volume, so images stay between runs
# like the Docker rigs'.
FROM quay.io/podman/stable:latest@sha256:59580634d8b5e22e47b01d75bf435756303d9ceb8d084d1286ad02e94b2701da
COPY --from=docker:29-cli /usr/local/bin/docker /usr/local/bin/docker
COPY --from=docker/compose-bin:v5.7.1 /docker-compose /usr/libexec/docker/cli-plugins/docker-compose
# The image's own defaults are for building images inside a container (every namespace the host's, cgroups off): a rig
# is a Podman host instead, so containers get their own namespaces and cgroups, as on any machine. No systemd here:
# cgroupfs, events in a file, and containers' output in files (Fedora's default, journald, has nothing running here, so
# docker logs would be empty), as Podman does on a host without systemd.
RUN rm -f /etc/containers/containers.conf.d/20-image_build.conf \
 && printf '[containers]\nlog_driver = "k8s-file"\n[engine]\ncgroup_manager = "cgroupfs"\nevents_logger = "file"\n' \
      > /etc/containers/containers.conf.d/50-gbe2e-rig.conf \
 && printf '[storage]\ndriver = "overlay"\ngraphroot = "/var/lib/docker/podman"\nrunroot = "/run/containers/storage"\n' \
      > /etc/containers/storage.conf
# The rig's scripts wait with wget (BusyBox's, in the docker:dind image they were written for).
RUN dnf install -y -q --setopt=install_weak_deps=False wget && dnf clean all
COPY entry.sh /usr/local/bin/gbe2e-podman
RUN chmod +x /usr/local/bin/gbe2e-podman
ENTRYPOINT ["/usr/local/bin/gbe2e-podman"]
