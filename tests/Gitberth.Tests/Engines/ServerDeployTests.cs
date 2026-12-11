using System.Net;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// An app on a Proxmox server deployed by the pipeline, over a stand-in home docker CLI and a stand-in server: its image
/// gets Gitberth's agent in a layer of its own (run.json from the image, the app's settings over it), is saved to a file
/// in Gitberth's data folder (gone after) and shipped as a template, and its container is made there with the app's
/// card, environment and volumes, and swapped for the running one; the agent's key and the card address are made once
/// and kept, and so is this install's ID. What a server can't carry is refused before anything is built or shipped, in
/// one sentence, naming a variable but never saying its value.
/// </summary>
public sealed class ServerDeployTests : IAsyncLifetime
{
    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private sealed class Nothing : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class OneAgent(string? path) : IAgentFiles
    {
        public string? PathFor(string platform) => platform == "linux/amd64" ? path : null;
    }

    /// <summary>
    /// This host's docker CLI as the server path asks it: images (inspect, labels, volumes, pull), the agent layer's build,
    /// docker save to a file, and the layered image's removal; every command written down.
    /// </summary>
    private sealed class HomeDocker
    {
        public Dictionary<string, JsonObject> Images { get; } = new(StringComparer.Ordinal);
        public List<IReadOnlyList<string>> Commands { get; } = [];
        /// <summary>The agent layer's files at its build: Dockerfile, run.json, and the agent's size.</summary>
        public (string Dockerfile, string RunJson, long Agent)? Layer { get; private set; }
        public List<string> Saved { get; } = [];
        private int _builds;

        public static JsonObject Image(string id, string arch = "amd64", JsonObject? config = null) => new()
        {
            ["Id"] = id, ["Os"] = "linux", ["Architecture"] = arch, ["Size"] = 12_000_000,
            ["Config"] = config ?? new JsonObject
            {
                ["Env"] = new JsonArray("PATH=/usr/local/bin:/usr/bin:/bin", "GREETING=from the image", "NODE_ENV=production"),
                ["Entrypoint"] = new JsonArray("docker-entrypoint.sh"),
                ["Cmd"] = new JsonArray("node", "server.js"),
                ["WorkingDir"] = "/app",
                ["User"] = "node",
                ["StopSignal"] = "SIGINT",
                ["ExposedPorts"] = new JsonObject { ["8080/tcp"] = new JsonObject() },
            },
        };

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> a, ProcessOptions? options, CancellationToken ct)
        {
            lock (this)
            {
                Commands.Add(a);
                return Task.FromResult(Run(a));
            }
        }

        private static ProcessResult Ok(string output = "") => new(0, output, "");

