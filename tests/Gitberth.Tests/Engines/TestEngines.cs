using System.Net;
using Gitberth.Backup;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Network;

// In the tests' own namespace: every test that makes a service over its own clients makes this host's engine with it.
namespace Gitberth.Tests;

/// <summary>
/// The engines as Gitberth knows them, with a home engine that answers GET /version as Docker or as Podman does (and
/// nothing else: no docker CLI, no other call), for tests of what Gitberth does on each; and this host's engine over a
/// test's own clients, for the services that take it (<see cref="Home"/>, <see cref="Of"/>).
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

    /// <summary>
    /// This host's engine over the test's own clients, as Program.cs makes it over Gitberth's: what the test doesn't give is
    /// one that's never there (an API that finds nothing, a docker CLI that isn't installed, the recreate engine over that
    /// API). The recreate engine is made over the given API when it's Gitberth's own client.
    /// </summary>
    public static HomeEngine Home(IDockerApi? api = null, IDockerCli? cli = null, IContainerEngine? recreate = null, IBackupEngine? backup = null)
    {
        var given = api ?? Nowhere();
        return new HomeEngine(given, cli ?? NoCli(), recreate ?? new DockerEngine(given as DockerApi ?? Nowhere()), backup);
    }

    /// <summary>An API that answers GET /version as Podman does, and nothing else.</summary>
    public static DockerApi PodmanApi() => new("unix:///var/run/docker.sock", new VersionOnly(PodmanVersion));

    /// <summary>This host's engine as Podman (its GET /version answer), over the test's docker CLI; its API answers nothing else.</summary>
    public static HomeEngine PodmanHome(IDockerCli cli)
    {
        var api = new DockerApi("unix:///var/run/docker.sock", new VersionOnly(PodmanVersion));
        return new HomeEngine(api, cli, new DockerEngine(api));
    }

    /// <summary>The engines of a test that has this host's alone (<see cref="Home"/>).</summary>
    public static IEngines Of(IDockerApi? api = null, IDockerCli? cli = null, IContainerEngine? recreate = null, IBackupEngine? backup = null) =>
        new EngineSet(Home(api, cli, recreate, backup));

    /// <summary>The engines of a test whose home engine it made itself.</summary>
    public static IEngines Of(HomeEngine home) => new EngineSet(home);

    private static EngineRegistry With(string version)
    {
        var api = new DockerApi("unix:///var/run/docker.sock", new VersionOnly(version));
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() }) { Runner = (_, _, _) => throw new InvalidOperationException("No docker CLI here.") };
        return new EngineRegistry(new HomeEngine(api, cli, new DockerEngine(api)));
    }

    // An engine that finds nothing: every call is Docker's 404.
    private static DockerApi Nowhere() => new("unix:///var/run/docker.sock", new NotHere());

    // A docker CLI that isn't installed here: every command fails as a missing CLI does.
    private static DockerCli NoCli() =>
        new(new GitberthOptions { DataDir = Path.GetTempPath() }) { Runner = (_, _, _) => Task.FromResult(new ProcessResult(-1, "", "The docker CLI wasn't found ('docker').")) };

    // GET /version as the engine answers it; anything else isn't found.
    private sealed class VersionOnly(string version) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/version"
                ? EngineAnswers.Json(version)
                : EngineAnswers.Error(HttpStatusCode.NotFound, $"Nothing but /version here, not {request.RequestUri.AbsolutePath}."));
    }

    private sealed class NotHere : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(EngineAnswers.Error(HttpStatusCode.NotFound, $"Nothing here, not {request.RequestUri!.AbsolutePath}."));
    }
}

/// <summary>
/// The engines as a test has them: this host's, and the servers it gives (stand-in servers' engines, whose clocks and polls
/// the test sets), changed as Settings › Engines would change them.
/// </summary>
internal sealed class EngineSet(HomeEngine home, params IEngine[] others) : IEngines
{
    private IReadOnlyList<IEngine> _all = [home, .. others];

    public HomeEngine Home => home;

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
