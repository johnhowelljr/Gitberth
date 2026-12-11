using System.Net;
using Gitberth.Docker;
using Gitberth.Engines;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The engines as Gitberth knows them, with a home engine that answers GET /version as Docker or as Podman does (and
/// nothing else: no docker CLI, no other call), for tests of what Gitberth does on each.
/// </summary>
internal static class TestEngines
{
    /// <summary>Podman 6.2.1's answer to GET /version, cut down: its Components name its engine.</summary>
    public const string PodmanVersion =
        """{"Components":[{"Name":"Podman Engine","Version":"6.2.1","Details":{"APIVersion":"6.2.1"}}],"Version":"6.2.1","ApiVersion":"1.44","MinAPIVersion":"1.24"}""";

    /// <summary>Docker 29's answer, cut down.</summary>
    public const string DockerVersion =
        """{"Components":[{"Name":"Engine","Version":"29.1.0","Details":{"ApiVersion":"1.52"}}],"Version":"29.1.0","ApiVersion":"1.52","MinAPIVersion":"1.44"}""";

    /// <summary>A home engine that's Podman.</summary>
    public static IEngines Podman() => With(PodmanVersion);

    /// <summary>A home engine that's Docker.</summary>
    public static IEngines Docker() => With(DockerVersion);

    private static EngineRegistry With(string version)
    {
        var api = new DockerApi("unix:///var/run/docker.sock", new VersionOnly(version));
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() }) { Runner = (_, _, _) => throw new InvalidOperationException("No docker CLI here.") };
        return new EngineRegistry(new HomeEngine(api, cli, new DockerEngine(api)));
    }

    // GET /version as the engine answers it; anything else isn't found.
    private sealed class VersionOnly(string version) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/version"
                ? EngineAnswers.Json(version)
                : EngineAnswers.Error(HttpStatusCode.NotFound, $"Nothing but /version here, not {request.RequestUri.AbsolutePath}."));
    }
}

/// <summary>
/// The engines as a test has them: this host's, and the servers it gives (stand-in servers' engines, whose clocks and polls
/// the test sets), changed as Settings › Engines would change them.
/// </summary>
internal sealed class EngineSet(IEngine home, params IEngine[] others) : IEngines
{
    private IReadOnlyList<IEngine> _all = [home, .. others];

    public IEngine Home => home;

    public IReadOnlyList<IEngine> All => _all;

    public IEngine? Get(string id) => _all.FirstOrDefault(e => e.Id == id);

    public IEngine For(Gitberth.Data.AppDefinition app) =>
        app.EngineId is not { } id ? home : Get(id) is { } engine && !ReferenceEquals(engine, home) ? engine : throw new EngineMissingException(app);

    public event Action? Changed;

    /// <summary>The servers now, as the registry has them after a change: the engines' handlers are told.</summary>
    public void Set(params IEngine[] servers)
    {
        _all = [home, .. servers];
        Changed?.Invoke();
    }
}
