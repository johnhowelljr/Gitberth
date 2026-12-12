using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Joining, leaving, own LAN addresses and the networks Gitberth keeps, when Docker refuses a connect or a disconnect,
/// can't be read, or the database won't take what changed; and the helper containers when Docker refuses them. On the
/// LAN kept in memory (<see cref="LanAddressTests.NewLan"/>), its Engine API behind a handler a test can make refuse or
/// throw.
/// </summary>
public sealed class NetworkFailuresTests : IDisposable
{
    private sealed class Db(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    /// <summary>The Engine API, answered by the LAN unless a test answers first; <see cref="Before"/> sees each call as it comes.</summary>
    private sealed class Failing(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public Func<HttpRequestMessage, HttpResponseMessage?>? Answer { get; set; }

        public Action<HttpRequestMessage>? Before { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Before?.Invoke(request);
            return Answer?.Invoke(request) is { } answer ? Task.FromResult(answer) : base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>What a service logged, by its message.</summary>
    private sealed class Lines<T> : ILogger<T>
    {
        private readonly List<string> _lines = [];

        public bool Has(string text)
        {
            lock (_lines) return _lines.Any(l => l.Contains(text, StringComparison.Ordinal));
        }

        public int Count(string text)
        {
            lock (_lines) return _lines.Count(l => l.Contains(text, StringComparison.Ordinal));
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add($"{logLevel}: {formatter(state, exception)}");
        }
    }

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Db _db;
    private readonly FakeClock _clock = new();
    private readonly FakeEngine _engine;
    private readonly LanAddressTests.Lan _lan;
    private readonly Failing _api;
    private readonly AuditLog _audit = new();
    private readonly GitberthOptions _options = new() { DataDir = Path.GetTempPath(), RunningInContainer = true };

    public NetworkFailuresTests()
    {
        _connection.Open();
        _db = new Db(new DbContextOptionsBuilder<GitberthDb>().UseSqlite(_connection).Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.Apps.Add(new AppDefinition { Name = "Kanban", Slug = "kanban", Owner = "acme", Repo = "kanban" });
            db.SaveChanges();
        }
        (_engine, _lan) = LanAddressTests.NewLan(_clock);
        _api = new Failing(_lan);
        // A network of the owner's, besides CT 101's.
        var media = (JsonObject)_engine.Networks.OfType<JsonObject>().Single(n => (string)n["Name"]! == "gitberth").DeepClone();
        media["Name"] = "media";
        media["Id"] = "media" + new string('0', 59);
        media["Labels"] = new JsonObject();
        _engine.Networks.Add(media);
    }

    public void Dispose()
    {
        _api.Dispose();
        _audit.Dispose();
        _connection.Dispose();
    }

    private DockerApi Api() => new("unix:///var/run/docker.sock", _api);

    private NetworkService Networks() => new(TestEngines.Home(api: Api()), _db, _options, audit: _audit);

    private HostHelpers Helpers(ILogger<HostHelpers>? log = null) =>
        new(TestEngines.Home(recreate: _engine), _options, log ?? NullLogger<HostHelpers>.Instance) { InContainer = true, Image = "gitberth:local" };

    private LanAddresses Addresses(NetworkService networks, ILogger<LanAddresses>? log = null) =>
        new(Settings(),
            new HostScanner(TestEngines.Home(cli: new DockerCli(_options)), _options, NullLogger<HostScanner>.Instance)
            {
                InContainer = false, OnLinux = true, ReadFile = path => DockerFixtures.ProcFiles().GetValueOrDefault(path),
            },
            TestEngines.Home(api: Api(), recreate: _engine), Helpers(), networks, _db, log ?? NullLogger<LanAddresses>.Instance);

    private SettingsService Settings() => new(_db, new SecretProtector(new EphemeralDataProtectionProvider()));

    private static HttpResponseMessage Refused(string message) =>
        new(HttpStatusCode.InternalServerError) { Content = new StringContent($$"""{"message":"{{message}}"}""", Encoding.UTF8, "application/json") };

    private static bool Is(HttpRequestMessage r, HttpMethod method, string pathEnd) =>
        r.Method == method && r.RequestUri!.AbsolutePath.EndsWith(pathEnd, StringComparison.Ordinal);

    private void Sql(string sql)
    {
        using var db = _db.CreateDbContext();
        db.Database.ExecuteSqlRaw(sql);
    }

    private string Table<T>()
    {
        using var db = _db.CreateDbContext();
        return db.Model.FindEntityType(typeof(T))!.GetTableName()!;
    }

    private static uint Ip(string text) => LanAddresses.TryParse(text, out var ip) ? ip : throw new ArgumentException(text);

    [Fact]
    public async Task Joining_and_leaving_say_why_when_docker_refuses_or_cant_be_read_and_each_change_is_recorded()
    {
        var networks = Networks();
        var joined = await networks.JoinAsync("sample-index", "media");
        Assert.True(joined.Ok, joined.Error);
        Assert.Contains(_audit.Entries, e => (e.Action, e.Container, e.Outcome) == ("app.network.joined", "sample-index", AuditOutcome.Succeeded));
        Assert.Equal("sample-index is already on media.", (await networks.PlanJoinAsync("sample-index", "media")).Refusal);

        // Docker refuses the leave.
        _api.Answer = r => Is(r, HttpMethod.Post, "/networks/media/disconnect") ? Refused("container is restarting") : null;
        var refused = await networks.LeaveAsync("sample-index", "media");
        Assert.StartsWith("Couldn't leave media: ", refused.Error);
        Assert.Contains("container is restarting", refused.Error);

        // Docker can't be read.
        _api.Answer = r => Is(r, HttpMethod.Get, "/containers/sample-index/json") ? throw new HttpRequestException("Connection refused") : null;
        Assert.Equal("Couldn't read sample-index from Docker (Connection refused).", (await networks.PlanJoinAsync("sample-index", "media")).Refusal);
        Assert.Equal("Couldn't join media: Connection refused", (await networks.JoinAsync("sample-index", "media")).Error);
        Assert.Equal("Couldn't read sample-index from Docker (Connection refused).", (await networks.PlanLeaveAsync("sample-index", "media")).Refusal);
        Assert.Equal("Couldn't leave media: Connection refused", (await networks.LeaveAsync("sample-index", "media")).Error);

        // Who'd lose its name there can't be told while another member can't be read: the plan says nobody's known.
        _api.Answer = null;
        Assert.True((await networks.JoinAsync("gb-kanban", "media")).Ok);
        var kanban = _engine.Get("gb-kanban").Id;
        _api.Answer = r => Is(r, HttpMethod.Get, $"/containers/{kanban}/json") ? throw new HttpRequestException("Connection reset") : null;
        var plan = await networks.PlanLeaveAsync("sample-index", "media");
        Assert.Null(plan.Refusal);
        Assert.Null(plan.Users);
    }

    [Fact]
    public async Task A_change_stands_when_its_record_in_the_audit_log_cant_name_the_app()
    {
        var networks = Networks();
        // The apps go away while Docker joins it: the record can't be made, the join stands.
        _api.Before = r =>
        {
            if (Is(r, HttpMethod.Post, "/networks/media/connect")) Sql($"ALTER TABLE \"{Table<AppDefinition>()}\" RENAME TO AppsGone");
        };

        var joined = await networks.JoinAsync("sample-index", "media");

        Assert.True(joined.Ok, joined.Error);
        Assert.DoesNotContain(_audit.Entries, e => e.Action == "app.network.joined");
        Assert.True(_engine.Get("sample-index").Endpoints.ContainsKey("media"));
    }

    [Fact]
    public async Task An_own_address_change_docker_or_the_database_refuses_leaves_the_container_as_it_was()
    {
        var networks = Networks();
        var lan = Addresses(networks);
        Assert.True((await lan.TurnOnAsync("10.1.1.224/28")).Passed);
        // While on, a test runs on gitberth-lan itself.
        Assert.True((await lan.TestAsync("10.1.1.224/28")).Passed);
        Assert.Equal("sample-index has its own address 10.1.1.230 now.", (await networks.SetLanAddressAsync("sample-index", "10.1.1.230")).Done);
        Assert.Equal("sample-index has 10.1.1.230 already.", (await networks.SetLanAddressAsync("sample-index", "10.1.1.230")).Done);
        string? Address() => (string?)_engine.Get("sample-index").Endpoints[LanAddresses.Network]?["IPAMConfig"]?["IPv4Address"];

        // Docker won't take the old one away: nothing changes, and turning own addresses off says why.
        _api.Answer = r => Is(r, HttpMethod.Post, "/networks/gitberth-lan/disconnect") ? Refused("endpoint is in use") : null;
        Assert.StartsWith("Couldn't change sample-index's own address: ", (await networks.SetLanAddressAsync("sample-index", "10.1.1.231")).Error);
        Assert.StartsWith("Couldn't change sample-index's own address: ", await lan.TurnOffAsync());
        Assert.Equal("10.1.1.230", Address());

        // It takes the old one away but won't give the new one, nor the old one back: Docker has it off, kept as it was.
        _api.Answer = r => Is(r, HttpMethod.Post, "/networks/gitberth-lan/connect") ? Refused("Address already in use") : null;
        Assert.StartsWith("Couldn't give sample-index 10.1.1.232: ", (await networks.SetLanAddressAsync("sample-index", "10.1.1.232")).Error);
        Assert.Null(Address());
        _api.Answer = null;
        Assert.Equal("sample-index has its own address 10.1.1.230 now.", (await networks.SetLanAddressAsync("sample-index", "10.1.1.230")).Done);

        // The database won't forget it: it gets its address back.
        var kept = Table<KeptNetwork>();
        Sql($"CREATE TRIGGER keep_lan BEFORE DELETE ON \"{kept}\" BEGIN SELECT RAISE(ABORT, 'database is locked'); END");
        // In plain words, never SQLite's own ("SQLite Error 19: ..."): a refusal of a kind of its own (a trigger's) is the general one.
        Assert.Equal("Couldn't take sample-index's own address away: The database refused the change, so it wasn't saved. Gitberth's log says why.",
            (await networks.SetLanAddressAsync("sample-index", null)).Error);
        Assert.Equal("10.1.1.230", Address());
        Sql("DROP TRIGGER keep_lan");

        // Nor write the new one down: the new one goes and the old one comes back.
        Sql($"CREATE TRIGGER keep_lan BEFORE UPDATE ON \"{kept}\" BEGIN SELECT RAISE(ABORT, 'database is locked'); END");
        Sql($"CREATE TRIGGER keep_lan_new BEFORE INSERT ON \"{kept}\" BEGIN SELECT RAISE(ABORT, 'database is locked'); END");
        Assert.Equal("Couldn't give sample-index 10.1.1.233: The database refused the change, so it wasn't saved. Gitberth's log says why.",
            (await networks.SetLanAddressAsync("sample-index", "10.1.1.233")).Error);
        Assert.Equal("10.1.1.230", Address());
        Sql("DROP TRIGGER keep_lan");
        Sql("DROP TRIGGER keep_lan_new");
    }

    [Fact]
    public async Task Own_addresses_say_when_the_block_is_unknown_full_or_docker_cant_be_read_and_when_its_network_wont_go()
    {
        var networks = Networks();
        var log = new Lines<LanAddresses>();
        var lan = Addresses(networks, log);

        // A test that fails, whose network Docker won't remove: it's said, and the network stays.
        _lan.Devices["10.1.1.230"] = [80];
        _engine.Fail = (call, _) => call == "remove-network" ? new EngineException(500, "network gitberth-lan has active endpoints") : null;
        Assert.False((await lan.TurnOnAsync("10.1.1.224/28")).Passed);
        Assert.True(log.Has("Couldn't remove gitberth-lan after its test failed: network gitberth-lan has active endpoints"));
        _engine.Fail = null;
        await _engine.RemoveNetworkAsync(LanAddresses.Network, default);
        _lan.Devices.Clear();
        Assert.True((await lan.TurnOnAsync("10.1.1.224/28")).Passed);

        // A saved block that isn't one.
        var settings = Settings();
        await settings.SetAsync(SettingKeys.OwnLanBlock, "the top of the LAN");
        Assert.Equal("Docker doesn't say which block gitberth-lan has. Turn own LAN addresses off and on again.", (await lan.GiveAsync("gb-kanban", null)).Error);
        await settings.SetAsync(SettingKeys.OwnLanBlock, "10.1.1.224/28");

        // Every address of the block answers.
        for (var i = 224; i < 240; i++) _lan.Devices[$"10.1.1.{i}"] = [80];
        Assert.Equal("Every address of 10.1.1.224/28 is taken, or a device answers there.", (await lan.GiveAsync("gb-kanban", null)).Error);
        _lan.Devices.Clear();

        // Docker can't be read.
        _api.Answer = r => Is(r, HttpMethod.Get, "/networks/gitberth-lan") ? throw new HttpRequestException("Connection refused") : null;
        Assert.Equal("Couldn't give gb-kanban its own address: Connection refused", (await lan.GiveAsync("gb-kanban", null)).Error);
        _api.Answer = null;

        // Turned off, but Docker won't remove the network.
        _engine.Fail = (call, _) => call == "remove-network" ? new EngineException(500, "network gitberth-lan has active endpoints") : null;
        Assert.Equal("Docker didn't remove gitberth-lan: network gitberth-lan has active endpoints", await lan.TurnOffAsync());

        // A network smaller than a /28 shows itself as the example.
        Assert.Equal("10.1.1.0/29", LanAddresses.Example(new LanSubnet("eth0", Ip("10.1.1.0"), 29, Ip("10.1.1.1"), Ip("10.1.1.2"))));
    }

    [Fact]
    public async Task The_keeper_says_a_rejoin_docker_refuses_once_and_goes_on_past_a_container_it_cant_read()
    {
        var networks = Networks();
        await using (var db = _db.CreateDbContext())
        {
            db.KeptNetworks.Add(new KeptNetwork { ContainerName = "sample-index", Network = "media" });
            await db.SaveChangesAsync();
        }
        var api = Api();
        var events = new ContainerEventWatcher(TestEngines.Home(api: api), new StatsStore(_options), NullLogger<ContainerEventWatcher>.Instance);
        var locks = new ContainerLocks();
        var log = new Lines<NetworkKeeper>();
        var keeper = new NetworkKeeper(networks, TestEngines.Home(api: api), events, locks, _db, log) { BusyPoll = TimeSpan.FromMilliseconds(10) };

        // Docker refuses the join: said once as a warning, then quietly.
        _api.Answer = r => Is(r, HttpMethod.Post, "/networks/media/connect") ? Refused("network media is being removed") : null;
        var first = Assert.Single(await keeper.KeepAsync("sample-index", default));
        Assert.StartsWith("Couldn't join sample-index to media again: ", first.Error);
        Assert.Single(await keeper.KeepAsync("sample-index", default));
        Assert.Equal((1, 1), (log.Count("Warning: Couldn't join sample-index"), log.Count("Debug: Couldn't join sample-index")));

        // A container that can't be read is passed by, at startup and when it starts.
        _api.Answer = r => Is(r, HttpMethod.Get, "/containers/sample-index/json") ? throw new HttpRequestException("Connection reset") : null;
        await keeper.ReconcileAsync();
        Assert.Equal(1, log.Count("Joining sample-index to its kept networks again failed"));

        using var stopping = new CancellationTokenSource();
        await keeper.StartAsync(stopping.Token);
        // Its loop runs on its own: it listens for starts once it's under way.
        var started = typeof(ContainerEventWatcher).GetField(nameof(ContainerEventWatcher.Started), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await Eventually.UntilAsync(() => started.GetValue(events) is not null, "the keeper listens for starts");
        var id = _engine.Get("sample-index").Id;
        events.Heard(new ContainerEvent(DateTime.UtcNow, id, "sample-index", "start"), DateTime.UtcNow);
        await Eventually.UntilAsync(() => log.Count("Joining sample-index to its kept networks again failed") == 2, "the start's look fails and is said");

        // One that waits for Gitberth's own change of it when Gitberth stops: it just ends.
        _api.Answer = null;
        var looking = (ConcurrentDictionary<string, byte>)typeof(NetworkKeeper).GetField("_looking", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(keeper)!;
        await Eventually.UntilAsync(() => looking.IsEmpty, "the failed look is over");
        using (await locks.TryAcquireAsync("sample-index"))
        {
            events.Heard(new ContainerEvent(DateTime.UtcNow.AddSeconds(1), id, "sample-index", "start"), DateTime.UtcNow);
            await Eventually.UntilAsync(() => !looking.IsEmpty, "the start is looked at");
            await keeper.StopAsync(default);
            await Eventually.UntilAsync(() => looking.IsEmpty, "the look ends with Gitberth");
        }
        Assert.Equal(2, log.Count("Joining sample-index to its kept networks again failed"));
    }

    [Fact]
    public async Task A_timed_look_that_fails_is_logged_and_the_keeper_goes_on_until_gitberth_stops()
    {
        var api = Api();
        var log = new Lines<NetworkKeeper>();
        var keeper = new NetworkKeeper(Networks(), TestEngines.Home(api: api), new ContainerEventWatcher(TestEngines.Home(api: api), new StatsStore(_options), NullLogger<ContainerEventWatcher>.Instance),
            new ContainerLocks(), _db, log) { LookEvery = TimeSpan.FromMilliseconds(20) };
        // What it keeps can't be read.
        Sql($"DROP TABLE \"{Table<KeptNetwork>()}\"");

        await keeper.StartAsync(default);
        await Eventually.UntilAsync(() => log.Has("Checking the networks Gitberth keeps containers on failed"), "the failed look is logged");
        await keeper.StopAsync(default);
        Assert.True(keeper.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Helpers_docker_refuses_say_why_and_what_they_leave_goes_at_the_next_start()
    {
        var log = new Lines<HostHelpers>();
        // Without Gitberth's image there's no probe.
        Assert.Null(await new HostHelpers(TestEngines.Home(recreate: _engine), _options, log) { InContainer = true }.ProbeAsync([new ProbePort("", 8080, "tcp")], default));
        Assert.True(log.Has("Couldn't probe host ports: Gitberth couldn't find its own container's image"));

        // A lan-check on a network of its own: Docker won't make the network (nothing to remove), or won't make the helper
        // and then won't remove the network.
        var helpers = Helpers(log);
        var subnet = new LanSubnet("eth0", Ip("10.1.1.0"), 24, Ip("10.1.1.1"), Ip("10.1.1.80"));
        var check = new LanCheck(null, "10.1.1.239", LanAddresses.NetworkBody(null, subnet, "10.1.1.239/32", new Dictionary<string, string>()), "10.1.1.1", [80], ["10.1.1.230"]);
        _engine.Fail = (call, _) => call == "create-network" ? new EngineException(500, "ipvlan isn't supported here") : null;
        Assert.Equal("ipvlan isn't supported here", (await helpers.LanCheckAsync(check, default)).Error);
        _engine.Fail = (call, _) => call is "create" or "remove-network" ? new EngineException(500, "no space left on device") : null;
        Assert.Equal("no space left on device", (await helpers.LanCheckAsync(check, default)).Error);
        Assert.True(log.Has("it goes at the next start"));
        _engine.Fail = null;

        // Outside a container Gitberth connects itself: a name nobody knows can't be told, and a connect nobody answers is no.
        var outside = new HostHelpers(TestEngines.Home(recreate: _engine), _options, log) { InContainer = false };
        var unknown = await outside.ConnectAsync("gb-nope.invalid", 80, default);
        Assert.False(unknown.Answered);
        Assert.NotNull(unknown.Error);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(0);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, port);
        await Eventually.UntilAsync(listener.Pending, "the first connection waits to be accepted");
        Assert.Equal(ConnectResult.No, await outside.ConnectAsync("127.0.0.1", port, default));

        // Leftovers of a restart: a probe and a lan-check's network, which Docker won't remove now.
        using var rig = new AppsRig();
        rig.Engine.AddLike("sample-index", "gitberth-helper-probe-old", new Dictionary<string, string> { [HostScanHelper.Label] = HostScanHelper.ProbeKind });
        rig.Engine.Networks.Add(new JsonObject
        {
            ["Name"] = "gitberth-helper-lan-check-old", ["Id"] = new string('c', 64), ["Created"] = "2026-11-01T00:00:00Z", ["Driver"] = "ipvlan",
            ["Labels"] = new JsonObject { [HostScanHelper.Label] = HostScanHelper.LanCheckKind },
        });
        var leftovers = new Lines<HostHelpers>();
        await new HostHelpers(TestEngines.Home(recreate: new DockerEngine(rig.Api)), rig.Options, leftovers).RemoveLeftoversAsync(default);
        Assert.True(leftovers.Has("Removing 1 helper container(s) left behind"));
        Assert.True(leftovers.Has("Couldn't remove helper container"));
        Assert.True(leftovers.Has("Removing 1 helper network(s) left behind"));
        Assert.True(leftovers.Has("Couldn't remove the helper network"));
    }
}