        private ProcessResult Run(IReadOnlyList<string> a)
        {
            switch (a)
            {
                case ["image", "inspect", "--format", "{{.Id}}", var image]:
                    return Images.TryGetValue(image, out var i) ? Ok((string)i["Id"]! + "\n") : new ProcessResult(1, "", "Error: No such image");
                case ["image", "inspect", "--format", "{{json .Config.Labels}}", var image]:
                    return Images.ContainsKey(image) ? Ok("{}") : new ProcessResult(1, "", "Error: No such image");
                case ["image", "inspect", "--format", "{{json .Config.Volumes}}", var image]:
                    return Images.ContainsKey(image) ? Ok("null") : new ProcessResult(1, "", "Error: No such image");
                case ["image", "inspect", "--format", _, _]:
                    return Ok("");
                case ["image", "inspect", var image]:
                    return Images.TryGetValue(image, out var found) ? Ok(new JsonArray(found.DeepClone()).ToJsonString()) : new ProcessResult(1, "[]", "Error: No such image");
                case ["image", "ls", ..]:
                    return Ok("");
                case ["image", "rm", var tag]:
                    return Images.Remove(tag) ? Ok() : new ProcessResult(1, "", "Error: No such image");
                case ["pull", "--platform", "linux/amd64", var image]:
                    Images[image] = Image("sha256:" + new string('c', 64));
                    return Ok();
                case ["build", ..]:
                {
                    var tag = a[a.ToList().IndexOf("-t") + 1];
                    var dir = a[^1];
                    Layer = (File.ReadAllText(Path.Combine(dir, "Dockerfile")), File.ReadAllText(Path.Combine(dir, "run.json")), new FileInfo(Path.Combine(dir, "gitberth-agent")).Length);
                    Images[tag] = Image($"sha256:{++_builds:x4}aaaabbbbccccdddd" + new string('0', 44));
                    return Ok();
                }
                case ["save", "--platform", "linux/amd64", "-o", var path, var tag] when Images.ContainsKey(tag):
                    File.WriteAllBytes(path, new byte[8192]);
                    Saved.Add(path);
                    return Ok();
                default:
                    return new ProcessResult(1, "", "unknown command " + string.Join(' ', a));
            }
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Db _db;
    private readonly GitberthOptions _options;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly ProxmoxStandIn _server = new();
    private readonly ProxmoxEngine _engine;
    private readonly HomeDocker _home = new();
    private readonly ServerApps _servers;
    private readonly DeployPipeline _pipeline;
    private readonly string _agent;
    private readonly List<(string Address, string Key)> _asked = [];
    private int _appId;

    /// <summary>Whether the agent answers at an address, by address: every one does unless it says no.</summary>
    private readonly Dictionary<string, bool> _answers = new(StringComparer.Ordinal);

    public ServerDeployTests()
    {
        _options = new GitberthOptions { DataDir = _dir };
        Directory.CreateDirectory(_options.LogsDir);
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "gitberth.db")}").Options);
        var settings = new SettingsService(_db, _protector);
        _engine = _server.Engine();
        ((ProxmoxDeploys)_engine.Deploys).LeftoverWaits = [];
        var docker = new DockerCli(_options) { Runner = _home.RunAsync };
        var engines = new EngineSet(TestEngines.Docker().Home, _engine);
        var locks = new AppLocks();
        _servers = new ServerApps(_db, engines, _protector, locks);
        var http = new Factory(new Nothing());
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(docker), docker, NullLogger<DomainService>.Instance);
        _agent = Path.Combine(_dir, "gitberth-agent");
        File.WriteAllBytes(_agent, new byte[3000]);
        var git = new GitClient(_options, settings) { Runner = (_, _, _) => Task.FromResult(new ProcessResult(128, "", "fatal: no git server here")) };
        _pipeline = new DeployPipeline(_db, git, docker, new ProjectAnalyzer(), locks, new LiveLogHub(), _protector, _options, http,
            new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance,
            engines: engines, servers: _servers, agentFiles: new OneAgent(_agent))
        {
            StableFor = TimeSpan.FromMilliseconds(30),
            StatePoll = TimeSpan.FromMilliseconds(5),
            ListenWait = TimeSpan.FromSeconds(2),
            AgentWait = TimeSpan.FromSeconds(2),
            Accepts = (_, _) => Task.FromResult(true),
            Agent = (address, key, _) =>
            {
                lock (_asked) _asked.Add((address, key));
                return Task.FromResult(new DeployPipeline.AgentAnswer(_answers.GetValueOrDefault(address, true), null));
            },
        };
        _home.Images["gitberth/shop:1"] = HomeDocker.Image("sha256:" + new string('1', 64));
        _home.Images["gitberth/shop:2"] = HomeDocker.Image("sha256:" + new string('2', 64));
    }

    public async Task InitializeAsync()
    {
        await using var db = _db.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var app = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", MemoryLimitMb = 256, CpuLimit = 0.5, VercelVariables = false };
        app.Ports.Add(new PortMapping { ContainerPort = 8080, IsWeb = true, Access = PortAccess.Internal });
        app.Volumes.Add(new VolumeMount { Source = "data", Target = "/data" });
        app.EnvVars.Add(new EnvVar { Key = "GREETING", ProtectedValue = _protector.Protect("hello there") });
        app.EnvVars.Add(new EnvVar { Key = "API_TOKEN", ProtectedValue = _protector.Protect("s3cr3t-value"), IsSecret = true });
        db.Apps.Add(app);
        await db.SaveChangesAsync();
        _appId = app.Id;
    }

    public Task DisposeAsync()
    {
        _engine.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        return Task.CompletedTask;
    }

    private async Task<(Deployment Deployment, string Log)> DeployAsync(string image = "gitberth/shop:2", bool build = false, CancellationToken ct = default)
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = _appId, Trigger = DeployTrigger.Manual, ImageTag = image };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await _pipeline.RunAsync(new DeployRequest(_appId, id, Build: build, Image: build ? null : image), ct);
        await using var after = _db.CreateDbContext();
        var log = DeployPaths.LogFile(_options, id);
        return (await after.Deployments.SingleAsync(d => d.Id == id), File.Exists(log) ? await File.ReadAllTextAsync(log) : "");
    }

    private async Task<AppDefinition> AppAsync()
    {
        await using var db = _db.CreateDbContext();
        return await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Volumes).Include(a => a.EnvVars).SingleAsync(a => a.Id == _appId);
    }

    private async Task ChangeAppAsync(Action<AppDefinition> change)
    {
        await using var db = _db.CreateDbContext();
        var app = await db.Apps.Include(a => a.Ports).Include(a => a.Volumes).Include(a => a.EnvVars).SingleAsync(a => a.Id == _appId);
        change(app);
        await db.SaveChangesAsync();
    }

    private Dictionary<string, string> Form(string call) => _server.Forms.Last(f => f.Call == call).Form;

    [Fact]
    public async Task A_deploy_adds_the_agent_ships_the_image_and_runs_it_in_a_container_of_its_own_on_the_server()
    {
        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        var app = await AppAsync();
        Assert.Equal("gitberth/shop:2", app.CurrentImage);
        // Its card address and its agent's key: made now, and kept.
        Assert.True(ServerNames.IsMac(app.LanMac));
        Assert.StartsWith("BC:24:11:", app.LanMac, StringComparison.Ordinal);
        var key = _servers.KeyOf(app)!;
        Assert.Equal(64, key.Length);
        Assert.All(key, c => Assert.True(char.IsAsciiHexDigitLower(c)));

        // The agent's layer: the image's own command, folder, user and stop signal in run.json, the agent its first process.
        var (dockerfile, runJson, agent) = _home.Layer!.Value;
        Assert.Equal(ServerImages.Dockerfile("gitberth/shop:2"), dockerfile);
        Assert.Equal(3000, agent);
        var run = JsonNode.Parse(runJson)!;
        Assert.Equal("""["docker-entrypoint.sh"]""", run["Entrypoint"]!.ToJsonString());
        Assert.Equal("""["node","server.js"]""", run["Cmd"]!.ToJsonString());
        Assert.Equal(("/app", "node", "SIGINT"), ((string)run["WorkingDir"]!, (string)run["User"]!, (string)run["StopSignal"]!));
        var build = Assert.Single(_home.Commands, c => c[0] == "build");
        Assert.Equal(["build", "--provenance=false", "--sbom=false", "--platform", "linux/amd64", "-t", $"gitberth-server/shop:{dep.Id}"], build.Take(7));
        // Saved to a file in Gitberth's data folder, gone once it's shipped; the layered image's tag gone too.
        var saved = Assert.Single(_home.Saved);
        Assert.StartsWith(_options.WorkDir, saved, StringComparison.Ordinal);
        Assert.False(File.Exists(saved));
        Assert.Contains(_home.Commands, c => c is ["image", "rm", var tag] && tag == $"gitberth-server/shop:{dep.Id}");
        Assert.False(_home.Images.ContainsKey($"gitberth-server/shop:{dep.Id}"));

        // Shipped as one of the app's templates (this install's), and its container made from it.
        var install = await InstallIds.GetAsync(_db);
        var template = Assert.Single(_server.Templates.Keys);
        Assert.StartsWith($"local:vztmpl/gitberth-shop-{install.Replace("-", "", StringComparison.Ordinal)[..8]}-0001aaaabbbb", template, StringComparison.Ordinal);
        var create = Form("POST nodes/pve/lxc");
        Assert.Equal((template, "gb-shop"), (create["ostemplate"], create["hostname"]));
        Assert.Equal($"name=eth0,bridge=vmbr0,hwaddr={app.LanMac},ip=dhcp,host-managed=1", create["net0"]);
        var labels = ProxmoxNotes.Read(create["description"]).Labels;
        Assert.Equal((install, app.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "shop", dep.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (labels["gitberth.install"], labels["gitberth.app"], labels["gitberth.slug"], labels["gitberth.deployment"]));
        // The image's environment with the app's over it, and the agent's key last.
        var config = _server.Forms.First(f => f.Call == "PUT nodes/pve/lxc/9000/config").Form;
        Assert.Equal(
            ["PATH=/usr/local/bin:/usr/bin:/bin", "GREETING=hello there", "NODE_ENV=production", "API_TOKEN=s3cr3t-value", "GITBERTH_AGENT_KEY=" + key],
            config["env"].Split('\0'));
        Assert.Equal(("256", "1", "0.5", "local-lvm:8,mp=/data"), (config["memory"], config["cores"], config["cpulimit"], config["mp0"]));
        Assert.True(_server.Guests[9000].Running);
        // The agent was asked at the container's own address, with the app's key.
        Assert.Contains((_server.Guests[9000].Address!, key), _asked);
        // Nothing secret in the log.
        Assert.DoesNotContain("s3cr3t-value", log);
        Assert.DoesNotContain(key, log);
        Assert.Contains("==> Adding Gitberth's agent to gitberth/shop:2", log);
        Assert.Contains("==> Shipping it to Rack as gitberth-shop-", log);
        Assert.Contains("==> Making the app's container on Rack", log);
        Assert.Contains($"It's at {_server.Guests[9000].Address}.", log);
    }

    [Fact]
    public async Task A_redeploy_keeps_the_address_and_the_data_and_the_one_before_stays_stopped()
    {
        var (first, _) = await DeployAsync();
        var address = _server.Guests[9000].Address;
        var mac = (await AppAsync()).LanMac;

        var (second, log) = await DeployAsync("gitberth/shop:1");

        Assert.Equal(DeployStatus.Succeeded, second.Status);
        Assert.Equal(mac, (await AppAsync()).LanMac);
        Assert.Equal((true, address, "gb-shop"), (_server.Guests[9001].Running, _server.Guests[9001].Address, _server.Guests[9001].Hostname));
        Assert.Equal(("gb-shop--prev", false), (_server.Guests[9000].Hostname, _server.Guests[9000].Running));
        Assert.StartsWith("local-lvm:vm-9001-disk-1,mp=/data", (string)_server.Guests[9001].Config["mp0"]!, StringComparison.Ordinal);
        Assert.False(_server.Guests[9000].Config.ContainsKey("mp0"));
        Assert.Contains("==> Stopping the current container (9000)", log);
        Assert.Contains("Moving the volume at /data to the new container", log);
        Assert.Contains("The app was down for ", log);
        // Its two templates stay (the one that runs, the one before's); one shipped anew each time the layered image differs.
        Assert.Equal(2, _server.Templates.Count);
        Assert.Equal(first.Id + 1, second.Id);
    }

    [Fact]
    public async Task A_redeploy_whose_new_container_fails_goes_back_to_the_running_one()
    {
        await DeployAsync();
        var address = _server.Guests[9000].Address!;
        // The new container's agent never answers.
        _answers[address] = false;

        var (dep, log) = await DeployAsync("gitberth/shop:1");

        Assert.Equal(DeployStatus.RolledBack, dep.Status);
        Assert.StartsWith("Gitberth's agent in the new container didn't answer at ", dep.Error, StringComparison.Ordinal);
        Assert.Equal(("gb-shop", true), (_server.Guests[9000].Hostname, _server.Guests[9000].Running));
        Assert.StartsWith("local-lvm:vm-9000-disk-1,mp=/data", (string)_server.Guests[9000].Config["mp0"]!, StringComparison.Ordinal);
        Assert.False(_server.Guests.ContainsKey(9001));
        Assert.Equal("gitberth/shop:2", (await AppAsync()).CurrentImage);
        Assert.Contains("Rolled back to the previous container.", log);
    }

    [Fact]
    public async Task An_image_apps_image_is_pulled_for_linux_amd64_where_a_git_app_builds_its_own()
    {
        await ChangeAppAsync(a => (a.Source, a.ImageRef, a.Owner, a.Repo) = (AppSource.Registry, "nginx:1.29-alpine", "", ""));

        var (dep, log) = await DeployAsync(build: true);

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Contains(_home.Commands, c => c is ["pull", "--platform", "linux/amd64", "nginx:1.29-alpine"]);
        Assert.Equal(ServerImages.Dockerfile("nginx:1.29-alpine"), _home.Layer!.Value.Dockerfile);
        Assert.Equal("nginx:1.29-alpine", (await AppAsync()).CurrentImage);
        Assert.Contains("==> Pulling nginx:1.29-alpine", log);
    }

    public static TheoryData<string, string> Refusals => new()
    {
        { "compose", "Shop is a Compose app, and Compose apps run on this host only: a server runs one container per app." },
        { "previews", "Shop has previews on, which Rack can't run yet: turn them off in its Previews settings." },
        { "release", "Shop has a release command, which Rack can't run yet: take it out of its Settings." },
        { "commands", "Shop has scheduled commands, which Rack can't run yet: delete them." },
        { "configs", "Shop has config files, which Rack can't run yet: delete them from its Files tab." },
        { "networks", "Shop has networks of its own, which Rack can't run yet: take it off them in its Network settings." },
        { "databases", "Shop has databases from Settings › Databases, which Rack can't run yet: remove them from it." },
        { "bind", "Shop has a folder of this host (/srv/shop) mounted at /data, which Rack can't run yet: make it a volume of its own." },
        { "extras", "Shop has tmpfs mounts, devices or GPUs and a terminal or open stdin, which Rack can't run yet: clear them in its Settings." },
        { "registry", "Shop has an image from a registry Gitberth signs in to, which Rack can't run yet: use a public image." },
        { "server", "Shop runs on a server that isn't in Settings › Engines any more (pve-9). Add it again to reach the app." },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task What_a_server_cant_carry_is_refused_before_anything_is_built(string what, string refused)
    {
        await using (var db = _db.CreateDbContext())
        {
            var app = await db.Apps.Include(a => a.Volumes).SingleAsync(a => a.Id == _appId);
            switch (what)
            {
                case "compose": app.ComposeFile = "compose.yaml"; break;
                case "previews": app.PreviewMode = PreviewMode.PullRequests; break;
                case "release": app.ReleaseCommand = "npm run migrate"; break;
                case "commands": db.ScheduledCommands.Add(new ScheduledCommand { AppId = _appId, Name = "nightly", Schedule = "0 3 * * *", Command = "x" }); break;
                case "configs": db.ConfigFiles.Add(new ConfigFile { AppId = _appId, Path = "/etc/x.conf", ContentProtected = _protector.Protect("x") }); break;
                case "networks": db.AppNetworks.Add(new AppNetwork { AppId = _appId, Network = "media" }); break;
                case "databases": db.ManagedDatabases.Add(new ManagedDatabase { AppId = _appId, Server = "postgres", Name = "shop", Variable = "DATABASE_URL", ProtectedPassword = "x" }); break;
                case "bind": app.Volumes[0].Source = "/srv/shop"; break;
                case "extras":
                    app.RuntimeExtras = GitExtras.Write(new GitExtras
                    {
                        Tmpfs = [new GitTmpfs("/tmp")], Gpus = "all", Tty = true,
                        // Carried: its own command, user and stop signal, its health check, labels and an init.
                        Command = ["node", "worker.js"], User = "1000", StopSignal = "SIGTERM", Init = true, Labels = new SortedDictionary<string, string> { ["team"] = "web" },
                    });
                    break;
                case "registry": app.RegistryId = 3; break;
                case "server": app.EngineId = "pve-9"; break;
            }
            await db.SaveChangesAsync();
        }

        var (dep, _) = await DeployAsync();

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Equal(refused, dep.Error);
        Assert.DoesNotContain(_home.Commands, c => c[0] is "build" or "save" or "pull");
        Assert.DoesNotContain(_server.Calls, c => !c.StartsWith("GET ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_preview_of_an_app_on_a_server_is_refused()
    {
        int previewId;
        await using (var db = _db.CreateDbContext())
        {
            var preview = new AppDefinition { Name = "Shop #12", Slug = "shop-pr-12", Owner = "acme", Repo = "shop", ParentAppId = _appId };
            db.Apps.Add(preview);
            await db.SaveChangesAsync();
            previewId = preview.Id;
            db.Previews.Add(new PreviewInfo { AppId = previewId, ParentAppId = _appId, Kind = PreviewKind.PullRequest, Branch = "feature", PullRequest = 12, Ref = "refs/pull/12/head" });
            await db.SaveChangesAsync();
        }
        var app = await AppAsync();

        await using var check = _db.CreateDbContext();
        var (server, refused) = await _pipeline.ServerRefusalAsync(check, new AppDefinition { Name = "Shop #12", Slug = "shop-pr-12", ParentAppId = _appId }, app);

        Assert.Null(server);
        Assert.Equal("Shop runs on a server, and previews aren't carried to a server yet, so this one isn't deployed.", refused);
        // An app on this host: nothing to say, no server.
        var here = await _pipeline.ServerRefusalAsync(check, new AppDefinition { Name = "Here", Slug = "here" }, null);
        Assert.Null(here.Server);
        Assert.Null(here.Refused);
    }

    [Theory]
    [InlineData("line one\nline two", "its value has a line break or another control character, which Proxmox refuses")]
    [InlineData("héllo", "its value has a character outside ASCII, which Proxmox doesn't keep as it is")]
    [InlineData("trailing ", "its value ends with a space or a tab, which Proxmox drops")]
    public async Task A_variable_the_server_cant_keep_is_refused_by_its_name_before_anything_is_built(string value, string why)
    {
        await ChangeAppAsync(a => a.EnvVars.Single(v => v.Key == "GREETING").ProtectedValue = _protector.Protect(value));

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Equal($"The variable GREETING can't go to Rack as it is: {why}. Change it in its Environment tab.", dep.Error);
        Assert.DoesNotContain(value.Trim(), log);
        // Its own variables are known before anything is built, as its page says before the deploy.
        Assert.Empty(_home.Commands);
        Assert.Empty(_server.Templates);
        Assert.DoesNotContain(_server.Calls, c => !c.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal(dep.Error, await _pipeline.WhyNotOnServerAsync(_appId));
    }

    [Fact]
    public async Task The_images_own_variable_the_server_cant_keep_is_named_as_the_images()
    {
        var image = HomeDocker.Image("sha256:" + new string('3', 64));
        image["Config"]!["Env"] = new JsonArray("PATH=/bin", "MOTTO=ends here ");
        _home.Images["gitberth/shop:3"] = image;

        var (dep, _) = await DeployAsync("gitberth/shop:3");

        Assert.Equal("The variable MOTTO, which the image sets, can't go to Rack as it is: its value ends with a space or a tab, which Proxmox drops. Give it a value of its own in its Environment tab.",
            dep.Error);
    }

    [Fact]
    public async Task A_server_before_proxmox_ve_9_1_is_refused_before_anything_is_built()
    {
        _server.Version = "8.4.1";

        var (dep, _) = await DeployAsync();

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Equal("Rack runs Proxmox VE 8.4.1, and Gitberth's apps need Proxmox VE 9.1 or later.", dep.Error);
        Assert.Empty(_home.Commands);
        Assert.DoesNotContain(_server.Calls, c => !c.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal(dep.Error, await _pipeline.WhyNotOnServerAsync(_appId));
    }

    [Fact]
    public async Task An_image_that_isnt_linux_amd64_is_refused_in_one_sentence()
    {
        _home.Images["gitberth/shop:arm"] = HomeDocker.Image("sha256:" + new string('4', 64), arch: "arm64");

        var (dep, _) = await DeployAsync("gitberth/shop:arm");

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Equal("gitberth/shop:arm is built for linux/arm64, and a Proxmox server runs linux/amd64 images only.", dep.Error);
        Assert.DoesNotContain(_home.Commands, c => c[0] == "build");
    }

    [Fact]
    public async Task Without_gitberths_agent_nothing_is_shipped()
    {
        var bare = new DeployPipeline(_db, new GitClient(_options, new SettingsService(_db, _protector)), new DockerCli(_options) { Runner = _home.RunAsync },
            new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector, _options, new Factory(new Nothing()),
            new RepoVariables(new GitHubApi(new Factory(new Nothing())), new SettingsService(_db, _protector)),
            new DomainService(_db, new SettingsService(_db, _protector), new CloudflareApi(new Factory(new Nothing())), new TunnelLocator(new DockerCli(_options) { Runner = _home.RunAsync }),
                new DockerCli(_options) { Runner = _home.RunAsync }, NullLogger<DomainService>.Instance),
            new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance, servers: _servers, agentFiles: new OneAgent(null));
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = _appId, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }

        await bare.RunAsync(new DeployRequest(_appId, id, Build: false, Image: "gitberth/shop:2"), CancellationToken.None);

        await using var after = _db.CreateDbContext();
        Assert.Equal("This Gitberth has no agent for Proxmox servers: it comes in Gitberth's image.", (await after.Deployments.SingleAsync(d => d.Id == id)).Error);
        Assert.Empty(_server.Templates);
    }

    [Fact]
    public async Task The_install_id_is_made_once_and_kept()
    {
        var made = await InstallIds.GetAsync(_db);

        Assert.True(Guid.TryParse(made, out _));
        Assert.Equal(made, await InstallIds.GetAsync(_db));
        Assert.Equal(made, await new SettingsService(_db, _protector).GetAsync(SettingKeys.InstallId));
    }

    // ---- What an independent review found (M4b) ----

    [Fact]
    public async Task A_volume_added_after_the_first_deploy_is_made_with_the_next_container_and_kept_from_then_on()
    {
        await DeployAsync();
        await ChangeAppAsync(a => a.Volumes.Add(new VolumeMount { Source = "uploads", Target = "/uploads" }));

        var (dep, _) = await DeployAsync("gitberth/shop:1");

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Equal(["mp=/data", "mp=/uploads"], MountsOf(9001));
        Assert.Empty(MountsOf(9000));

        // The next deploy moves both to its container.
        var (again, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, again.Status);
        Assert.Equal(["mp=/data", "mp=/uploads"], MountsOf(9000 + 2));
    }

    // Where a container's volumes are mounted, as its configuration says.
    private List<string> MountsOf(int vmid) =>
        [.. _server.Guests[vmid].Config.Where(p => p.Key.StartsWith("mp", StringComparison.Ordinal))
            .Select(p => ((string)p.Value!).Split(',').First(s => s.StartsWith("mp=", StringComparison.Ordinal))).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_deploy_that_fails_after_its_image_was_shipped_leaves_no_template_of_its_own_behind()
    {
        await DeployAsync();
        var used = Assert.Single(_server.Templates.Keys);
        // The server makes no new container (its disks are full, say).
        _server.Answer = (_, call) => call == "POST nodes/pve/lxc" ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "unable to create CT 9001 - no space left on device") : null;

        var (dep, _) = await DeployAsync("gitberth/shop:1");

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Contains("no space left on device", dep.Error, StringComparison.Ordinal);
        Assert.Equal([used], _server.Templates.Keys);
        Assert.True(_server.Guests[9000].Running);
    }

    [Fact]
    public async Task The_image_archive_is_kept_in_the_deploys_own_work_folder_which_start_up_clears()
    {
        var (dep, _) = await DeployAsync();

        var saved = Assert.Single(_home.Saved);
        Assert.Equal(Path.Combine(_options.WorkDir, $"dep-{dep.Id}"), Path.GetDirectoryName(saved));
        Assert.False(File.Exists(saved));
    }

    [Fact]
    public async Task A_cancel_while_the_image_is_shipped_ends_the_deploy_before_anything_of_the_app_is_touched()
    {
        await DeployAsync();
        using var cancel = new CancellationTokenSource();
        _server.Answer = (_, call) =>
        {
            if (call.StartsWith("POST nodes/pve/storage/local/upload", StringComparison.Ordinal)) cancel.Cancel();
            return null;
        };
        var before = _server.CallsNow.Count;

        var (dep, log) = await DeployAsync("gitberth/shop:1", ct: cancel.Token);

        Assert.Equal(DeployStatus.Cancelled, dep.Status);
        Assert.DoesNotContain(_server.CallsNow.Skip(before), c => c == "POST nodes/pve/lxc" || c.Contains("/status/", StringComparison.Ordinal)
            || c.Contains("move_volume", StringComparison.Ordinal));
        Assert.True(_server.Guests[9000].Running);
        Assert.Equal("gb-shop", _server.Guests[9000].Hostname);
        Assert.Contains("Cancelled. The running container wasn't touched.", log);
    }
}
