using System.IO.Compression;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Sources;
using Gitberth.Workbench;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A Compose app's deploy through the pipeline, with git, docker and docker compose as stand-ins (compose config answers
/// with the file as Compose resolves it): the folders its services write kept from one release to the next, the services
/// it builds (with its own runner or docker compose build), joining Gitberth's network, the services' checks, its release
/// command, its config files, and each way one fails: a file Gitberth can't read, a Compose file that isn't there or
/// leads out of the repo, Docker refusing, a first deploy taken down.
/// </summary>
public sealed class ComposeDeployTests : IDisposable
{
    private const string HostData = "/var/lib/docker/volumes/gitberth-data/_data";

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

    private static ProcessResult Ok(string output = "") => new(0, output, "");
    private static ProcessResult Fail(string error) => new(1, "", error);

    /// <summary>A container's state as `docker container inspect` prints it.</summary>
    internal static string State(bool running = true, int exit = 0, string? health = null, int restarts = 0) =>
        "[{\"State\":{\"Running\":" + (running ? "true" : "false") + ",\"Status\":\"" + (running ? "running" : "exited") + "\",\"ExitCode\":" + exit
        + ",\"OOMKilled\":false" + (health is null ? "" : ",\"Health\":{\"Status\":\"" + health + "\"}") + "},\"RestartCount\":" + restarts + "}]";

    /// <summary>
    /// The docker CLI with docker compose: compose config answers with <see cref="Config"/> (given the project's folder),
    /// up makes the file's members, and every call is kept. A test answers any command first with <see cref="Answer"/>.
    /// </summary>
    private sealed class ComposeDocker
    {
        public List<List<string>> Calls { get; } = [];
        public Func<string, JsonObject>? Config { get; set; }
        /// <summary>Each member's states, in order: the last one stays.</summary>
        public Dictionary<string, List<string>> States { get; } = new(StringComparer.Ordinal);
        /// <summary>What `docker container inspect` says of each member's networks.</summary>
        public Dictionary<string, string> Networks { get; } = new(StringComparer.Ordinal);
        public Func<IReadOnlyList<string>, ProcessResult?>? Answer { get; set; }
        public HashSet<string> Up { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _looks = new(StringComparer.Ordinal);

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> a, ProcessOptions? options, CancellationToken ct)
        {
            lock (Calls)
            {
                Calls.Add([.. a]);
                return Task.FromResult(Answer?.Invoke(a) ?? Run(a));
            }
        }

        public bool Ran(Func<List<string>, bool> which)
        {
            lock (Calls) return Calls.Any(which);
        }

        public List<List<string>> All(Func<List<string>, bool> which)
        {
            lock (Calls) return Calls.Where(which).ToList();
        }

        private ProcessResult Run(IReadOnlyList<string> a)
        {
            switch (a)
            {
                case ["version", ..]:
                    return Ok("1.52\n");
                case ["info", ..]:
                    return Ok("json-file\n");
                case ["network", "inspect", ..]:
                    return Ok("gitberth\n");
                case ["compose", ..]:
                    return Compose(a);
                case ["container", "inspect", "--format", "{{json .NetworkSettings.Networks}}", var member]:
                    return Ok(Networks.TryGetValue(member, out var networks) ? networks : """{"gb-shop_default":{}}""");
                case ["container", "inspect", "--format", "{{.Image}}", var member]:
                    return Ok("sha256:" + member.Replace("_", "", StringComparison.Ordinal) + "\n");
                case ["container", "inspect", "--format", "{{.Id}}", var member]:
                    return Up.Contains(member) ? Ok("id\n") : Fail("Error: No such container: " + member);
                case ["container", "inspect", "--format", ..]:
                    return Fail("Error: No such container");
                case ["container", "inspect", var member]:
                    if (!Up.Contains(member) && !States.ContainsKey(member)) return Fail("Error: No such container: " + member);
                    if (!States.TryGetValue(member, out var states)) return Ok(State());
                    var look = _looks.GetValueOrDefault(member);
                    _looks[member] = look + 1;
                    return Ok(states[Math.Min(look, states.Count - 1)]);
                case ["logs", ..]:
                    return Ok("listening on :80\n");
                case ["image", "inspect", ..]:
                    return Fail("Error: No such image");
                default:
                    return Ok();
            }
        }

        private ProcessResult Compose(IReadOnlyList<string> a)
        {
            var at = a.ToList().IndexOf("--project-directory");
            var dir = at >= 0 ? a[at + 1] : "";
            var command = a.Skip(at + 2).ToList();
            switch (command)
            {
                case ["config", ..]:
                    return Config is null ? Fail("no configuration file provided: not found") : Ok(Config(dir).ToJsonString());
                case ["up", "-d", ..]:
                    var file = a[a.ToList().IndexOf("-f") + 1];
                    foreach (var (_, service) in (JsonNode.Parse(File.ReadAllText(file))!["services"] as JsonObject)!)
                        if ((string?)service?["container_name"] is { } member) Up.Add(member);
                    return Ok();
                default:
                    return Ok();
            }
        }
    }

