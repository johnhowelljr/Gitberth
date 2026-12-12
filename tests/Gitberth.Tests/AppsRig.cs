using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// CT 101 for the unified apps' tests: its eight containers from the fixtures, plus any a test adds, answered alike by the
/// Engine API (DockerApi's handler) and the docker CLI (DockerCli.Runner), on a database with orb and kanban as the
/// migration leaves them (Git apps, pinned). Every call that would change something is recorded; the Engine API refuses
/// them all, and the CLI carries out the few a test allows (start, stop, restart, rm, volume rm, image rm).
/// </summary>
/// <remarks>
/// The database is a file in the rig's data folder, in WAL mode, and each context opens its own connection, as Gitberth's
/// does. One in-memory connection shared by every context broke whenever a background job (a change's follow-up, an
/// Activity write) used the database while the test did: EF Core registers its SQL functions on the connection each new
/// context gets, and SQLite refuses that while another statement on it is active ("unable to delete/modify user-function
/// due to active statements").
/// </remarks>
internal sealed class AppsRig : IDisposable
{
    public const string Self = "455b8ea31b6d";

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("Nothing here talks to GitHub or Cloudflare.");
    }

    private sealed class Stopping : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => new(canceled: true);
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    /// <param name="network">Where GitHub, Cloudflare and the rest are asked; by default nothing here talks to them (it throws).</param>
    public AppsRig(IHttpClientFactory? network = null)
    {
        Http = network ?? new NoHttp();
        Options = new GitberthOptions { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-apps-" + Guid.NewGuid().ToString("N")[..8]), RunningInContainer = true, OwnContainer = Self };
        Directory.CreateDirectory(Options.DataDir);
        Db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Options.DbPath}").Options);
        using (var db = Db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
            var orb = new AppDefinition { Name = "orb", Slug = "orb", Owner = "acme", Repo = "orb", CurrentImage = "gitberth/orb:1d2948c", CurrentCommit = "1d2948cc693a", Pinned = true, AutoDeploy = true };
            orb.Ports.Add(new PortMapping { ContainerPort = 80, HostPort = 3000, IsWeb = true });
            var kanban = new AppDefinition { Name = "Kanban", Slug = "kanban", Owner = "acme", Repo = "kanban", CurrentImage = "gitberth/kanban:425df8a", CurrentCommit = "425df8a3bf54", Pinned = true, AutoDeploy = true };
            kanban.Ports.Add(new PortMapping { ContainerPort = 3000, HostPort = 3001, IsWeb = true });
            db.Apps.AddRange(orb, kanban);
            db.SaveChanges();
            (OrbId, KanbanId) = (orb.Id, kanban.Id);
        }
        Protector = new SecretProtector(new EphemeralDataProtectionProvider());
        Settings = new SettingsService(Db, Protector);
        Engine = new HostEngine();
        Api = new DockerApi("unix:///var/run/docker.sock", Engine);
        Cli = new DockerCli(Options) { Runner = Engine.RunAsync };
        // This host's engine over them, as Program.cs has it: every service of this host's takes it.
        Home = new Gitberth.Engines.HomeEngine(Api, Cli, new DockerEngine(Api));
        var http = Http;
        Domains = new DomainService(Db, Settings, new CloudflareApi(http), new TunnelLocator(Home), Home, NullLogger<DomainService>.Instance);
        Health = new HealthSettings(Settings);
        Titles = new ContainerTitles(Settings);
        Restarts = new RestartSchedules(Settings);
        Network = new NetworkService(Home, Db, Options, ContainerLocks, AppLocks);
        // The engines: this host's, and any Proxmox server a test adds (AddServerAsync), answered by the stand-in; their
        // containers' agents reached through AgentClient (by default nowhere: a refused loopback port, never the LAN).
        // Gitberth's own apps on those servers are reached through Servers, as Program.cs has it.
        Keys = new AgentKeys(Db, Protector);
        Engines = new Gitberth.Engines.EngineRegistry(Home, Db, Protector, keys: Keys) { Handler = _ => Proxmox, Agents = _ => (address, key) => AgentClient(address, key) };
        Servers = new ServerApps(Db, Engines, Protector, AppLocks);
        // The look at their health (their agents'), which the catalogue shows: a test makes its looks by hand, at the time its
        // clock says (the system's, moved ahead when a test says so).
        ServerHealth = new Gitberth.Keeper.ServerHealth(Db, Engines, Servers, NullLogger<Gitberth.Keeper.ServerHealth>.Instance, ServerHealthClock);
        Apps = new AppService(Db, Protector, Engines, Settings, Health, Domains, Options, Restarts, new WatchState(), network: Network);
        Book = new AddressBook(Network, Apps, Domains, Db, Servers);
        Store = new StatsStore(Options);
        Events = new ContainerEventWatcher(Home, Store, NullLogger<ContainerEventWatcher>.Instance);
        Stats =new ContainerStatsCollector(Engines, Health, Store, Events, NullLogger<ContainerStatsCollector>.Instance);
        Journal = new DbChangeJournal(Db);
        Activity = new ActivityLog(Db, Store);
        Catalog = new AppCatalog(Db, Network, Book, Apps, Stats, Titles, Health, Restarts, Journal, Domains, Protector, Options, Activity,
            new Lazy<UpdateService>(() => Updates ?? throw new InvalidOperationException("No update checks here.")), NullLogger<AppCatalog>.Instance,
            databases: new Lazy<Gitberth.Databases.DatabaseService>(() => Databases!), engines: Engines, serverHealth: ServerHealth)
        {
            ReadSettings = ReadSettings,
        };
        Databases = new Gitberth.Databases.DatabaseService(Db, Home, Protector,
            new Gitberth.Databases.DatabaseServers(Home, Settings, Options, NullLogger<Gitberth.Databases.DatabaseServers>.Instance), Options,
            NullLogger<Gitberth.Databases.DatabaseService>.Instance, catalog: Catalog, serverApps: Servers);
        var hub = Hub = new LiveLogHub();
        var repoVariables = RepoVariables = new RepoVariables(new GitHubApi(http), Settings);
        var pipeline = new DeployPipeline(Db, new GitClient(Options, Settings), Engines, new ProjectAnalyzer(), AppLocks, hub, Protector, Options, http, repoVariables,
            Domains, new WatchState(), new Stopping(), NullLogger<DeployPipeline>.Instance, servers: Servers);
        Pipeline = pipeline;
        var queue = Queue = new DeployQueue(pipeline, hub, Db, new Stopping(), NullLogger<DeployQueue>.Instance);
        ContainerService? containers = null;
        Actions = new AppActions(Db, queue, Home, AppLocks, Options, repoVariables, Domains, Restarts, Apps, NullLogger<AppActions>.Instance,
            Catalog, new Lazy<ContainerService>(() => containers!), changer: null, settings: null, Network, Titles, Health, PreviewGate, servers: Servers)
        {
            Create = (request, _) =>
            {
                lock (Created) Created.Add(request);
                return Task.FromResult(CreateAnswer);
            },
        };
        Containers = containers = new ContainerService(Home, Apps, Actions, Titles, Stats, Options, Db, ContainerLocks, changer: null, Network);
    }

    public int OrbId { get; }
    public int KanbanId { get; }
    /// <summary>The previews' gate AppActions holds while deleting an app's previews; a PreviewService here shares it.</summary>
    public Gitberth.Previews.PreviewGate PreviewGate { get; } = new();
    public IDbContextFactory<GitberthDb> Db { get; }
    public GitberthOptions Options { get; }
    public SecretProtector Protector { get; }
    public SettingsService Settings { get; }
    public HostEngine Engine { get; }
    public DockerApi Api { get; }
    public DockerCli Cli { get; }
    public DomainService Domains { get; }
    public HealthSettings Health { get; }
    public ContainerTitles Titles { get; }
    public RestartSchedules Restarts { get; }
    public ContainerLocks ContainerLocks { get; } = new();
    public AppLocks AppLocks { get; } = new();
    public NetworkService Network { get; }
    public AppService Apps { get; }
    public AddressBook Book { get; }
    public StatsStore Store { get; }
    public ContainerEventWatcher Events { get; }
    public ContainerStatsCollector Stats { get; }
    /// <summary>A Proxmox server, for the tests that add one (<see cref="AddServerAsync"/>): its guests, and every call made to it.</summary>
    public Gitberth.Tests.Engines.Proxmox.ProxmoxStandIn Proxmox { get; } = new();
    public Gitberth.Engines.HomeEngine Home { get; }
    /// <summary>The engines: this host's alone until a test adds a server.</summary>
    public Gitberth.Engines.EngineRegistry Engines { get; }
    /// <summary>The keys of Gitberth's agents, from the rig's database.</summary>
    public AgentKeys Keys { get; }
    /// <summary>Gitberth's own apps on the servers a test adds, as the pipeline, the actions and the address book reach them.</summary>
    public ServerApps Servers { get; }
    /// <summary>The look at the health of Gitberth's apps on servers, as their agents say it; its looks are made by hand (LookAsync).</summary>
    public Gitberth.Keeper.ServerHealth ServerHealth { get; }

    /// <summary>The health look's clock: the system's, which a test moves ahead to make a later look now.</summary>
    public AheadClock ServerHealthClock { get; } = new();

    /// <summary>
    /// How the servers' engines reach their containers' agents (address, key): by default a loopback port nothing answers,
    /// so no test dials the LAN; a test with an agent of its own (AgentStandIn) points it there.
    /// </summary>
    public Func<string, string, DockerApi> AgentClient { get; set; } = (_, key) => DockerApi.ForAgent("127.0.0.1", key, 9);
    public DbChangeJournal Journal { get; }
    public ActivityLog Activity { get; }
    public AppCatalog Catalog { get; }
    /// <summary>Apps' databases: the catalog lets go of them when it forgets an app.</summary>
    public Gitberth.Databases.DatabaseService Databases { get; }
    public DeployPipeline Pipeline { get; }
    /// <summary>The network every service here asks (GitHub, Cloudflare, registries): <see cref="NoHttp"/> unless the test gave one.</summary>
    public IHttpClientFactory Http { get; }
    public LiveLogHub Hub { get; }
    public RepoVariables RepoVariables { get; }
    public DeployQueue Queue { get; }
    public AppActions Actions { get; }
    public ContainerService Containers { get; }

    /// <summary>The update badges, when a test has some; without, asking for them fails, as a broken UpdateService would.</summary>
    public UpdateService? Updates { get; set; }

    /// <summary>What the change engine was asked to create (AppActions' create stands in for it).</summary>
    public List<NewContainerRequest> Created { get; } = [];

    /// <summary>What a create says: null when it started.</summary>
    public string? CreateAnswer { get; set; }

    /// <summary>ContainerSettingsJson.Read's stand-in: the image, environment, ports, mounts and restart policy as the inspect has them.</summary>
    public static ContainerSettings ReadSettings(JsonObject inspect, JsonObject? image) => new()
    {
        Image = ContainerPorts.Str(inspect["Config"], "Image"),
        Env = (inspect["Config"]?["Env"] as JsonArray ?? []).Select(e => (string)e!).Select(e => e.Split('=', 2)).Select(kv => new EnvSetting(kv[0], kv.Length > 1 ? kv[1] : "")).ToList(),
        Ports = ContainerPorts.Rules(inspect),
        Mounts = (inspect["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new MountSetting(
            ContainerPorts.Str(m, "Type") == "bind" ? MountKind.Bind : MountKind.Volume,
            ContainerPorts.Str(m, ContainerPorts.Str(m, "Type") == "bind" ? "Source" : "Name"), ContainerPorts.Str(m, "Destination"))).ToList(),
        Restart = new RestartSetting(ContainerPorts.Str(inspect["HostConfig"]?["RestartPolicy"], "Name")),
        Hostname = ContainerPorts.Str(inspect["Config"], "Hostname"),
    };

    public async Task<AppDefinition?> RowAsync(Func<AppDefinition, bool> which)
    {
        await using var db = Db.CreateDbContext();
        return (await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Networks).Include(a => a.Domains).AsSplitQuery().ToListAsync()).FirstOrDefault(which);
    }

    public async Task<int> CountAppsAsync()
    {
        await using var db = Db.CreateDbContext();
        return await db.Apps.CountAsync();
    }

    public async Task<int> AddAsync(AppDefinition app)
    {
        await using var db = Db.CreateDbContext();
        db.Apps.Add(app);
        await db.SaveChangesAsync();
        return app.Id;
    }

    public async Task AddAsync(object row)
    {
        await using var db = Db.CreateDbContext();
        db.Add(row);
        await db.SaveChangesAsync();
    }

    /// <summary>The stand-in Proxmox server, saved as Settings › Engines saves one (its secret encrypted), and the engines read again.</summary>
    public async Task<string> AddServerAsync(string id = "pve-1", string name = "Rack")
    {
        await using (var db = Db.CreateDbContext())
        {
            var row = Gitberth.Tests.Engines.Proxmox.ProxmoxStandIn.Row(id, name);
            row.ProtectedTokenSecret = Protector.Protect(Gitberth.Tests.Engines.Proxmox.ProxmoxStandIn.Secret);
            db.Engines.Add(row);
            await db.SaveChangesAsync();
        }
        await Engines.LoadAsync();
        return id;
    }

    public void Dispose()
    {
        Engine.Dispose();
        Engines.Dispose();
        // The pooled connections let go of the database file before its folder goes.
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Options.DataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>The engine of <see cref="AppsRig"/>: CT 101's containers and any added, by the Engine API and the docker CLI.</summary>
internal sealed class HostEngine : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _listed = [];
    private readonly Dictionary<string, JsonObject> _inspects = new(StringComparer.Ordinal);

    public HostEngine()
    {
        foreach (var listed in DockerFixtures.Json("containers-json.json").AsArray().OfType<JsonObject>())
        {
            var name = ((string)listed["Names"]![0]!).TrimStart('/');
            Know((JsonObject)listed.DeepClone(), DockerFixtures.Inspect(name));
        }
        // postgres:18 came from Docker Hub; the samples' images were built here.
        Images[ContainerPorts.Str(Inspect("postgres"), "Image")] = new JsonObject
        {
            ["Id"] = ContainerPorts.Str(Inspect("postgres"), "Image"),
            ["RepoTags"] = new JsonArray("postgres:18"),
            ["RepoDigests"] = new JsonArray("postgres@sha256:" + new string('d', 64)),
        };
    }

    /// <summary>Images by ID, as GET /images/{id}/json answers them; any other is missing.</summary>
    public Dictionary<string, JsonObject> Images { get; } = new(StringComparer.Ordinal);

    /// <summary>What GET /info answers (the host's name, CPUs, memory and Docker's version); not found when null.</summary>
    public string? Info { get; set; }

    /// <summary>Docker's networks as GET /networks lists them: CT 101's from the fixtures, less or more as a test makes them.</summary>
    public List<JsonObject> Networks { get; } = DockerFixtures.Json("networks-json.json").AsArray().OfType<JsonObject>().Select(n => (JsonObject)n.DeepClone()).ToList();

    /// <summary>A container as GET /containers/json lists it (its state, ports and networks there), to change in place.</summary>
    public JsonObject Listed(string name)
    {
        lock (_gate) return _listed.Single(l => ((string)l["Names"]![0]!).TrimStart('/') == name);
    }

    /// <summary>Every call to the Engine API, as "GET /v1.56/containers/json".</summary>
    public List<string> Requests { get; } = [];

    /// <summary>Every docker command run.</summary>
    public List<string> Commands { get; } = [];

    /// <summary>The calls that would change something, by either way in: the Engine API's are refused.</summary>
    public List<string> Writes { get; } = [];

    /// <summary>docker commands that fail, by their first words ("volume rm", "image rm"), with what they say.</summary>
    public Dictionary<string, string> Failing { get; } = new(StringComparer.Ordinal);

    /// <summary>The volumes `docker volume ls` lists.</summary>
    public HashSet<string> Volumes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The image tags `docker image ls` lists ("gitberth/orb:1d2948c"), and `docker image rm` of one takes away unless
    /// <see cref="Failing"/> says it fails. None unless a test adds them.
    /// </summary>
    public List<string> Tags { get; } = [];

    /// <summary>When a `docker start` or `docker restart` says the container started (its State.StartedAt); a fixed time of the fixtures' when null.</summary>
    public DateTime? StartsAt { get; set; }

    public JsonObject Inspect(string name)
    {
        lock (_gate) return _inspects[name];
    }

    public bool Has(string name)
    {
        lock (_gate) return _inspects.ContainsKey(name);
    }

    /// <summary>
    /// A container besides CT 101's, made from one of them (its image, ports, mounts and networks), under a new name and ID,
    /// with labels added or replaced, and in the state given.
    /// </summary>
    public string AddLike(string template, string name, IDictionary<string, string>? labels = null, string state = "running", string? configImage = null,
        string? listedImage = null)
    {
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant();
        JsonObject listed, inspect;
        lock (_gate)
        {
            listed = (JsonObject)_listed.Single(l => ((string)l["Names"]![0]!).TrimStart('/') == template).DeepClone();
            inspect = (JsonObject)_inspects[template].DeepClone();
        }
        listed["Id"] = id;
        listed["Names"] = new JsonArray("/" + name);
        inspect["Id"] = id;
        inspect["Name"] = "/" + name;
        foreach (var (key, value) in labels ?? new Dictionary<string, string>())
        {
            ((JsonObject)(listed["Labels"] ??= new JsonObject()))[key] = value;
            ((JsonObject)(inspect["Config"]!["Labels"] ??= new JsonObject()))[key] = value;
        }
        if (configImage is not null) inspect["Config"]!["Image"] = configImage;
        if (listedImage is not null || configImage is not null) listed["Image"] = listedImage ?? configImage;
        SetState(listed, inspect, state);
        Know(listed, inspect);
        return id;
    }

    /// <summary>A container gone, as docker rm leaves it.</summary>
    public void Remove(string name)
    {
        lock (_gate)
        {
            if (!_inspects.TryGetValue(name, out var inspect)) return;
            var id = (string)inspect["Id"]!;
            _inspects.Remove(name);
            _inspects.Remove(id);
            _listed.RemoveAll(l => (string)l["Id"]! == id);
        }
    }

    /// <summary>The same name, a new container: docker run again, or compose up. Returns its ID.</summary>
    public string Recreate(string name)
    {
        JsonObject listed, inspect;
        lock (_gate)
        {
            inspect = (JsonObject)_inspects[name].DeepClone();
            listed = (JsonObject)_listed.Single(l => (string)l["Id"]! == (string)inspect["Id"]!).DeepClone();
        }
        Remove(name);
        var id = new string('f', 52) + Guid.NewGuid().ToString("N")[..12];
        inspect["Id"] = id;
        listed["Id"] = id;
        Know(listed, inspect);
        return id;
    }

    /// <summary>
    /// A container that stopped as a crash, a stop or a failed start leaves it: its exit code and when, whether it ran out
    /// of memory, what Docker said when it couldn't start it, and its restart policy ("no", "on-failure:3"; as it was when
    /// null). <see cref="SetState"/> only writes an exit with 0 and no time.
    /// </summary>
    public void SetExited(string name, int exitCode, DateTime finishedAt, bool oom = false, string? error = null, string? policy = null)
    {
        lock (_gate)
        {
            var inspect = _inspects[name];
            var listed = _listed.Single(l => (string)l["Id"]! == (string)inspect["Id"]!);
            listed["State"] = "exited";
            listed["Status"] = $"Exited ({exitCode.ToString(CultureInfo.InvariantCulture)}) 1 minute ago";
            inspect["State"] = new JsonObject
            {
                ["Status"] = "exited", ["Running"] = false, ["ExitCode"] = exitCode, ["OOMKilled"] = oom, ["Error"] = error ?? "",
                ["StartedAt"] = ContainerPorts.Str(inspect["State"], "StartedAt") ?? "2026-11-07T01:00:00.123456789Z", ["FinishedAt"] = Stamp(finishedAt),
            };
            if (policy is not null)
            {
                var parts = policy.Split(':');
                inspect["HostConfig"]!["RestartPolicy"] = new JsonObject
                {
                    ["Name"] = parts[0], ["MaximumRetryCount"] = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0,
                };
            }
        }
    }

    /// <summary>A container someone started at <paramref name="startedAt"/>; Docker keeps when it last stopped.</summary>
    public void SetRunning(string name, DateTime startedAt)
    {
        lock (_gate)
        {
            var inspect = _inspects[name];
            var listed = _listed.Single(l => (string)l["Id"]! == (string)inspect["Id"]!);
            listed["State"] = "running";
            listed["Status"] = "Up 1 second";
            inspect["State"] = new JsonObject
            {
                ["Status"] = "running", ["Running"] = true, ["ExitCode"] = 0, ["OOMKilled"] = false, ["Error"] = "",
                ["StartedAt"] = Stamp(startedAt), ["FinishedAt"] = ContainerPorts.Str(inspect["State"], "FinishedAt") ?? "0001-01-01T00:00:00Z",
            };
        }
    }

    private static string Stamp(DateTime at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private void Know(JsonObject listed, JsonObject inspect)
    {
        lock (_gate)
        {
            _listed.Add(listed);
            _inspects[(string)inspect["Id"]!] = _inspects[((string)inspect["Name"]!).TrimStart('/')] = inspect;
        }
    }

    private static void SetState(JsonObject listed, JsonObject inspect, string state)
    {
        listed["State"] = state;
        listed["Status"] = state switch { "running" => "Up 2 hours", "exited" => "Exited (0) 3 hours ago", "created" => "Created", _ => state };
        inspect["State"] = new JsonObject
        {
            ["Status"] = state, ["Running"] = state == "running", ["ExitCode"] = 0, ["StartedAt"] = "2026-11-07T01:00:00.123456789Z", ["OOMKilled"] = false,
            ["FinishedAt"] = "0001-01-01T00:00:00Z",
        };
    }

    /// <summary>Awaited before each Engine API call is answered, with its path: a test holds one while something else happens.</summary>
    public Func<string, Task>? BeforeRequest { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // A request held by a test's gate ends as a real one would when its caller gives up on it.
        if (BeforeRequest is { } before) await before(request.RequestUri!.AbsolutePath).WaitAsync(cancellationToken);
        return Respond(request);
    }

    /// <summary>A test's own answer to an Engine API call (a registry's sign-in, say), before the containers'; null lets it through.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Answers { get; set; }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (_gate) Requests.Add($"{request.Method} {path}");
        if (Answers?.Invoke(request) is { } answered) return answered;
        if (Joins && request.Method == HttpMethod.Post && Joined(request, path) is { } joined) return joined;
        if (request.Method != HttpMethod.Get)
        {
            lock (_gate) Writes.Add($"engine {request.Method} {path}");
            return Answer("""{"message":"refused: the tests never change a container"}""", HttpStatusCode.InternalServerError);
        }
        // Docker's API version (1.56), or the one an engine a test stands in for speaks (Podman's 1.44).
        var rest = System.Text.RegularExpressions.Regex.Replace(path, @"^/v1\.\d+/", "").TrimStart('/');
        lock (_gate)
        {
            return rest switch
            {
                "version" => Answer(DockerFixtures.Text("version.json")),
                "info" when Info is { } info => Answer(info),
                "containers/json" => Answer(new JsonArray([.. _listed.Select(l => (JsonNode?)l.DeepClone())]).ToJsonString()),
                "networks" => Answer(new JsonArray([.. Networks.Select(n => (JsonNode?)n.DeepClone())]).ToJsonString()),
                _ when rest.StartsWith("containers/", StringComparison.Ordinal) && rest.EndsWith("/json", StringComparison.Ordinal)
                    => _inspects.TryGetValue(Uri.UnescapeDataString(rest["containers/".Length..^"/json".Length]), out var inspect)
                        ? Answer(inspect.ToJsonString()) : Answer("""{"message":"No such container"}""", HttpStatusCode.NotFound),
                _ when rest.StartsWith("images/", StringComparison.Ordinal) && rest.EndsWith("/json", StringComparison.Ordinal)
                    => Images.TryGetValue(Uri.UnescapeDataString(rest["images/".Length..^"/json".Length]), out var image)
                        ? Answer(image.ToJsonString()) : Answer("""{"message":"No such image"}""", HttpStatusCode.NotFound),
                _ when rest.StartsWith("networks/", StringComparison.Ordinal)
                    => Networks.FirstOrDefault(n => (string)n["Name"]! == Uri.UnescapeDataString(rest["networks/".Length..])) is { } network
                        ? Answer(network.ToJsonString()) : Answer("""{"message":"network not found"}""", HttpStatusCode.NotFound),
                _ => Answer("""{"message":"not here"}""", HttpStatusCode.NotFound),
            };
        }
    }

    /// <summary>
    /// POST /networks/{name}/connect and /disconnect carried out on the container's endpoints (its inspect and its line in
    /// the list), with the aliases and address asked for, as Docker would. Off by default: refused like every change.
    /// </summary>
    public bool Joins { get; set; }

    private HttpResponseMessage? Joined(HttpRequestMessage request, string path)
    {
        var match = System.Text.RegularExpressions.Regex.Match(path, "/networks/([^/]+)/(connect|disconnect)$");
        if (!match.Success) return null;
        var network = Uri.UnescapeDataString(match.Groups[1].Value);
        var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!;
        var container = (string)body["Container"]!;
        lock (_gate)
        {
            Writes.Add($"engine POST {path}");
            if (!_inspects.TryGetValue(container, out var inspect)) return Answer("""{"message":"No such container"}""", HttpStatusCode.NotFound);
            var listed = _listed.Single(l => (string)l["Id"]! == (string)inspect["Id"]!);
            var name = ((string)inspect["Name"]!).TrimStart('/');
            var config = body["EndpointConfig"] as JsonObject;
            var aliases = (config?["Aliases"] as JsonArray ?? []).Select(a => (string)a!).ToList();
            foreach (var endpoints in new[] { Endpoints(inspect), Endpoints(listed) })
            {
                if (match.Groups[2].Value == "disconnect")
                {
                    endpoints.Remove(network);
                    continue;
                }
                endpoints[network] = new JsonObject
                {
                    ["Aliases"] = new JsonArray([.. aliases.Select(a => (JsonNode?)a)]),
                    ["DNSNames"] = new JsonArray([name, .. aliases.Select(a => (JsonNode?)a)]),
                    ["NetworkID"] = Networks.FirstOrDefault(n => (string)n["Name"]! == network)?["Id"]?.DeepClone(),
                    ["IPAMConfig"] = config?["IPAMConfig"]?.DeepClone(),
                    ["IPAddress"] = ContainerPorts.Running(inspect) ? "172.21.0.99" : "",
                };
            }
        }
        return Answer("");
    }

    private static JsonObject Endpoints(JsonObject container) =>
        (JsonObject)(((JsonObject)(container["NetworkSettings"] ??= new JsonObject()))["Networks"] ??= new JsonObject());

    /// <summary>Awaited before each docker command runs, with its line: a test holds one while something else happens.</summary>
    public Func<string, Task>? BeforeCommand { get; set; }

    /// <summary>The docker CLI, answered from the same containers.</summary>
    public async Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
    {
        var line = string.Join(' ', args);
        if (BeforeCommand is { } before) await before(line);
        lock (_gate)
        {
            Commands.Add(line);
            return (args switch
            {
                ["ps", ..] => Ok(string.Concat(_listed.Where(l => !args.Contains("label=gitberth.managed=true") || ContainerPorts.Str(l["Labels"], "gitberth.managed") == "true")
                    .Select(PsLine))),
                ["container", "inspect", "--format", "{{.Id}}", var name] => _inspects.TryGetValue(name, out var i) ? Ok((string)i["Id"]! + "\n") : Missing(name),
                ["container", "inspect", "--format", "{{json .Config.StopTimeout}} {{json .Config.Image}}", var name] =>
                    _inspects.TryGetValue(name, out var i) ? Ok($"null {JsonSerializer.Serialize(ContainerPorts.Str(i["Config"], "Image"))}\n") : Missing(name),
                ["container", "inspect", "--format", "{{.State.Running}} {{.State.StartedAt}}", var name] =>
                    _inspects.TryGetValue(name, out var i) ? Ok($"{(ContainerPorts.Running(i) ? "true" : "false")} {ContainerPorts.Str(i["State"], "StartedAt")}\n") : Missing(name),
                ["container", "inspect", ..] when !args.Contains("--format") => InspectAll(args.Skip(2).ToList()),
                ["volume", "ls", ..] => Ok(string.Concat(Volumes.Order(StringComparer.Ordinal).Select(v => v + "\n"))),
                ["start" or "stop" or "restart" or "rm" or "volume" or "image" or "update" or "network" or "rename" or "run" or "create", ..] => Write(args, line),
                _ => Ok(""),
            });
        }
    }

    private ProcessResult InspectAll(IReadOnlyList<string> names)
    {
        var found = names.Where(_inspects.ContainsKey).Select(n => (JsonNode?)_inspects[n].DeepClone()).ToArray();
        var json = new JsonArray(found).ToJsonString();
        return found.Length == names.Count ? Ok(json) : new ProcessResult(1, json, "Error: No such container: " + string.Join(' ', names.Where(n => !_inspects.ContainsKey(n))));
    }

    private ProcessResult Write(IReadOnlyList<string> args, string line)
    {
        Writes.Add("docker " + line);
        if (Failing.FirstOrDefault(f => line.StartsWith(f.Key, StringComparison.Ordinal)) is { Key: not null } failing) return new ProcessResult(1, "", failing.Value);
        var name = args[^1];
        // The tags a test gave: listed by repository (or all of them), and taken away by a removal that works.
        if (args is ["image", "ls", var what, ..])
            return Ok(string.Concat(Tags.Where(t => what.StartsWith("--", StringComparison.Ordinal) || t.StartsWith(what + ":", StringComparison.Ordinal))
                .Select(t => t + "\n")));
        if (args is ["image", "rm", var tag])
        {
            Tags.Remove(tag);
            return Ok("Untagged: " + tag + "\n");
        }
        switch (args[0])
        {
            case "rm":
                if (!_inspects.TryGetValue(name, out var gone)) return Missing(name);
                var id = (string)gone["Id"]!;
                _inspects.Remove(name);
                _inspects.Remove(id);
                _listed.RemoveAll(l => (string)l["Id"]! == id);
                return Ok(name + "\n");
            case "start" or "restart":
                if (!_inspects.TryGetValue(name, out var started)) return Missing(name);
                SetState(_listed.Single(l => (string)l["Id"]! == (string)started["Id"]!), started, "running");
                if (StartsAt is { } at) started["State"]!["StartedAt"] = Stamp(at);
                return Ok(name + "\n");
            case "stop":
                if (!_inspects.TryGetValue(name, out var stopped)) return Missing(name);
                SetState(_listed.Single(l => (string)l["Id"]! == (string)stopped["Id"]!), stopped, "exited");
                return Ok(name + "\n");
            default:
                return Ok("");
        }
    }

    // A docker ps line: {"ID","Names","Image","State","Status","Ports","Labels","Command"}.
    private static string PsLine(JsonObject l)
    {
        var ports = string.Join(", ", (l["Ports"] as JsonArray ?? []).OfType<JsonObject>().Select(p =>
            p["PublicPort"] is JsonValue pub
                ? $"{(ContainerPorts.Str(p, "IP") is { Length: > 0 } ip ? AddressBook.HostPart(ip) + ":" : "")}{pub.GetValue<int>().ToString(CultureInfo.InvariantCulture)}->{p["PrivatePort"]!.GetValue<int>()}/{ContainerPorts.Str(p, "Type")}"
                : $"{p["PrivatePort"]!.GetValue<int>()}/{ContainerPorts.Str(p, "Type")}"));
        var labels = string.Join(',', (l["Labels"] as JsonObject ?? []).Select(kv => $"{kv.Key}={(string?)kv.Value}"));
        return new JsonObject
        {
            ["ID"] = (string)l["Id"]!,
            ["Names"] = ((string)l["Names"]![0]!).TrimStart('/'),
            ["Image"] = ContainerPorts.Str(l, "Image"),
            ["State"] = ContainerPorts.Str(l, "State"),
            ["Status"] = ContainerPorts.Str(l, "Status"),
            ["Ports"] = ports,
            ["Labels"] = labels,
            ["Command"] = "\"run\"",
        }.ToJsonString() + "\n";
    }

    private static ProcessResult Ok(string output) => new(0, output, "");

    private static ProcessResult Missing(string name) => new(1, "", "Error: No such container: " + name);

    private static HttpResponseMessage Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>The system's clock, moved ahead by what a test says: a look that's due later, made now.</summary>
public sealed class AheadClock : TimeProvider
{
    public TimeSpan Ahead { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;
}
