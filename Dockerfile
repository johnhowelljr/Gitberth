# The build stage runs on the builder's own platform, so an ARM image doesn't have to compile under emulation: .NET's
# ReadyToRun compiler (crossgen2) runs there and compiles ahead of time for the image's platform (TARGETARCH), which
# saves the start the work of compiling Gitberth as it runs (a restart or an update is back sooner).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
# false: plain .NET instead, the same for every platform, for a build whose /app is replaced (the test rig's coverage build).
ARG READYTORUN=true
WORKDIR /src
# Restore with the full source present: .NET 10 only restores the package that ships blazor.web.js
# when it can see the .razor files, so a csproj-only restore step produces a UI that never starts.
COPY src/Gitberth/ src/Gitberth/
# The docs, which the build embeds for the built-in Help (/help works without internet).
COPY docs/ docs/
# Set by the release workflow: the tag it builds (v1.2.3, which overrides Version in the csproj) and the commit, which
# Settings › System shows. A build from a folder leaves both empty.
ARG GITBERTH_VERSION=
ARG GITBERTH_COMMIT=
# One publish per platform since ReadyToRun, which a multi-platform build runs side by side: the package cache is theirs
# one at a time (locked), as NuGet's own locks don't reach from one build container to the other.
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages,sharing=locked \
    version="${GITBERTH_VERSION#v}" \
    && case "$version" in [0-9]*.[0-9]*.[0-9]*) ;; *) version= ;; esac \
    && case "$TARGETARCH" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) rid= ;; esac \
    && if [ "$READYTORUN" = true ] && [ -n "$rid" ]; then r2r="-r $rid --self-contained false -p:PublishReadyToRun=true"; else r2r=; fi \
    && dotnet publish src/Gitberth/Gitberth.csproj -c Release -o /app -p:UseAppHost=false $r2r \
       ${version:+-p:Version=$version} ${GITBERTH_COMMIT:+-p:SourceRevisionId=$GITBERTH_COMMIT} \
    && test -f /app/Gitberth.dll \
    && test -f /app/wwwroot/_framework/blazor.web.js \
    && test -f /app/wwwroot/_content/MudBlazor/MudBlazor.min.css

# Gitberth's agent (src/Gitberth.Agent), which Gitberth adds to every image it ships to a Proxmox server and runs there as
# the container's first process: one static file (Native AOT, musl, nothing loaded at run time), so it runs on any
# image, musl's or glibc's. Built for x64, what Proxmox hosts run (arm64 later), from the same package cache as the build
# above. The stage runs on the builder's own platform, so no builder needs another's emulation: an amd64 builder (the
# release's) builds it, for every platform of the image (its arm64 image carries the amd64 agent too, for the servers it
# ships to); another leaves it out, and the image is built without it (Gitberth then says servers can't be used, up
# front). GITBERTH_REQUIRE_AGENT=1 (the release's) makes a builder that can't build it fail instead, so no published
# image is ever without it.
# Static linking needs clang and musl's static C library (build-base); no zlib of the system's: .NET's runtime pack links
# its own (zlib-ng).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS agent
ARG BUILDARCH
RUN if [ "$BUILDARCH" = amd64 ]; then apk add --no-cache clang build-base; fi
WORKDIR /src
COPY src/Gitberth.Agent/ src/Gitberth.Agent/
ARG GITBERTH_VERSION=
ARG GITBERTH_REQUIRE_AGENT=
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages,sharing=locked \
    mkdir -p /agent \
    && if [ "$BUILDARCH" != amd64 ] && [ -n "$GITBERTH_REQUIRE_AGENT" ]; then echo "The agent is built on an amd64 builder, and this one is $BUILDARCH: build the image there."; exit 1; fi \
    && if [ "$BUILDARCH" != amd64 ]; then echo "No agent in this image: it's built on an amd64 builder, and this one is $BUILDARCH."; exit 0; fi \
    && version="${GITBERTH_VERSION#v}" \
    && case "$version" in [0-9]*.[0-9]*.[0-9]*) ;; *) version= ;; esac \
    && dotnet publish src/Gitberth.Agent/Gitberth.Agent.csproj -c Release -r linux-musl-x64 -o /tmp/agent ${version:+-p:Version=$version} \
    && mkdir /agent/linux-amd64 && cp /tmp/agent/gitberth-agent /agent/linux-amd64/ \
    && test -x /agent/linux-amd64/gitberth-agent