    private readonly ImageKit.Db _db = new();
    private readonly GitberthOptions _options = new() { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-compose-" + Guid.NewGuid().ToString("N")[..8]) };
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly SettingsService _settings;
    private readonly ComposeDocker _docker = new();
    private readonly DockerCli _cli;
    private readonly ComposeRunner _composer;
    private readonly UploadStore _uploads;
    private readonly ConfigFiles _configFiles;
    private readonly LogLines<DeployPipeline> _logger = new();
    private readonly DeployPipeline _pipeline;

    /// <summary>The repo's files at <see cref="Sha"/>, as a clone has them.</summary>
    private Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
    /// <summary>Links in the repo (Linux), by path, to their targets.</summary>
    private Dictionary<string, string> Links { get; } = new(StringComparer.Ordinal);
    private string Sha { get; set; } = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";

    public ComposeDeployTests()
    {
        Directory.CreateDirectory(_options.LogsDir);
        Directory.CreateDirectory(_options.WorkDir);
        _settings = new SettingsService(_db, _protector);
        _cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        var http = new NoHttp();
        var domains = new DomainService(_db, _settings, new CloudflareApi(http), new TunnelLocator(TestEngines.Home(cli: _cli)), TestEngines.Home(cli: _cli), NullLogger<DomainService>.Instance);
        _composer = new ComposeRunner(TestEngines.Home(cli: _cli), _options, NullLogger<ComposeRunner>.Instance) { DataHostDir = HostData };
        _uploads = new UploadStore(_options, NullLogger<UploadStore>.Instance);
        _configFiles = new ConfigFiles(_db, _protector, new SelfContainer(_cli, _options, NullLogger<SelfContainer>.Instance) { DataHostDir = HostData }, _options,
            NullLogger<ConfigFiles>.Instance);
        _pipeline = Pipeline(_options, _composer);
    }

    /// <param name="users">Gitberth's people, whose roles say whose deploy may give an app more of the host; none: whoever's on the page, as before people.</param>
    private DeployPipeline Pipeline(GitberthOptions options, ComposeRunner composer, UserAccounts? users = null)
    {
        var http = new NoHttp();
        var domains = new DomainService(_db, _settings, new CloudflareApi(http), new TunnelLocator(TestEngines.Home(cli: _cli)), TestEngines.Home(cli: _cli), NullLogger<DomainService>.Instance);
        return new DeployPipeline(_db, new GitClient(options, _settings) { Runner = GitAsync }, TestEngines.Of(cli: _cli), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector,
            options, http, new RepoVariables(new GitHubApi(http), _settings), domains, new WatchState(), new Lifetime(), _logger, composer: composer, uploads: _uploads,
            configFiles: _configFiles, users: users)
        {
            StableFor = TimeSpan.FromMilliseconds(30),
            StatePoll = TimeSpan.FromMilliseconds(5),
        };
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_options.DataDir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // git: a clone is the test's files at Sha; nothing reaches a server.
    private Task<ProcessResult> GitAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct) => Task.FromResult(args switch
    {
        ["clone", .., var dir] => Checkout(dir),
        // A pull request's ref (a preview of one): made empty, fetched, then checked out.
        ["init", "--quiet", var dir] => Checkout(dir),
        ["fetch", .., var gitRef] when gitRef.StartsWith("refs/pull/", StringComparison.Ordinal) => Ok(),
        ["checkout", "--quiet", "--detach", ..] => Ok(),
        ["log", ..] => Ok($"{Sha}\u001fAda\u001f2026-12-05T10:00:00+00:00\u001fCommit {Sha[..7]}\u001fCommit {Sha[..7]}\n"),
        _ => Fail("fatal: the test's git reaches no server"),
    });

    private ProcessResult Checkout(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        foreach (var (path, text) in Files)
        {
            var full = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        foreach (var (path, target) in Links) File.CreateSymbolicLink(Path.Combine(dir, path), target);
        return Ok();
    }

    private ComposeReleases Releases => ComposeReleases.For(_options, "shop");

    /// <summary>A Git app deployed with the repo's compose.yaml, its web service web.</summary>
    private Task<AppDefinition> GitAppAsync(Action<AppDefinition>? change = null)
    {
        var app = new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", Branch = "main", ComposeFile = "compose.yaml", WebService = "web", Container = "gb-shop_web",
            VercelVariables = false,
        };
        app.Ports.Add(new PortMapping { ContainerPort = 80, HostPort = 3007, IsWeb = true });
        change?.Invoke(app);
        return _db.AddAsync(app);
    }

    // Who asked, as a deploy keeps it: the admin on Gitberth's page.
    private const string Admin = "User|UI|10.1.1.5|admin";

    /// <param name="requestedBy">Who asked: the admin on Gitberth's page for what the admin starts (Deploy, the first, an upload), else nobody (Gitberth's own).</param>
    /// <param name="noCache">Deploy without the build cache.</param>
    private async Task<(Deployment Dep, string Log)> DeployAsync(AppDefinition app, bool build = true, int? from = null, DeployTrigger trigger = DeployTrigger.Manual,
        DeployPipeline? pipeline = null, string? requestedBy = null, bool noCache = false)
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment
            {
                AppId = app.Id, Trigger = trigger,
                RequestedBy = requestedBy ?? (trigger is DeployTrigger.Manual or DeployTrigger.Created or DeployTrigger.Upload ? Admin : null),
            };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await (pipeline ?? _pipeline).RunAsync(new DeployRequest(app.Id, id, Build: build, FromDeployment: from, NoCache: noCache), CancellationToken.None);
        await using var after = _db.CreateDbContext();
        var log = DeployPaths.LogFile(_options, id);
        return (await after.Deployments.AsNoTracking().SingleAsync(d => d.Id == id), File.Exists(log) ? await File.ReadAllTextAsync(log) : "");
    }

    // A service as docker compose config --format json resolves it.
    private static JsonObject Service(string? image = null, params (string Key, JsonNode? Value)[] more)
    {
        var service = new JsonObject();
        if (image is not null) service["image"] = image;
        foreach (var (key, value) in more) service[key] = value;
        return service;
    }

    private static JsonObject Bind(string dir, string relative, string target) => new()
    {
        ["type"] = "bind", ["source"] = Path.Combine(dir, relative), ["target"] = target, ["bind"] = new JsonObject { ["create_host_path"] = true },
    };

