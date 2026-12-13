using Gitberth.Docker;

namespace Gitberth.Engines;

/// <summary>
/// How Gitberth's docker builds land among the engine's images. Where BuildKit is the engine's own (Docker: buildx's docker
/// driver), a build's image is one of the engine's images as soon as it's built, and a build's arguments stay as they are.
/// Where it isn't (Podman, which answers buildx's /grpc with 404), buildx falls back to a BuildKit container it makes on the
/// engine (buildx_buildkit_default, its docker-container driver), and what it builds stays in that container's cache ("No
/// output specified with docker-container driver") unless it's loaded into the engine: <see cref="LoadOutput"/> does that.
/// </summary>
public static class EngineBuilds
{
    /// <summary>What the docker CLI is given for a build on the engine's own builder (<see cref="OnEnginesBuilder"/>).</summary>
    public static readonly IReadOnlyDictionary<string, string> EnginesBuilderEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DOCKER_BUILDKIT"] = "0",
    };

    /// <summary>
    /// How a build is loaded into an engine without BuildKit of its own: buildx's docker exporter (what --load is short for),
    /// with Docker's media types. Podman keeps an image loaded with OCI's (the exporter's own choice) as an OCI image, and
    /// leaves an OCI image's health check out: its containers don't run the image's HEALTHCHECK, and its APIs don't say it.
    /// An image in Docker's keeps it, as on Docker.
    /// </summary>
    public const string LoadOutput = "--output=type=docker,oci-mediatypes=false";

    // BuildKit's own options, in the --name=value form Gitberth writes them, which the engine's own builder doesn't take
    // ("docker build [OPTIONS]" is all it says), its output among them; and --load.
    private static readonly string[] BuildKitOptions = ["--progress=", "--provenance=", "--sbom=", "--output="];

    /// <summary>
    /// docker build's arguments (build …) on an engine that can do <paramref name="can"/>: as they are where BuildKit is the
    /// engine's own, with <see cref="LoadOutput"/> after build where it isn't (unless they load it already).
    /// </summary>
    public static List<string> Landing(EngineCan can, IEnumerable<string> args)
    {
        var list = args.ToList();
        if (!can.HasFlag(EngineCan.OwnBuildKit) && list is ["build", ..] && !list.Contains("--load") && !list.Any(a => a.StartsWith("--output=", StringComparison.Ordinal)))
            list.Insert(1, LoadOutput);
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

    /// <summary>
    /// buildx's own builder on an engine without BuildKit of its own: the container its docker-container driver makes for the
    /// default builder the first time something builds. Gitberth's builds run in it there, so it's Gitberth's, never an app.
    /// </summary>
    public const string BuildxBuilder = "buildx_buildkit_default";

    /// <summary>The builder's volume: its BuildKit state, which is its build cache.</summary>
    public const string BuildxBuilderVolume = BuildxBuilder + "_state";

    /// <summary>The image buildx makes its builder from (its docker-container driver's BuildKit), pulled when it makes it.</summary>
    public const string BuildxBuilderImage = "moby/buildkit:buildx-stable-1";

    /// <summary>
    /// Joins buildx's builder (<see cref="BuildxBuilder"/>) to <paramref name="network"/>, made and started first when it isn't
    /// there yet: its RUN steps share its network namespace (BuildKit's host network mode), so with it on Gitberth's network
    /// they reach the containers there by name, through the network's own DNS, as the apps do. For an engine without BuildKit
    /// of its own (<see cref="ReachesContainers"/> says no). Null once it's on the network; otherwise why it isn't.
    /// </summary>
    public static async Task<string?> JoinBuilderAsync(IDockerCli cli, string network, CancellationToken ct)
    {
        const string Format = "{{json .NetworkSettings.Networks}}";
        var networks = await cli.ContainerInspectAsync([BuildxBuilder], Format, ct: ct);
        if (!networks.Ok)
        {
            // Not made yet: buildx makes it (and starts it) for its default builder.
            var made = await cli.BuildAsync(["buildx", "inspect", "--bootstrap"], new ProcessOptions { MaxCapture = 64 * 1024 }, ct);
            if (!made.Ok) return Words(made);
            networks = await cli.ContainerInspectAsync([BuildxBuilder], Format, ct: ct);
            if (!networks.Ok) return Words(networks);
        }
        if (OnNetwork(networks.StdOut, network)) return null;
        var joined = await cli.NetworkConnectAsync(network, BuildxBuilder, ct: ct);
        return joined.Ok || joined.ErrorText.Contains("already", StringComparison.OrdinalIgnoreCase) ? null : Words(joined);
    }

    /// <summary>Whether a container's networks (docker inspect's {{json .NetworkSettings.Networks}}) include <paramref name="network"/>.</summary>
    internal static bool OnNetwork(string networksJson, string network)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(networksJson.Trim()) is System.Text.Json.Nodes.JsonObject o && o.ContainsKey(network);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The base image a build couldn't find in any registry, from BuildKit's words ("failed to resolve source metadata for
    /// docker.io/library/base:1: pull access denied…"); null when the build failed for something else.
    /// </summary>
    public static string? MissingBase(string output)
    {
        const string Marker = "failed to resolve source metadata for ";
        var at = output.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var rest = output[(at + Marker.Length)..];
        var end = rest.IndexOf(": ", StringComparison.Ordinal);
        var reference = (end < 0 ? rest.Split('\n')[0] : rest[..end]).Trim();
        return reference.Length == 0 || reference.Any(char.IsWhiteSpace) ? null : reference;
    }

    /// <summary>
    /// The name a build context stands in for a base image under: the reference as people write it, without :latest
    /// (m5b/base for docker.io/m5b/base:latest), as BuildKit's Dockerfile frontend looks named contexts up. Null for a
    /// reference it can't read.
    /// </summary>
    public static string? BaseContextName(string reference) =>
        Images.ImageReference.Parse(reference) is { } parsed
            ? parsed.Familiar.EndsWith(":latest", StringComparison.Ordinal) && parsed.Digest is null ? parsed.Familiar[..^":latest".Length] : parsed.Familiar
            : null;

    /// <summary>
    /// Podman's own name for an image a build asks for by a short name (localhost/m5b/base:1 for docker.io/m5b/base:1, from
    /// FROM m5b/base:1): what podman build and podman tag name such an image, and docker load one from an archive that names
    /// it so. Null for another registry's, or one asked for by its digest.
    /// </summary>
    public static string? PodmansLocalName(string reference) =>
        Images.ImageReference.Parse(reference) is { IsDockerHub: true, Digest: null } parsed ? $"localhost/{parsed.Name}:{parsed.Tag ?? "latest"}" : null;

    /// <summary>
    /// The argument that hands a build a base image as an OCI layout on this host (<see cref="OciLayout"/>), in place of a
    /// registry's: --build-context name=oci-layout:///path.
    /// </summary>
    public static string[] BaseContext(string name, string layout) => ["--build-context", $"{name}=oci-layout://{layout}"];

    private static string Words(ProcessResult r) =>
        r.ErrorText.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0)?.TrimEnd('.') ?? $"exit code {r.ExitCode}";
}
