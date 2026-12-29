using System.Net;
using System.Reflection;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Notifications;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The Health page's collectors and alerts when something under them fails: stats.db that can't be read or written, Docker
/// refusing its list, its events or an image's inspect, a page that throws as it's told, a track that aged out, the
/// longer ranges; the event watcher's saved events, stream and handlers; and the health alerts when the settings, the
/// Activity tab, the app's row or the notice's link can't be had. The board's dismissal kept across a restart, too.
/// </summary>
public sealed class HealthLeftoversTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-health-left-" + Guid.NewGuid().ToString("N")[..8]);

    public HealthLeftoversTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private sealed class Engine(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/version") return Task.FromResult(EngineAnswers.Json("""{"ApiVersion":"1.47","Version":"28.0.0"}"""));
            Interlocked.Increment(ref Calls);
            return Task.FromResult(answer(request, path.StartsWith("/v1.", StringComparison.Ordinal) ? path[path.IndexOf('/', 1)..] : path));
        }
    }

    // stats.db can't be opened: a folder where it should be.
    private GitberthOptions Broken()
    {
        var dir = Path.Combine(_dir, "broken-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(dir, "stats.db"));
        return new GitberthOptions { DataDir = dir };
    }

    private GitberthOptions Working()
    {
        var dir = Path.Combine(_dir, "ok-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        return new GitberthOptions { DataDir = dir };
    }

    private static string Event(string action, string id, string name, long unix) =>
        "{\"Type\":\"container\",\"Action\":\"" + action + "\",\"Actor\":{\"ID\":\"" + id + "\",\"Attributes\":{\"name\":\"" + name + "\"}},\"time\":" + unix + "}";

    // ---- The board ----

    [Fact]
    public void A_dismissal_kept_across_a_restart_hides_the_item_once_its_set_with_that_stamp()
    {
        var board = new AttentionBoard();
        var item = new AttentionItem("backup:auto", "backup", AttentionLevel.Warn, "Backups fail", "The last one failed.", Dismiss: "run-7");
        Assert.Equal(item.GetHashCode(), (item with { }).GetHashCode());
        board.Set(item);
        var changed = 0;
        board.Changed += () => changed++;

        board.KeepDismissed("backup:auto", "run-7");

        Assert.True(board.IsDismissed("backup:auto"));
        Assert.Equal(1, changed);
    }

    // ---- The stats collector ----

    private static ContainerStatsCollector Stats(DockerApi docker, GitberthOptions options, HealthSettings? settings, ContainerEventWatcher? events = null,
        Microsoft.Extensions.Logging.ILogger<ContainerStatsCollector>? logger = null)
    {
        var store = new StatsStore(options);
        return new ContainerStatsCollector(TestEngines.Of(api: docker), settings!, store, events ?? new ContainerEventWatcher(TestEngines.Home(api: docker), store, NullLogger<ContainerEventWatcher>.Instance),
            logger ?? NullLogger<ContainerStatsCollector>.Instance);
    }

    private static HealthSettings Settings(ImageKit.Db db) => new(new SettingsService(db, ImageKit.Protector()));

    [Fact]
    public async Task Docker_refusing_the_list_keeps_the_last_readings_and_says_why_in_words()
    {
        using var db = new ImageKit.Db();
        var answer = (Func<HttpRequestMessage, string, HttpResponseMessage>)((_, _) => throw new HttpRequestException("no route", new TimeoutException("connect timed out")));
        var stats = Stats(new DockerApi("tcp://127.0.0.1:2375", new Engine((r, p) => answer(r, p))), Working(), Settings(db));
        var told = 0;
        stats.Updated += () => throw new InvalidOperationException("a page that's gone");
        stats.Updated += () => told++;

        await stats.SampleAsync(CancellationToken.None);
        Assert.Equal("Can't reach the Docker engine at tcp://127.0.0.1:2375: it didn't answer within 10 seconds.", stats.Current.Error);
        answer = (_, _) => throw new HttpRequestException("refused", new IOException("Connection refused"));
        await stats.SampleAsync(CancellationToken.None);
        Assert.EndsWith(": Connection refused", stats.Current.Error);
        Assert.Equal(2, told);
    }

    [Fact]
    public async Task Readings_that_cant_be_saved_or_read_back_are_said_and_the_charts_go_on()
    {
        using var db = new ImageKit.Db();
        var image = "sha256:" + new string('7', 64);
        var docker = new DockerApi("tcp://127.0.0.1:2375", new Engine((_, path) => path switch
        {
            "/info" => EngineAnswers.Json("""{"Name":"host","NCPU":2,"MemTotal":4294967296}"""),
            "/containers/json" => EngineAnswers.Json("[{\"Id\":\"" + new string('9', 64) + "\",\"Names\":[\"/whoami\"],\"Image\":\"" + image + "\",\"State\":\"running\",\"Status\":\"Up\",\"Labels\":{}}]"),
            _ when path.EndsWith("/stats", StringComparison.Ordinal) => EngineAnswers.Json(
                """{"read":"2026-11-28T12:00:00Z","cpu_stats":{"cpu_usage":{"total_usage":100},"system_cpu_usage":1000,"online_cpus":2},"precpu_stats":{},"memory_stats":{"usage":1048576,"limit":4294967296}}"""),
            // The image it was created with can't be read.
            _ => EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is busy"),
        }));
        var log = new LogLines<ContainerStatsCollector>();
        var stats = Stats(docker, Broken(), Settings(db), logger: log);

        await stats.SampleAsync(CancellationToken.None);
        await stats.SampleAsync(CancellationToken.None);

        Assert.Equal(image, Assert.Single(stats.Current.Containers).Image);
        Assert.True(log.Has("Couldn't read the image whoami was created with"));
        Assert.Single(log.All, l => l.Contains("Couldn't save readings", StringComparison.Ordinal));
        Assert.Empty(await stats.RangeAsync(ChartRange.Day));
        Assert.True(log.Has("Couldn't read the longer history from stats.db"));
        Assert.Equal(["whoami"], (await stats.RangeAsync(ChartRange.Hour)).Keys);
        Assert.Equal(["whoami"], (await stats.RangeAsync(ChartRange.SixHours, "whoami")).Keys);
    }

    [Fact]
    public async Task Ninety_days_are_drawn_as_three_hour_averages_of_the_hourly_readings()
    {
        using var db = new ImageKit.Db();
        var options = Working();
        var store = new StatsStore(options);
        var now = DateTime.UtcNow;
        var start = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddHours(-8);
        var points = new List<(string, StatsPoint)>();
        for (var t = start; t <= now; t = t.AddSeconds(30)) points.Add(("web", new StatsPoint(t, 10, null, null, 100e6)));
        await store.AddPointsAsync(points);
        await store.RollUpAsync(now);
        var stats = Stats(new DockerApi("tcp://127.0.0.1:2375", new Engine((_, _) => EngineAnswers.Json("[]"))), options, Settings(db));

        var quarter = (await stats.RangeAsync(ChartRange.Quarter))["web"];

        Assert.NotEmpty(quarter);
        Assert.All(quarter, p => Assert.Equal(10, p.Cpu, 3));
    }

    [Fact]
    public async Task Twelve_hours_are_drawn_as_the_five_minute_averages_of_the_last_twelve_hours()
    {
        using var db = new ImageKit.Db();
        var options = Working();
        var store = new StatsStore(options);
        var now = DateTime.UtcNow;
        var points = new List<(string, StatsPoint)>();
        for (var t = now.AddHours(-14); t <= now; t = t.AddSeconds(30)) points.Add(("web", new StatsPoint(t, 10, null, null, 100e6)));
        await store.AddPointsAsync(points);
        // Rolled up as time went by: one go reaches back 6 hours, as long as readings are kept.
        foreach (var hoursAgo in new[] { 9, 4, 0 }) await store.RollUpAsync(now.AddHours(-hoursAgo));
        var stats = Stats(new DockerApi("tcp://127.0.0.1:2375", new Engine((_, _) => EngineAnswers.Json("[]"))), options, Settings(db));

        var half = (await stats.RangeAsync(ChartRange.HalfDay, "web"))["web"];
        var day = (await stats.RangeAsync(ChartRange.Day, "web"))["web"];

        Assert.InRange(half.Count, 140, 145);
        Assert.All(half, p => Assert.True(p.Time >= now.AddHours(-12)));
        Assert.All(half, p => Assert.Equal(10, p.Cpu, 3));
        Assert.True(day.Count > half.Count);
    }

    [Fact]
    public async Task A_sample_that_fails_as_a_whole_is_said_and_the_next_one_is_still_taken()
    {
        var log = new LogLines<ContainerStatsCollector>();
        var listed = 0;
        var docker = new DockerApi("tcp://127.0.0.1:2375", new Engine((_, path) =>
        {
            if (path == "/containers/json") Interlocked.Increment(ref listed);
            return path == "/info" ? EngineAnswers.Json("""{"Name":"host","NCPU":2,"MemTotal":4294967296}""") : EngineAnswers.Json("[]");
        }));
        // No health settings: what the sample reads first after the list throws (the guard for anything unforeseen).
        var stats = Stats(docker, Broken(), settings: null, logger: log);

        await stats.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => log.Has("Reading container stats failed"), "the failed sample said");
        await stats.StopAsync(CancellationToken.None);

        Assert.True(log.Has("Couldn't read the saved readings, so the charts start empty"));
        Assert.True(listed >= 1);
    }

    [Fact]
    public async Task A_containers_track_is_forgotten_once_its_readings_aged_out()
    {
        using var db = new ImageKit.Db();
        var stats = Stats(new DockerApi("tcp://127.0.0.1:2375", new Engine((_, path) =>
            path == "/info" ? EngineAnswers.Json("""{"Name":"host","NCPU":2,"MemTotal":4294967296}""") : EngineAnswers.Json("[]"))), Working(), Settings(db));
        var tracks = (System.Collections.IDictionary)typeof(ContainerStatsCollector).GetField("_tracks", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(stats)!;
        var trackType = typeof(ContainerStatsCollector).GetNestedType("Track", BindingFlags.NonPublic)!;
        var old = Activator.CreateInstance(trackType)!;
        trackType.GetField("LastUp")!.SetValue(old, DateTime.UtcNow - ContainerStatsCollector.Kept - TimeSpan.FromMinutes(1));
        tracks["gone"] = old;

        await stats.SampleAsync(CancellationToken.None);

        Assert.False(tracks.Contains("gone"));
    }

    // ---- The event watcher ----

    [Fact]
    public async Task The_watcher_says_once_that_docker_refused_saves_what_it_can_and_follows_the_stream_again()
    {
        var calls = 0;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var docker = new DockerApi("tcp://127.0.0.1:2375", new Engine((_, _) => Interlocked.Increment(ref calls) switch
        {
            1 => EngineAnswers.Error(HttpStatusCode.InternalServerError, "the daemon is restarting"),
            2 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Event("start", "c0ffee", "web", now) + "\n") },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HeldStream()) },
        }));
        var log = new LogLines<ContainerEventWatcher>();
        // stats.db can't be read or written: the events are kept in memory all the same.
        var watcher = new ContainerEventWatcher(TestEngines.Home(api: docker), new StatsStore(Broken()), log) { RetryAfter = TimeSpan.FromMilliseconds(20) };
        var heard = new List<string>();
        watcher.Happened += _ => throw new InvalidOperationException("a page that's gone");
        watcher.Happened += e => { lock (heard) heard.Add(e.Name); };

        await watcher.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => Volatile.Read(ref calls) >= 3, "the stream followed again");
        await watcher.StopAsync(CancellationToken.None);

        Assert.True(log.Has("Couldn't read the saved container events"));
        Assert.Single(log.All, l => l.Contains("Following Docker's events stopped", StringComparison.Ordinal));
        Assert.True(log.Has("Couldn't save a container event"));
        Assert.True(log.Has("Handling an event of web failed"));
        Assert.Equal(["web"], heard);
        Assert.Equal(["web"], watcher.Events.Select(e => e.Name));
    }

    [Fact]
    public async Task A_stop_during_the_watchers_wait_before_the_next_try_ends_it()
    {
        var log = new LogLines<ContainerEventWatcher>();
        var watcher = new ContainerEventWatcher(TestEngines.Home(api: new DockerApi("tcp://127.0.0.1:2375", new Engine((_, _) => EngineAnswers.Error(HttpStatusCode.InternalServerError, "no")))),
            new StatsStore(Working()), log) { RetryAfter = TimeSpan.FromHours(1) };

        await watcher.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => log.Has("Following Docker's events stopped"), "the refusal said");
        var stopping = System.Diagnostics.Stopwatch.StartNew();
        await watcher.StopAsync(CancellationToken.None);
        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Events_too_old_to_show_are_forgotten_as_new_ones_come()
    {
        var watcher = new ContainerEventWatcher(TestEngines.Home(api: new DockerApi("tcp://127.0.0.1:2375", new Engine((_, _) => EngineAnswers.Json("[]")))), new StatsStore(Working()),
            NullLogger<ContainerEventWatcher>.Instance);
        var then = new DateTime(2026, 11, 28, 6, 0, 0, DateTimeKind.Utc);
        Assert.True(watcher.Remember(new ContainerEvent(then, "a", "web", "start"), then));

        var later = then + ContainerEventWatcher.Kept + TimeSpan.FromMinutes(5);
        Assert.True(watcher.Remember(new ContainerEvent(later, "a", "web", "die", ExitCode: 0), later));

        Assert.Equal(["die"], watcher.Events.Select(e => e.Action));
    }

    // A body that stays open until it's disposed: Docker's event stream with nothing happening.
    private sealed class HeldStream : Stream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await _closed.Task.WaitAsync(ct);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            _closed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    // ---- The alerts ----

    private sealed class FailingDb : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => throw new InvalidOperationException("the database can't be opened");
    }

    private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DockerHostInfo Host = new("host", 4, 8UL << 30, "29.0.0");

    private static HealthSnapshot Snapshot(DateTime now, params (string Name, double Cpu, ulong? Limit, double Memory)[] containers) => new(now, null, Host,
        [.. containers.Select(c => new ContainerHealth(c.Name, "nginx:1", "running", "Up", null, null, true, (ulong)c.Memory, c.Limit,
            [.. Enumerable.Range(0, 25).Select(i => new StatsPoint(now.AddSeconds(-120 + i * 5), c.Cpu, null, null, c.Memory))], [], [], []))]);

    private (ResourceAlerts Alerts, HealthRules Rules, LogLines<ResourceAlerts> Log) Alerts(AutoRig rig, SettingsService? settings = null,
        IDbContextFactory<GitberthDb>? activityDb = null, IDbContextFactory<GitberthDb>? appsDb = null, Notifier? notifier = null, ContainerStatsCollector? stats = null)
    {
        var options = new GitberthOptions { DataDir = rig.Host.Options.DataDir, DockerHost = "tcp://127.0.0.1:9" };
        var docker = new DockerApi(options);
        var store = new StatsStore(options);
        stats ??= new ContainerStatsCollector(TestEngines.Of(api: docker), new HealthSettings(rig.Settings), store,
            new ContainerEventWatcher(TestEngines.Home(api: docker), store, NullLogger<ContainerEventWatcher>.Instance), NullLogger<ContainerStatsCollector>.Instance);
        var rules = new HealthRules(rig.Settings, rig.Audit);
        var log = new LogLines<ResourceAlerts>();
        return (new ResourceAlerts(stats, rules, TestEngines.Home(api: docker), notifier ?? rig.Notifier, new ActivityLog(activityDb ?? rig.Host.Db, store), rig.Board,
            new ContainerTitles(rig.Settings), settings ?? rig.Settings, appsDb ?? rig.Host.Db, log), rules, log);
    }

    // A settings service over a database that isn't there.
    private SettingsService BrokenSettings() =>
        new(new LogsDb(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "missing", "x.db")};Mode=ReadOnly").Options),
            new SecretProtector(new EphemeralDataProtectionProvider()));

    private sealed class LogsDb(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    [Fact]
    public async Task A_memory_alert_of_an_apps_own_limit_is_told_even_when_its_activity_and_the_state_cant_be_written()
    {
        using var rig = new AutoRig();
        await rig.TellAsync();
        await using (var ctx = rig.Host.Db.CreateDbContext())
        {
            ctx.Apps.Add(new AppDefinition { Name = "Shop", Slug = "shop", Container = "web", Source = AppSource.Git });
            await ctx.SaveChangesAsync();
        }
        var (alerts, rules, log) = Alerts(rig, settings: BrokenSettings(), activityDb: new FailingDb());
        await rules.SaveAlertsAsync(new AlertRules { CpuPercent = 90, CpuMinutes = 1, MemoryPercent = 90, MemoryMinutes = 1 });

        // 500 MB of its own 512 MB limit.
        await alerts.LookAsync(Snapshot(T0, ("web", 5, 512UL << 20, 500.0 * (1 << 20))), default);

        var told = Assert.Single(rig.Notices());
        Assert.Equal((NotifyEvent.HighMemory, "Shop's memory is high"), (told.Event, told.Title));
        Assert.Contains("of its 512 MiB limit", told.Text);
        Assert.True(log.Has("Couldn't write web's health alert to its Activity"));
        Assert.True(log.Has("Couldn't keep what's alerting"));

        // Gone from the readings: what it had goes quietly.
        await alerts.LookAsync(Snapshot(T0.AddSeconds(5)), default);
        Assert.Empty(alerts.Alerting);
        Assert.Empty(rig.Notices());
    }

    [Fact]
    public async Task An_alert_whose_app_cant_be_found_names_the_container_and_a_failed_look_is_said_by_the_loop()
    {
        using var rig = new AutoRig();
        await rig.TellAsync();
        var (direct, rules, _) = Alerts(rig, appsDb: new FailingDb());
        await rules.SaveAlertsAsync(new AlertRules { CpuPercent = 90, CpuMinutes = 1, MemoryPercent = 90, MemoryMinutes = 1 });
        await direct.LookAsync(Snapshot(T0, ("web", 380, null, 100e6)), default);
        Assert.Equal("web's CPU is high", Assert.Single(rig.Notices()).Title);

        // The loop: a notice whose link can't be read fails the look, which is said, and the loop goes on.
        var broken = BrokenSettings();
        var notifier = new Notifier(new NotificationSettings(broken), new NotificationSender(new ImageKit.NoHttp(), null!), broken, NullLogger<Notifier>.Instance);
        var docker = new DockerApi(new GitberthOptions { DataDir = rig.Host.Options.DataDir, DockerHost = "tcp://127.0.0.1:9" });
        var store = new StatsStore(rig.Host.Options);
        var stats = new ContainerStatsCollector(TestEngines.Of(api: docker), new HealthSettings(rig.Settings), store, new ContainerEventWatcher(TestEngines.Home(api: docker), store, NullLogger<ContainerEventWatcher>.Instance),
            NullLogger<ContainerStatsCollector>.Instance);
        var (looped, loopRules, log) = Alerts(rig, notifier: notifier, stats: stats);
        typeof(ContainerStatsCollector).GetProperty(nameof(ContainerStatsCollector.Current))!.SetValue(stats, Snapshot(T0, ("api", 380, null, 100e6)));
        // What was alerting before the restart can't be read: it starts from nothing.
        await rig.Settings.SetAsync(ResourceAlerts.StateKey, "{not json");
        await looped.StartAsync(CancellationToken.None);
        await loopRules.SaveAlertsAsync(new AlertRules { CpuPercent = 90, CpuMinutes = 1, MemoryPercent = 90, MemoryMinutes = 1 });
        await Eventually.UntilAsync(() => log.Has("Looking at the health alerts failed"), "the failed look said");
        await looped.StopAsync(CancellationToken.None);
    }
}