    [Fact]
    public async Task A_commit_that_gives_its_app_more_of_the_host_is_deployed_only_by_the_admin()
    {
        // Whoever could push to the branch decided what a Compose app's file asked of the host (privileged mode, the Docker
        // socket, Gitberth's own data volume), and the next poll deployed it: its container had the host (the security
        // review, 2026-12-17). A push, a poll or a hook deploys no more of the host than the release that runs has; the
        // admin's own deploy takes it, and after that the same file deploys by itself.
        Files["compose.yaml"] = "services:\n  web:\n    image: nginx:1.27-alpine\n";
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine")));
        var app = await GitAppAsync();
        var (first, _) = await DeployAsync(app);
        Assert.True(first.Status == DeployStatus.Succeeded, first.Error);

        Sha = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine", ("privileged", true),
            ("volumes", new JsonArray(new JsonObject { ["type"] = "bind", ["source"] = "/var/run/docker.sock", ["target"] = "/var/run/docker.sock" })))));
        var (polled, _) = await DeployAsync(app, trigger: DeployTrigger.Poll);
        Assert.Equal((DeployStatus.Failed, "This commit gives shop more of this host than the release that runs has: web: privileged mode; "
            + "web: the host folder /var/run/docker.sock. Gitberth deploys that only when you do: press Deploy on its page."), (polled.Status, polled.Error));
        Assert.DoesNotContain(_docker.All(c => c is ["compose", ..] && c.Contains("up")), c => c.Contains("b2b2b2b"));

        var (manual, _) = await DeployAsync(app, trigger: DeployTrigger.Manual);
        Assert.True(manual.Status == DeployStatus.Succeeded, manual.Error);
        Sha = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
        var (again, _) = await DeployAsync(app, trigger: DeployTrigger.Webhook);
        Assert.True(again.Status == DeployStatus.Succeeded, again.Error);
    }

    [Fact]
    public async Task Every_way_a_file_takes_more_of_the_host_is_held_for_the_admin_whatever_deploys_it()
    {
        // The verification of the guard found more ways than privileged mode and a host folder (the security review of
        // 2026-12-17): another container's volumes, a volume bound to the host or named like Gitberth's own, a device rule, a
        // network named like another app's, a path that climbs out of the app's own folder, a writable folder above another
        // mount, a build that takes Gitberth's SSH or the host's network, a key Gitberth doesn't know; and the watcher's retry,
        // a promote, a token's deploy, or an app with no release that ran, deployed them all the same.
        const string data = "/var/lib/docker/volumes/gitberth-data/_data/compose/shop/data";
        Files["compose.yaml"] = "services:\n  web:\n    image: nginx:1.27-alpine\n";
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine")));
        var app = await GitAppAsync();
        Assert.True((await DeployAsync(app)).Dep.Status == DeployStatus.Succeeded);

        static JsonObject With(JsonObject model, string key, JsonNode node)
        {
            model[key] = node;
            return model;
        }
        (Func<string, JsonObject> File, string Said)[] cases =
        [
            (_ => Model(("web", Service("nginx:1.27-alpine", ("volumes_from", new JsonArray("container:gitberth"))))), "web: the volumes of container:gitberth"),
            (_ => With(Model(("web", Service("nginx:1.27-alpine", ("volumes", new JsonArray(new JsonObject { ["type"] = "volume", ["source"] = "root", ["target"] = "/host" }))))),
                "volumes", new JsonObject { ["root"] = new JsonObject { ["driver"] = "local", ["driver_opts"] = new JsonObject { ["type"] = "none", ["o"] = "bind", ["device"] = "/" } } }),
                "the volume root's driver_opts {\"type\":\"none\",\"o\":\"bind\",\"device\":\"/\"}"),
            (_ => With(Model(("web", Service("nginx:1.27-alpine"))), "volumes", new JsonObject { ["d"] = new JsonObject { ["name"] = "gitberth_gitberth-data" } }),
                "the volume d, named gitberth_gitberth-data"),
            (_ => Model(("web", Service("nginx:1.27-alpine", ("device_cgroup_rules", new JsonArray("b *:* rwm"))))), "web: device_cgroup_rules [\"b *:* rwm\"]"),
            (_ => With(Model(("web", Service("nginx:1.27-alpine"))), "networks", new JsonObject { ["default"] = new JsonObject { ["name"] = "gb-other_default" } }),
                "the network default, named gb-other_default"),
            (_ => Model(("web", Service("nginx:1.27-alpine", ("volumes", new JsonArray(new JsonObject { ["type"] = "bind", ["source"] = data + "/../../../../..", ["target"] = "/host" }))))),
                $"web: the host folder {data}/../../../../.."),
            (dir => Model(("web", Service("nginx:1.27-alpine", ("volumes", new JsonArray(Bind(dir, "state", "/state"))))),
                ("db", Service("postgres:17", ("volumes", new JsonArray(Bind(dir, "state/db", "/var/lib/postgresql/data")))))),
                $"web: the folder {data}/state, writable, above {data}/state/db (db)"),
            (dir => Model(("web", Service("nginx:1.27-alpine")), ("worker", Service(null, ("build", new JsonObject { ["context"] = dir, ["network"] = "host" })))),
                "worker: its build's network host"),
            (_ => With(Model(("web", Service("nginx:1.27-alpine"))), "models", new JsonObject { ["m"] = new JsonObject { ["model"] = "ai/x" } }),
                "the file's models {\"m\":{\"model\":\"ai/x\"}}"),
        ];
        var n = 0;
        foreach (var (file, said) in cases)
        {
            Sha = $"{++n:x}".PadLeft(40, 'd');
            _docker.Config = file;
            var (polled, _) = await DeployAsync(app, trigger: DeployTrigger.Poll);
            Assert.True(polled.Status == DeployStatus.Failed && polled.Error!.Contains(said, StringComparison.Ordinal), $"{said} | {polled.Status} | {polled.Error}");
        }

        // Privileged mode, by whatever isn't the admin on Gitberth's page.
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine", ("privileged", true))));
        foreach (var (trigger, by) in new (DeployTrigger, string?)[] { (DeployTrigger.Retry, null), (DeployTrigger.Promote, null), (DeployTrigger.Restart, null),
            (DeployTrigger.Manual, "ApiToken|Api|10.1.1.9|ci"), (DeployTrigger.Upload, "ApiToken|Api|10.1.1.9|ci") })
        {
            Sha = $"{++n:x}".PadLeft(40, 'e');
            var (dep, _) = await DeployAsync(app, trigger: trigger, requestedBy: by);
            Assert.True(dep.Status == DeployStatus.Failed && dep.Error!.Contains("web: privileged mode", StringComparison.Ordinal), $"{trigger} {by}: {dep.Status} {dep.Error}");
        }

        // An app with no release that ran: nothing more than an app gets without the admin.
        var fresh = await GitAppAsync(a => { a.Name = "Fresh"; a.Slug = "fresh"; a.Container = "gb-fresh_web"; a.Ports[0].HostPort = 3008; });
        _docker.Config = _ => new JsonObject
        {
            ["name"] = "gb-fresh", ["services"] = new JsonObject { ["web"] = Service("nginx:1.27-alpine", ("privileged", true)) },
            ["networks"] = new JsonObject { ["default"] = new JsonObject { ["name"] = "gb-fresh_default" } },
        };
        var (first, _) = await DeployAsync(fresh, trigger: DeployTrigger.Poll);
        Assert.Equal((DeployStatus.Failed, "This commit gives fresh more of this host than an app gets without you: web: privileged mode. "
            + "Gitberth deploys that only when you do: press Deploy on its page."), (first.Status, first.Error));
        // The admin's own Deploy takes it.
        Assert.True((await DeployAsync(fresh)).Dep.Status == DeployStatus.Succeeded);
    }

    // Gitberth's people, as their rows are kept: an Owner, an Admin and a Developer.
    private async Task<UserAccounts> PeopleAsync()
    {
        await using (var db = _db.CreateDbContext())
        {
            foreach (var (name, role) in new[] { ("admin", UserRole.Owner), ("ada", UserRole.Admin), ("dev", UserRole.Developer) })
                db.Users.Add(new GitberthUser { UserName = name, NormalizedName = name, DisplayName = name, Role = role, PasswordHash = "x", Stamp = name });
            await db.SaveChangesAsync();
        }
        var users = new UserAccounts(_db);
        await users.LoadAsync();
        return users;
    }

    [Fact]
    public async Task A_developers_own_deploy_gives_an_app_no_more_of_the_host_than_one_gets_without_an_owner_or_admin()
    {
        // The guard counted anyone on Gitberth's page as the admin (the security review of 2026-12-21, RG finding 1): a
        // Developer made a Compose app that mounts Docker's socket from New app (its first deploy theirs), and its container
        // had the host. Rights decides now: an Owner's or an Admin's own deploy takes it; a Developer's, a token's (create_app
        // with a Developer's token) or a guest's doesn't.
        var pipeline = Pipeline(_options, _composer, await PeopleAsync());
        Files["compose.yaml"] = "services:\n  web:\n    image: docker:cli\n";
        _docker.Config = _ => Model(("web", Service("docker:cli",
            ("volumes", new JsonArray(new JsonObject { ["type"] = "bind", ["source"] = "/var/run/docker.sock", ["target"] = "/var/run/docker.sock" })))));
        var app = await GitAppAsync();

        var (dev, _) = await DeployAsync(app, trigger: DeployTrigger.Created, pipeline: pipeline, requestedBy: "User|UI|10.1.1.5|dev");
        Assert.Equal((DeployStatus.Failed, "This commit gives shop more of this host than an app gets without an Owner or Admin: web: the host folder "
            + "/var/run/docker.sock. Only an Owner or Admin can deploy that: they press Deploy on its page."), (dev.Status, dev.Error));
        Assert.DoesNotContain(_docker.All(c => c is ["compose", ..] && c.Contains("up")), c => c.Count > 0);
        foreach (var by in new[] { "ApiToken|Mcp|10.1.1.9|agent (dev)", "User|UI|10.1.1.5|guest 3fa94c21", "User|UI|10.1.1.5|someone-removed" })
        {
            var (refused, _) = await DeployAsync(app, trigger: DeployTrigger.Manual, pipeline: pipeline, requestedBy: by);
            Assert.True(refused.Status == DeployStatus.Failed && refused.Error!.Contains("web: the host folder /var/run/docker.sock", StringComparison.Ordinal), $"{by}: {refused.Error}");
        }

        var (admin, _) = await DeployAsync(app, trigger: DeployTrigger.Manual, pipeline: pipeline, requestedBy: "User|UI|10.1.1.5|ada");
        Assert.True(admin.Status == DeployStatus.Succeeded, admin.Error);
    }

    [Fact]
    public async Task A_tokens_first_deploy_of_a_file_that_asks_nothing_of_the_host_runs_as_docker_compose_config_writes_it()
    {
        // docker compose config writes an empty ipam on every network, the default one too, and the guard took it for more of
        // the host: an agent's template (Miniflux in the regression run of 2026-12-19), or any first deploy that wasn't the
        // admin's, was held. An empty ipam, or the default driver alone, is nothing of the host; an address range is.
        const string token = "ApiToken|Mcp|10.1.1.9|agent";
        static JsonObject File(string project, JsonObject ipam) => new()
        {
            ["name"] = project,
            ["services"] = new JsonObject { ["web"] = Service("nginx:1.27-alpine", ("networks", new JsonObject { ["default"] = null })) },
            ["networks"] = new JsonObject { ["default"] = new JsonObject { ["name"] = project + "_default", ["ipam"] = ipam } },
        };
        Files["compose.yaml"] = "services:\n  web:\n    image: nginx:1.27-alpine\n";
        var app = await GitAppAsync();
        _docker.Config = _ => File("gb-shop", new JsonObject());

        var (first, _) = await DeployAsync(app, trigger: DeployTrigger.Created, requestedBy: token);

        Assert.True(first.Status == DeployStatus.Succeeded, first.Error);

        // The default driver alone, on an app with no release that ran.
        var plain = await GitAppAsync(a => { a.Name = "Plain"; a.Slug = "plain"; a.Container = "gb-plain_web"; a.Ports[0].HostPort = 3008; });
        _docker.Config = _ => File("gb-plain", new JsonObject { ["driver"] = "default" });
        var (driver, _) = await DeployAsync(plain, trigger: DeployTrigger.Created, requestedBy: token);
        Assert.True(driver.Status == DeployStatus.Succeeded, driver.Error);

        // An address range of its own is still the admin's to give.
        var ranged = await GitAppAsync(a => { a.Name = "Ranged"; a.Slug = "ranged"; a.Container = "gb-ranged_web"; a.Ports[0].HostPort = 3009; });
        _docker.Config = _ => File("gb-ranged", new JsonObject { ["config"] = new JsonArray(new JsonObject { ["subnet"] = "10.1.1.0/24" }) });
        var (held, _) = await DeployAsync(ranged, trigger: DeployTrigger.Created, requestedBy: token);
        Assert.Equal((DeployStatus.Failed, "This commit gives ranged more of this host than an app gets without you: the network default's ipam {\"config\":[{\"subnet\":\"10.1.1.0/24\"}]}. "
            + "Gitberth deploys that only when you do: press Deploy on its page."), (held.Status, held.Error));
    }

    [Fact]
    public async Task A_pull_docker_trips_over_in_its_own_image_store_is_tried_once_more_and_nothing_else_is()
    {
        // containerd loses a race now and then when two pulls fetch the same file at once: "failed commit on ref …: commit
        // failed: rename …" (Miniflux's deploy in the regression run of 2026-12-22). Nothing was made from it, and the pull
        // goes through the next time.
        const string race = "failed commit on ref \"attestation-sha256:d9f5b4ecc02d\": commit failed: rename "
            + "/var/lib/docker/containerd/daemon/io.containerd.content.v1.content/ingest/0bae50a53678/data "
            + "/var/lib/docker/containerd/daemon/io.containerd.content.v1.content/blobs/sha256/d9f5b4ecc02d: no such file or directory";
        static JsonObject File(string project) => new()
        {
            ["name"] = project,
            ["services"] = new JsonObject { ["web"] = Service("nginx:1.27-alpine") },
            ["networks"] = new JsonObject { ["default"] = new JsonObject { ["name"] = project + "_default" } },
        };
        static bool Makes(List<string> c) => c is ["compose", ..] && c.Contains("--no-start");
        _pipeline.ImageStoreWait = TimeSpan.Zero;
        Files["compose.yaml"] = "services:\n  web:\n    image: nginx:1.27-alpine\n";
        var app = await GitAppAsync();
        _docker.Config = _ => File("gb-shop");
        var tripped = 0;
        _docker.Answer = a => a.Contains("--no-start") && tripped++ == 0 ? Fail(race) : null;

        var (dep, log) = await DeployAsync(app);

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Equal(2, _docker.All(Makes).Count);
        Assert.Contains("Docker's image store lost a file it was saving (two downloads of the same file at once): pulling again.", log);

        // The same race, said the other way: the file the other download was saving is gone (the screenshots' run, Miniflux's
        // first deploy beside the Postgres server's).
        var again = await GitAppAsync(a => { a.Name = "Again"; a.Slug = "again"; a.Container = "gb-again_web"; a.Ports[0].HostPort = 3009; });
        _docker.Config = _ => File("gb-again");
        tripped = 0;
        _docker.Answer = a => a.Contains("--no-start") && tripped++ == 0
            ? Fail("NotFound: content digest sha256:fd622fa7310da7f0c2c5cd627a2fd38f23e8250b28eaf8698f6353215fe1b686: not found") : null;
        var made = _docker.All(Makes).Count;

        var (second, secondLog) = await DeployAsync(again);

        Assert.True(second.Status == DeployStatus.Succeeded, second.Error);
        Assert.Equal(made + 2, _docker.All(Makes).Count);
        Assert.Contains("Docker's image store lost a file it was saving (two downloads of the same file at once): pulling again.", secondLog);

        // Anything else is said as it came, and not tried again.
        var other = await GitAppAsync(a => { a.Name = "Other"; a.Slug = "other"; a.Container = "gb-other_web"; a.Ports[0].HostPort = 3008; });
        _docker.Config = _ => File("gb-other");
        _docker.Answer = a => a.Contains("--no-start") ? Fail("Error response from daemon: pull access denied for nginx") : null;
        var before = _docker.All(Makes).Count;

        var (failed, _) = await DeployAsync(other);

        Assert.Equal((DeployStatus.Failed, "docker compose up didn't make every service: Error response from daemon: pull access denied for nginx"), (failed.Status, failed.Error));
        Assert.Equal(before + 1, _docker.All(Makes).Count);
    }

    private static JsonObject Model(params (string Name, JsonObject Service)[] services)
    {
        var all = new JsonObject();
        foreach (var (name, service) in services) all[name] = service;
        return new JsonObject { ["name"] = "gb-shop", ["services"] = all, ["networks"] = new JsonObject { ["default"] = new JsonObject { ["name"] = "gb-shop_default" } } };
    }

    // ---- The release's files ----

    [Fact]
    public async Task An_inline_compose_file_gitberth_cant_decrypt_is_said_and_nothing_starts()
    {
        var app = await _db.AddAsync(new AppDefinition
        {
            Name = "Shop", Slug = "shop", Source = AppSource.Compose, ComposeYamlProtected = "not something this key ring made", WebService = "web", Container = "gb-shop_web",
        });

        var (dep, _) = await DeployAsync(app);

        Assert.Equal((DeployStatus.Failed, "The app's Compose file can't be read (Gitberth's key ring may have been lost). Paste it again in the app's settings."),
            (dep.Status, dep.Error));
        Assert.False(_docker.Ran(c => c is ["compose", ..]));
    }

    [Fact]
    public async Task A_compose_file_the_repo_doesnt_have_any_more_or_that_leads_out_of_it_is_refused()
    {
        Files["docker-compose.yml"] = "services:\n  web:\n    image: nginx:1.27-alpine\n";
        var app = await GitAppAsync();

        var (missing, _) = await DeployAsync(app);

        Assert.Equal((DeployStatus.Failed, "There's no compose.yaml in the repo's root on main any more. Pick the Compose file again in the app's settings."),
            (missing.Status, missing.Error));

        // A link out of the repo (Linux: a link needs no rights there) is never read.
        if (OperatingSystem.IsWindows()) return;
        Links["compose.yaml"] = "/etc/hostname";
        var (linked, _) = await DeployAsync(app);

        Assert.Equal((DeployStatus.Failed, "compose.yaml is a link out of the repo, which Gitberth doesn't follow."), (linked.Status, linked.Error));
        Assert.False(_docker.Ran(c => c is ["compose", ..]));
    }

    [Fact]
    public async Task An_uploaded_compose_app_without_its_file_or_with_an_upload_that_wont_unpack_says_so()
    {
        var zip = Path.Combine(_options.DataDir, "site.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("docker-compose.yml");
            await using var stream = entry.Open();
            await stream.WriteAsync("services:\n  web:\n    image: nginx:1.27-alpine\n"u8.ToArray());
        }
        StagedUpload staged;
        await using (var body = File.OpenRead(zip))
            staged = await _uploads.ReceiveArchiveAsync("site.zip", body, CancellationToken.None);
        var app = await _db.AddAsync(new AppDefinition
        {
            Name = "Shop", Slug = "shop", Source = AppSource.Upload, UploadName = "site.zip", UploadSha = staged.Sha, UploadSize = staged.Size, UploadedAt = DateTime.UtcNow,
            UploadedBy = "admin", ComposeFile = "compose.yaml", WebService = "web", Container = "gb-shop_web", VercelVariables = false,
        });
        _uploads.Keep(app.Id, staged, []);

        var (missing, _) = await DeployAsync(app, trigger: DeployTrigger.Upload);

        Assert.Equal((DeployStatus.Failed, "There's no compose.yaml in the upload's root in the upload any more. Pick the Compose file again in the app's settings."),
            (missing.Status, missing.Error));

        // The kept archive is damaged since it came: unpacking it is refused, and said.
        await File.WriteAllBytesAsync(_uploads.ArchiveOf(app.Id, staged.Sha)!, "not a zip at all"u8.ToArray());
        var (damaged, log) = await DeployAsync(app, trigger: DeployTrigger.Upload);

        Assert.Equal(DeployStatus.Failed, damaged.Status);
        Assert.Contains("==> Unpacking site.zip", log);
        Assert.Contains("==> Failed: ", log);
        Assert.False(_docker.Ran(c => c is ["compose", ..]));
    }

    // ---- Kept folders ----

    [Fact]
    public async Task The_folders_its_services_write_are_kept_and_brought_up_to_date_unless_the_app_changed_them()
    {
        Files["compose.yaml"] = """
            services:
              web:
                image: nginx:1.27-alpine
                volumes:
                  - ./conf:/etc/nginx/conf.d
                  - ./settings.ini:/app/settings.ini
                  - ./data:/var/data
                  - ./blocked:/var/blocked
                  - ./linked:/var/linked
            """;
        Files["conf/default.conf"] = "server { listen 80; }\n";
        Files["conf/sub/extra.conf"] = "# extra\n";
        Files["settings.ini"] = "mode=1\n";
        Files["blocked/readme.txt"] = "blocked\n";
        Files["linked/readme.txt"] = "linked\n";
        _docker.Config = dir => Model(("web", Service("nginx:1.27-alpine", ("volumes", new JsonArray(
            Bind(dir, "conf", "/etc/nginx/conf.d"), Bind(dir, "settings.ini", "/app/settings.ini"), Bind(dir, "data", "/var/data"),
            Bind(dir, "blocked", "/var/blocked"), Bind(dir, "linked", "/var/linked"))))));
        var data = Releases.DataDir;
        // Where blocked/ is kept, the app's container left a file; and (Linux) linked is a link the container made.
        Directory.CreateDirectory(data);
        await File.WriteAllTextAsync(Path.Combine(data, "blocked"), "a file the app made");
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(data, "linked"), "/tmp");
        var app = await GitAppAsync();

        var (first, firstLog) = await DeployAsync(app);

        Assert.True(first.Status == DeployStatus.Succeeded, first.Error);
        Assert.Equal("server { listen 80; }\n", await File.ReadAllTextAsync(Path.Combine(data, "conf", "default.conf")));
        Assert.Equal("# extra\n", await File.ReadAllTextAsync(Path.Combine(data, "conf", "sub", "extra.conf")));
        Assert.Equal("mode=1\n", await File.ReadAllTextAsync(Path.Combine(data, "settings.ini")));
        Assert.True(Directory.Exists(Path.Combine(data, "data")));
        Assert.Contains("warning: ./blocked couldn't be brought up to date in the kept folder: ", firstLog);
        if (!OperatingSystem.IsWindows()) Assert.Contains("warning: ./linked in the kept folder is a link, so Gitberth leaves it as it is.", firstLog);

        // The app changes its copy of default.conf; the next commit changes both files in the repo.
        await File.WriteAllTextAsync(Path.Combine(data, "conf", "default.conf"), "server { listen 8080; }\n");
        Sha = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        Files["conf/default.conf"] = "server { listen 81; }\n";
        Files["settings.ini"] = "mode=2\n";

        var (second, _) = await DeployAsync(app);

        Assert.True(second.Status == DeployStatus.Succeeded, second.Error);
        // settings.ini was as the release before left it: it takes the new one. default.conf is the app's own now: it stays.
        Assert.Equal("mode=2\n", await File.ReadAllTextAsync(Path.Combine(data, "settings.ini")));
        Assert.Equal("server { listen 8080; }\n", await File.ReadAllTextAsync(Path.Combine(data, "conf", "default.conf")));

        // The same commit again: its files are kept from that deploy.
        var (third, thirdLog) = await DeployAsync(app);

        Assert.True(third.Status == DeployStatus.Succeeded, third.Error);
        Assert.Contains("The files of b2b2b2b are kept from an earlier deploy: they're used as they are.", thirdLog);
    }

    // ---- Builds ----

    [Fact]
    public async Task Its_services_are_built_by_gitberths_runner_or_by_docker_compose_build_and_a_failed_build_touches_nothing()
    {
        Files["compose.yaml"] = """
            services:
              web:
                build:
                  context: .
                  dockerfile_inline: |
                    FROM nginx:1.27-alpine
              worker:
                build:
                  context: .
                  ssh: [default]
              jobs:
                build:
                  context: .
            """;
        Files["Dockerfile"] = "FROM alpine:3.22\n";
        _docker.Config = dir => Model(
            ("web", Service(null, ("build", new JsonObject
            {
                ["context"] = dir, ["dockerfile_inline"] = "FROM nginx:1.27-alpine\n",
                ["labels"] = new JsonObject { ["org.example.team"] = "shop", ["gitberth.app"] = "someone-else" },
                ["args"] = new JsonObject { ["PLAIN"] = "1", ["GIT_SHA"] = "abc123", ["RETRIES"] = 3, ["UNSET"] = null },
                ["extra_hosts"] = new JsonArray("db.local=10.0.0.5", "cache.local:10.0.0.6", ""),
            }))),
            ("worker", Service(null, ("build", new JsonObject { ["context"] = dir, ["dockerfile"] = "Dockerfile", ["ssh"] = new JsonArray("default") }))),
            ("jobs", Service(null, ("build", new JsonObject
            {
                ["context"] = dir, ["dockerfile"] = "Dockerfile", ["extra_hosts"] = new JsonObject { ["api.local"] = "10.0.0.7", ["none.local"] = "" },
            }))));
        // This Docker host doesn't let builds use its network.
        _docker.Answer = a => a is ["build", ..] && a.Contains("--network") ? Fail("ERROR: failed to build: granting entitlement network.host is not allowed") : null;
        var app = await GitAppAsync();

        var (dep, log) = await DeployAsync(app);

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        var builds = _docker.All(c => c is ["build", ..] && !c.Contains("--network"));
        var web = Assert.Single(builds, b => b.Contains("gitberth/shop/web:a1a1a1a"));
        // Its own Dockerfile, written from the file; its labels but Gitberth's own names; its args, GIT_SHA on the command line.
        Assert.EndsWith("web.Dockerfile", web[web.IndexOf("-f") + 1], StringComparison.Ordinal);
        Assert.Contains("org.example.team=shop", web);
        Assert.DoesNotContain("gitberth.app=someone-else", web);
        Assert.Contains("PLAIN", web);
        Assert.Contains("GIT_SHA=abc123", web);
        Assert.Contains("RETRIES", web);
        Assert.DoesNotContain(web, a => a.StartsWith("UNSET", StringComparison.Ordinal));
        Assert.Contains("db.local:10.0.0.5", web);
        Assert.Contains("cache.local:10.0.0.6", web);
        var jobs = Assert.Single(builds, b => b.Contains("gitberth/shop/jobs:a1a1a1a"));
        Assert.Contains("api.local:10.0.0.7", jobs);
        Assert.DoesNotContain("none.local:", jobs);
        // What the runner can't build (ssh) goes to docker compose build, from a file that still builds it, which goes after.
        var composeBuild = Assert.Single(_docker.All(c => c is ["compose", ..] && c.Contains("build")));
        Assert.Equal("worker", composeBuild[^1]);
        Assert.Contains("==> Building worker with docker compose build", log);
        Assert.Empty(Directory.EnumerateFiles(Releases.Dir("a1a1a1a"), "*.build.json"));
        // Every build's cache mounts under the app's own scope (BuildKit's namespace), after the file's own args, so a
        // repo's build (a fork's preview) can't leave files in another app's caches; docker compose build's the same.
        var ns = "BUILDKIT_CACHE_MOUNT_NS=" + Deploy.CacheMounts.Scope(await Deploy.BuildSecrets.KeyAsync(_db, _protector), app.Id);
        foreach (var built in new[] { web, jobs, composeBuild })
            Assert.Equal("--build-arg", built[built.IndexOf(ns) - 1]);
        Assert.True(web.IndexOf(ns) > web.IndexOf("GIT_SHA=abc123"));

        // The web image doesn't build: nothing else happens.
        Sha = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        _docker.Answer = a => a is ["build", ..] && a.Contains("gitberth/shop/web:b2b2b2b") ? Fail("#7 ERROR: process did not complete successfully") : null;
        var (failed, _) = await DeployAsync(app);

        Assert.Equal((DeployStatus.Failed, "The image of web didn't build; the log above shows why. The running services weren't touched."), (failed.Status, failed.Error));

        // docker compose build fails.
        Sha = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
        _docker.Answer = a => a is ["compose", ..] && a[^1] == "worker" && a.Contains("build") ? Fail("failed to solve: ssh agent requested but no SSH_AUTH_SOCK") : null;
        var (composeFailed, _) = await DeployAsync(app);

        Assert.Equal((DeployStatus.Failed, "docker compose build failed; the log above shows why. The running services weren't touched."),
            (composeFailed.Status, composeFailed.Error));
        Assert.Empty(Directory.EnumerateFiles(Releases.Dir("c3c3c3c"), "*.build.json"));
    }

    [Fact]
    public async Task A_forks_compose_builds_run_the_official_frontend_and_fetch_nothing_from_the_network()
    {
        // A pull request from a fork: its # syntax= frontend ignored --pull and read this host's images, and its ADD of a URL
        // was fetched by Docker's daemon from the host's own network (the verification of the security fixes, 2026-12-18).
        Files["compose.yaml"] = "services:\n  web:\n    build:\n      context: .\n  jobs:\n    build:\n      context: .\n";
        Files["Dockerfile"] = "FROM nginx:1.27-alpine\n";
        _docker.Config = dir => Model(
            ("web", Service(null, ("build", new JsonObject { ["context"] = dir, ["dockerfile"] = "Dockerfile" }))),
            ("jobs", Service(null, ("build", new JsonObject { ["context"] = dir, ["dockerfile"] = "Dockerfile", ["platforms"] = new JsonArray("linux/amd64", "linux/arm64") }))));
        var parent = await GitAppAsync(a => (a.PreviewMode, a.PreviewForks) = (PreviewMode.PullRequests, true));
        var preview = await GitAppAsync(a => { a.Name = "Shop · PR #12"; a.Slug = "shop-pr-12"; a.Container = "gb-shop-pr-12_web"; a.ParentAppId = parent.Id; a.Ports[0].HostPort = 3012; });
        await using (var db = _db.CreateDbContext())
        {
            db.Previews.Add(new PreviewInfo
            {
                AppId = preview.Id, ParentAppId = parent.Id, Kind = PreviewKind.PullRequest, PullRequest = 12, Branch = "patch-1", Ref = "refs/pull/12/head", FromFork = true,
            });
            await db.SaveChangesAsync();
        }

        var (dep, log) = await DeployAsync(preview, trigger: DeployTrigger.Poll);

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains(DeployPipeline.ForkBuildLine, log);
        var web = Assert.Single(_docker.All(c => c is ["build", ..] && c.Contains("gitberth/shop-pr-12/web:a1a1a1a")));
        var syntax = web.IndexOf("BUILDKIT_SYNTAX=" + ForkBuilds.Frontend);
        Assert.True(syntax > 0 && web[syntax - 1] == "--build-arg" && syntax < web.Count - 1, string.Join(' ', web));
        Assert.Contains("--pull", web);
        var composeBuild = Assert.Single(_docker.All(c => c is ["compose", ..] && c.Contains("build")));
        Assert.Contains("BUILDKIT_SYNTAX=" + ForkBuilds.Frontend, composeBuild);

        // A Dockerfile that ADDs from the network: nothing is built.
        Sha = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        Files["Dockerfile"] = "FROM nginx:1.27-alpine\nADD http://127.0.0.1:9000/api/export /usr/share/nginx/html/x\n";
        var builds = _docker.All(c => c is ["build", ..] || c is ["compose", ..] && c.Contains("build")).Count;
        var (refused, _) = await DeployAsync(preview, trigger: DeployTrigger.Poll);
        Assert.Equal(DeployStatus.Failed, refused.Status);
        Assert.StartsWith("A pull request from a fork doesn't fetch from the network in its build: the service ", refused.Error, StringComparison.Ordinal);
        Assert.Equal(builds, _docker.All(c => c is ["build", ..] || c is ["compose", ..] && c.Contains("build")).Count);

        // The address in a build arg the service's build section gives, which BuildKit puts in the ADD's source (the security
        // review of 2026-12-21): nothing is built either.
        Sha = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
        Files["Dockerfile"] = "FROM nginx:1.27-alpine\nARG U\nADD $U /usr/share/nginx/html/leak.json\n";
        _docker.Config = dir => Model(("web", Service(null, ("build", new JsonObject
        {
            ["context"] = dir, ["dockerfile"] = "Dockerfile", ["args"] = new JsonObject { ["U"] = "http://127.0.0.1:2375/containers/json?all=1" },
        }))));
        var (byArg, _) = await DeployAsync(preview, trigger: DeployTrigger.Poll);
        Assert.Equal((DeployStatus.Failed, ForkBuilds.FetchRefused("the service web's Dockerfile", "ADD $U /usr/share/nginx/html/leak.json")), (byArg.Status, byArg.Error));
        Assert.Equal(builds, _docker.All(c => c is ["build", ..] || c is ["compose", ..] && c.Contains("build")).Count);

        // One too big for Gitberth to read isn't built unchecked: BuildKit would read all of it.
        Sha = "d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4";
        Files["Dockerfile"] = "FROM nginx:1.27-alpine\nARG U\nADD $U /usr/share/nginx/html/leak.json\n" + string.Concat(Enumerable.Repeat("# padding padding padding padding\n", 40_000));
        var (unread, _) = await DeployAsync(preview, trigger: DeployTrigger.Poll);
        Assert.Equal((DeployStatus.Failed, ForkBuilds.Unread("the service web's Dockerfile")), (unread.Status, unread.Error));
        Assert.Equal(builds, _docker.All(c => c is ["build", ..] || c is ["compose", ..] && c.Contains("build")).Count);
    }

    [Fact]
    public async Task A_rebuild_of_the_release_that_runs_that_doesnt_come_up_brings_that_release_back_with_the_images_it_ran()
    {
        // A built service's image is tagged by its commit (gitberth/shop/web:a1a1a1a). Built again without the cache, the
        // tag went to the new image, so when the new release didn't come up, "the release of deploy #1" was brought back
        // with that new image (its file names the tag), and so was every later deploy without a build.
        Files["compose.yaml"] = "services:\n  web:\n    build:\n      context: .\n";
        Files["Dockerfile"] = "FROM nginx:1.27-alpine\n";
        _docker.Config = dir => Model(("web", Service(null, ("build", new JsonObject { ["context"] = dir, ["dockerfile"] = "Dockerfile" }))));
        // Images by their IDs: a build moves its tag to a new image, docker tag names one by its ID, and each up runs the
        // images its file's tags name then. Once the first release runs, an up of any other file fails.
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        var made = 0;
        var ran = new List<string>();
        string? onlyUp = null;
        _docker.Answer = a =>
        {
            switch (a)
            {
                case ["build", ..]:
                    tags[a[a.ToList().IndexOf("-t") + 1]] = $"sha256:{++made}";
                    return Ok();
                case ["image", "inspect", "--format", "{{.Id}}", var reference]:
                    return tags.TryGetValue(reference, out var id) ? Ok(id + "\n") : Fail("Error: No such image: " + reference);
                case ["tag", var source, var target]:
                    tags[target] = tags.GetValueOrDefault(source, source);
                    return Ok();
                case ["compose", ..] when a.Contains("up") && a.Contains("-d"):
                    var file = a[a.ToList().IndexOf("-f") + 1];
                    if (onlyUp is not null && file != onlyUp) return Fail("dependency failed to start: container gb-shop_web exited (1)");
                    ran.Add(tags[(string)JsonNode.Parse(File.ReadAllText(file))!["services"]!["web"]!["image"]!]);
                    return null;
                default:
                    return null;
            }
        };
        var app = await GitAppAsync();
        var (first, _) = await DeployAsync(app);
        Assert.True(first.Status == DeployStatus.Succeeded, first.Error);
        Assert.Equal(["sha256:1"], ran);
        onlyUp = Releases.ResolvedOf(first.Id);

        var (again, log) = await DeployAsync(app, noCache: true);

        Assert.Equal(DeployStatus.RolledBack, again.Status);
        Assert.Contains("==> Building web (gitberth/shop/web:a1a1a1a) without the build cache", log);
        Assert.Equal("sha256:1", tags["gitberth/shop/web:a1a1a1a"]);
        Assert.Contains("gitberth/shop/web:a1a1a1a names the image the app runs again.", log);
        Assert.True(log.IndexOf("names the image the app runs again.", StringComparison.Ordinal) > log.IndexOf("==> Bringing the release of deploy #", StringComparison.Ordinal));
        Assert.Equal(["sha256:1", "sha256:1"], ran);

        // A settings change runs that release again, without a build: with the image it ran.
        onlyUp = null;
        var (settings, _) = await DeployAsync(app, build: false, trigger: DeployTrigger.ConfigChange);

        Assert.True(settings.Status == DeployStatus.Succeeded, settings.Error);
        Assert.Equal("sha256:1", ran[^1]);
    }

    // ---- Up, Gitberth's network and the checks ----

    private static string Yaml(string web = "    image: nginx:1.27-alpine\n") => "services:\n  web:\n" + web + "  db:\n    image: postgres:17\n";

    [Fact]
    public async Task Every_service_joins_gitberths_network_is_checked_runs_its_release_command_and_gets_its_config_files()
    {
        Files["compose.yaml"] = Yaml();
        _docker.Config = _ => Model(
            ("web", Service("nginx:1.27-alpine", ("depends_on", new JsonObject { ["db"] = new JsonObject { ["condition"] = "service_started" } }))),
            ("db", Service("postgres:17", ("healthcheck", new JsonObject { ["test"] = new JsonArray("CMD", "pg_isready"), ["start_period"] = "1m30s" }))),
            ("migrate", Service("alpine:3.22", ("restart", "no"))),
            ("cache", Service("redis:8")));
        // web's health check starts, then passes; migrate runs once and ends well; db can't join (it's restarting); cache's
        // networks can't be read, so it's joined as one that isn't there.
        _docker.States["gb-shop_web"] = [State(health: "starting"), State(health: "healthy")];
        _docker.States["gb-shop_migrate"] = [State(running: false, exit: 0)];
        _docker.Networks["gb-shop_cache"] = "not JSON";
        _docker.Answer = a => a is ["network", "connect", .., "gb-shop_db"] ? Fail("Error response from daemon: container gb-shop_db is restarting") : null;
        var app = await GitAppAsync(a => a.ReleaseCommand = "npm run migrate");
        await _settings.SetAsync(ComposeNames.EveryServiceSharedKey(app.Id), "true");
        // A config file for web, and one for a service the file doesn't have.
        await using (var db = _db.CreateDbContext())
        {
            db.ConfigFiles.AddRange(
                new ConfigFile { AppId = app.Id, Path = "/etc/nginx/extra.conf", ContentProtected = _protector.Protect("gzip on;\n") },
                new ConfigFile { AppId = app.Id, Path = "/etc/ghost.conf", ContentProtected = _protector.Protect("x\n"), Service = "ghost" });
            await db.SaveChangesAsync();
        }
        _pipeline.ComposeWait = TimeSpan.FromSeconds(30);

        var (first, log) = await DeployAsync(app);

        Assert.True(first.Status == DeployStatus.Succeeded, first.Error);
        Assert.Contains("Its file gives a service up to 90 s to start, so up waits up to 150 s.", log);
        Assert.Contains("warning: db couldn't join gitberth: Error response from daemon: container gb-shop_db is restarting", log);
        Assert.Contains("On gitberth too, as the app asks (they reach its database and the other apps by name): ", log);
        Assert.True(_docker.Ran(c => c is ["network", "connect", "--alias", "shop", "--gw-priority", "-1", "gitberth", "gb-shop_web"]));
        Assert.True(_docker.Ran(c => c is ["network", "connect", "--gw-priority", "-1", "gitberth", "gb-shop_cache"]));
        Assert.Contains("Its config files for ghost aren't mounted: the Compose file has no service called ghost.", log);
        Assert.Contains("web's config files, mounted read-only: /etc/nginx/extra.conf.", log);
        var ran = JsonNode.Parse(await File.ReadAllTextAsync(Releases.ResolvedOf(first.Id)!))!;
        Assert.Contains(ran["services"]!["web"]!["volumes"]!.AsArray(), v => (string?)v!["target"] == "/etc/nginx/extra.conf" && (bool?)v["read_only"] == true);
        // The first release runs its release command with what it depends on started from its file.
        var release = Assert.Single(_docker.All(c => c is ["compose", ..] && c.Contains("run")));
        Assert.DoesNotContain("--no-deps", release);

        // The next release: db runs, so the command uses it as it is.
        Sha = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var (second, secondLog) = await DeployAsync(app);

        Assert.True(second.Status == DeployStatus.Succeeded, second.Error);
        Assert.Contains("--no-deps", _docker.All(c => c is ["compose", ..] && c.Contains("run")).Last());
        Assert.Contains("It uses the services it depends on as they run now", secondLog);
    }

    [Theory]
    [InlineData("137", true, "db ran out of memory. Raise its memory limit in the Compose file.")]
    [InlineData("3", false, "db exited (code 3).")]
    public async Task A_service_docker_started_again_is_said_with_what_it_ended_with(string code, bool oom, string error)
    {
        Files["compose.yaml"] = Yaml();
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine")), ("db", Service("postgres:17")));
        // It crashed and runs again: its state says 0, the engine's events say what it was.
        _docker.States["gb-shop_db"] = [State(restarts: 1).Replace("[{", "[{\"Id\":\"1f2e3d\",", StringComparison.Ordinal)];
        static string Event(string action, string attributes) =>
            "{\"Type\":\"container\",\"Action\":\"" + action + "\",\"Actor\":{\"ID\":\"1f2e3d\",\"Attributes\":{" + attributes + "\"name\":\"gb-shop_db\"}},\"time\":1798494370,\"timeNano\":1798494370842074634}\n";
        _docker.Answer = a => a is ["events", ..] && a.Contains("container=1f2e3d") ? Ok((oom ? Event("oom", "") : "") + Event("die", $"\"exitCode\":\"{code}\",")) : null;

        var (dep, _) = await DeployAsync(await GitAppAsync());

        Assert.Equal((DeployStatus.Failed, error), (dep.Status, dep.Error));
    }

    [Fact]
    public async Task A_web_service_that_cant_join_gitberths_network_takes_down_a_first_deploy()
    {
        Files["compose.yaml"] = Yaml();
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine")), ("db", Service("postgres:17")));
        _docker.Answer = a => a is ["network", "connect", .., "gb-shop_web"] ? Fail("Error response from daemon: network gitberth not found") : null;
        var app = await GitAppAsync();

        var (dep, log) = await DeployAsync(app);

        Assert.Equal((DeployStatus.Failed, "gb-shop_web couldn't join gitberth: Error response from daemon: network gitberth not found"), (dep.Status, dep.Error));
        Assert.Contains("Taking down what this deploy started: there's no earlier release to go back to (its volumes stay)", log);
        Assert.True(_docker.Ran(c => c is ["compose", ..] && c[^2] == "down"));
    }

    [Fact]
    public async Task A_web_service_on_the_hosts_network_is_said_and_a_service_that_cant_leave_gitberths_network_is_warned_about()
    {
        Files["compose.yaml"] = Yaml("    image: nginx:1.27-alpine\n    network_mode: host\n");
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine", ("network_mode", "host"))), ("db", Service("postgres:17")));
        // db is on gitberth from before; the app no longer puts every service there, and Docker won't take it off.
        _docker.Networks["gb-shop_db"] = """{"gitberth":{},"gb-shop_default":{}}""";
        _docker.Answer = a => a is ["network", "disconnect", "gitberth", "gb-shop_db"] ? Fail("Error response from daemon: container gb-shop_db is restarting") : null;
        var app = await GitAppAsync();

        var (dep, log) = await DeployAsync(app);

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains("The web service uses network mode host, so it isn't on gitberth: other apps and the tunnel can't reach it by name.", log);
        Assert.Contains("warning: db couldn't leave gitberth: Error response from daemon: container gb-shop_db is restarting", log);
    }

    [Fact]
    public async Task An_app_stopped_meanwhile_isnt_brought_up_and_docker_without_its_network_fails_the_deploy()
    {
        Files["compose.yaml"] = Yaml();
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine")), ("db", Service("postgres:17")));
        var app = await GitAppAsync(a => a.DesiredState = DesiredState.Stopped);

        var (stopped, stoppedLog) = await DeployAsync(app);

        Assert.Equal((DeployStatus.Cancelled, "Cancelled"), (stopped.Status, stopped.Error));
        Assert.Contains("The app was stopped while this deploy waited, so it isn't started again.", stoppedLog);

        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Running));
        _docker.Answer = a => a switch
        {
            ["network", "inspect", ..] => Fail("Error response from daemon: network gitberth not found"),
            ["network", "create", ..] => Fail("Error response from daemon: permission denied"),
            _ => null,
        };

        var (noNetwork, _) = await DeployAsync(app);

        Assert.Equal((DeployStatus.Failed, "Couldn't create the Docker network: Error response from daemon: permission denied"), (noNetwork.Status, noNetwork.Error));
        Assert.False(_docker.Ran(c => c is ["compose", ..] && c.Contains("up")));
    }

    [Fact]
    public async Task Without_the_hosts_data_folder_the_bind_mounts_cant_be_given_their_paths()
    {
        Files["compose.yaml"] = Yaml();
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine")), ("db", Service("postgres:17")));
        // Gitberth in a container whose own mounts Docker won't show.
        var inContainer = new GitberthOptions { DataDir = _options.DataDir, RunningInContainer = true, OwnContainer = "gitberth" };
        var pipeline = Pipeline(inContainer, new ComposeRunner(TestEngines.Home(cli: _cli), inContainer, NullLogger<ComposeRunner>.Instance));
        var app = await GitAppAsync();

        var (dep, _) = await DeployAsync(app, pipeline: pipeline);

        // Every Compose file is read in a helper that has the release alone, which needs that place too.
        Assert.Equal((DeployStatus.Failed, "Compose couldn't read compose.yaml: Gitberth couldn't find where its data folder is on the Docker host."),
            (dep.Status, dep.Error));
    }

    [Fact]
    public async Task Config_files_that_cant_be_written_are_said_and_the_services_start_without_them()
    {
        Files["compose.yaml"] = Yaml();
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine")), ("db", Service("postgres:17")));
        var app = await GitAppAsync();
        await using (var db = _db.CreateDbContext())
        {
            db.ConfigFiles.Add(new ConfigFile { AppId = app.Id, Path = "/etc/nginx/extra.conf", ContentProtected = _protector.Protect("gzip on;\n") });
            await db.SaveChangesAsync();
        }
        Directory.CreateDirectory(Path.Combine(_options.DataDir, "configs"));
        await File.WriteAllTextAsync(ConfigFiles.FolderOf(_options, app.Id), "not a folder");

        var (dep, log) = await DeployAsync(app);

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains("Its config files couldn't be written to Gitberth's data folder (", log);
        Assert.Contains("), so its services start without them.", log);
    }

    [Fact]
    public async Task A_release_whose_file_now_leads_out_of_it_isnt_run_again_and_a_cleanup_that_fails_is_only_logged()
    {
        Files["compose.yaml"] = Yaml();
        _docker.Config = _ => Model(("web", Service("nginx:1.27-alpine")), ("db", Service("postgres:17")));
        // Listing the app's images fails as the deploy tidies up after itself.
        _docker.Answer = a => a is ["image", "ls", ..] ? throw new IOException("The docker CLI's pipe broke.") : null;
        var app = await GitAppAsync();

        var (first, _) = await DeployAsync(app);

        Assert.True(first.Status == DeployStatus.Succeeded, first.Error);
        Assert.True(_logger.Has("Warning: Release cleanup failed for shop"), string.Join("\n", _logger.All));

        // Linux: the release's compose.yaml is now a link out of it (a link needs no rights there).
        if (OperatingSystem.IsWindows()) return;
        var file = Path.Combine(Releases.Dir("a1a1a1a"), "compose.yaml");
        File.Delete(file);
        File.CreateSymbolicLink(file, "/etc/hostname");

        var (again, _) = await DeployAsync(app, build: false, from: first.Id, trigger: DeployTrigger.Rollback);

        Assert.Equal((DeployStatus.Failed, "compose.yaml is a link out of the release, which Gitberth doesn't follow."), (again.Status, again.Error));
    }

    [Fact]
    public void Go_durations_in_milliseconds_and_smaller_units_and_ones_that_dont_start_with_a_number_are_read()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(1500), DeployPipeline.GoDuration(JsonValue.Create("1500ms")));
        // Microseconds and nanoseconds are too short to count.
        Assert.Equal(TimeSpan.FromSeconds(2), DeployPipeline.GoDuration(JsonValue.Create("2s300us")));
        Assert.Equal(TimeSpan.Zero, DeployPipeline.GoDuration(JsonValue.Create("90ns")));
        Assert.Null(DeployPipeline.GoDuration(JsonValue.Create("x5s")));
    }
}