# Static docker CLI (official image) + the buildx plugin (installed the way the buildx docs describe).
# Gitberth drives the host's Docker Engine through the mounted socket; the CLI negotiates the API version.
# Pinned to Docker 29's CLI: `network connect --gw-priority` needs a CLI from Docker 28 on.
FROM docker:29-cli AS docker-cli

# The buildx plugin, pinned (Docker Hub's tag has no v), by its index's digest too: Railpack's builds go through its remote
# driver and --load. And the Compose plugin, pinned: Gitberth deploys apps that come as a Compose file (a repo's
# compose.yaml, a pasted one) with `docker compose` itself, so they don't depend on what the host has installed. Each is a
# named stage with its full name, so Podman's builder (Buildah) finds them too: it doesn't take an image's tag and digest
# straight in COPY --from.
FROM docker.io/docker/buildx-bin:0.39.1@sha256:65035f720fc63f266620394a62edcde2318b3611ceb50b77af984578d011a0d6 AS buildx-bin
FROM docker.io/docker/compose-bin:v5.7.1 AS compose-bin

# Railpack (Railway's builder, MIT), for the projects Gitberth doesn't build itself: its CLI plans a build (railpack
# prepare). It's the binary of Railpack's own frontend image, pinned by digest, so the plan and the frontend that builds
# it (RailpackRelease.Frontend) always come from the same release.
FROM ghcr.io/railwayapp/railpack-frontend:v0.43.0@sha256:355ef61fae6f2551103cd8b10c710cb07167dd353d561f15c69b8d7ac1c676cc AS railpack

# mise, which railpack prepare runs to look up tool versions: the release Railpack 0.43.0 asks for (core/mise/version.txt),
# checked against mise's SHASUMS256.txt, and put where prepare looks for it, so prepare never downloads it.
FROM scratch AS mise-amd64
ADD --checksum=sha256:0f95d528ad0b8c54f7022be2ff22a36be149123ff9b27bdaa216d349a9f59c17 \
    https://github.com/jdx/mise/releases/download/v2026.10.14/mise-v2026.10.14-linux-x64-musl.tar.gz /mise.tar.gz
FROM scratch AS mise-arm64
ADD --checksum=sha256:8f7fa64c3d08ba515aac501f18f6f43c00c381793185380fd1a92c411c00cdde \
    https://github.com/jdx/mise/releases/download/v2026.10.14/mise-v2026.10.14-linux-arm64-musl.tar.gz /mise.tar.gz
FROM mise-${TARGETARCH} AS mise

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# git, and ssh for repositories on Git servers reached over ssh (Settings › Git hosts makes their key pairs).
RUN apt-get update \
    && apt-get install -y --no-install-recommends git openssh-client ca-certificates \
    && rm -rf /var/lib/apt/lists/*
COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker
COPY --from=buildx-bin /buildx /usr/libexec/docker/cli-plugins/docker-buildx
COPY --from=compose-bin /docker-compose /usr/libexec/docker/cli-plugins/docker-compose
# Railpack's CLI and its mise (RailpackRelease). CI=1 keeps mise from asking its site for a newer mise.
COPY --from=railpack /railpack /usr/local/bin/railpack
RUN --mount=type=bind,from=mise,target=/mnt/mise \
    mkdir -p /usr/local/lib/railpack \
    && tar -xzf /mnt/mise/mise.tar.gz -C /tmp mise/bin/mise \
    && mv /tmp/mise/bin/mise /usr/local/lib/railpack/mise && rm -rf /tmp/mise \
    && CI=1 /usr/local/lib/railpack/mise --version | grep -qF 2026.10.14 \
    && railpack --version | grep -qF 0.43.0
WORKDIR /app
COPY --from=build /app .
# The agent, for the images Gitberth ships to Proxmox servers, by their platform (linux-amd64; none from a builder of
# another platform's, see the agent's stage).
COPY --from=agent /agent/ /app/agent/
# The license travels with every copy of the image, forks' included, and so do the notices of what it ships of others'.
COPY LICENSE.md THIRD-PARTY-NOTICES.md ./
LABEL org.opencontainers.image.licenses="PolyForm-Noncommercial-1.0.0"
ENV GITBERTH_DATA=/data \
    ASPNETCORE_HTTP_PORTS=8080
VOLUME /data
EXPOSE 8080
# Runs as root: it needs the Docker socket, which is root-equivalent on the host anyway.
ENTRYPOINT ["dotnet", "Gitberth.dll"]
