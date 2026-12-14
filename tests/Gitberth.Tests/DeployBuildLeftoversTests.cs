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

        /// <summary>Every command, builds and the rest, as one line each.</summary>
        public List<string> Ran { get; } = [];

        /// <summary>docker network connect fails, as on an engine whose network isn't there.</summary>
        public bool RefuseJoin { get; set; }

        /// <summary>The test's own answers, asked first (a build it answers is still kept); null: the fake's.</summary>
        public Func<IReadOnlyList<string>, ProcessResult?>? First { get; set; }

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
        {
            lock (Builds)
            {
                Ran.Add(string.Join(' ', args));
                if (First?.Invoke(args) is { } own)
                {
                    if (args is ["build", ..]) Builds.Add([.. args]);
                    return Task.FromResult(own);
                }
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
                    ["network", "connect", ..] when RefuseJoin => new ProcessResult(1, "", "Error response from daemon: unable to find network with name or ID gitberth: network not found"),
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
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(TestEngines.Home(cli: cli)), TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance);
        // This host's engine over the fake CLI, answering GET /version as the given engines' does.
        return new DeployPipeline(_db, new GitClient(_options, settings) { Runner = GitAsync }, TestEngines.Of(api: engines?.Home.Api, cli: cli), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(),
            _protector, _options, http, new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance);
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
    public async Task On_podman_a_build_from_an_image_only_this_host_has_gets_this_hosts_copy_as_an_oci_layout()
    {
        // buildx's builder can't see Podman's images: the first build doesn't find gbe2e/base:1 in any registry. Podman has it,
        // so it's saved and handed to the build again as a named context, and the layout goes once the build is done.
        var app = await _db.AddAsync(new AppDefinition { Name = "api", Slug = "api", Owner = "acme", Repo = "api", Branch = "main", VercelVariables = false });
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        string? layout = null;
        _docker.First = args => args switch
        {
            ["build", ..] when args.Contains("--build-context") => Built(args),
            ["build", ..] => new ProcessResult(1, "", "ERROR: failed to build: failed to solve: gbe2e/base:1: failed to resolve source metadata for docker.io/gbe2e/base:1: "
                + "pull access denied, repository does not exist or may require authorization"),
            ["image", "inspect", "--format", _, "docker.io/gbe2e/base:1"] => new ProcessResult(0, "sha256:" + new string('b', 64) + "\n", ""),
            ["save", "-o", var file, "docker.io/gbe2e/base:1"] => Saved(file),
            _ => null,
        };
        ProcessResult Built(IReadOnlyList<string> args)
        {
            var context = args[args.ToList().IndexOf("--build-context") + 1];
            layout = context["gbe2e/base:1=oci-layout://".Length..];
            Assert.StartsWith("gbe2e/base:1=oci-layout://", context);
            Assert.True(File.Exists(Path.Combine(layout, "index.json")));
            return new ProcessResult(1, "#5 ERROR: process \"/bin/sh -c false\" did not complete successfully", "");
        }
        static ProcessResult Saved(string file)
        {
            var source = Directory.CreateTempSubdirectory("gitberth-saved-").FullName;
            File.WriteAllText(Path.Combine(source, "c.json"), "{}");
            File.WriteAllText(Path.Combine(source, "l.tar"), "layer");
            File.WriteAllText(Path.Combine(source, "manifest.json"), """[{"Config":"c.json","RepoTags":["docker.io/gbe2e/base:1"],"Layers":["l.tar"]}]""");
            System.Formats.Tar.TarFile.CreateFromDirectory(source, file, includeBaseDirectory: false);
            Directory.Delete(source, recursive: true);
            return new ProcessResult(0, "", "");
        }

        await Pipeline(TestEngines.Podman()).RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Equal(2, _docker.Builds.Count);
        Assert.DoesNotContain("--build-context", _docker.Builds[0]);
        Assert.Contains("--build-context", _docker.Builds[1]);
        // The named context comes before the build's context, which stays last.
        Assert.Equal(_docker.Builds[0][^1], _docker.Builds[1][^1]);
        Assert.Contains("gbe2e/base:1 is only on this host, where buildx's builder can't see it, so the build gets this host's copy…", log);
        Assert.NotNull(layout);
        Assert.False(Directory.Exists(layout), "the layout outlived the build");
    }

    // A deploy of a new app, api, built from its repo; without the build cache when asked.
    private async Task<(AppDefinition App, int Deploy)> DeployOfApiAsync(bool noCache = false)
    {
        var app = await _db.AddAsync(new AppDefinition { Name = "api", Slug = "api", Owner = "acme", Repo = "api", Branch = "main", VercelVariables = false });
        await using var db = _db.CreateDbContext();
        var dep = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual, NoCache = noCache };
        db.Deployments.Add(dep);
        await db.SaveChangesAsync();
        return (app, dep.Id);
    }

    // docker save's archive of one image with one layer, written to file: its manifest.json as given, else one naming the
    // image by tag.
    private static ProcessResult SavedArchive(string file, string tag, string? manifest = null)
    {
        var source = Directory.CreateTempSubdirectory("gitberth-saved-").FullName;
        File.WriteAllText(Path.Combine(source, "c.json"), "{}");
        File.WriteAllText(Path.Combine(source, "l.tar"), "layer");
        File.WriteAllText(Path.Combine(source, "manifest.json"), manifest ?? $$"""[{"Config":"c.json","RepoTags":["{{tag}}"],"Layers":["l.tar"]}]""");
        System.Formats.Tar.TarFile.CreateFromDirectory(source, file, includeBaseDirectory: false);
        Directory.Delete(source, recursive: true);
        return new ProcessResult(0, "", "");
    }

    private const string BaseMissing = "ERROR: failed to build: failed to solve: gbe2e/base:1: failed to resolve source metadata for docker.io/gbe2e/base:1: "
        + "pull access denied, repository does not exist or may require authorization";

    [Fact]
    public async Task On_podman_the_builds_tries_after_the_base_was_handed_over_get_the_same_layout_which_goes_when_the_build_is_over()
    {
        // Without the build cache, --pull asks a registry for every base: gbe2e/base:1 is only on this host, so it's handed
        // over; then the build finds a second base in no registry, and is built again without --pull, with the first's
        // layout still there for it.
        var (app, id) = await DeployOfApiAsync(noCache: true);
        var seen = new List<(string Layout, bool There, bool Pull)>();
        _docker.First = args => args switch
        {
            ["build", ..] when args.Contains("--build-context") => Built(args),
            ["build", ..] => new ProcessResult(1, "", BaseMissing),
            ["image", "inspect", "--format", _, "docker.io/gbe2e/base:1"] => new ProcessResult(0, "sha256:" + new string('b', 64) + "\n", ""),
            ["save", "-o", var file, "docker.io/gbe2e/base:1"] => SavedArchive(file, "docker.io/gbe2e/base:1"),
            _ => null,
        };
        ProcessResult Built(IReadOnlyList<string> args)
        {
            var layout = args[args.ToList().IndexOf("--build-context") + 1]["gbe2e/base:1=oci-layout://".Length..];
            seen.Add((layout, File.Exists(Path.Combine(layout, "index.json")), args.Contains("--pull")));
            return args.Contains("--pull")
                ? new ProcessResult(1, "", "ERROR: failed to solve: failed to resolve source metadata for docker.io/gbe2e/other:2: pull access denied")
                : new ProcessResult(1, "#5 ERROR: process \"/bin/sh -c false\" did not complete successfully", "");
        }

        await Pipeline(TestEngines.Podman()).RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Contains("A base image is only on this host, not in a registry, so it's built again without pulling the base images…", log);
        Assert.Equal(3, _docker.Builds.Count);
        // Both tries with the layout had it, the one without --pull too; it went once the build was over.
        Assert.Equal([true, false], seen.Select(s => s.Pull));
        Assert.All(seen, s => Assert.True(s.There, $"the build was handed {s.Layout}, which wasn't there"));
        Assert.Single(seen.Select(s => s.Layout).Distinct());
        Assert.False(Directory.Exists(seen[0].Layout), "the layout outlived the build");
        // gbe2e/other:2 was looked for under both of its names, and isn't here.
        Assert.Contains("image inspect --format {{.Id}} localhost/gbe2e/other:2", _docker.Ran);
    }

    [Fact]
    public async Task On_podman_a_base_this_host_has_only_under_podmans_own_local_name_is_handed_over_under_the_dockerfiles_name()
    {
        // podman build -t gbe2e/base:1 (or docker load of an archive that names it so) makes localhost/gbe2e/base:1, which
        // BuildKit, asking for docker.io/gbe2e/base:1, never finds.
        var (app, id) = await DeployOfApiAsync();
        _docker.First = args => args switch
        {
            ["build", ..] when args.Contains("--build-context") => new ProcessResult(1, "#5 ERROR: process \"/bin/sh -c false\" did not complete successfully", ""),
            ["build", ..] => new ProcessResult(1, "", BaseMissing),
            ["image", "inspect", "--format", _, "localhost/gbe2e/base:1"] => new ProcessResult(0, "sha256:" + new string('b', 64) + "\n", ""),
            ["save", "-o", var file, "localhost/gbe2e/base:1"] => SavedArchive(file, "localhost/gbe2e/base:1"),
            _ => null,
        };

        await Pipeline(TestEngines.Podman()).RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Contains("gbe2e/base:1 is only on this host, where buildx's builder can't see it, so the build gets this host's copy…", log);
        Assert.Equal(2, _docker.Builds.Count);
        var handed = _docker.Builds[1][_docker.Builds[1].IndexOf("--build-context") + 1];
        Assert.StartsWith("gbe2e/base:1=oci-layout://", handed);
        Assert.Contains(_docker.Ran, r => r.StartsWith("save -o ", StringComparison.Ordinal) && r.EndsWith(" localhost/gbe2e/base:1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task On_podman_a_base_whose_saved_archive_cant_be_read_says_so_in_the_log_and_the_build_fails_as_it_did()
    {
        var (app, id) = await DeployOfApiAsync();
        _docker.First = args => args switch
        {
            ["build", ..] => new ProcessResult(1, "", BaseMissing),
            ["image", "inspect", "--format", _, "docker.io/gbe2e/base:1"] => new ProcessResult(0, "sha256:" + new string('b', 64) + "\n", ""),
            ["save", "-o", var file, "docker.io/gbe2e/base:1"] => SavedArchive(file, "docker.io/gbe2e/base:1", manifest: "[{\"Config\":"),
            _ => null,
        };

        await Pipeline(TestEngines.Podman()).RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        await using var after = _db.CreateDbContext();
        var done = await after.Deployments.AsNoTracking().SingleAsync(d => d.Id == id);
        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Equal((DeployStatus.Failed, "The image build failed; the log above shows why. The running container wasn't touched."), (done.Status, done.Error));
        Assert.Contains("gbe2e/base:1 couldn't be handed to the build: ", log);
        Assert.Single(_docker.Builds);
    }

    [Fact]
    public async Task On_docker_a_base_no_registry_has_is_never_looked_for_on_the_host()
    {
        // Docker's BuildKit sees its images itself: a base it can't find is in no registry and not on the host either.
        var app = await _db.AddAsync(new AppDefinition { Name = "api", Slug = "api", Owner = "acme", Repo = "api", Branch = "main", VercelVariables = false });
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        _docker.First = args => args is ["build", ..]
            ? new ProcessResult(1, "", "ERROR: failed to solve: failed to resolve source metadata for docker.io/gbe2e/base:1: pull access denied")
            : null;

        await Pipeline(TestEngines.Docker()).RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        Assert.DoesNotContain(_docker.Ran, r => r.StartsWith("save ", StringComparison.Ordinal) || r.Contains("docker.io/gbe2e/base:1", StringComparison.Ordinal) && !r.StartsWith("build ", StringComparison.Ordinal));
        Assert.All(_docker.Builds, b => Assert.DoesNotContain("--build-context", b));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task On_podman_a_build_loads_its_image_reaches_the_containers_through_buildxs_builder_and_never_asks_for_the_hosts_network(bool refused)
    {
        // Podman has no BuildKit of its own: buildx builds in a BuildKit container, whose image must be loaded into Podman,
        // and whose host network isn't the host's (buildx's refuses it anyway). So: loaded, with Docker's media types (which
        // keep its HEALTHCHECK on Podman), and no second try without it.
        // The builder joins Gitberth's network instead, where the network's own DNS answers the containers' names.
        _docker.RefuseJoin = refused;
        var app = await _db.AddAsync(new AppDefinition { Name = "api", Slug = "api", Owner = "acme", Repo = "api", Branch = "main", VercelVariables = false });
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }

        await Pipeline(TestEngines.Podman()).RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        var build = Assert.Single(_docker.Builds);
        Assert.Equal(["build", "--output=type=docker,oci-mediatypes=false", "--progress=plain", "-f"], build.Take(4));
        Assert.Equal($"gitberth/api:{Sha[..7]}", build[build.IndexOf("-t") + 1]);
        Assert.DoesNotContain("--network", build);
        Assert.DoesNotContain("--add-host", build);
        Assert.Contains("network connect gitberth buildx_buildkit_default", _docker.Ran);
        Assert.True(_docker.Ran.IndexOf("network connect gitberth buildx_buildkit_default") < _docker.Ran.FindIndex(r => r.StartsWith("build ", StringComparison.Ordinal)));
        if (refused)
        {
            // It couldn't join: the log says why, and that the build can't reach them.
            Assert.Contains("buildx's builder (buildx_buildkit_default) couldn't join the gitberth network (Error response from daemon: unable to find network with name or ID gitberth: network not found).", log);
            Assert.Contains(DeployPipeline.NoReachLine, log);
            Assert.DoesNotContain("Reachable by name while building", log);
        }
        else
        {
            Assert.Contains("Reachable by name while building: postgres", log);
            Assert.DoesNotContain(DeployPipeline.NoReachLine, log);
        }
        Assert.DoesNotContain("doesn't let builds use its network", log);
    }
}
