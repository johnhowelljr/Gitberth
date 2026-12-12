using System.Net;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Health;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The stats of another engine's containers (a Proxmox server's), read by the one sampler every page gets them from:
/// each running one's CPU, memory and network through its own engine, every round, under its app's key and apart from
/// this host's containers; saved and restored with the rest, until its server is removed or moved to another address; and
/// a server that's slow or down keeps its last readings and says why, without holding up this host's round or another
/// server's.
/// </summary>
public sealed class EngineStatsTests
{
    private static ContainerStatsCollector Collector(AppsRig rig, IEngines engines) =>
        new(engines, rig.Health, rig.Store, rig.Events, NullLogger<ContainerStatsCollector>.Instance);

    private static (ProxmoxStandIn Server, ProxmoxStandIn.Guest Shop, ProxmoxStandIn.Guest Db) Server()
    {
        var server = new ProxmoxStandIn();
        var shop = server.App(101, "shop");
        var db = server.System(102, "postgres");
        server.App(103, "cache", running: false);
        return (server, shop, db);
    }

    // The next round, five seconds on by the server's clock, the containers five seconds older.
    private static async Task NextRoundAsync(ContainerStatsCollector stats, HeldClock clock, params ProxmoxStandIn.Guest[] running)
    {
        clock.Advance(TimeSpan.FromSeconds(5));
        foreach (var g in running) g.Uptime += 5;
        await stats.SampleEnginesAsync(default);
    }

