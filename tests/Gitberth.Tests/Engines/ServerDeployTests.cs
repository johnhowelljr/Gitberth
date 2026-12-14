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
public sealed partial class ServerDeployTests : IAsyncLifetime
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
        /// <summary>The config files in the agent layer's build context at its build: their names, contents and modes; and the context's folder.</summary>
        public List<(string Name, string Content, UnixFileMode? Mode)> Configs { get; } = [];
        public string? Context { get; private set; }
        public List<string> Saved { get; } = [];
        /// <summary>What the next pull brings: its ID's hex digit, and its registry digest's.</summary>
        public char PullId { get; set; } = 'c';
        public char PullDigest { get; set; } = 'e';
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

        /// <summary>A test's own answer for a command, asked first (a Redis made here); null lets the stand-in answer.</summary>
        public Func<IReadOnlyList<string>, ProcessResult?>? Answer { get; set; }

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> a, ProcessOptions? options, CancellationToken ct)
        {
            lock (this)
            {
                Commands.Add(a);
                return Task.FromResult(Answer?.Invoke(a) ?? Run(a));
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
                {
                    // What the registry has for the tag now: its ID here, and its digest there (it's found by that too, as Docker finds it).
                    var pulled = Image("sha256:" + new string(PullId, 64));
                    var digest = $"{Gitberth.Images.ImageReference.Parse(image)!.Name}@sha256:{new string(PullDigest, 64)}";
                    pulled["RepoDigests"] = new JsonArray(digest);
                    Images[image] = pulled;
                    Images[digest] = (JsonObject)pulled.DeepClone();
                    return Ok();
                }
                case ["build", ..]:
                {
                    var tag = a[a.ToList().IndexOf("-t") + 1];
                    var dir = a[^1];
                    Layer = (File.ReadAllText(Path.Combine(dir, "Dockerfile")), File.ReadAllText(Path.Combine(dir, "run.json")), new FileInfo(Path.Combine(dir, "gitberth-agent")).Length);
                    Context = dir;
                    Configs.Clear();
                    if (Directory.Exists(Path.Combine(dir, "configs")))
                        foreach (var f in Directory.GetFiles(Path.Combine(dir, "configs")).Order(StringComparer.Ordinal))
                            Configs.Add((Path.GetFileName(f), File.ReadAllText(f), OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(f)));
                    Images[tag] = Image($"sha256:{++_builds:x4}aaaabbbbccccdddd" + new string('0', 44));
                    return Ok();
                }
                case ["save", "--platform", "linux/amd64", "-o", var path, var tag] when Images.ContainsKey(tag):
                    // As Docker 25 and later save one: an OCI layout (shipped as it is), here its oci-layout file alone, 8 KiB in all.
                    using (var file = File.Create(path))
                    {
                        using (var tar = new System.Formats.Tar.TarWriter(file, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
                            tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "oci-layout")
                            {
                                DataStream = new MemoryStream("""{"imageLayoutVersion":"1.0.0"}"""u8.ToArray()),
                            });
                        file.SetLength(8192);
                    }
                    Saved.Add(path);
                    return Ok();
                default:
                    return new ProcessResult(1, "", "unknown command " + string.Join(' ', a));
            }
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-tests-" + Guid.NewGuid().ToString("N"));
    /// <summary>
    /// This host's Docker API as the server path asks it: GET /version (Docker's), and an image's pull (POST images/create),
    /// written down with the sign-in it was sent; the image is this host's from then on (the docker CLI's stand-in has it).
    /// </summary>
    private sealed class Pulls(HomeDocker home) : HttpMessageHandler
    {
        public List<(string Query, string? Auth)> Asked { get; } = [];

        /// <summary>The engine's answer to GET /version: Docker's, or Podman's when a test makes this host Podman before it deploys.</summary>
        public string Version { get; set; } = TestEngines.DockerVersion;

        /// <summary>
        /// The health checks Podman's own API has (GET libpod/images/{id}/json's Healthcheck), by image ID: its Docker API's
        /// inspect, the docker CLI's (<see cref="HomeDocker"/>'s images), has none.
        /// </summary>
        public Dictionary<string, JsonObject> Checks { get; } = new(StringComparer.Ordinal);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/version") return Task.FromResult(EngineAnswers.Json(Version));
            // On Podman, an image as its Docker API and its own give it (on Docker, the docker CLI alone is asked).
            if (Version == TestEngines.PodmanVersion && request.Method == HttpMethod.Get && Uri.UnescapeDataString(path) is var image
                && image.EndsWith("/json", StringComparison.Ordinal)
                && image.IndexOf("/images/", StringComparison.Ordinal) is var at and >= 0)
            {
                var name = image[(at + "/images/".Length)..^"/json".Length];
                JsonObject? found;
                lock (home) found = home.Images.TryGetValue(name, out var named) ? named : home.Images.Values.FirstOrDefault(i => (string?)i["Id"] == name);
                if (found is null) return Task.FromResult(EngineAnswers.Error(HttpStatusCode.NotFound, $"No such image: {name}"));
                var answer = (JsonObject)found.DeepClone();
                if (image.Contains("/libpod/", StringComparison.Ordinal) && Checks.TryGetValue((string)found["Id"]!, out var check))
                    answer["Healthcheck"] = check.DeepClone();
                return Task.FromResult(EngineAnswers.Json(answer.ToJsonString()));
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/images/create", StringComparison.Ordinal))
            {
                var q = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                lock (Asked) Asked.Add(($"{q["fromImage"]}:{q["tag"]} {q["platform"]}", request.Headers.TryGetValues("X-Registry-Auth", out var auth) ? auth.Single() : null));
                lock (home) home.Images[$"{q["fromImage"]}:{q["tag"]}"] = HomeDocker.Image("sha256:" + new string('d', 64));
                return Task.FromResult(EngineAnswers.Json("""
                    {"status":"Pulling from acme/shop"}
                    {"status":"Digest: sha256:eeee"}
                    {"status":"Status: Downloaded newer image"}
                    """));
            }
            return Task.FromResult(EngineAnswers.Error(HttpStatusCode.NotFound, $"Not here: {path}"));
        }
    }

    private readonly Pulls _pulls;
    private readonly Db _db;
    private readonly GitberthOptions _options;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly ProxmoxStandIn _server = new();
    private readonly ProxmoxEngine _engine;
    private readonly HomeDocker _home = new();
    private readonly ServerApps _servers;
    private readonly DeployPipeline _pipeline;
    private readonly Gitberth.Databases.DatabaseService _databases;
    private readonly AppLocks _locks = new();
    private readonly IEngines _engines;
    private readonly string _agent;
    private readonly List<(string Address, string Key)> _asked = [];
    private int _appId;

    /// <summary>Whether the agent answers at an address, by address: every one does unless it says no.</summary>
    private readonly Dictionary<string, bool> _answers = new(StringComparer.Ordinal);

    /// <summary>What the new container's agent says of its release command, from a byte of its output on: by default it worked at once.</summary>
    private Func<long, DeployPipeline.ReleaseState?> _release = from => new DeployPipeline.ReleaseState("succeeded", 0, null, from, []);

    private readonly List<(string Address, string Key, long From)> _releaseAsks = [];

    public ServerDeployTests()
    {
        _pulls = new Pulls(_home);
        _options = new GitberthOptions { DataDir = _dir };
        Directory.CreateDirectory(_options.LogsDir);
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "gitberth.db")}").Options);
        var settings = new SettingsService(_db, _protector);
        _engine = _server.Engine();
        ((ProxmoxDeploys)_engine.Deploys).LeftoverWaits = [];
        var docker = new DockerCli(_options) { Runner = _home.RunAsync };
        var engines = new EngineSet(TestEngines.Home(api: new DockerApi("unix:///var/run/docker.sock", _pulls), cli: docker), _engine);
        _engines = engines;
        var locks = _locks;
        _servers = new ServerApps(_db, engines, _protector, locks);
        var http = new Factory(new Nothing());
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(engines.Home), engines.Home, NullLogger<DomainService>.Instance);
        _agent = Path.Combine(_dir, "gitberth-agent");
        File.WriteAllBytes(_agent, new byte[3000]);
        var git = new GitClient(_options, settings) { Runner = (_, _, _) => Task.FromResult(new ProcessResult(128, "", "fatal: no git server here")) };
        // The app's databases (Settings › Databases): on a server, containers of their own there (M6b).
        _databases = new Gitberth.Databases.DatabaseService(_db, engines.Home, _protector,
            new Gitberth.Databases.DatabaseServers(engines.Home, settings, _options, NullLogger<Gitberth.Databases.DatabaseServers>.Instance), _options,
            NullLogger<Gitberth.Databases.DatabaseService>.Instance, serverApps: _servers);
        _pipeline = new DeployPipeline(_db, git, engines, new ProjectAnalyzer(), locks, new LiveLogHub(), _protector, _options, http,
            new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance, databases: _databases,
            servers: _servers, agentFiles: new OneAgent(_agent),
            registries: new Gitberth.Images.RegistryService(_db, _protector, engines.Home), configFiles: new Gitberth.Workbench.ConfigFiles(_db, _protector,
                new SelfContainer(docker, _options, NullLogger<SelfContainer>.Instance), _options, NullLogger<Gitberth.Workbench.ConfigFiles>.Instance))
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
            ReleasePoll = TimeSpan.FromMilliseconds(5),
            Release = (address, key, from, _) =>
            {
                lock (_releaseAsks) _releaseAsks.Add((address, key, from));
                return Task.FromResult(_release(from));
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
        // The app's own command, as run.json starts it, kept for its Container card (M6a3): its inspect there says it,
        // never the agent's line Proxmox keeps.
        Assert.Equal("""["docker-entrypoint.sh","node","server.js"]""", labels[ServerNames.CommandLabel]);
        var inspect = await _engine.Api.InspectContainerAsync("gb-shop");
        Assert.Equal("""["docker-entrypoint.sh","node","server.js"]""", inspect!["Config"]!["Cmd"]!.ToJsonString());
        Assert.Equal("docker-entrypoint.sh", (string)inspect["Path"]!);
        Assert.Equal("docker-entrypoint.sh node server.js", Gitberth.Engines.Proxmox.ProxmoxShapes.Command((await _engine.FindAsync("gb-shop", default))!));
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

    [Fact]
    public async Task An_image_apps_deploy_keeps_what_it_shipped_and_a_rollback_by_its_digest_ships_that_image_again()
    {
        await ChangeAppAsync(a => (a.Source, a.ImageRef, a.Owner, a.Repo) = (AppSource.Registry, "nginx:1.29-alpine", "", ""));
        var (first, _) = await DeployAsync(build: true);

        // Its ID here and its registry's digest in the repository it follows, kept with the deploy; the registry's digest is
        // what a check of the tag found, as a pull here records it.
        var e = "sha256:" + new string('e', 64);
        Assert.Equal((DeployStatus.Succeeded, "sha256:" + new string('c', 64), e), (first.Status, first.ImageId, first.ImageDigest));
        await using (var db = _db.CreateDbContext())
            Assert.Equal(e, (await db.ImageChecks.SingleAsync(c => c.Reference == "docker.io/library/nginx:1.29-alpine")).RemoteDigest);

        // A newer image of the tag, deployed.
        (_home.PullId, _home.PullDigest) = ('7', '8');
        var (second, _) = await DeployAsync(build: true);
        Assert.Equal(("sha256:" + new string('7', 64), "sha256:" + new string('8', 64)), (second.ImageId, second.ImageDigest));

        // Rolled back to the first: exactly its image, by its digest, whatever the tag names here now.
        var pinned = ServerImages.Pinned(first.ImageTag, first.ImageDigest)!;
        Assert.Equal("nginx@" + e, pinned);
        var (back, _) = await DeployAsync(pinned);
        Assert.Equal(DeployStatus.Succeeded, back.Status);
        Assert.Equal(ServerImages.Dockerfile(pinned), _home.Layer!.Value.Dockerfile);
        Assert.Equal((first.ImageId, first.ImageDigest), (back.ImageId, back.ImageDigest));
        Assert.Equal(pinned, (await AppAsync()).CurrentImage);
    }

    [Fact]
    public async Task A_git_apps_deploy_keeps_its_images_id_and_no_registry_digest()
    {
        var (dep, _) = await DeployAsync();

        Assert.Equal(("sha256:" + new string('2', 64), (string?)null), (dep.ImageId, dep.ImageDigest));
        await using var db = _db.CreateDbContext();
        Assert.Empty(db.ImageChecks);
    }

    public static TheoryData<string, string> Refusals => new()
    {
        { "compose", "Shop is a Compose app, and Compose apps run on this host only: a server runs one container per app." },
        { "networks", "Shop has networks of its own, which Rack can't run yet: take it off them in its Network settings." },
        { "bind", "Shop has a folder of this host (/srv/shop) mounted at /data, which Rack can't run yet: make it a volume of its own." },
        { "extras", "Shop has tmpfs mounts, devices or GPUs and a terminal or open stdin, which Rack can't run yet: clear them in its Settings." },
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
                case "networks": db.AppNetworks.Add(new AppNetwork { AppId = _appId, Network = "media" }); break;
                case "bind": app.Volumes[0].Source = "/srv/shop"; break;
                case "extras":
                    app.RuntimeExtras = GitExtras.Write(new GitExtras
                    {
                        Tmpfs = [new GitTmpfs("/tmp")], Gpus = "all", Tty = true,
                        // Carried: its own command, user and stop signal, its health check, labels and an init.
                        Command = ["node", "worker.js"], User = "1000", StopSignal = "SIGTERM", Init = true, Labels = new SortedDictionary<string, string> { ["team"] = "web" },
                    });
                    break;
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
    public async Task A_preview_made_for_another_place_than_its_parents_is_refused_and_one_on_its_server_goes_ahead()
    {
        var app = await AppAsync();
        await using var check = _db.CreateDbContext();

        // Made for this host before its parent ran on a server: never deployed here or there.
        var (server, refused) = await _pipeline.ServerRefusalAsync(check, new AppDefinition { Name = "Shop #12", Slug = "shop-pr-12", ParentAppId = _appId }, app);
        Assert.Null(server);
        Assert.Equal("Shop runs on a server, and this preview was made for this host before: remove it, and the next look makes it again on Shop's server.", refused);
        // Made on its parent's server, as the watcher makes it: deployed there.
        var there = await _pipeline.ServerRefusalAsync(check, new AppDefinition { Name = "Shop #12", Slug = "shop-pr-12", ParentAppId = _appId, EngineId = "pve-1" }, app);
        Assert.NotNull(there.Server);
        Assert.Null(there.Refused);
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
        var bare = new DeployPipeline(_db, new GitClient(_options, new SettingsService(_db, _protector)), TestEngines.Of(cli: new DockerCli(_options) { Runner = _home.RunAsync }),
            new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector, _options, new Factory(new Nothing()),
            new RepoVariables(new GitHubApi(new Factory(new Nothing())), new SettingsService(_db, _protector)),
            new DomainService(_db, new SettingsService(_db, _protector), new CloudflareApi(new Factory(new Nothing())), new TunnelLocator(TestEngines.Home(cli: new DockerCli(_options) { Runner = _home.RunAsync })),
                TestEngines.Home(cli: new DockerCli(_options) { Runner = _home.RunAsync }), NullLogger<DomainService>.Instance),
            new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance, servers: _servers, agentFiles: new OneAgent(null));
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = _appId, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }

        // Said before a deploy, as its warning (M6a3: early, never after a build).
        Assert.Equal(ServerImages.NoAgent, await bare.WhyNotOnServerAsync(_appId));

        await bare.RunAsync(new DeployRequest(_appId, id, Build: false, Image: "gitberth/shop:2"), CancellationToken.None);

        await using var after = _db.CreateDbContext();
        Assert.Equal("This Gitberth has no agent for Proxmox servers: it comes in Gitberth's image.", (await after.Deployments.SingleAsync(d => d.Id == id)).Error);
        Assert.Empty(_server.Templates);
        // Refused before anything was built or pulled for it.
        Assert.DoesNotContain(_home.Commands, c => c[0] is "build" or "pull" or "save");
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

    // ---- What an app on a server runs (M6a1) ----

    // The agent's answers for a release command that prints, as it goes, then ends with the code given.
    private static Func<long, DeployPipeline.ReleaseState?> Releasing(int code, params string[] chunks)
    {
        var asked = 0;
        var output = System.Text.Encoding.UTF8.GetBytes(string.Concat(chunks));
        return from =>
        {
            var step = Interlocked.Increment(ref asked);
            var upTo = Math.Min(output.Length, chunks.Take(step).Sum(c => System.Text.Encoding.UTF8.GetByteCount(c)));
            var done = step > chunks.Length;
            return new DeployPipeline.ReleaseState(done ? code == 0 ? "succeeded" : "failed" : "running", done ? code : null, null, upTo,
                output[(int)Math.Min(from, upTo)..upTo]);
        };
    }

    [Fact]
    public async Task On_Podman_the_images_health_check_its_docker_api_leaves_out_is_read_from_its_own_and_goes_in_run_json()
    {
        // This host is Podman: the docker CLI's inspect of the image has no Healthcheck, and Podman's own API has the image's.
        _pulls.Version = TestEngines.PodmanVersion;
        const string check = """{"Test":["CMD-SHELL","test ! -f /tmp/sick"],"Interval":2000000000,"Timeout":3000000000,"Retries":2}""";
        _pulls.Checks["sha256:" + new string('2', 64)] = JsonNode.Parse(check)!.AsObject();

        var (dep, _) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        // The agent runs the image's own check on the server, as it would have taken it from Docker's inspect.
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(check), JsonNode.Parse(_home.Layer!.Value.RunJson)!["Healthcheck"]));
    }

    [Fact]
    public async Task A_release_command_runs_in_the_new_container_before_its_app_and_its_output_reaches_the_deploy_log()
    {
        await ChangeAppAsync(a => (a.ReleaseCommand, a.ReleaseTimeoutMinutes) = ("npm run migrate -- --password s3cr3t-value", 5));
        _release = Releasing(0, "migrating 3 tables\n", "with s3cr3t-value\nall do", "ne\n");

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        // run.json carries it (with its time limit); the container's agent runs it once, for this deploy.
        var run = JsonNode.Parse(_home.Layer!.Value.RunJson)!;
        Assert.Equal(("npm run migrate -- --password s3cr3t-value", 300), ((string)run["Release"]!["Command"]!, (int)run["Release"]!["TimeoutSeconds"]!));
        var config = _server.Forms.First(f => f.Call == "PUT nodes/pve/lxc/9000/config").Form;
        Assert.Equal($"/.gitberth/gitberth-agent run --release {dep.Id}", config["entrypoint"]);
        // Followed at the container's own address with the app's key, from where each answer ended.
        var key = _servers.KeyOf(await AppAsync())!;
        Assert.All(_releaseAsks, a => Assert.Equal((_server.Guests[9000].Address, key), (a.Address, a.Key)));
        Assert.Equal([0L, 19L, 43L, 46L], _releaseAsks.Select(a => a.From));
        // Its output in the log as it came, line by line, its secret masked; and the app's down time said.
        Assert.Contains("Its release command runs in the new container on Rack, once the current one has stopped and its volumes have moved, before its app starts: Shop is down while it runs", log);
        Assert.Contains("==> Running the release command in the new container, before its app starts: npm run migrate -- --password ••••", log);
        Assert.Contains("migrating 3 tables\n", log);
        Assert.Contains("with ••••\n", log);
        Assert.Contains("all done\n", log);
        Assert.Contains("The release command finished (exit code 0) in ", log);
        Assert.DoesNotContain("s3cr3t-value", log);
    }

    [Fact]
    public async Task A_release_command_that_fails_puts_the_container_before_back_with_its_volumes()
    {
        await DeployAsync();
        await ChangeAppAsync(a => a.ReleaseCommand = "./migrate");
        _release = Releasing(3, "no database at db.lan\n");

        var (dep, log) = await DeployAsync("gitberth/shop:1");

        Assert.Equal(DeployStatus.RolledBack, dep.Status);
        Assert.Equal("The release command failed (exit code 3). Its output is in the log above.", dep.Error);
        Assert.Contains("no database at db.lan", log);
        Assert.Contains("Rolled back to the previous container.", log);
        // The one before runs again, with the app's volume; the new one went.
        Assert.Equal(("gb-shop", true), (_server.Guests[9000].Hostname, _server.Guests[9000].Running));
        Assert.StartsWith("local-lvm:vm-9000-disk-1,mp=/data", (string)_server.Guests[9000].Config["mp0"]!, StringComparison.Ordinal);
        Assert.False(_server.Guests.ContainsKey(9001));
        Assert.Equal("gitberth/shop:2", (await AppAsync()).CurrentImage);
    }

    [Theory]
    [InlineData("timedout", "The release command didn't finish within 1 minute, so it was stopped. Its output is in the log above.")]
    [InlineData("noshell", "There's no shell (/bin/sh) in the image, so a command can't run in it. So the release command couldn't run.")]
    [InlineData("stopped", "The new container stopped while its release command ran.")]
    public async Task A_release_command_that_runs_too_long_cant_run_or_whose_container_stops_fails_the_first_deploy_its_container_kept_stopped(string how, string error)
    {
        await ChangeAppAsync(a => (a.ReleaseCommand, a.ReleaseTimeoutMinutes) = ("./migrate", 1));
        _release = how switch
        {
            "timedout" => from => new DeployPipeline.ReleaseState("timedout", 137, null, from, []),
            "noshell" => from => new DeployPipeline.ReleaseState("failed", 127, "exec: \"/bin/sh\": stat /bin/sh: no such file or directory", from, []),
            _ => _ =>
            {
                _server.Guests[9000].Status = "stopped";
                return null;
            },
        };

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Equal(error, dep.Error);
        // A first deploy's container stays, stopped, with its new volume: the next deploy takes it from there.
        Assert.False(_server.Guests[9000].Running);
        Assert.Contains("It stays on Rack, stopped, with its volumes", log);
    }

    [Fact]
    public async Task Release_output_the_agent_dropped_part_of_goes_on_from_its_next_whole_line_so_no_piece_of_a_secret_reaches_the_log()
    {
        await ChangeAppAsync(a => a.ReleaseCommand = "./migrate");
        // More than the agent keeps came before the first answer, so what it has starts partway through a line that held the
        // app's secret (its end), and the answer ends partway through another (its start); by the next answer more came
        // again, so that one starts partway through a line too.
        var asked = 0;
        _release = from => Interlocked.Increment(ref asked) switch
        {
            1 => new DeployPipeline.ReleaseState("running", null, null, 70_000, "cr3t-value, retrying\nmigrating\nconnecting with s3cr"u8.ToArray(), Dropped: true),
            _ => new DeployPipeline.ReleaseState("succeeded", 0, null, 200_000, "-value again\nall done\n"u8.ToArray(), Dropped: true),
        };

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Contains("(Some of what it printed meanwhile isn't kept, as only its last 64 KB are: the log goes on from its next whole line.)", log);
        Assert.Contains("migrating\n", log);
        Assert.Contains("all done\n", log);
        // No piece of a line a drop cut through: a whole-value mask can't know them.
        Assert.DoesNotContain("cr3t-value", log);
        Assert.DoesNotContain("s3cr", log);
        Assert.DoesNotContain("-value again", log);
        Assert.DoesNotContain("connecting with", log);
    }

    [Fact]
    public async Task A_cancel_while_the_release_command_runs_puts_the_container_before_back_and_is_recorded_as_cancelled()
    {
        await DeployAsync();
        await ChangeAppAsync(a => a.ReleaseCommand = "./migrate");
        using var cancel = new CancellationTokenSource();
        _release = from =>
        {
            cancel.Cancel();
            return new DeployPipeline.ReleaseState("running", null, null, from, []);
        };

        var (dep, log) = await DeployAsync("gitberth/shop:1", ct: cancel.Token);

        Assert.Equal(DeployStatus.Cancelled, dep.Status);
        Assert.Equal("Cancelled", dep.Error);
        Assert.Contains("Cancelled. Its release command was stopped with the new container, and the container before runs again with the app's volumes.", log);
        Assert.DoesNotContain("Rolled back", log);
        // The give-back, as for a release that fails: the one before runs again, with the app's volume; the new one went.
        Assert.Equal(("gb-shop", true), (_server.Guests[9000].Hostname, _server.Guests[9000].Running));
        Assert.StartsWith("local-lvm:vm-9000-disk-1,mp=/data", (string)_server.Guests[9000].Config["mp0"]!, StringComparison.Ordinal);
        Assert.False(_server.Guests.ContainsKey(9001));
        Assert.Equal("gitberth/shop:2", (await AppAsync()).CurrentImage);
    }

    [Fact]
    public async Task A_deploy_of_the_same_image_doesnt_run_the_release_command_again()
    {
        await ChangeAppAsync(a => a.ReleaseCommand = "./migrate");
        await DeployAsync();
        var asked = _releaseAsks.Count;

        // A restart's deploy: the image it runs.
        var (dep, log) = await DeployAsync("gitberth/shop:2");

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Equal(asked, _releaseAsks.Count);
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, _server.Forms.First(f => f.Call == "PUT nodes/pve/lxc/9001/config").Form["entrypoint"]);
        // Its layer has the command all the same, so a restart ships what a deploy that ran it shipped.
        Assert.Equal("./migrate", (string)JsonNode.Parse(_home.Layer!.Value.RunJson)!["Release"]!["Command"]!);
        Assert.DoesNotContain("Running the release command", log);
    }

    [Fact]
    public async Task Config_files_go_into_the_shipped_layer_with_their_modes_and_their_copies_go_once_its_built()
    {
        int plain, secret;
        await using (var db = _db.CreateDbContext())
        {
            var conf = new ConfigFile { AppId = _appId, Path = "/etc/shop/app.conf", ContentProtected = _protector.Protect("port=8080\n"), Mode = 420 };
            var token = new ConfigFile { AppId = _appId, Path = "/run/secrets/token", ContentProtected = _protector.Protect("tok-s3cr3t-value"), Secret = true, Mode = 384 };
            // A Compose service's never reaches a server.
            db.ConfigFiles.AddRange(conf, token, new ConfigFile { AppId = _appId, Path = "/etc/other", ContentProtected = _protector.Protect("x"), Service = "worker" });
            await db.SaveChangesAsync();
            (plain, secret) = (conf.Id, token.Id);
        }

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Equal(ServerImages.Dockerfile("gitberth/shop:2", [($"configs/{plain}", "/etc/shop/app.conf"), ($"configs/{secret}", "/run/secrets/token")]),
            _home.Layer!.Value.Dockerfile);
        Assert.Contains($"COPY [\"configs/{plain}\", \"/etc/shop/app.conf\"]\n", _home.Layer.Value.Dockerfile);
        Assert.Equal([plain.ToString(System.Globalization.CultureInfo.InvariantCulture), secret.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            _home.Configs.Select(c => c.Name));
        Assert.Equal(["port=8080\n", "tok-s3cr3t-value"], _home.Configs.Select(c => c.Content));
        if (!OperatingSystem.IsWindows())
            Assert.Equal([(UnixFileMode)420, (UnixFileMode)384], _home.Configs.Select(c => c.Mode!.Value));
        // The layer's context, the secret's copy among it, went after the build; the log names the files, never what's in them.
        Assert.False(Directory.Exists(_home.Context));
        Assert.Contains("Its config files, in the image as files of their own: /etc/shop/app.conf (0644), /run/secrets/token (0600).", log);
        Assert.DoesNotContain("tok-s3cr3t-value", log);
    }

    [Fact]
    public void The_layers_dockerfile_escapes_each_config_files_path_so_a_builder_takes_it_as_it_is()
    {
        // A builder reads each word of COPY's JSON form as a shell word (quotes taken away, \ escapes, $ a variable), BuildKit
        // and Podman's alike: each ', ", \ and $ gets a backslash, inside JSON's quoting. (Checked with docker buildx build and
        // Podman's own builder: each file lands at exactly its path; before, ' failed the build and "x" landed at x.)
        Assert.Equal("FROM nginx\nCOPY gitberth-agent run.json /.gitberth/\n"
            + "COPY [\"configs/1\", \"/etc/my app/a \\\\\\u0022b\\\\\\u0022.conf\"]\n"
            + "COPY [\"configs/2\", \"/srv/\\\\$HOME/x\"]\n"
            + "COPY [\"configs/3\", \"/etc/app\\\\\\u0027s.conf\"]\n"
            + "USER root\nWORKDIR /\nSTOPSIGNAL SIGPWR\nENTRYPOINT [\"/.gitberth/gitberth-agent\", \"run\"]\nCMD []\n",
            ServerImages.Dockerfile("nginx", [("configs/1", "/etc/my app/a \"b\".conf"), ("configs/2", "/srv/$HOME/x"), ("configs/3", "/etc/app's.conf")]));
        // What JSON gives the builder: the path with a backslash before each of those four, nothing else.
        foreach (var (path, word) in new[]
                 {
                     ("/etc/app's.conf", "/etc/app\\'s.conf"), ("/srv/\"x\".conf", "/srv/\\\"x\\\".conf"), ("/srv/${HOME}.conf", "/srv/\\${HOME}.conf"),
                     ("/opt/it's \"both\" $x.conf", "/opt/it\\'s \\\"both\\\" \\$x.conf"), ("/a\\b", "/a\\\\b"), ("/opt/my app/naïve `x` +&<>*?[1] #~.conf", "/opt/my app/naïve `x` +&<>*?[1] #~.conf"),
                 })
            Assert.Equal(word, JsonNode.Parse(ServerImages.Word(path))!.GetValue<string>());
        Assert.Equal(ServerImages.Dockerfile("nginx"), ServerImages.Dockerfile("nginx", []));
    }

    [Fact]
    public async Task A_config_file_at_gitberths_own_folder_saved_before_that_was_refused_stops_the_deploy_before_anything_is_built()
    {
        await using (var db = _db.CreateDbContext())
        {
            db.ConfigFiles.AddRange(
                new ConfigFile { AppId = _appId, Path = "/etc/shop/app.conf", ContentProtected = _protector.Protect("port=8080\n"), Mode = 420 },
                new ConfigFile { AppId = _appId, Path = "/.gitberth/run.json", ContentProtected = _protector.Protect("{\"Cmd\":[\"sh\"]}"), Mode = 420 });
            await db.SaveChangesAsync();
        }
        var calls = _server.CallsNow.Count;

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Equal(Gitberth.Workbench.ConfigFiles.ServerPathProblem("/.gitberth/run.json"), dep.Error);
        Assert.Equal("/.gitberth/run.json is in /.gitberth, Gitberth's own folder in an app's container on a server (its agent, and how it starts the app): give the config file another path.",
            dep.Error);
        Assert.Contains("Failed: /.gitberth/run.json is in /.gitberth", log);
        // No layer was built, so nothing was shipped or made there.
        Assert.Null(_home.Layer);
        Assert.Empty(_home.Saved);
        Assert.DoesNotContain(_server.CallsNow.Skip(calls), c => c.StartsWith("POST", StringComparison.Ordinal) || c.StartsWith("PUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_deploy_takes_an_app_on_a_servers_config_files_from_the_database_and_leaves_no_copy_in_the_data_folder()
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var conf = new ConfigFile { AppId = _appId, Path = "/run/secrets/token", ContentProtected = _protector.Protect("tok-s3cr3t-value"), Secret = true, Mode = 384 };
            db.ConfigFiles.Add(conf);
            await db.SaveChangesAsync();
            id = conf.Id;
        }
        // What a save before this left in the data folder.
        var left = Gitberth.Workbench.ConfigFiles.FileOf(_options, _appId, id);
        Directory.CreateDirectory(Path.GetDirectoryName(left)!);
        await File.WriteAllTextAsync(left, "tok-s3cr3t-value");

        var (dep, _) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Equal(["tok-s3cr3t-value"], _home.Configs.Select(c => c.Content));
        Assert.False(Directory.Exists(Gitberth.Workbench.ConfigFiles.FolderOf(_options, _appId)));
    }

    [Fact]
    public async Task An_image_from_a_registry_gitberth_signs_in_to_is_pulled_here_with_its_saved_login_then_shipped()
    {
        int registry;
        await using (var db = _db.CreateDbContext())
        {
            var row = new RegistryCredential { Host = "registry.example.com", Username = "deploy", ProtectedSecret = _protector.Protect("reg-s3cr3t-value") };
            db.Registries.Add(row);
            await db.SaveChangesAsync();
            registry = row.Id;
        }
        await ChangeAppAsync(a => (a.Source, a.ImageRef, a.Owner, a.Repo, a.RegistryId) = (AppSource.Registry, "registry.example.com/acme/shop:1.4", "", "", registry));

        var (dep, log) = await DeployAsync(build: true);

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        var (query, auth) = Assert.Single(_pulls.Asked);
        Assert.Equal("registry.example.com/acme/shop:1.4 linux/amd64", query);
        Assert.Equal(Gitberth.Images.RegistryService.Header("deploy", "reg-s3cr3t-value", "registry.example.com"), auth);
        // Not through the docker CLI, which has no sign-in.
        Assert.DoesNotContain(_home.Commands, c => c[0] == "pull");
        Assert.Equal(ServerImages.Dockerfile("registry.example.com/acme/shop:1.4"), _home.Layer!.Value.Dockerfile);
        Assert.Contains("==> Pulling registry.example.com/acme/shop:1.4, signed in to registry.example.com with the login saved in Settings › Registries", log);
        Assert.DoesNotContain("reg-s3cr3t-value", log);
        Assert.True(_server.Guests[9000].Running);
    }
}
