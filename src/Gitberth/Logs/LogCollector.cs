using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Images;

namespace Gitberth.Logs;

/// <summary>
/// Keeps every container's output as it comes (Settings › Logs, an app's Logs tab › History): it follows each running
/// container's log stream from the last line it kept (a container it never saw from its start, at most an hour back), and
/// writes the lines to <see cref="LogStore"/> by app, so they last through deploys, restarts and recreates. Gitberth's own
/// short-lived helpers are left out. A new container, and one started again, gets a marker line, so the History shows
/// which version wrote what. A container that writes more than <see cref="LinesPerSecond"/> lines a second has the rest
/// counted and skipped, with a marker that says so. Each kept line goes to the destinations too (<see cref="LogShipper"/>).
/// The store is trimmed every 10 minutes (every 2 while Docker's disk is low, and harder then) to Settings › Logs' days and size.
/// </summary>
public sealed class LogCollector(
    DockerApi docker,
    LogStore store,
    LogSettings settings,
    LogShipper shipper,
    ILogger<LogCollector> logger,
    ContainerEventWatcher? events = null,
    ImageService? images = null) : BackgroundService
{
    /// <summary>The most lines a second kept of one container; the rest are counted and skipped.</summary>
    public const int LinesPerSecond = 1000;

    /// <summary>How far back a container Gitberth never saw is read: its own start, or at most this.</summary>
    public static readonly TimeSpan FirstLookBack = TimeSpan.FromHours(1);

    public static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan TrimEvery = TimeSpan.FromMinutes(10), TrimEveryLow = TimeSpan.FromMinutes(2);

    /// <summary>Lines waiting to be written; past it, a line is counted as lost and a marker says how many.</summary>
    public const int QueueSize = 100_000;

    // Up to this many lines a transaction, a quarter of a second apart: 20,000 lines a second at most, for every container.
    private const int BatchSize = 5000;
    private static readonly TimeSpan Unreadable = TimeSpan.FromMinutes(5);

    private readonly Channel<PendingLine> _queue = Channel.CreateBounded<PendingLine>(new BoundedChannelOptions(QueueSize)
    {
        FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true,
    });
    private readonly ConcurrentDictionary<string, Follower> _followers = new(StringComparer.Ordinal);
    // The newest line each container had when its follower ended, by ID: where a restarted container is read from.
    private readonly ConcurrentDictionary<string, DateTime> _seen = new(StringComparer.Ordinal);
    // Containers whose logs Docker can't give (a log driver without reading), by ID: tried again after a while.
    private readonly ConcurrentDictionary<string, DateTime> _unreadable = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lost> _lost = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _trimGate = new(1, 1);
    private Dictionary<string, DateTime> _cursors = new(StringComparer.Ordinal);
    private DateTime _pruned;
    private bool _lookFailing, _writeFailing;

    /// <summary>The last trim, for Settings › Logs.</summary>
    public TrimResult? LastTrim { get; private set; }
    public DateTime? LastTrimAt { get; private set; }

    /// <summary>Why lines can't be kept right now (logs.db can't be written), for Settings › Logs; null while they are.</summary>
    public string? Problem { get; private set; }

    /// <summary>Raised after a trim, for open Settings pages.</summary>
    public event Action? Trimmed;

    /// <summary>How many containers are followed now.</summary>
    public int Following => _followers.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _cursors = await store.CursorsAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Problem = $"logs.db can't be read: {ex.Message.TrimEnd('.')}.";
            logger.LogWarning(ex, "Couldn't read where the logs were kept up to; each container is read from its start, an hour back at most");
        }
        if (events is not null) events.Started += OnStarted;
        var writer = Task.Run(() => WriteLoopAsync(stoppingToken), CancellationToken.None);
        var trimmer = Task.Run(() => TrimLoopAsync(stoppingToken), CancellationToken.None);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await LookAsync(stoppingToken);
                    if (_lookFailing) logger.LogInformation("Following containers' logs again");
                    _lookFailing = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The engine away for a moment: said once, then tried again quietly.
                    if (!_lookFailing) logger.LogWarning("Couldn't list the containers to follow their logs ({Reason}); trying again every {Seconds} seconds", ex.Message, LookEvery.TotalSeconds);
                    _lookFailing = true;
                }
                await _wake.WaitAsync(LookEvery, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (events is not null) events.Started -= OnStarted;
            foreach (var f in _followers.Values) f.Stop();
            _queue.Writer.TryComplete();
            // What's queued is written before Gitberth stops, as long as the host waits.
            await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None));
            await Task.WhenAny(trimmer, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
        }
    }

    // A container started: looked at now, not at the next round.
    private void OnStarted(string container)
    {
        if (_wake.CurrentCount > 0) return;
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>One look at the containers: a follower for each running one that has none, and the skipped lines' markers due.</summary>
    internal async Task LookAsync(CancellationToken ct)
    {
        var listed = await docker.ListAllAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var c in listed)
        {
            if (HostScanHelper.IsHelper(c.Labels) || c.State is not ("running" or "paused")) continue;
            if (_followers.ContainsKey(c.Id)) continue;
            if (_unreadable.TryGetValue(c.Id, out var retry) && retry > now) continue;
            var follower = new Follower(c.Id, c.Name, LogSources.For(c.Name, c.Labels), ct);
            if (_followers.TryAdd(c.Id, follower)) _ = Task.Run(() => FollowAsync(follower), CancellationToken.None);
        }
        foreach (var f in _followers.Values) Skipped(f, now, force: false);
        if (now - _pruned > TimeSpan.FromMinutes(10))
        {
            _pruned = now;
            var ids = listed.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _seen.Keys.Where(id => !ids.Contains(id)).ToList()) _seen.TryRemove(gone, out _);
            foreach (var gone in _unreadable.Keys.Where(id => !ids.Contains(id)).ToList()) _unreadable.TryRemove(gone, out _);
            try
            {
                await store.ForgetCursorsAsync(ids, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Couldn't forget the cursors of containers that are gone");
            }
        }
    }

    private async Task FollowAsync(Follower f)
    {
        var token = f.Token;
        try
        {
            if (await docker.InspectContainerAsync(f.Id, token) is not { } inspect) return;
            var tty = inspect["Config"]?["Tty"] is JsonValue t && t.TryGetValue<bool>(out var isTty) && isTty;
            var created = Time(inspect["Created"]);
            var started = Time(inspect["State"]?["StartedAt"]);
            var now = DateTime.UtcNow;
            DateTime since;
            if (Cursor(f.Id) is { } cursor)
            {
                since = cursor;
                // Docker gives the lines from the cursor on, that one included: those are kept already.
                f.Resume = f.Last = cursor;
                // It stopped and started again since its last line: the History shows where.
                if (started is { } s && s > cursor) Mark(f, s, "The container started again.");
            }
            else
            {
                var from = now - FirstLookBack;
                since = created is { } c && c > from ? c : from;
                var before = created is { } old && old < from;
                var at = before ? since : started ?? since;
                f.Resume = DateTime.MinValue;
                // Its marker counts as its first line, so a container that never writes isn't new again at its restart.
                f.Last = at;
                Mark(f, at, NewContainer(inspect, before));
            }
            using var response = await docker.FollowLogsAsync(f.Id, since, token);
            await using var body = await response.Content.ReadAsStreamAsync(token);
            var frames = new LogFrames(tty);
            var buffer = new byte[64 * 1024];
            var lines = new List<RawLine>();
            while (true)
            {
                var n = await body.ReadAsync(buffer, token);
                if (n == 0) break;
                frames.Push(buffer.AsSpan(0, n), lines);
                foreach (var line in lines) Accept(f, line);
                lines.Clear();
            }
            frames.Flush(lines);
            foreach (var line in lines) Accept(f, line);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (DockerApiException ex) when (ex.NotFound)
        {
            // Gone between the list and the follow.
        }
        catch (DockerApiException ex)
        {
            // A log driver Docker can't read back (and no dual logging): said once, looked at again in a while.
            if (_unreadable.TryAdd(f.Id, DateTime.UtcNow + Unreadable))
                logger.LogInformation("Gitberth can't keep the logs of {Container}: Docker says {Reason}", f.Name, ex.Message);
            else _unreadable[f.Id] = DateTime.UtcNow + Unreadable;
        }
        catch (Exception ex)
        {
            // The engine restarting, a dropped connection: the next look follows it again from its last line.
            logger.LogDebug(ex, "Following the logs of {Container} stopped", f.Name);
        }
        finally
        {
            Skipped(f, DateTime.UtcNow, force: true);
            if (f.Last > DateTime.MinValue) _seen[f.Id] = f.Last;
            _followers.TryRemove(f.Id, out _);
        }
    }

    private DateTime? Cursor(string id) =>
        _seen.TryGetValue(id, out var seen) ? seen : _cursors.TryGetValue(id, out var kept) ? kept : null;

    /// <summary>
    /// A line read: kept unless it's one kept before (a follow starts again at its cursor), or over the limit. Lines of one
    /// follow are never compared with each other: a burst can share a stamp to the tenth of a microsecond.
    /// </summary>
    internal void Accept(Follower f, RawLine line)
    {
        lock (f)
        {
            if (line.Time <= f.Resume) return;
            if (line.Time > f.Last) f.Last = line.Time;
            // Limited by the lines' own seconds, so reading back a busy hour keeps what it would have kept live.
            var second = line.Time.Ticks / TimeSpan.TicksPerSecond;
            if (second != f.Second)
            {
                SkippedLocked(f);
                f.Second = second;
                f.InSecond = 0;
            }
            if (++f.InSecond > LinesPerSecond)
            {
                f.Skipped++;
                f.SkippedAt = line.Time;
                return;
            }
        }
        var pending = new PendingLine(f.Source, f.Id, line.Time, line.Stream, line.Text);
        Enqueue(pending);
        shipper.Offer(pending);
    }

    // The marker for lines skipped, once the flood is over (or the follow ends).
    private void Skipped(Follower f, DateTime now, bool force)
    {
        lock (f)
            if (f.Skipped > 0 && (force || now - f.SkippedAt > TimeSpan.FromSeconds(2))) SkippedLocked(f);
    }

    private void SkippedLocked(Follower f)
    {
        if (f.Skipped == 0) return;
        Enqueue(new PendingLine(f.Source, f.Id, f.SkippedAt, LogStreamKind.Marker,
            $"Gitberth skipped {f.Skipped.ToString("N0", CultureInfo.InvariantCulture)} lines here: {f.Name} wrote more than {LinesPerSecond.ToString("N0", CultureInfo.InvariantCulture)} lines a second."));
        f.Skipped = 0;
    }

    private void Mark(Follower f, DateTime at, string text) => Enqueue(new PendingLine(f.Source, f.Id, at, LogStreamKind.Marker, text));

    private void Enqueue(PendingLine line)
    {
        if (_queue.Writer.TryWrite(line)) return;
        _lost.AddOrUpdate(line.Source.Key, _ => new Lost(line.Source, line.ContainerId, 1, line.Time), (_, l) => l with { Count = l.Count + 1, Last = line.Time });
    }

    private async Task WriteLoopAsync(CancellationToken stoppingToken)
    {
        var reader = _queue.Reader;
        var batch = new List<PendingLine>(BatchSize);
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                // A moment for more, so lines go in batches rather than a transaction each.
                await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
                while (batch.Count < BatchSize && reader.TryRead(out var line)) batch.Add(line);
                await WriteAsync(batch, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        // Gitberth stops: what's queued is written all the same.
        while (reader.TryRead(out var line))
        {
            batch.Add(line);
            if (batch.Count >= BatchSize) await WriteAsync(batch, CancellationToken.None);
        }
        await WriteAsync(batch, CancellationToken.None);
    }

    private async Task WriteAsync(List<PendingLine> batch, CancellationToken ct)
    {
        foreach (var key in _lost.Keys.ToList())
            if (_lost.TryRemove(key, out var lost))
                batch.Add(new PendingLine(lost.Source, lost.ContainerId, lost.Last, LogStreamKind.Marker,
                    $"Gitberth couldn't keep {lost.Count.ToString("N0", CultureInfo.InvariantCulture)} lines here: writing them fell behind."));
        if (batch.Count == 0) return;
        try
        {
            await store.AddAsync(batch, ct);
            if (_writeFailing) logger.LogInformation("Keeping logs works again");
            _writeFailing = false;
            Problem = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Problem = $"logs.db can't be written: {ex.Message.TrimEnd('.')}.";
            if (!_writeFailing) logger.LogWarning(ex, "Couldn't keep {Count} log lines; Gitberth keeps trying with the next ones", batch.Count);
            _writeFailing = true;
        }
        finally
        {
            batch.Clear();
        }
    }

    private async Task TrimLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await TrimNowAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Trimming the logs failed; it's tried again in a while");
                }
                var low = images?.Disk() is { Known: true, Low: true };
                await Task.Delay(low ? TrimEveryLow : TrimEvery, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Trims the store now, oldest lines first: past Settings › Logs' days, then past its size, which counts for less while
    /// Docker's disk is getting low (three quarters) or almost full (half).
    /// </summary>
    public async Task<TrimResult> TrimNowAsync(CancellationToken ct = default)
    {
        await _trimGate.WaitAsync(ct);
        try
        {
            var cap = settings.MaxBytes;
            if (images?.Disk() is { Known: true } disk) cap = disk.TooLow ? cap / 2 : disk.Low ? cap / 4 * 3 : cap;
            var result = await store.TrimAsync(DateTime.UtcNow - TimeSpan.FromDays(settings.KeepDays), cap, ct);
            (LastTrim, LastTrimAt) = (result, DateTime.UtcNow);
            if (result.Removed > 0) logger.LogInformation("Trimmed {Removed} old log lines", result.Removed);
            Trimmed?.Invoke();
            return result;
        }
        finally
        {
            _trimGate.Release();
        }
    }

    /// <summary>The marker of a container the store first sees: the deploy that made it, or its image.</summary>
    internal static string NewContainer(JsonObject inspect, bool before)
    {
        if (before) return "Gitberth keeps this container's output from here on: the hour before it first saw it.";
        var labels = inspect["Config"]?["Labels"] as JsonObject;
        var deployment = Str(labels?["gitberth.deployment"]);
        var commit = Str(labels?[ImageOrigins.BuildLabel]);
        var trigger = Str(labels?["gitberth.trigger"]);
        if (deployment.Length > 0)
        {
            var what = commit.Length >= 7 ? $": commit {commit[..7]}" : "";
            var why = Enum.TryParse<Data.DeployTrigger>(trigger, out var tr) ? $", from {TriggerWords(tr)}" : "";
            // A deploy that keeps the domains' visitors on the old version starts the new one next to it first.
            return labels?[Docker.ContainerSpecFactory.BridgeLabel] is not null
                ? $"Deploy #{deployment} started this version next to the old one{what}{why}."
                : $"Deploy #{deployment} started this version{what}{why}.";
        }
        var image = Str(inspect["Config"]?["Image"]);
        return image.Length > 0 ? $"A new container started, from {image}." : "A new container started.";
    }

    private static string TriggerWords(Data.DeployTrigger trigger) => trigger switch
    {
        Data.DeployTrigger.Created => "its first deploy",
        Data.DeployTrigger.Manual => "Deploy",
        Data.DeployTrigger.Start => "a start",
        Data.DeployTrigger.ConfigChange => "a settings change",
        Data.DeployTrigger.Rollback => "a rollback",
        Data.DeployTrigger.Poll => "a new commit",
        Data.DeployTrigger.Retry => "a retry",
        Data.DeployTrigger.Restart => "a scheduled restart",
        Data.DeployTrigger.Webhook => "a push",
        Data.DeployTrigger.Promote => "a promote",
        Data.DeployTrigger.Hook => "a deploy hook",
        Data.DeployTrigger.Recover => "Gitberth bringing it back",
        Data.DeployTrigger.Upload => "an upload",
        _ => trigger.ToString(),
    };

    private static string Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    // Docker's times (Created, State.StartedAt) are RFC 3339 with nanoseconds, as its log stamps are; a container never
    // started says 0001-01-01.
    internal static DateTime? Time(JsonNode? node) =>
        LogFrames.ParseStamp(Str(node) + " ", out var t, out _) && t.Year > 1 ? t : null;

    private sealed record Lost(LogSource Source, string ContainerId, long Count, DateTime Last);

    /// <summary>One container being followed: where it is, and its limit's count for the second it's in.</summary>
    internal sealed class Follower(string id, string name, LogSource source, CancellationToken stopping)
    {
        private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);

        public string Id { get; } = id;
        public string Name { get; } = name;
        public LogSource Source { get; } = source;
        public CancellationToken Token => _cts.Token;

        /// <summary>The cursor the follow started from: a line at or before it was kept before.</summary>
        public DateTime Resume;

        /// <summary>The newest line read (or its marker), where a restart of the container is read from.</summary>
        public DateTime Last;
        public long Second;
        public int InSecond;
        public long Skipped;
        public DateTime SkippedAt;

        public void Stop()
        {
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }
}
