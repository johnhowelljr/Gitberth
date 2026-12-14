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

    private DeployPipeline Pipeline(GitberthOptions options, ComposeRunner composer)
    {
        var http = new NoHttp();
        var domains = new DomainService(_db, _settings, new CloudflareApi(http), new TunnelLocator(TestEngines.Home(cli: _cli)), TestEngines.Home(cli: _cli), NullLogger<DomainService>.Instance);
        return new DeployPipeline(_db, new GitClient(options, _settings) { Runner = GitAsync }, TestEngines.Of(cli: _cli), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector,
            options, http, new RepoVariables(new GitHubApi(http), _settings), domains, new WatchState(), new Lifetime(), _logger, composer: composer, uploads: _uploads,
            configFiles: _configFiles)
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

    private async Task<(Deployment Dep, string Log)> DeployAsync(AppDefinition app, bool build = true, int? from = null, DeployTrigger trigger = DeployTrigger.Manual,
        DeployPipeline? pipeline = null)
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = trigger };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await (pipeline ?? _pipeline).RunAsync(new DeployRequest(app.Id, id, Build: build, FromDeployment: from), CancellationToken.None);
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

        Assert.Equal((DeployStatus.Failed, "Gitberth couldn't find where its data folder is on the Docker host, so the Compose file's bind mounts can't be given their host paths."),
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
