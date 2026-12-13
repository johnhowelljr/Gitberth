using Gitberth.Backup;
using Gitberth.Engines;

namespace Gitberth.Tests.Engines;

/// <summary>
/// How a build's image lands in the engine (EngineBuilds): as it always has on Docker, whose BuildKit is its own; loaded
/// from buildx's BuildKit container on Podman, which has none (the end-to-end rig's "No output specified with
/// docker-container driver", then "Unable to find image ... locally").
/// </summary>
public sealed class EngineBuildsTests
{
    private static readonly EngineCan Docker = HomeEngine.CanOf(EngineKind.Docker);
    private static readonly EngineCan Podman = HomeEngine.CanOf(EngineKind.Podman);

    // A Git app's build, as the deploy writes it (its context last).
    private static readonly string[] AppBuild =
    [
        "build", "--progress=plain", "-f", "/data/work/dep-3/build/Dockerfile", "-t", "gitberth/shop:1a2b3c4",
        "--label", "gitberth.app=shop", "--label", "gitberth.commit=1a2b3c4d", "/data/work/dep-3/src",
    ];

    // Railpack's finishing build, as FinishArgs writes it: FROM the image Railpack's build just loaded.
    private static readonly string[] FinishBuild =
    [
        "build", "--progress=plain", "--provenance=false", "--sbom=false", "-f", "/data/work/dep-7/railpack/finish/Dockerfile", "-t", "gitberth/shop:1a2b3c4",
        "--label", "gitberth.app=shop", "--label", "gitberth.builder=railpack", "--label", "gitberth.railpack.packages=node@24.22.2 python@3.13.1",
        "/data/work/dep-7/railpack/finish",
    ];

    [Fact]
    public void Only_dockers_buildkit_is_its_own()
    {
        Assert.True(Docker.HasFlag(EngineCan.OwnBuildKit));
        Assert.False(Podman.HasFlag(EngineCan.OwnBuildKit));
        // Podman still builds, with BuildKit too: in buildx's container.
        Assert.True(Podman.HasFlag(EngineCan.Builds | EngineCan.BuildKit));
    }

    [Fact]
    public void On_docker_a_builds_arguments_stay_as_they_always_were()
    {
        Assert.Equal(AppBuild, EngineBuilds.Landing(Docker, AppBuild));
        Assert.Equal(FinishBuild, EngineBuilds.Landing(Docker, FinishBuild));
        Assert.True(EngineBuilds.ReachesContainers(Docker));
        Assert.Null(EngineBuilds.OnEnginesBuilder(Docker, FinishBuild));
    }

    [Fact]
    public void On_podman_a_build_loads_its_image_into_the_engine_and_reaches_no_container()
    {
        var landed = EngineBuilds.Landing(Podman, AppBuild);

        // Loaded with Docker's media types: Podman keeps an image loaded with OCI's without its HEALTHCHECK.
        Assert.Equal(["build", "--output=type=docker,oci-mediatypes=false", .. AppBuild[1..]], landed);
        // Once is enough, and a build that loads its image already is left as it is.
        Assert.Equal(landed, EngineBuilds.Landing(Podman, landed));
        Assert.Equal(["build", "--load", "-t", "x", "."], EngineBuilds.Landing(Podman, ["build", "--load", "-t", "x", "."]));
        // Only docker build: buildx build names its own builder and output (Railpack's), and anything else isn't a build.
        string[] railpack = ["buildx", "build", "--builder", "gitberth-buildkit", "--load", "-t", "gitberth/shop:1a2b3c4-railpack", "."];
        Assert.Equal(railpack, EngineBuilds.Landing(Podman, railpack));
        Assert.Equal(["image", "inspect", "gitberth/shop:1a2b3c4"], EngineBuilds.Landing(Podman, ["image", "inspect", "gitberth/shop:1a2b3c4"]));
        // buildx's BuildKit container refuses the host's network ("granting entitlement network.host is not allowed").
        Assert.False(EngineBuilds.ReachesContainers(Podman));
    }

    [Fact]
    public void On_podman_a_build_from_an_image_only_the_engine_has_runs_on_the_engines_own_builder()
    {
        // A BuildKit container can't see the engine's images: FROM gitberth/shop:…-railpack would be looked for on Docker
        // Hub. Podman's own builder sees them, through docker build's classic path, which takes none of BuildKit's options.
        Assert.Equal(
        [
            "build", "-f", "/data/work/dep-7/railpack/finish/Dockerfile", "-t", "gitberth/shop:1a2b3c4",
            "--label", "gitberth.app=shop", "--label", "gitberth.builder=railpack", "--label", "gitberth.railpack.packages=node@24.22.2 python@3.13.1",
            "/data/work/dep-7/railpack/finish",
        ], EngineBuilds.OnEnginesBuilder(Podman, FinishBuild));
        Assert.Equal(["build", "-t", "x", "."], EngineBuilds.OnEnginesBuilder(Podman, ["build", "--load", "--progress=plain", "-t", "x", "."]));
        Assert.Equal(["build", "-t", "x", "."], EngineBuilds.OnEnginesBuilder(Podman, EngineBuilds.Landing(Podman, ["build", "--progress=plain", "-t", "x", "."])));
        Assert.Equal("0", EngineBuilds.EnginesBuilderEnvironment["DOCKER_BUILDKIT"]);
        Assert.Single(EngineBuilds.EnginesBuilderEnvironment);
    }

    [Fact]
    public void The_transfer_helpers_image_lands_in_the_engine_too()
    {
        Assert.Equal(["build", "-t", AutoDestinations.TransferImage, "--label", "gitberth.helper=transfer", "-"], AutoDestinations.TransferBuildArgs(Docker));
        Assert.Equal([
            "build", "--output=type=docker,oci-mediatypes=false", "-t", AutoDestinations.TransferImage, "--label", "gitberth.helper=transfer", "-",
        ], AutoDestinations.TransferBuildArgs(Podman));
    }

    [Fact]
    public async Task What_builds_can_do_is_the_home_engines_once_it_has_said_what_it_is()
    {
        // Asked before anything else read the engine's version: it waits for the answer rather than take Docker's.
        Assert.Equal(Podman, await TestEngines.Podman().Home.ReadCanAsync(CancellationToken.None));
        Assert.Equal(Docker, await TestEngines.Docker().Home.ReadCanAsync(CancellationToken.None));
        // An engine that can't say (a test's own, which finds nothing): Docker's.
        Assert.Equal(Docker, await TestEngines.Home().ReadCanAsync(CancellationToken.None));
    }
}
