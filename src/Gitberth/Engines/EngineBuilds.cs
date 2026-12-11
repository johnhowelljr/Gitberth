namespace Gitberth.Engines;

/// <summary>
/// How Gitberth's docker builds land among the engine's images. Where BuildKit is the engine's own (Docker: buildx's docker
/// driver), a build's image is one of the engine's images as soon as it's built, and a build's arguments stay as they are.
/// Where it isn't (Podman, which answers buildx's /grpc with 404), buildx falls back to a BuildKit container it makes on the
/// engine (buildx_buildkit_default, its docker-container driver), and what it builds stays in that container's cache ("No
/// output specified with docker-container driver") unless it's loaded into the engine: --load does that.
/// </summary>
public static class EngineBuilds
{
    /// <summary>What the docker CLI is given for a build on the engine's own builder (<see cref="OnEnginesBuilder"/>).</summary>
    public static readonly IReadOnlyDictionary<string, string> EnginesBuilderEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DOCKER_BUILDKIT"] = "0",
    };

    // BuildKit's own options, in the --name=value form Gitberth writes them, which the engine's own builder doesn't take
    // ("docker build [OPTIONS]" is all it says); and --load.
    private static readonly string[] BuildKitOptions = ["--progress=", "--provenance=", "--sbom="];

    /// <summary>
    /// What the engine builds run on can do: the home engine's (builds always run there), once it has said what it is;
    /// Docker's when there are no engines (in tests).
    /// </summary>
    public static async Task<EngineCan> CanAsync(IEngines? engines, CancellationToken ct) =>
        engines is null ? HomeEngine.CanOf(EngineKind.Docker) : await engines.Home.ReadCanAsync(ct);

    /// <summary>
    /// docker build's arguments (build …) on an engine that can do <paramref name="can"/>: as they are where BuildKit is the
    /// engine's own, with --load after build where it isn't.
    /// </summary>
    public static List<string> Landing(EngineCan can, IEnumerable<string> args)
    {
        var list = args.ToList();
        if (!can.HasFlag(EngineCan.OwnBuildKit) && list is ["build", ..] && !list.Contains("--load")) list.Insert(1, "--load");
        return list;
    }

    /// <summary>
    /// Whether a build may use the host's network to reach the containers on Gitberth's network by name (--network host, with
    /// each of them as an --add-host): only where BuildKit is the engine's own. A BuildKit container's host network would be
    /// the container's own, and buildx's refuses it ("granting entitlement network.host is not allowed").
    /// </summary>
    public static bool ReachesContainers(EngineCan can) => can.HasFlag(EngineCan.OwnBuildKit);

    /// <summary>
    /// A build FROM an image only the engine has (one Gitberth just built), on an engine without BuildKit of its own, where a
    /// BuildKit container can't see the engine's images: the engine's own builder builds it instead (docker build's classic
    /// path, with <see cref="EnginesBuilderEnvironment"/>: Podman's builder, through its Docker-compatible API), without
    /// BuildKit's options. Null where BuildKit is the engine's own: the build runs as it is.
    /// </summary>
    public static List<string>? OnEnginesBuilder(EngineCan can, IEnumerable<string> args) =>
        can.HasFlag(EngineCan.OwnBuildKit) ? null
        : args.Where(a => a != "--load" && !BuildKitOptions.Any(o => a.StartsWith(o, StringComparison.Ordinal))).ToList();
}
