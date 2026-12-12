using System.Collections.Concurrent;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Network;

namespace Gitberth.Health;

/// <summary>
/// CPU and network averaged over one sampling interval and memory as read at its end, stamped at the end of it. Rates
/// and memory are null when unknown.
/// </summary>
public readonly record struct StatsPoint(DateTime Time, double Cpu, double? RxRate, double? TxRate, double? Memory = null);

/// <param name="Gathered">False when stats are switched off for this container; it then has no new readings.</param>
/// <param name="MemoryBytes">Null when there's no current reading of this container.</param>
/// <param name="Recent">The last hour: every reading.</param>
/// <param name="History">The last 6 hours: averages over <see cref="ContainerStatsCollector.HistoryStep"/>.</param>
/// <param name="Marks">Deploys, restarts, stops and crashes in the last 6 hours, oldest first.</param>
/// <param name="Down">When it wasn't running in the last 6 hours.</param>
public sealed record ContainerHealth(
    string Name,
    string Image,
    string State,
    string Status,
    string? AppSlug,
    string? NetworkMode,
    bool Gathered,
    ulong? MemoryBytes,
    ulong? MemoryLimit,
    IReadOnlyList<StatsPoint> Recent,
    IReadOnlyList<StatsPoint> History,
    IReadOnlyList<ChartMark> Marks,
    IReadOnlyList<DownSpan> Down)
{
    /// <summary>Running, paused or restarting: anything but stopped.</summary>
    public bool IsUp => ContainerStatsCollector.IsUp(State);

    /// <summary>The container's ID as Docker lists it (a recreated container has a new one); null where it isn't known.</summary>
    public string? Id { get; init; }
}

/// <param name="Containers">This host's containers: what the host's figures, the health alerts and the agents' tools go by.</param>
public sealed record HealthSnapshot(DateTime? SampledAt, string? Error, DockerHostInfo? Host, IReadOnlyList<ContainerHealth> Containers)
{
    public static readonly HealthSnapshot Empty = new(null, null, null, []);

    /// <summary>
    /// Each other engine's containers (a Proxmox server's), each named by its app's key (pve-1~web), read beside this host's:
    /// kept apart from <see cref="Containers"/>, so nothing that goes by this host's containers counts them.
    /// </summary>
    public IReadOnlyList<EngineReadings> Engines { get; init; } = [];

    /// <summary>
    /// The container an app's key names: this host's by its name, another engine's by its key (pve-1~web). The two never
    /// meet: a key of another engine's has a "~", which no name of this host's has.
    /// </summary>
    public ContainerHealth? Find(string key) => Gitberth.Engines.EngineKeys.IsOther(key)
        ? Engines.SelectMany(e => e.Containers).FirstOrDefault(c => c.Name == key)
        : Containers.FirstOrDefault(c => c.Name == key);
}

/// <summary>
/// Another engine's containers as the sampler last read them: running ones with their readings, and stopped ones while they
/// have readings from the last hours; each named by its app's key. <see cref="Error"/> says why the engine couldn't be read
/// in the last round, when it couldn't (its last readings stay).
/// </summary>
public sealed record EngineReadings(string EngineId, string Name, Gitberth.Engines.EngineKind Kind, DateTime? SampledAt, string? Error,
    IReadOnlyList<ContainerHealth> Containers);

