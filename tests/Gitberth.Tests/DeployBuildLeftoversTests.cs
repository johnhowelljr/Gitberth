using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A build on a Docker host that doesn't let builds use its network: it's built again without the other containers, and
/// a value docker's CLI can't be handed through its environment goes on its command line. A repo whose Dockerfile now
/// opens another port than the one detection gave before moves the app's web port with it.
/// </summary>
public sealed class DeployBuildLeftoversTests : IDisposable
{
    private const string Sha = "5555555555555555555555555555555555555555";

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("Nothing here talks to GitHub or Cloudflare.");
    }

    /// <summary>git: a clone is the repo's Dockerfile, at <see cref="Sha"/>; nothing else reaches a server.</summary>
    private static Task<ProcessResult> GitAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct) => Task.FromResult(args switch
    {
        ["clone", .., var dir] => Checkout(dir),
        ["log", ..] => new ProcessResult(0, $"{Sha}\u001fAda\u001f2026-12-05T10:00:00+00:00\u001fListen on 8080\u001fListen on 8080\n", ""),
        _ => new ProcessResult(128, "", "fatal: the test's git reaches no server"),
    });

    private static ProcessResult Checkout(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Dockerfile"), "FROM alpine:3.22\nARG GIT_TAG\nEXPOSE 8080\nCMD [\"true\"]\n");
        return new ProcessResult(0, "", "");
    }

    /// <summary>The docker CLI: builds are refused the host's network, then fail; every build is kept.</summary>
    private sealed class FakeDocker
    {
        public List<List<string>> Builds { get; } = [];

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
        {
            lock (Builds)
            {
                if (args is ["build", ..])
                {
                    Builds.Add([.. args]);
                    return Task.FromResult(args.Contains("--network")
                        ? new ProcessResult(1, "", "ERROR: failed to build: granting entitlement network.host is not allowed")
                        : new ProcessResult(1, "#5 ERROR: process \"/bin/sh -c false\" did not complete successfully", ""));
                }
                return Task.FromResult(args switch
                {
                    ["ps", "-q", ..] => new ProcessResult(0, "id-postgres\n", ""),
                    ["container", "inspect", "--format", _, "id-postgres"] => new ProcessResult(0,
                        """{"Id":"id-postgres","Name":"/postgres","NetworkSettings":{"Networks":{"gitberth":{"IPAddress":"172.19.0.3","Aliases":["postgres"]}}}}""", ""),
                    ["image", "inspect", ..] => new ProcessResult(1, "", "Error: No such image"),
                    _ => new ProcessResult(0, "", ""),
                });
            }
        }
    }

    private readonly ImageKit.Db _db = new();
    private readonly GitberthOptions _options = new() { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-build-" + Guid.NewGuid().ToString("N")[..8]) };
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly FakeDocker _docker = new();
    private readonly DeployPipeline _pipeline;

    public DeployBuildLeftoversTests()
    {
        Directory.CreateDirectory(_options.LogsDir);
        Directory.CreateDirectory(_options.WorkDir);
        _pipeline = Pipeline();
    }

    // The pipeline over the fake docker CLI, on the engines given (none: Docker, as the other tests have it).
    private DeployPipeline Pipeline(Gitberth.Engines.IEngines? engines = null)
    {
        var settings = new SettingsService(_db, _protector);
        var cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        var http = new NoHttp();
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(cli), cli, NullLogger<DomainService>.Instance);
        return new DeployPipeline(_db, new GitClient(_options, settings) { Runner = GitAsync }, cli, new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(),
            _protector, _options, http, new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance,
            engines: engines);
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_options.DataDir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task A_build_refused_the_hosts_network_is_built_again_without_it_and_its_web_port_follows_the_dockerfile()
    {
        // Detection gave 3000 last time, and the web port is still on it; GIT_TAG is a build-time value docker's CLI reads
        // nothing from, so it can't travel through the CLI's environment.
        var app = new AppDefinition
        {
            Name = "api", Slug = "api", Owner = "acme", Repo = "api", Branch = "main", DetectedKind = nameof(ProjectKind.NextJs), DetectedPort = 3000, VercelVariables = false,
        };
        app.Ports.Add(new PortMapping { ContainerPort = 3000, HostPort = 3005, IsWeb = true });
        app.EnvVars.Add(new EnvVar { Key = "GIT_TAG", ProtectedValue = _protector.Protect("v1.2"), BuildTime = true });
        app = await _db.AddAsync(app);
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }

        await _pipeline.RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        await using var after = _db.CreateDbContext();
        var done = await after.Deployments.AsNoTracking().SingleAsync(d => d.Id == id);
        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Equal((DeployStatus.Failed, "The image build failed; the log above shows why. The running container wasn't touched."), (done.Status, done.Error));
        Assert.Contains("The app now listens on port 8080, not 3000, so its web port moves with it", log);
        Assert.Contains("Reachable by name while building: postgres", log);
        Assert.Contains("This Docker host doesn't let builds use its network, so the build can't reach the other containers. Building without them…", log);
        // Twice: with the host's network and the other containers by name, then without either.
        Assert.Equal(2, _docker.Builds.Count);
        Assert.Contains("postgres:172.19.0.3", _docker.Builds[0]);
        Assert.DoesNotContain("--network", _docker.Builds[1]);
        Assert.DoesNotContain("--add-host", _docker.Builds[1]);
        // The image is labelled with the port it listens on, and GIT_TAG is on the command line, value and all.
        Assert.Contains("gitberth.port=8080", _docker.Builds[1]);
        Assert.Contains("GIT_TAG=v1.2", _docker.Builds[1]);
        // A build that failed moves nothing: the web port stays until a version on the new one runs.
        Assert.Equal(3000, (await after.Ports.AsNoTracking().SingleAsync(p => p.AppId == app.Id)).ContainerPort);
    }

    [Fact]
    public async Task On_podman_a_build_loads_its_image_and_never_asks_for_the_hosts_network()
    {
        // Podman has no BuildKit of its own: buildx builds in a BuildKit container, whose image must be loaded into Podman,
        // and whose host network isn't the host's (buildx's refuses it anyway). So: --load, and no second try without it.
        var app = await _db.AddAsync(new AppDefinition { Name = "api", Slug = "api", Owner = "acme", Repo = "api", Branch = "main", VercelVariables = false });
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }

        await Pipeline(Engines.TestEngines.Podman()).RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        var build = Assert.Single(_docker.Builds);
        Assert.Equal(["build", "--load", "--progress=plain", "-f"], build.Take(4));
        Assert.Equal($"gitberth/api:{Sha[..7]}", build[build.IndexOf("-t") + 1]);
        Assert.DoesNotContain("--network", build);
        Assert.DoesNotContain("--add-host", build);
        Assert.Contains(DeployPipeline.NoReachLine, log);
        Assert.DoesNotContain("Reachable by name while building", log);
        Assert.DoesNotContain("doesn't let builds use its network", log);
    }
}