    [Fact]
    public async Task A_servers_running_containers_are_read_each_round_under_their_keys_apart_from_this_hosts()
    {
        using var rig = new AppsRig();
        var clock = new HeldClock();
        var (server, shop, db) = Server();
        using var engine = server.Engine(clock);
        var stats = Collector(rig, new EngineSet(rig.Home, engine));

        await stats.SampleEnginesAsync(default);
        await NextRoundAsync(stats, clock, shop, db);

        var readings = Assert.Single(stats.Current.Engines);
        Assert.Equal(("pve-1", "Rack", EngineKind.ProxmoxLxc, (string?)null), (readings.EngineId, readings.Name, readings.Kind, readings.Error));
        Assert.NotNull(readings.SampledAt);
        // The running ones; a stopped one with nothing to show yet isn't charted.
        Assert.Equal(["pve-1~postgres", "pve-1~shop"], readings.Containers.Select(c => c.Name).Order(StringComparer.Ordinal));
        var s = readings.Containers.Single(c => c.Name == "pve-1~shop");
        Assert.Equal((41_943_040UL, 536_870_912UL, true, (string?)null), (s.MemoryBytes, s.MemoryLimit, s.Gathered, s.AppSlug));
        // A quarter of its one CPU; a quarter of postgres's two is half a core.
        Assert.Equal(25, Assert.Single(s.Recent).Cpu, 3);
        Assert.Equal(50, Assert.Single(readings.Containers.Single(c => c.Name == "pve-1~postgres").Recent).Cpu, 3);
        Assert.Equal(0, Assert.Single(s.Recent).RxRate);

        // Never among this host's containers, which the host's figures and the alerts go by; found by its key.
        Assert.Empty(stats.Current.Containers);
        Assert.Same(s, stats.Current.Find("pve-1~shop"));
        Assert.Null(stats.Current.Find("shop"));
        // The app page's charts: the sampler's hour, and the saved readings under its key.
        Assert.Single((await stats.RangeAsync(Gitberth.Health.ChartRange.Hour, "pve-1~shop"))["pve-1~shop"]);
        Assert.Contains("pve-1~shop", (await rig.Store.LoadPointsAsync(DateTime.UtcNow.AddHours(-1))).Keys);
        // Nothing on the server changed: one list a round, and its readings from it.
        Assert.DoesNotContain(server.Calls, c => !c.StartsWith("GET ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Readings_under_a_name_never_run_on_into_another_container_that_takes_that_name()
    {
        using var rig = new AppsRig();
        var clock = new HeldClock();
        var (server, shop, db) = Server();
        using var engine = server.Engine(clock);
        var stats = Collector(rig, new EngineSet(rig.Home, engine));
        await stats.SampleEnginesAsync(default);
        await NextRoundAsync(stats, clock, shop, db);
        Assert.Single(stats.Current.Find("pve-1~shop")!.Recent);

        // Another container with its host name takes the name "shop" (the first one went): its readings start afresh.
        server.Guests.Remove(101);
        var other = server.App(104, "shop");
        await NextRoundAsync(stats, clock, other, db);

        Assert.Empty(stats.Current.Find("pve-1~shop")!.Recent);
        await NextRoundAsync(stats, clock, other, db);
        Assert.Single(stats.Current.Find("pve-1~shop")!.Recent);
    }

    [Fact]
    public async Task A_server_that_cant_be_read_says_why_and_neither_another_server_nor_this_hosts_round_waits_for_it()
    {
        using var rig = new AppsRig();
        rig.Engine.Info = """{"Name":"ct101","NCPU":6,"MemTotal":17179869184,"ServerVersion":"29.0.0"}""";
        var clock = new HeldClock();
        var (server, shop, db) = Server();
        using var engine = server.Engine(clock);
        var broken = new ProxmoxStandIn();
        broken.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "pveproxy is restarting")
            : null;
        using var down = broken.Engine(clock, id: "pve-2");
        var stats = Collector(rig, new EngineSet(rig.Home, engine, down));
        stats.EngineWait = TimeSpan.FromMilliseconds(400);

        await stats.SampleEnginesAsync(default);
        await NextRoundAsync(stats, clock, shop, db);

        var ok = stats.Current.Engines.Single(e => e.EngineId == "pve-1");
        var bad = stats.Current.Engines.Single(e => e.EngineId == "pve-2");
        Assert.Null(ok.Error);
        Assert.Equal(2, ok.Containers.Count);
        Assert.Contains("pveproxy is restarting", bad.Error);
        Assert.Empty(bad.Containers);
        Assert.Null(bad.SampledAt);

        // Slow now: this host's round goes on meanwhile; past its time, its last readings stay and it says so.
        var held = new SemaphoreSlim(0);
        server.Answer = (_, call) =>
        {
            if (call.StartsWith("GET cluster/resources", StringComparison.Ordinal)) held.Wait(TimeSpan.FromSeconds(20));
            return null;
        };
        stats.EngineWait = TimeSpan.FromSeconds(3);
        clock.Advance(TimeSpan.FromSeconds(5));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var round = stats.SampleEnginesAsync(default);
        await stats.SampleAsync(default);
        Assert.False(round.IsCompleted, "the servers' round ended before this host's");
        Assert.Contains(stats.Current.Containers, c => c.Name == "gb-orb");
        await round;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"the round took {watch.Elapsed}");
        var slow = stats.Current.Engines.Single(e => e.EngineId == "pve-1");
        Assert.Equal("Rack didn't answer within 3 seconds.", slow.Error);
        Assert.Equal(ok.Containers.Select(c => c.Name), slow.Containers.Select(c => c.Name));
        // This host's round published its own containers along with the servers' last.
        Assert.Contains(stats.Current.Containers, c => c.Name == "gb-orb");
        Assert.DoesNotContain(stats.Current.Containers, c => c.Name.Contains('~'));
        held.Release(20);
    }

    [Fact]
    public async Task A_servers_readings_are_restored_after_a_restart_and_go_when_the_server_does()
    {
        using var rig = new AppsRig();
        var clock = new HeldClock();
        var (server, shop, db) = Server();
        using var engine = server.Engine(clock);
        var engines = new EngineSet(rig.Home, engine);
        var stats = Collector(rig, engines);
        await stats.SampleEnginesAsync(default);
        await NextRoundAsync(stats, clock, shop, db);

        // Gitberth starts again: the saved readings are the server's again, and this host's are its own; one under a key
        // that names no engine is no one's.
        var point = new StatsPoint(DateTime.UtcNow.AddSeconds(-5), 3, 1, 1, 1 << 20);
        await rig.Store.AddPointsAsync([("gb-orb", point), ("~nobody", point)]);
        var again = Collector(rig, engines);
        await again.RestoreAsync(default);
        await again.SampleEnginesAsync(default);
        Assert.Single(again.Current.Find("pve-1~shop")!.Recent);
        Assert.Empty(again.Current.Containers);
        rig.Engine.Info = """{"Name":"ct101","NCPU":6,"MemTotal":17179869184,"ServerVersion":"29.0.0"}""";
        await again.SampleAsync(default);
        Assert.Contains(point, again.Current.Containers.Single(c => c.Name == "gb-orb").Recent);
        Assert.DoesNotContain(again.Current.Containers.Concat(again.Current.Engines.SelectMany(e => e.Containers)), c => c.Name == "~nobody");
        // A stopped container with readings stays charted until they age out.
        shop.Status = "stopped";
        await NextRoundAsync(again, clock);
        var stopped = again.Current.Find("pve-1~shop")!;
        Assert.Equal(("exited", (ulong?)null), (stopped.State, stopped.MemoryBytes));
        Assert.Single(stopped.Recent);

        // The server removed in Settings: its readings go.
        engines.Set();
        await again.SampleEnginesAsync(default);
        Assert.Empty(again.Current.Engines);
        await again.SampleEnginesAsync(default);
        Assert.Empty(again.Current.Engines);

        // No engines at all (this host's alone): nothing to read.
        var plain = new ContainerStatsCollector(rig.Engines, rig.Health, rig.Store, rig.Events, NullLogger<ContainerStatsCollector>.Instance);
        await plain.SampleEnginesAsync(default);
        Assert.Empty(plain.Current.Engines);
    }

    // What stats.db keeps of an engine's containers (pve-1~…): its readings, and its 5-minute and hourly roll-ups.
    private static async Task<List<string>> SavedAsync(AppsRig rig, string engineId)
    {
        var since = DateTime.UtcNow.AddDays(-1);
        var saved = (await rig.Store.LoadPointsAsync(since)).Keys.Select(k => $"points {k}")
            .Concat((await rig.Store.LoadRolledAsync(hourly: false, since)).Keys.Select(k => $"5m {k}"))
            .Concat((await rig.Store.LoadRolledAsync(hourly: true, since)).Keys.Select(k => $"1h {k}"));
        return [.. saved.Where(s => s.Split(' ')[1].StartsWith(engineId + EngineKeys.Separator, StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
    }

    // The server's engine as the registry makes it again after an edit in Settings: at another address, or under another name.
    private static Gitberth.Engines.Proxmox.ProxmoxEngine Edited(ProxmoxStandIn server, HeldClock clock, string address = ProxmoxStandIn.Address, string name = "Rack")
    {
        var row = ProxmoxStandIn.Row(name: name);
        row.Address = address;
        return new Gitberth.Engines.Proxmox.ProxmoxEngine(Gitberth.Engines.Proxmox.ProxmoxServer.Of(row), server.Api()) { Time = clock };
    }

    [Fact]
    public async Task A_server_removed_or_moved_to_another_address_takes_its_readings_with_it_and_its_id_starts_afresh()
    {
        using var rig = new AppsRig();
        var clock = new HeldClock();
        var (server, shop, db) = Server();
        using var engine = server.Engine(clock);
        var engines = new EngineSet(rig.Home, engine);
        var stats = Collector(rig, engines);
        await stats.SampleEnginesAsync(default);
        await NextRoundAsync(stats, clock, shop, db);
        // Its readings, and the longer charts' roll-ups of them (which this host's rounds make).
        await rig.Store.RollUpAsync(DateTime.UtcNow.AddHours(2));
        string[] all = ["1h pve-1~postgres", "1h pve-1~shop", "5m pve-1~postgres", "5m pve-1~shop", "points pve-1~postgres", "points pve-1~shop"];
        Assert.Equal(all, await SavedAsync(rig, "pve-1"));

        // Renamed in Settings (a new engine, at the same address): what was read of it carries on.
        using var renamed = Edited(server, clock, name: "Rack 2");
        engines.Set(renamed);
        await NextRoundAsync(stats, clock, shop, db);
        Assert.NotEmpty(stats.Current.Find("pve-1~shop")!.Recent);
        Assert.Equal(all, await SavedAsync(rig, "pve-1"));

        // Pointed at another machine (another address, the same ID): nothing read at the old one carries on, on disk either.
        using var moved = Edited(server, clock, address: "pve-b.test:8006");
        engines.Set(moved);
        await NextRoundAsync(stats, clock, shop, db);
        Assert.Empty(stats.Current.Find("pve-1~shop")!.Recent);
        Assert.Empty(await SavedAsync(rig, "pve-1"));

        // Read there a while, then removed: its readings go, and another server added next (which takes the ID pve-1 again)
        // shows none of them for its own shop, after a restart of Gitberth too.
        await NextRoundAsync(stats, clock, shop, db);
        Assert.NotEmpty(await SavedAsync(rig, "pve-1"));
        engines.Set();
        await stats.SampleEnginesAsync(default);
        Assert.Empty(await SavedAsync(rig, "pve-1"));
        var another = new ProxmoxStandIn();
        var theirs = another.App(101, "shop");
        using var added = another.Engine(clock);
        engines.Set(added);
        await stats.SampleEnginesAsync(default);
        Assert.Empty(stats.Current.Find("pve-1~shop")!.Recent);
        var again = Collector(rig, engines);
        await again.RestoreAsync(default);
        await again.SampleEnginesAsync(default);
        Assert.Empty(again.Current.Find("pve-1~shop")!.Recent);
        Assert.Empty((await again.RangeAsync(Gitberth.Health.ChartRange.Day, "pve-1~shop")).GetValueOrDefault("pve-1~shop") ?? []);
        // Its own readings are kept as ever.
        await NextRoundAsync(again, clock, theirs);
        Assert.Single(again.Current.Find("pve-1~shop")!.Recent);
    }

    [Fact]
    public async Task Running_it_reads_the_servers_in_a_round_of_their_own_beside_this_hosts()
    {
        using var rig = new AppsRig();
        rig.Engine.Info = """{"Name":"ct101","NCPU":6,"MemTotal":17179869184,"ServerVersion":"29.0.0"}""";
        var (server, _, _) = Server();
        using var engine = server.Engine();
        // Its first round finds the engines can't be read (said, and the next round goes on).
        var stats = Collector(rig, new Flaky(new EngineSet(rig.Home, engine)));

        await stats.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAsync(() => stats.Current.Engines.Count == 1 && stats.Current.Containers.Count > 0, "both rounds");
        }
        finally
        {
            await stats.StopAsync(CancellationToken.None);
        }

        Assert.Equal(2, stats.Current.Engines.Single().Containers.Count);
        Assert.Contains(stats.Current.Containers, c => c.Name == "gb-orb");
    }

    [Fact]
    public async Task A_reading_that_fails_or_runs_out_of_time_waits_for_the_next_round()
    {
        using var rig = new AppsRig();
        var clock = new HeldClock();
        var (server, shop, db) = Server();
        using var inner = server.Engine(clock);
        // Its stats: shop's fails, postgres's never comes.
        var shopId = (await inner.Api.ListAllAsync()).Single(c => c.Name == "shop").Id;
        var api = StatsOf.Wrap(inner.Api, (id, ct) => id == shopId
            ? Task.FromException<StatsReading>(new InvalidOperationException("gone meanwhile"))
            : Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => new StatsReading(0, 0, 0, null), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default));
        var stats = Collector(rig, new EngineSet(rig.Home, new Wrapped(inner, api)));
        stats.EngineWait = TimeSpan.FromMilliseconds(500);

        await stats.SampleEnginesAsync(default);

        var readings = stats.Current.Engines.Single();
        Assert.Null(readings.Error);
        // Listed, but without a reading yet: no memory, no points.
        Assert.All(readings.Containers, c => Assert.Equal(((ulong?)null, 0), (c.MemoryBytes, c.Recent.Count)));
        Assert.Equal(2, readings.Containers.Count);
    }

    [Fact]
    public async Task Readings_that_cant_be_saved_are_still_shown()
    {
        using var rig = new AppsRig();
        var clock = new HeldClock();
        var (server, shop, db) = Server();
        using var engine = server.Engine(clock);
        // Where the readings would be saved is taken by a folder.
        var options = new GitberthOptions { DataDir = Path.Combine(rig.Options.DataDir, "broken") };
        Directory.CreateDirectory(Path.Combine(options.DataDir, "stats.db"));
        var engines = new EngineSet(rig.Home, engine);
        var stats = new ContainerStatsCollector(engines, rig.Health, new StatsStore(options), rig.Events, NullLogger<ContainerStatsCollector>.Instance);

        await stats.SampleEnginesAsync(default);
        await NextRoundAsync(stats, clock, shop, db);

        Assert.Single(stats.Current.Find("pve-1~shop")!.Recent);
        // Removed in Settings: its readings go from the page even when stats.db can't be written.
        engines.Set();
        await stats.SampleEnginesAsync(default);
        Assert.Empty(stats.Current.Engines);
    }

    /// <summary>Engines whose first read fails, as a registry that's being read again might.</summary>
    private sealed class Flaky(IEngines inner) : IEngines
    {
        private int _reads;
        public HomeEngine Home => inner.Home;
        public IReadOnlyList<IEngine> All => Interlocked.Increment(ref _reads) == 1 ? throw new InvalidOperationException("Not read yet.") : inner.All;
        public IEngine? Get(string id) => inner.Get(id);
        public IEngine For(Gitberth.Data.AppDefinition app) => inner.For(app);
        public event Action? Changed { add { } remove { } }
    }

    /// <summary>An engine as another one is, but with its own API face (a test's stats).</summary>
    private sealed class Wrapped(IEngine inner, IDockerApi api) : IEngine
    {
        public string Id => inner.Id;
        public string Name => inner.Name;
        public EngineKind Kind => inner.Kind;
        public EngineCan Can => inner.Can;
        public Task<EngineCan> ReadCanAsync(CancellationToken ct = default) => inner.ReadCanAsync(ct);
        public IDockerApi Api => api;
        public IDockerCli Cli => inner.Cli;
        public Gitberth.Network.IContainerEngine Recreate => inner.Recreate;
        public ContainerSnapshot Containers => inner.Containers;
        public string? Address => inner.Address;
        public string? ConsoleUrl(IReadOnlyDictionary<string, string> labels) => inner.ConsoleUrl(labels);
        public IReadOnlyList<EngineFact> Facts(System.Text.Json.Nodes.JsonObject inspect) => inner.Facts(inspect);
    }

    /// <summary>An engine's API face with its stats answered by the test, everything else by the engine.</summary>
    public class StatsOf : System.Reflection.DispatchProxy
    {
        private IDockerApi _inner = null!;
        private Func<string, CancellationToken, Task<StatsReading>> _stats = null!;

        public static IDockerApi Wrap(IDockerApi inner, Func<string, CancellationToken, Task<StatsReading>> stats)
        {
            var proxy = Create<IDockerApi, StatsOf>();
            var of = (StatsOf)(object)proxy;
            (of._inner, of._stats) = (inner, stats);
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IDockerApi.GetStatsAsync) ? _stats((string)args![0]!, (CancellationToken)args[1]!) : method.Invoke(_inner, args);
    }
}