/// <summary>
/// Reads every running container's counters every 5 seconds and keeps the last 6 hours, in memory and on disk
/// (StatsStore), so the charts come back after a restart of Gitberth. CPU time and network bytes are running totals, so
/// each point is the exact average over its interval and nothing between two readings is missed. Memory is a plain
/// reading taken at that moment. A container that stops stays on the page while it has readings or events to show.
/// The counters come from the host's cgroup files, through the stats helper (<see cref="HostStats"/>), which costs Docker
/// no calls; a container the helper has no reading of (no helper, or one that can't read here) is read through Docker's
/// stats API, one call each, as the helper's readings are the same counters Docker's API reads.
/// <para>
/// Each other engine's containers (a Proxmox server's) are read too, every 5 seconds, through that engine's own stats
/// (<see cref="IDockerApi.GetStatsAsync"/>) and under their apps' keys (pve-1~web), in a round of their own beside this
/// host's: each engine with its own time limit (<see cref="EngineWait"/>), so one that's slow or down never holds up this
/// host's readings. They're kept apart (<see cref="HealthSnapshot.Engines"/>), saved with the rest for the longer charts.
/// </para>
/// </summary>
/// <param name="self">Gitberth's own container, whose image the stats helper runs; none (tests): Docker's API alone.</param>
/// <param name="engines">The engines: this host's containers are read through the home engine, and the other ones' too.</param>
public sealed class ContainerStatsCollector(
    Gitberth.Engines.IEngines engines,
    HealthSettings settings,
    StatsStore store,
    ContainerEventWatcher events,
    ILogger<ContainerStatsCollector> logger,
    SelfContainer? self = null) : BackgroundService
{
    // This host's round reads the home engine.
    private readonly IDockerApi _docker = engines.Home.Api;

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>How long readings are kept and shown.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromHours(6);

    /// <summary>The short view, which shows every reading.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromHours(1);

    /// <summary>The long view averages readings over this long, so 6 hours draw as many points as the last hour.</summary>
    public static readonly TimeSpan HistoryStep = TimeSpan.FromSeconds(30);

    /// <summary>Readings further apart than this aren't averaged, and charts break the line there.</summary>
    public static readonly TimeSpan MaxGap = Interval * 3;

    // A container that keeps crashing could mark thousands; the latest are the ones worth showing.
    private const int MaxMarks = 100;
    private static readonly TimeSpan PruneEvery = TimeSpan.FromMinutes(10);

    // Keyed by name rather than ID, so an app's history carries on across deploys, which replace its container.
    // Only the sampling loop touches this.
    private readonly Dictionary<string, Track> _tracks = new(StringComparer.Ordinal);
    // Config.Image of the containers Docker lists by their image's ID, by container ID. Only the sampling loop touches this.
    private readonly Dictionary<string, string> _configImages = new(StringComparer.Ordinal);
    private DockerHostInfo? _host;
    private DateTime _pruned, _rolled;
    private bool _saveFailing;
    // The containers the stats helper has no reading of while it reads others: said once each, at Debug. Only the sampling
    // loop touches this.
    private readonly HashSet<string> _notFromHost = new(StringComparer.Ordinal);
    // Each other engine's tracks, by the engine's ID, then by app key (pve-1~web): only that engine's part of a round touches its own.
    private readonly ConcurrentDictionary<string, Dictionary<string, Track>> _engineTracks = new(StringComparer.Ordinal);
    // Each other engine's address as its containers were last read, by its ID: one removed in Settings › Engines, or now at
    // another address (another machine, maybe, under the same ID), has what was read of it forgotten. Only the other
    // engines' rounds touch this.
    private readonly Dictionary<string, string?> _engineAddresses = new(StringComparer.Ordinal);
    // The other engines' last round, which this host's rounds publish along with their own.
    private IReadOnlyList<EngineReadings> _engineReadings = [];
    // This host's round and the other engines' each publish: one at a time.
    private readonly Lock _publishing = new();

    /// <summary>How long one engine's part of the other engines' round may take: past it, its last readings stay and it says so.</summary>
    internal TimeSpan EngineWait { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// The host's cgroup files, through the stats helper: none outside Gitberth's own container (in tests unless one is
    /// given), and every reading is Docker's API's.
    /// </summary>
    internal HostStats? Host { get; init; } = self is null ? null : new HostStats(engines.Home.Api, OwnImageOf(self), logger);

    /// <summary>
    /// The image the stats helper runs, Gitberth's own: none only outside a container, where there's never a helper. One
    /// that can't be read (Docker slow to answer as the host starts) is a failure, so the helper is tried again later.
    /// </summary>
    internal static Func<CancellationToken, Task<string?>> OwnImageOf(SelfContainer self) => async ct =>
        !self.InContainer ? null
        : await self.OwnImageAsync(ct) ?? throw new InvalidOperationException("Docker didn't say which image Gitberth's own container runs");

    // builder A: how often the readings are rolled up (each 5-minute step once it's done; a minute late at most).
    private static readonly TimeSpan RollEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A range's points for every container (or one's): every reading or the 30-second averages from what the sampler holds,
    /// else stats.db's roll-ups (averages; 90 days as 3-hour averages of the hourly ones). Empty when stats.db can't be read.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<StatsPoint>>> RangeAsync(ChartRange range, string? container = null, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (!ChartRanges.Stored(range))
            return Current.Containers.Concat(Current.Engines.SelectMany(e => e.Containers)).Where(c => container is null || c.Name == container)
                .GroupBy(c => c.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => range == ChartRange.Hour ? g.First().Recent : g.First().History, StringComparer.Ordinal);
        try
        {
            var rolled = await store.LoadRolledAsync(range != ChartRange.Day, now - ChartRanges.Window(range), container, ct);
            return rolled.ToDictionary(r => r.Key, r =>
            {
                var points = r.Value.Select(p => p.Average).ToList();
                // An hour stamped at its end belongs to the 3 hours it ends in, so it's grouped by the moment before.
                return range == ChartRange.Quarter
                    ? (IReadOnlyList<StatsPoint>)Averages(points.Select(p => p with { Time = p.Time.AddTicks(-1) }).ToList(), ChartRanges.Step(range), now)
                    : points;
            }, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't read the longer history from stats.db");
            return new Dictionary<string, IReadOnlyList<StatsPoint>>();
        }
    }

    /// <summary>The latest readings. Replaced as a whole after each sample, so it's safe to read from any thread.</summary>
    public HealthSnapshot Current { get; private set; } = HealthSnapshot.Empty;

    /// <summary>Raised on the sampling thread after each sample.</summary>
    public event Action? Updated;

    internal static bool IsUp(string state) => state is "running" or "paused" or "restarting";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RestoreAsync(stoppingToken);
            // The other engines' rounds go on beside this host's, so neither waits for the other; both end at Gitberth's stop.
            var others = SampleEnginesLoopAsync(stoppingToken);
            try
            {
                using var timer = new PeriodicTimer(Interval);
                do
                {
                    try
                    {
                        await SampleAsync(stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Reading container stats failed");
                    }
                }
                while (await NextTickAsync(timer, stoppingToken));
            }
            finally
            {
                await others;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // The other engines' rounds, every Interval until Gitberth stops: a round that fails is said, and the next goes on.
    private async Task SampleEnginesLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await SampleEnginesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Reading the other engines' stats failed");
            }
        }
        while (await NextTickAsync(timer, ct));
    }

    // The next round's tick; false once Gitberth stops.
    private static async Task<bool> NextTickAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>At Gitberth's stop: sampling ends, and the stats helper goes (it would end by itself within the hour).</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (Host is not null) await Host.DisposeAsync();
    }

    // The readings saved before Gitberth last stopped, so the charts carry on where they were.
    internal async Task RestoreAsync(CancellationToken ct)
    {
        try
        {
            var saved = await store.LoadPointsAsync(DateTime.UtcNow - Kept, ct);
            foreach (var (name, points) in saved)
            {
                var track = new Track { LastUp = points[^1].Time };
                track.Points.AddRange(points);
                // Another engine's container's (pve-1~web) go with that engine's, never among this host's.
                if (Gitberth.Engines.EngineKeys.TryParse(name, out var engineId, out _))
                    _engineTracks.GetOrAdd(engineId, _ => new Dictionary<string, Track>(StringComparer.Ordinal))[name] = track;
                else if (!Gitberth.Engines.EngineKeys.IsOther(name))
                    _tracks[name] = track;
            }
            if (saved.Count > 0)
                logger.LogInformation("Restored {Points} readings of {Containers} containers", saved.Sum(s => s.Value.Count), saved.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't read the saved readings, so the charts start empty");
        }
    }

    /// <summary>One sample: every container's readings, published as <see cref="Current"/>.</summary>
    internal async Task SampleAsync(CancellationToken ct)
    {
        using var caller = DockerCalls.As("stats");
        // The stats helper reads a second before each sample, so it learns when they are (and starts, the first time).
        Host?.Sampled(DateTime.UtcNow);
        List<RunningContainer> listed;
        try
        {
            // Gitberth's own short-lived helpers have no history worth charting, and don't count as running. The list is the
            // shared one, read again after a change (Docker's event, or one Gitberth made) and at least once a minute: each
            // running container's readings are still taken every sample.
            listed = (await _docker.Containers.ListAsync(ContainerSnapshot.Followed, ct)).Where(c => !HostScanHelper.IsHelper(c.Labels, c.Name)).ToList();
            _host ??= await _docker.GetHostInfoAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Keep the last good readings on screen; the error says they're stale.
            Publish(Current with { Error = $"Can't reach the Docker engine at {_docker.Endpoint}: {Reason(ex)}" });
            return;
        }

        var start = DateTime.UtcNow;
        var byName = events.Events.GroupBy(e => e.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        // Stopped containers only while they have something from the last hours to show; most are long done with.
        var shown = listed.Where(c => IsUp(c.State) || _tracks.ContainsKey(c.Name)
            || (byName.TryGetValue(c.Name, out var list) && list[^1].Time >= start - Kept)).ToList();

        await ConfigImagesAsync(shown, ct);
        var skipped = settings.Skipped;
        var readings = new (StatsReading? Reading, DateTime At)[shown.Count];
        var wanted = Enumerable.Range(0, shown.Count)
            .Where(i => shown[i].State is "running" or "paused" && !skipped.Contains(shown[i].Name)).ToList();
        // The stats helper's reading when it has a recent one with the container in it (no call to Docker), else the API's.
        var asked = FromHost(listed, shown, wanted, readings, _host);
        await Parallel.ForEachAsync(asked, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, token) =>
            {
                try
                {
                    readings[i] = (await _docker.GetStatsAsync(shown[i].Id, token), DateTime.UtcNow);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // Usually a container that stopped between the list and the stats call.
                    logger.LogDebug(ex, "No stats for {Container}", shown[i].Name);
                }
            });

        var now = DateTime.UtcNow;
        var fresh = new List<(string Container, StatsPoint Point)>();
        var containers = new List<ContainerHealth>(shown.Count);
        for (var i = 0; i < shown.Count; i++)
        {
            var c = shown[i];
            var slug = c.Labels.TryGetValue("gitberth.app", out var s) ? s : null;
            var (marks, down) = MarksFor(byName, c, now);
            _tracks.TryGetValue(c.Name, out var track);
            if (skipped.Contains(c.Name) || !IsUp(c.State))
            {
                // No new readings: switched off, or stopped. Its history stays until it ages out.
                track?.Trim(now - Kept);
                containers.Add(new ContainerHealth(c.Name, ImageOf(c), c.State, c.Status, slug, c.NetworkMode, !skipped.Contains(c.Name),
                    null, null, Recent(track, now), History(track, now), marks, down) { Id = c.Id });
                continue;
            }

            if (track is null) _tracks[c.Name] = track = new Track();
            // Docker answers some failed reads with an empty placeholder (zero time, zero counters). Comparing the next
            // real reading with it would plot the container's lifetime CPU as one point, so keep the last real one.
            if (readings[i] is { Reading: { } reading, At: var at } && !IsPlaceholder(reading))
            {
                var sample = new RawSample(c.Id, at, reading);
                if (track.Last is { } last && Rate(last, sample) is { } point)
                {
                    track.Points.Add(point);
                    fresh.Add((c.Name, point));
                }
                track.Last = sample;
            }
            track.LastUp = now;
            track.Trim(now - Kept);

            // Memory is a plain reading, so only show one that's current and from this very container.
            var current = track.Last is { } l && l.ContainerId == c.Id && now - l.At <= MaxGap ? l.Reading : null;
            containers.Add(new ContainerHealth(
                c.Name, ImageOf(c), c.State, c.Status, slug, c.NetworkMode, true,
                current?.MemoryBytes, current?.MemoryLimit, Recent(track, now), History(track, now), marks, down) { Id = c.Id });
        }

        // A container that's gone (or stopped and quiet for hours) is forgotten once its readings have aged out.
        foreach (var gone in _tracks.Where(t => now - t.Value.LastUp > Kept).Select(t => t.Key).ToList())
            _tracks.Remove(gone);

        Publish(new HealthSnapshot(now, null, _host, containers));
        await SaveAsync(fresh, now, ct);
    }

    // The stats helper's readings of the wanted containers it read all of (from a recent reading), into readings; the rest
    // are returned, for Docker's API. A container on another's network (container:<id>) has that one's interfaces, so it's
    // taken as on that one's network: the host's, say, which Docker counts nothing of.
    private List<int> FromHost(List<RunningContainer> listed, List<RunningContainer> shown, List<int> wanted,
        (StatsReading? Reading, DateTime At)[] readings, DockerHostInfo? host)
    {
        if (host is null || Host?.Fresh(DateTime.UtcNow) is not { } block) return wanted;
        var byId = new Dictionary<string, RunningContainer>(StringComparer.Ordinal);
        foreach (var c in listed) byId.TryAdd(c.Id, c);
        var asked = new List<int>();
        foreach (var i in wanted)
        {
            var c = shown[i];
            var mode = c.NetworkMode is { } m && m.StartsWith("container:", StringComparison.Ordinal)
                && byId.TryGetValue(m["container:".Length..], out var joined)
                    ? joined.NetworkMode
                    : c.NetworkMode;
            if (block.Reading(c.Id, mode, host.MemoryBytes) is { } reading)
            {
                readings[i] = (reading, block.ReadAt);
                _notFromHost.Remove(c.Id);
                continue;
            }
            asked.Add(i);
            if (_notFromHost.Add(c.Id))
                logger.LogDebug("The stats helper has no reading of {Container}: Docker's stats API is asked for it", c.Name);
        }
        if (_notFromHost.Count > 0) _notFromHost.IntersectWith(asked.Select(i => shown[i].Id));
        return asked;
    }

    // Docker's list names a container's image by its ID once the tag it was created with names another image (pulled again,
    // or rebuilt): the reference it was created with is read from it once, and kept by its ID while it's listed.
    private async Task ConfigImagesAsync(List<RunningContainer> shown, CancellationToken ct)
    {
        foreach (var c in shown.Where(c => ImageReference.IsImageId(c.Image) && !_configImages.ContainsKey(c.Id)))
        {
            try
            {
                _configImages[c.Id] = ContainerPorts.Str((await _docker.InspectContainerAsync(c.Id, ct))?["Config"], "Image");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Couldn't read the image {Container} was created with", c.Name);
            }
        }
        var listed = shown.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _configImages.Keys.Where(id => !listed.Contains(id)).ToList()) _configImages.Remove(gone);
    }

    private string ImageOf(RunningContainer c) => _configImages.GetValueOrDefault(c.Id) is { Length: > 0 } image ? image : c.Image;

    private static (IReadOnlyList<ChartMark> Marks, IReadOnlyList<DownSpan> Down) MarksFor(
        Dictionary<string, List<ContainerEvent>> byName, RunningContainer c, DateTime now)
    {
        if (!byName.TryGetValue(c.Name, out var list)) return ([], []);
        var (marks, down) = EventMarks.For(list, now - Kept, now, c.State == "running");
        if (marks.Count > MaxMarks) marks.RemoveRange(0, marks.Count - MaxMarks);
        if (down.Count > MaxMarks) down.RemoveRange(0, down.Count - MaxMarks);
        return (marks, down);
    }

    private async Task SaveAsync(List<(string Container, StatsPoint Point)> fresh, DateTime now, CancellationToken ct)
    {
        try
        {
            await store.AddPointsAsync(fresh, ct);
            // builder A: the longer history, rolled up from the readings as each 5 minutes finish (and pruned by kind).
            if (now - _rolled > RollEvery)
            {
                await store.RollUpAsync(now, ct);
                _rolled = now;
            }
            if (now - _pruned > PruneEvery)
            {
                await store.PruneAsync(now - Kept, now - ContainerEventWatcher.Kept, ct);
                _pruned = now;
            }
            if (_saveFailing) logger.LogInformation("Saving readings works again");
            _saveFailing = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Said once: the charts still work, they just won't survive a restart.
            if (!_saveFailing) logger.LogWarning(ex, "Couldn't save readings, so the charts won't survive a restart of Gitberth");
            _saveFailing = true;
        }
    }

    private static IReadOnlyList<StatsPoint> Recent(Track? track, DateTime now)
    {
        if (track is null) return [];
        var from = FirstAtOrAfter(track.Points, now - RecentWindow);
        return track.Points.GetRange(from, track.Points.Count - from).ToArray();
    }

    private static IReadOnlyList<StatsPoint> History(Track? track, DateTime now) =>
        track is null ? [] : Averages(track.Points, HistoryStep, now);

    /// <summary>
    /// Readings averaged over steps of the clock, each stamped at the end of its step. The steps are fixed to the clock,
    /// so a finished step's average never changes; the one still filling up is left out, as it would change under the chart.
    /// </summary>
    internal static List<StatsPoint> Averages(IReadOnlyList<StatsPoint> points, TimeSpan step, DateTime now)
    {
        var result = new List<StatsPoint>();
        var i = 0;
        while (i < points.Count)
        {
            var bucket = points[i].Time.Ticks / step.Ticks;
            var end = new DateTime((bucket + 1) * step.Ticks, DateTimeKind.Utc);
            if (end > now) break;
            double cpu = 0, rx = 0, tx = 0, memory = 0;
            int n = 0, net = 0, mem = 0;
            for (; i < points.Count && points[i].Time.Ticks / step.Ticks == bucket; i++)
            {
                var p = points[i];
                cpu += p.Cpu;
                n++;
                if (p is { RxRate: { } r, TxRate: { } t })
                {
                    rx += r;
                    tx += t;
                    net++;
                }
                if (p.Memory is { } m)
                {
                    memory += m;
                    mem++;
                }
            }
            result.Add(new StatsPoint(end, cpu / n, net > 0 ? rx / net : null, net > 0 ? tx / net : null, mem > 0 ? memory / mem : null));
        }
        return result;
    }

    // Points are oldest first.
    private static int FirstAtOrAfter(List<StatsPoint> points, DateTime time)
    {
        int lo = 0, hi = points.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid].Time < time) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    internal sealed record RawSample(string ContainerId, DateTime At, StatsReading Reading);

    /// <summary>Docker's stand-in for a read that failed: no timestamp and no counters. A running container always has used some CPU.</summary>
    internal static bool IsPlaceholder(StatsReading reading) => reading is { ReadAt: null, CpuNanos: 0 };

    /// <summary>The average use between two readings, or null when they can't be compared.</summary>
    internal static StatsPoint? Rate(RawSample previous, RawSample current)
    {
        var (a, b) = (previous.Reading, current.Reading);
        // The engine stamps each reading, which times the interval exactly; arrival times also include request latency.
        var interval = a.ReadAt is { } r0 && b.ReadAt is { } r1 && r1 > r0 ? r1 - r0 : current.At - previous.At;
        if (current.ContainerId != previous.ContainerId || interval <= TimeSpan.Zero || interval > MaxGap) return null;

        // Counters start again from zero when a container restarts.
        if (b.CpuNanos < a.CpuNanos) return null;

        // 100% is one core busy for the whole interval, the same scale `docker stats` uses.
        var seconds = interval.TotalSeconds;
        var cpu = (b.CpuNanos - a.CpuNanos) / (seconds * 1e9) * 100;

        double? rx = null, tx = null;
        if (a.Network is { } n0 && b.Network is { } n1 && n1.RxBytes >= n0.RxBytes && n1.TxBytes >= n0.TxBytes)
        {
            rx = (n1.RxBytes - n0.RxBytes) / seconds;
            tx = (n1.TxBytes - n0.TxBytes) / seconds;
        }
        // A running container always uses some memory: none means the engine couldn't say.
        return new StatsPoint(current.At, cpu, rx, tx, b.MemoryBytes > 0 ? b.MemoryBytes : null);
    }

    // This host's round: its snapshot, with the other engines' last round.
    private void Publish(HealthSnapshot snapshot)
    {
        lock (_publishing) Current = snapshot with { Engines = _engineReadings };
        Tell();
    }

    // The other engines' round: this host's last snapshot, with these.
    private void PublishEngines(IReadOnlyList<EngineReadings> readings)
    {
        lock (_publishing)
        {
            _engineReadings = readings;
            Current = Current with { Engines = readings };
        }
        Tell();
    }

    private void Tell()
    {
        // One broken subscriber (say, a page whose connection just dropped) must not stop sampling.
        foreach (var handler in Updated?.GetInvocationList() ?? [])
        {
            try { ((Action)handler)(); }
            catch (Exception ex) { logger.LogDebug(ex, "A health page failed to refresh"); }
        }
    }

    /// <summary>
    /// One round of the other engines (a Proxmox server's containers): every engine beside the others, each with its own
    /// time limit (<see cref="EngineWait"/>), through its own list and stats, published as <see cref="HealthSnapshot.Engines"/>
    /// and saved with this host's readings. An engine that's slow or can't be read keeps its last readings, and says why.
    /// </summary>
    internal async Task SampleEnginesAsync(CancellationToken ct)
    {
        var others = engines.All.Where(e => !ReferenceEquals(e, engines.Home) && e.Id != Gitberth.Engines.HomeEngine.HomeId).ToList();
        if (others.Count == 0 && _engineReadings.Count == 0 && _engineTracks.IsEmpty && _engineAddresses.Count == 0) return;
        // A server removed in Settings › Engines, or moved to another address: what was read of it goes, on disk too, so none
        // of it shows under a server that's added with its ID next, or under the machine it points at now.
        var gone = _engineTracks.Keys.Concat(_engineAddresses.Keys).Distinct(StringComparer.Ordinal)
            .Where(id => others.FirstOrDefault(e => e.Id == id) is not { } now || _engineAddresses.TryGetValue(id, out var was) && was != now.Address)
            .ToList();
        foreach (var id in gone) await ForgetAsync(id, ct);
        foreach (var e in others) _engineAddresses[e.Id] = e.Address;
        var before = _engineReadings.Where(r => !gone.Contains(r.EngineId)).ToDictionary(r => r.EngineId, StringComparer.Ordinal);
        var rounds = await Task.WhenAll(others.Select(e => SampleEngineAsync(e, before.GetValueOrDefault(e.Id), ct)));
        PublishEngines([.. rounds.Select(r => r.Readings)]);
        var fresh = rounds.SelectMany(r => r.Fresh).ToList();
        if (fresh.Count == 0) return;
        try
        {
            await store.AddPointsAsync(fresh, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Couldn't save the other engines' readings");
        }
    }

    // What was read of a server: its tracks, its address, and its readings and roll-ups in stats.db (pve-1~…).
    private async Task ForgetAsync(string engineId, CancellationToken ct)
    {
        _engineTracks.TryRemove(engineId, out _);
        _engineAddresses.Remove(engineId);
        try
        {
            await store.ForgetAsync(Gitberth.Engines.EngineKeys.Of(engineId, ""), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Couldn't forget the readings of the engine {Engine}", engineId);
        }
    }

    // One engine's part of the round: its containers as its own list has them (kept between its events while they're
    // followed), each running one's reading through its own stats, beside the others; stopped ones while they have
    // readings to show. Named by their apps' keys, never by their own names.
    private async Task<(EngineReadings Readings, List<(string Container, StatsPoint Point)> Fresh)> SampleEngineAsync(
        Gitberth.Engines.IEngine engine, EngineReadings? before, CancellationToken ct)
    {
        var tracks = _engineTracks.GetOrAdd(engine.Id, _ => new Dictionary<string, Track>(StringComparer.Ordinal));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(EngineWait);
        List<RunningContainer> listed;
        try
        {
            listed = [.. await engine.Containers.ListAsync(ContainerSnapshot.Followed, CancellationToken.None).WaitAsync(limit.Token)];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Its last readings stay on screen; the error says they're stale.
            var error = ex is OperationCanceledException
                ? $"{engine.Name} didn't answer within {Gitberth.Apps.AppCatalog.Seconds(EngineWait)}."
                : Reason(ex);
            return (new EngineReadings(engine.Id, engine.Name, engine.Kind, before?.SampledAt, error, before?.Containers ?? []), []);
        }

        var skipped = settings.Skipped;
        var shown = listed.Where(c => IsUp(c.State) || tracks.ContainsKey(Key(c))).ToList();
        var readings = new (StatsReading? Reading, DateTime At)[shown.Count];
        var wanted = Enumerable.Range(0, shown.Count).Where(i => shown[i].State == "running" && !skipped.Contains(Key(shown[i]))).ToList();
        try
        {
            await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = limit.Token },
                async (i, token) =>
                {
                    try
                    {
                        readings[i] = (await engine.Api.GetStatsAsync(shown[i].Id, token), DateTime.UtcNow);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        logger.LogDebug(ex, "No stats for {Container} on {Engine}", shown[i].Name, engine.Name);
                    }
                });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Out of time: the readings that came in count, the rest wait for the next round.
        }

        var now = DateTime.UtcNow;
        var fresh = new List<(string Container, StatsPoint Point)>();
        var containers = new List<ContainerHealth>(shown.Count);
        for (var i = 0; i < shown.Count; i++)
        {
            var c = shown[i];
            var key = Key(c);
            tracks.TryGetValue(key, out var track);
            // A name is no container's own on a server (two may share a host name, and a numbered one's changes as others
            // come and go): readings under it that were another app's or container's never run on into this one's.
            if (track is not null && track.Owner is { } was && was != OwnerOf(c))
            {
                tracks.Remove(key);
                track = null;
            }
            if (skipped.Contains(key) || !IsUp(c.State))
            {
                track?.Trim(now - Kept);
                containers.Add(new ContainerHealth(key, c.Image, c.State, c.Status, null, null, !skipped.Contains(key), null, null,
                    Recent(track, now), History(track, now), [], []) { Id = c.Id });
                continue;
            }
            if (track is null) tracks[key] = track = new Track { Owner = OwnerOf(c) };
            if (readings[i] is { Reading: { } reading, At: var at } && !IsPlaceholder(reading))
            {
                var sample = new RawSample(c.Id, at, reading);
                if (track.Last is { } last && Rate(last, sample) is { } point)
                {
                    track.Points.Add(point);
                    fresh.Add((key, point));
                }
                track.Last = sample;
            }
            track.LastUp = now;
            track.Trim(now - Kept);
            var current = track.Last is { } l && l.ContainerId == c.Id && now - l.At <= MaxGap ? l.Reading : null;
            containers.Add(new ContainerHealth(key, c.Image, c.State, c.Status, null, null, true, current?.MemoryBytes, current?.MemoryLimit,
                Recent(track, now), History(track, now), [], []) { Id = c.Id });
        }
        foreach (var gone in tracks.Where(t => now - t.Value.LastUp > Kept).Select(t => t.Key).ToList()) tracks.Remove(gone);
        return (new EngineReadings(engine.Id, engine.Name, engine.Kind, now, null, containers), fresh);

        string Key(RunningContainer c) => Gitberth.Engines.EngineKeys.Of(engine.Id, c.Name);
    }

    // Whose a server container's readings are: an app's of a Gitberth (by the labels it gave it, the same across its
    // deploys), else that very container (its number there).
    private static string OwnerOf(RunningContainer c) =>
        c.Labels.GetValueOrDefault(Gitberth.Engines.ServerNames.InstallLabel) is { Length: > 0 } install && c.Labels.GetValueOrDefault(Gitberth.Engines.ServerNames.AppLabel) is { Length: > 0 } app
            ? $"app:{install}/{app}"
            : c.Labels.GetValueOrDefault(Gitberth.Engines.Proxmox.ProxmoxShapes.VmidLabel) is { Length: > 0 } vmid ? $"vmid:{vmid}" : $"id:{c.Id}";

    private static string Reason(Exception ex)
    {
        while (ex is HttpRequestException { InnerException: { } inner }) ex = inner;
        return ex is TaskCanceledException or TimeoutException ? "it didn't answer within 10 seconds." : ex.Message;
    }

    private sealed class Track
    {
        public RawSample? Last;
        /// <summary>Whose readings these are, for a server's container (<see cref="OwnerOf"/>); null for this host's, and for one restored from disk.</summary>
        public string? Owner;
        /// <summary>When the container was last seen up; for one restored from disk, its newest reading.</summary>
        public DateTime LastUp;
        public readonly List<StatsPoint> Points = [];

        public void Trim(DateTime before)
        {
            var n = 0;
            while (n < Points.Count && Points[n].Time < before) n++;
            if (n > 0) Points.RemoveRange(0, n);
        }
    }
}
