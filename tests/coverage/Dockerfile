# The coverage build of Gitberth, for the end-to-end rig only (run.sh --coverage, tests/e2e/rig/inner.sh). The image
# that ships is the repo's own Dockerfile, untouched. Built from the repo's root:
#   docker build -f tests/coverage/Dockerfile --build-arg SDK=<image> --build-arg BASE=<the rig's image> .
#   docker build -f tests/coverage/Dockerfile --target tool --build-arg SDK=<image> .   (the report's tool image)
# SDK is the image the unit run compiles with too (run.sh pins it by digest), so both Gitberth.dll's have the same lines.
# BASE is the repo's Dockerfile built as it ships: its /app is replaced with this build's, instrumented by coverlet
# (tests/coverage/coverlet/Coverlet.proj), and tests/coverage/entry.sh gives each start a folder for its counts.
ARG SDK=mcr.microsoft.com/dotnet/sdk:10.0
ARG BASE=gitberth:e2e-plain

# coverlet's MSBuild tasks, restored into the image, and the script that makes the report.
FROM ${SDK} AS tool
WORKDIR /cov-tool
COPY tests/coverage/coverlet/Coverlet.proj ./
RUN dotnet restore Coverlet.proj -p:RestorePackagesPath=/cov-tool/packages
COPY tests/coverage/report.sh ./

# Gitberth published as the repo's Dockerfile publishes it, then instrumented. coverlet puts the original module back
# when MSBuild ends, so the instrumented copy is what goes into /app.
FROM tool AS build
WORKDIR /src
COPY src/Gitberth/ src/Gitberth/
COPY docs/ docs/
RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    dotnet publish src/Gitberth/Gitberth.csproj -c Release -o /app -p:UseAppHost=false --nologo \
    && mkdir -p /coverage/current /cov \
    && TMPDIR=/coverage/current/ dotnet msbuild /cov-tool/Coverlet.proj -t:CovInstrument -m:1 -nodeReuse:false -nologo -v:m \
       -p:Module=/app/Gitberth.dll -p:InstrumentedOut=/cov/app -p:StateOut=/cov/state.xml -p:HitsPathOut=/cov/hits-path.txt \
    && cp /cov/app/Gitberth.dll /cov/app/Gitberth.pdb /app/ \
    && gzip -9 /cov/state.xml \
    && rm -rf /cov/app /coverage

FROM ${BASE}
COPY --from=build /app /app
# What the report needs of this build: the instrumenter's state, and where the counts go.
COPY --from=build /cov/state.xml.gz /cov/hits-path.txt /cov/
COPY tests/coverage/entry.sh /usr/local/lib/gitberth-coverage/entry.sh
# A start without the entry (an image built FROM this one with an entry of its own) writes its counts here, and they go
# with its container.
RUN mkdir -p /coverage/hits /coverage/current
LABEL gitberth.coverage=1
ENTRYPOINT ["/bin/sh", "/usr/local/lib/gitberth-coverage/entry.sh"]
