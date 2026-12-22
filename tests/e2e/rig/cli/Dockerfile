# The `gitberth` command line for scenario 71: published from the tree as the release workflow publishes it (one
# self-contained, trimmed file), for the rig's own platform. inner.sh up builds it as gbe2e-cli:latest; the scenario copies
# /gitberth out of it into the runner and runs it against the rig's Gitberth. Unchanged, the build's cache gives the same
# image, so nothing is built again.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY src/Gitberth.Cli/ src/Gitberth.Cli/
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages,sharing=locked \
    case "$TARGETARCH" in arm64) rid=linux-arm64 ;; *) rid=linux-x64 ;; esac \
    && dotnet publish src/Gitberth.Cli/Gitberth.Cli.csproj -c Release -r "$rid" -o /out --nologo \
    && /out/gitberth version

FROM scratch
COPY --from=build /out/gitberth /gitberth
CMD ["/gitberth", "version"]
