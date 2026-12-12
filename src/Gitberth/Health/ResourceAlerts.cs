using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Notifications;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Health;

/// <summary>
/// Health alerts (Settings › Health alerts, and each app's own on its Settings tab): an app whose CPU stays above its line
/// for its minutes (of its CPU limit, or of the host's CPUs when it has none), or its memory (of its memory limit, or of
/// the host's memory), is told once (HighCpu, HighMemory), written in its Activity and kept on the attention board; once
/// every reading of its window is back under the line, that's told too (ResourcesOk) and the item goes. Looked at after
/// each of the sampler's readings, from the last hour it holds. What's alerting is kept across restarts of Gitberth, so
/// a restart doesn't tell it again. It looks at this host's containers (<see cref="HealthSnapshot.Containers"/>, on
/// <paramref name="home"/>), and at Gitberth's own apps on servers (<paramref name="serverHealth"/> says which container each runs
/// in), from that server's readings (<see cref="HealthSnapshot.Engines"/>), against their own CPUs and memory, else the
/// server's: under their apps' keys (gb-&lt;slug&gt;), with the same rules, Activity, notifications and attention board. A
/// server's other containers (the owner's own) are never watched. While a server can't be read (the look at its apps'
/// health couldn't read it, or its readings couldn't be), its apps' alerts stay as they are: neither ended quietly, nor
/// told again once it's back, so a server that comes and goes doesn't repeat its notices.
/// </summary>
public sealed class ResourceAlerts(
    ContainerStatsCollector stats,
    HealthRules rules,
    Engines.HomeEngine home,
    Notifier notifier,
    ActivityLog activity,
    AttentionBoard board,
    ContainerTitles titles,
    SettingsService settings,
    IDbContextFactory<GitberthDb> dbFactory,
    ILogger<ResourceAlerts> logger,
    TimeProvider? time = null,
    Keeper.ServerHealth? serverHealth = null,
    Engines.IEngines? engines = null) : BackgroundService
{
    /// <summary>Its items on the attention board.</summary>
    public const string Source = "resources";

    /// <summary>What's alerting (container names and kinds), kept across restarts.</summary>
    public const string StateKey = "health.alerts.state";

    /// <summary>How long a minute of an alert's window lasts: a minute, but for the end-to-end rig's (TestTimings).</summary>
    internal TimeSpan MinuteLength { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a container's CPU limit is kept between reads while Docker's events aren't followed, and after a read that
    /// failed. While they are, it's kept until the container's own change: a limit changes in place (docker update, as
    /// Gitberth's settings do it), which Docker tells of, and a recreated container is a new one (<see cref="LimitKeptFollowed"/>).
    /// </summary>
    private static readonly TimeSpan LimitKept = TimeSpan.FromMinutes(10);

    /// <summary>The longest a CPU limit is kept while the events are followed: in case Docker dropped the one that changed it.</summary>
    private static readonly TimeSpan LimitKeptFollowed = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly IDockerApi _docker = home.Api;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    // CPU limits by container ID: read by the looking loop, dropped by Docker's events (ContainerSnapshot.Stale).
    private readonly ConcurrentDictionary<string, (double? Cores, DateTime At, bool Failed)> _limits = new(StringComparer.Ordinal);
    // Counts the drops: a limit read while one happened may be from before it, so it isn't kept.
    private long _drops;
    private Dictionary<string, HashSet<ResourceKind>> _alerting = new(StringComparer.Ordinal);

    /// <summary>What's high now, by container.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<ResourceKind>> Alerting =>
        _alerting.ToDictionary(a => a.Key, a => (IReadOnlySet<ResourceKind>)a.Value.ToHashSet(), StringComparer.Ordinal);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        stats.Updated += Wake;
        rules.Changed += Wake;
        _docker.Containers.Stale += Drop;
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        stats.Updated -= Wake;
        rules.Changed -= Wake;
        _docker.Containers.Stale -= Drop;
        return base.StopAsync(cancellationToken);
    }

    private void Wake() => _wake.Writer.TryWrite(true);

    // A container changed (by its ID), or any may have (null): its CPU limit is read again.
    private void Drop(string? id)
    {
        Interlocked.Increment(ref _drops);
        if (id is null) _limits.Clear();
        else _limits.TryRemove(id, out _);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var actor = Audit.AuditScope.Begin(Audit.AuditActor.System(Audit.AuditVia.Health));
        try
        {
            _alerting = ParseState(await settings.GetAsync(StateKey, stoppingToken));
            // What was high before the restart is on the board again at once, not only once something changes.
            if (_alerting.Count > 0) board.Replace(Source, await ItemsAsync(stoppingToken));
            await foreach (var _ in _wake.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await LookAsync(stats.Current, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Looking at the health alerts failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One look at the latest readings: alerts that start, alerts that end, and the attention board.</summary>
    internal async Task LookAsync(HealthSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.SampledAt is not { } now) return;
        var changed = false;
        var up = snapshot.Containers.Where(c => c.IsUp && c.Gathered).ToDictionary(c => c.Name, StringComparer.Ordinal);
        // Gitberth's apps on servers whose container runs, under their apps' keys, from their server's readings; and those
        // whose server can't be read now, which are neither up nor gone.
        var (onServers, unknown) = OnServers(snapshot);
        foreach (var (key, s) in onServers) up.TryAdd(key, s.Health);
        // Stopped, gone or switched off: what it had goes quietly. An app on a server isn't known to be gone before the first
        // look at the servers' apps (a restart of Gitberth), nor while its server can't be read: what it had stays meanwhile,
        // so it isn't told again.
        var serversUnread = serverHealth is { LookedAt: null };
        foreach (var name in _alerting.Keys.Where(n => !up.ContainsKey(n) && !unknown.Contains(n) && !(serversUnread && snapshot.Containers.All(c => c.Name != n))
                     || !rules.For(n).On).ToList())
        {
            _alerting.Remove(name);
            changed = true;
        }
        // The CPU limits of containers that are gone (a deploy makes a new one each time) go too.
        var current = up.Values.Select(LimitKey).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _limits.Keys.Where(k => !current.Contains(k)).ToList()) _limits.TryRemove(key, out _);
        foreach (var c in up.Values)
        {
            var r = rules.For(c.Name);
            if (!r.On) continue;
            // An app on a server: its own CPUs, else its server's (whose CPUs and memory are its host's here).
            var server = onServers.GetValueOrDefault(c.Name);
            var host = server is null ? snapshot.Host : await ServerHostAsync(server.App.EngineId, ct);
            var cores = server is null ? await CoresAsync(c, snapshot.Host, ct) : server.App.CpuLimit is > 0 and var own ? own : host?.Cpus ?? 0;
            foreach (var kind in new[] { ResourceKind.Cpu, ResourceKind.Memory })
            {
                var (percent, minutes) = kind == ResourceKind.Cpu ? (r.CpuPercent, r.CpuMinutes) : (r.MemoryPercent, r.MemoryMinutes);
                var window = MinuteLength * minutes;
                var capacity = kind == ResourceKind.Cpu ? cores * 100 : (double?)(c.MemoryLimit ?? host?.MemoryBytes);
                var shares = Shares(c.Recent, kind == ResourceKind.Cpu ? p => p.Cpu : p => p.Memory, capacity, now, window);
                var on = _alerting.TryGetValue(c.Name, out var kinds) && kinds.Contains(kind);
                switch (Step(on, shares, percent))
                {
                    case AlertStep.Starts:
                        _alerting.TryAdd(c.Name, []);
                        _alerting[c.Name].Add(kind);
                        changed = true;
                        await TellAsync(c, kind, true, shares!.Value.Average, percent, minutes, cores, host, ct, server?.App);
                        break;
                    case AlertStep.Ends:
                        _alerting[c.Name].Remove(kind);
                        if (_alerting[c.Name].Count == 0) _alerting.Remove(c.Name);
                        changed = true;
                        await TellAsync(c, kind, false, shares!.Value.Average, percent, minutes, cores, host, ct, server?.App);
                        break;
                }
            }
        }
        if (!changed) return;
        board.Replace(Source, await ItemsAsync(ct));
        try
        {
            await settings.SetAsync(StateKey, _alerting.Count == 0 ? null : JsonSerializer.Serialize(_alerting.ToDictionary(a => a.Key, a => a.Value.Order().ToArray())), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't keep what's alerting; a restart of Gitberth tells it again");
        }
    }

    /// <summary>
    /// The window's readings as shares of what the container may use (percent): their average and their peak, or null when
    /// the readings don't reach back over the whole window yet, or there's nothing to measure against.
    /// </summary>
    internal static (double Average, double Peak)? Shares(IReadOnlyList<StatsPoint> points, Func<StatsPoint, double?> value, double? capacity, DateTime now, TimeSpan window)
    {
        if (capacity is not > 0) return null;
        var from = now - window;
        var first = -1;
        for (var i = 0; i < points.Count; i++)
            if (points[i].Time >= from)
            {
                first = i;
                break;
            }
        // A reading is stamped at the end of its 5 seconds: the first must start the window, give or take one.
        if (first < 0 || points[first].Time > from + ContainerStatsCollector.Interval * 2) return null;
        var values = new List<double>();
        for (var i = first; i < points.Count; i++)
            if (value(points[i]) is { } v)
                values.Add(v / capacity.Value * 100);
        return values.Count == 0 ? null : (values.Average(), values.Max());
    }

    /// <summary>An alert starts when the window's average is over the line, and ends when every reading of it is back under.</summary>
    internal static AlertStep Step(bool alerting, (double Average, double Peak)? shares, int percent) => shares switch
    {
        null => AlertStep.None,
        { Average: var a } when !alerting && a > percent => AlertStep.Starts,
        { Peak: var p } when alerting && p <= percent => AlertStep.Ends,
        _ => AlertStep.None,
    };

    /// <summary>One of Gitberth's apps on a server, up, as its server's readings have it under its app's key, and as the look at the servers' apps found it.</summary>
    private sealed record OnServer(ContainerHealth Health, Keeper.ServerAppHealth App);

    // Gitberth's apps on servers whose container runs (as the look at their health last found it), each with that container's
    // readings from its server's part of the snapshot, named by its app's key (gb-<slug>): the rules, the Activity and the
    // board know an app by it. A server's own containers aren't among them. Unknown: the apps whose server can't be read now,
    // by the look at their health or for its readings (none this time, or not of their container yet): what they had of
    // alerts stays as it is, and nothing starts or ends on readings from before.
    private (Dictionary<string, OnServer> Up, HashSet<string> Unknown) OnServers(HealthSnapshot snapshot)
    {
        var found = new Dictionary<string, OnServer>(StringComparer.Ordinal);
        var unknown = new HashSet<string>(StringComparer.Ordinal);
        if (serverHealth is null) return (found, unknown);
        unknown.UnionWith(serverHealth.UnreadApps);
        foreach (var app in serverHealth.All)
        {
            var readings = snapshot.Engines.FirstOrDefault(e => e.EngineId == app.EngineId);
            if (readings is not { Error: null } || readings.Containers.FirstOrDefault(c => c.Id == app.ContainerId) is not { } reading)
            {
                unknown.Add(app.Key);
                continue;
            }
            if (reading.IsUp && reading.Gathered) found.TryAdd(app.Key, new OnServer(reading with { Name = app.Key }, app));
        }
        return (found, unknown);
    }

    /// <summary>How long a server's CPUs and memory may take to read.</summary>
    internal TimeSpan ServerWait { get; set; } = TimeSpan.FromSeconds(5);

    // Each server's own CPUs and memory (its node's), read through its engine once an hour (10 minutes after a read that failed).
    private readonly ConcurrentDictionary<string, (DockerHostInfo? Host, DateTime At)> _serverHosts = new(StringComparer.Ordinal);

    private async Task<DockerHostInfo?> ServerHostAsync(string engineId, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (_serverHosts.TryGetValue(engineId, out var kept) && now - kept.At < (kept.Host is null ? LimitKept : LimitKeptFollowed)) return kept.Host;
        DockerHostInfo? host = null;
        // A server that's slow or down never holds up this host's alerts for long: its CPUs and memory are read again later.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ServerWait);
        try
        {
            if (engines?.Get(engineId) is { } engine) host = await engine.Api.GetHostInfoAsync(limit.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Couldn't read the CPUs and memory of the server {Engine}", engineId);
        }
        _serverHosts[engineId] = (host, now);
        return host;
    }

    // A container's CPU limit is kept by its ID: a recreated container is a new one.
    private static string LimitKey(ContainerHealth c) => c.Id ?? c.Name;

    /// <summary>
    /// The container's CPU limit in cores, else the host's CPUs: kept until the container changes while Docker's events are
    /// followed (an hour at most), otherwise for <see cref="LimitKept"/>.
    /// </summary>
    internal async Task<double> CoresAsync(ContainerHealth c, DockerHostInfo? host, CancellationToken ct)
    {
        var key = LimitKey(c);
        var now = _time.GetUtcNow().UtcDateTime;
        if (!_limits.TryGetValue(key, out var known)
            || now - known.At > (known.Failed || !_docker.Containers.Following ? LimitKept : LimitKeptFollowed))
        {
            var drops = Interlocked.Read(ref _drops);
            double? cores = null;
            var failed = false;
            try
            {
                cores = CoresOf((await _docker.InspectContainerAsync(key, ct))?["HostConfig"]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed = true;
                logger.LogDebug(ex, "Couldn't read {Container}'s CPU limit", c.Name);
            }
            known = (cores, now, failed);
            // A change heard of while it was read: what was read may be from before it, so it's read again next time.
            if (Interlocked.Read(ref _drops) == drops) _limits[key] = known;
        }
        return known.Cores ?? Math.Max(1, host?.Cpus ?? 1);
    }

    /// <summary>A container's CPU limit in cores (--cpus, or a quota over its period); null when it has none.</summary>
    internal static double? CoresOf(System.Text.Json.Nodes.JsonNode? hostConfig)
    {
        if (hostConfig?["NanoCpus"] is System.Text.Json.Nodes.JsonValue nano && nano.TryGetValue<long>(out var n) && n > 0) return n / 1e9;
        if (hostConfig?["CpuQuota"] is System.Text.Json.Nodes.JsonValue quota && quota.TryGetValue<long>(out var q) && q > 0)
        {
            var period = hostConfig["CpuPeriod"] is System.Text.Json.Nodes.JsonValue p && p.TryGetValue<long>(out var pp) && pp > 0 ? pp : 100_000;
            return (double)q / period;
        }
        return null;
    }

    private async Task TellAsync(ContainerHealth c, ResourceKind kind, bool starts, double share, int percent, int minutes, double cores, DockerHostInfo? host, CancellationToken ct,
        Keeper.ServerAppHealth? server = null)
    {
        var (name, appId) = await AppOfAsync(c.Name, ct);
        var (title, text) = Words(name, kind, starts, share, percent, minutes, Of(kind, c, cores, host, server is null ? "the host's" : $"{server.EngineName}'s"));
        try
        {
            await activity.AddAsync(c.Name, appId, ActivityKind.Event, text, starts ? ActivityTone.Warning : ActivityTone.Good, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't write {Container}'s health alert to its Activity", c.Name);
        }
        notifier.Publish(new Notice(starts ? kind == ResourceKind.Cpu ? NotifyEvent.HighCpu : NotifyEvent.HighMemory : NotifyEvent.ResourcesOk,
            starts ? NoticeLevel.Warning : NoticeLevel.Good, title, text, await notifier.LinkAsync($"apps/{Uri.EscapeDataString(c.Name)}", ct), name, c.Name,
            _time.GetUtcNow().UtcDateTime) { AppId = appId });
        logger.LogInformation("{Title}", title);
    }

    // What the share is of: "of its 0.5-CPU limit", "of the host's 4 CPUs", "of its 512 MB limit", "of the host's memory"; an app on a
    // server's, of that server's ("of Rack's 20 CPUs").
    internal static string Of(ResourceKind kind, ContainerHealth c, double cores, DockerHostInfo? host, string where = "the host's")
    {
        if (kind == ResourceKind.Cpu)
            return host is not null && Math.Abs(cores - host.Cpus) < 0.001 ? $"of {where} {Count(host.Cpus, "CPU")}" : $"of its {cores.ToString("0.##", CultureInfo.InvariantCulture)}-CPU limit";
        return c.MemoryLimit is ulong limit && host is not null && limit < host.MemoryBytes ? $"of its {Format.Memory(limit)} limit" : $"of {where} memory";
    }

    private static string Count(int n, string what) => $"{n.ToString(CultureInfo.InvariantCulture)} {what}{(n == 1 ? "" : "s")}";

    /// <summary>A notice's title and text: an alert that starts, or ends.</summary>
    internal static (string Title, string Text) Words(string app, ResourceKind kind, bool starts, double share, int percent, int minutes, string of)
    {
        var what = kind == ResourceKind.Cpu ? "CPU" : "memory";
        var span = minutes == 1 ? "a minute" : $"{minutes.ToString(CultureInfo.InvariantCulture)} minutes";
        return starts
            ? ($"{app}'s {what} is high",
                $"It used {share.ToString("0", CultureInfo.InvariantCulture)}% {of} on average over {span}, above its alert's {percent.ToString(CultureInfo.InvariantCulture)}%. " +
                "Gitberth says so again once it's back under.")
            : ($"{app}'s {what} is back under its line",
                $"It stayed under {percent.ToString(CultureInfo.InvariantCulture)}% {of} for {span}.");
    }

    private async Task<(string Name, int? AppId)> AppOfAsync(string container, CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var slug = container.StartsWith("gb-", StringComparison.Ordinal) ? container["gb-".Length..] : null;
            if (await db.Apps.AsNoTracking().Where(a => a.Container == container || (a.Container == null && slug != null && a.Slug == slug))
                    .Select(a => new { a.Id, a.Name }).FirstOrDefaultAsync(ct) is { } row)
                return (row.Name, row.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Couldn't find {Container}'s app", container);
        }
        return (titles.For(container) ?? container, null);
    }

    private async Task<List<AttentionItem>> ItemsAsync(CancellationToken ct)
    {
        var items = new List<AttentionItem>();
        foreach (var (name, kinds) in _alerting.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            var (app, _) = await AppOfAsync(name, ct);
            var what = kinds.Count == 2 ? "CPU and memory" : kinds.Contains(ResourceKind.Cpu) ? "CPU" : "memory";
            var r = rules.For(name);
            var href = $"apps/{Uri.EscapeDataString(name)}";
            items.Add(new AttentionItem($"resources:{name}", Source, AttentionLevel.Warn, $"{app}'s {what} is high",
                $"Above its alert's line ({(kinds.Contains(ResourceKind.Cpu) ? $"CPU {r.CpuPercent}% for {r.CpuMinutes} min" : "")}" +
                $"{(kinds.Count == 2 ? ", " : "")}{(kinds.Contains(ResourceKind.Memory) ? $"memory {r.MemoryPercent}% for {r.MemoryMinutes} min" : "")}). " +
                "It goes once every reading of its window is back under.", href, Tip: "dashboard.resources-high", Actions:
                [new AttentionAction($"Open {app}", href), new AttentionAction("Health", $"health#hc-title-{Uri.EscapeDataString(ReadingsKey(name))}")],
                // Dismissed, it stays hidden while the same alerts last.
                Dismiss: string.Join(',', kinds.Order())));
        }
        return items;
    }

    // Where the Health page has an app's charts: this host's by its name, an app on a server's under its server's (pve-1~gb-shop).
    private string ReadingsKey(string name) =>
        serverHealth?.All.FirstOrDefault(a => a.Key == name) is { } app ? Engines.EngineKeys.Of(app.EngineId, app.ContainerName) : name;

    internal static Dictionary<string, HashSet<ResourceKind>> ParseState(string? json)
    {
        var result = new Dictionary<string, HashSet<ResourceKind>>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            foreach (var (name, kinds) in JsonSerializer.Deserialize<Dictionary<string, ResourceKind[]>>(json) ?? [])
                if (kinds is { Length: > 0 }) result[name] = [.. kinds];
        }
        catch (JsonException)
        {
        }
        return result;
    }
}

/// <summary>What an alert is about.</summary>
public enum ResourceKind { Cpu, Memory }

/// <summary>What a look at an alert does: nothing, start it, or end it.</summary>
internal enum AlertStep { None, Starts, Ends }
