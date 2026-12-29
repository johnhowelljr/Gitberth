using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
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
/// which version wrote what. A container that writes more than <see cref="LinesPerSecond"/> lines, or
/// <see cref="BytesPerSecond"/> bytes, a second has the rest counted and skipped, with a marker that says so. Each kept line
/// goes to the destinations too (<see cref="LogShipper"/>). The store is trimmed to Settings › Logs' days and size every 10
/// minutes (every 2 while Docker's disk is low, and harder then), and as soon as the lines written since the last trim come
/// to <see cref="TrimAfterShare"/> of its size, so a flood never takes much more room than Settings allows.
/// <para>
/// Gitberth's own apps on other engines (a Proxmox server's containers, whose output Gitberth's agent in each keeps) are
/// followed the same way, each through its own engine, from the engine's list kept while its events are followed: only the
/// containers the engine says give their logs (<see cref="Engines.IEngine.CanForAsync"/>), never the owner's own there.
/// </para>
/// </summary>
/// <param name="options">Which container is Gitberth's own, whose lines a destination for every app leaves out; without it (in tests) none is.</param>
/// <param name="engines">The engines: this host's containers are followed through the home engine, and the other engines' Gitberth apps too.</param>
/// <param name="signIns">What reads a container's first lines for its sign-in details; none in older tests.</param>
public sealed class LogCollector(
    Engines.IEngines engines,
    LogStore store,
    LogSettings settings,
    LogShipper shipper,
    ILogger<LogCollector> logger,
    ContainerEventWatcher? events = null,
    ImageService? images = null,
    GitberthOptions? options = null,
    Notes.SignInWatcher? signIns = null) : BackgroundService
{
    // This host's containers, followed through the home engine.
    private readonly IDockerApi _docker = engines.Home.Api;

    /// <summary>How long one look waits for another engine's list before it goes on without it (and follows its containers at the next).</summary>
    internal TimeSpan EngineWait { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>The most lines a second kept of one container; the rest are counted and skipped.</summary>
    public const int LinesPerSecond = 1000;

    /// <summary>
    /// The most text a second kept of one container, in bytes as it's stored (UTF-8); the rest is counted and skipped. A
    /// public site's access log under a flood of long requests is 16 KB a line: this keeps it to about 16 lines a second.
    /// </summary>
    public const int BytesPerSecond = 256 * 1024;

    /// <summary>How far back a container Gitberth never saw is read: its own start, or at most this.</summary>
    public static readonly TimeSpan FirstLookBack = TimeSpan.FromHours(1);

    public static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan TrimEvery = TimeSpan.FromMinutes(10), TrimEveryLow = TimeSpan.FromMinutes(2);

    /// <summary>A trim starts as soon as the text written since the last one comes to this share of Settings › Logs' size.</summary>
    public const double TrimAfterShare = 0.05;

    /// <summary>Lines waiting to be written; past it, a line is counted as lost and a marker says how many.</summary>
    public const int QueueSize = 100_000;

    /// <summary>The most memory the lines waiting to be written take (<see cref="PendingLine.Memory"/>); past it, as past <see cref="QueueSize"/>.</summary>
    public const long QueueBytes = 64L * 1024 * 1024;

    // Up to this many lines a transaction, a quarter of a second apart: 20,000 lines a second at most, for every container.
    private const int BatchSize = 5000;
    private static readonly TimeSpan Unreadable = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a container may not be followed yet before that's said: one on a server that has started but has no address
    /// on the LAN yet, or whose agent doesn't answer yet (its engine's 409), is looked at again at each look, quietly,
    /// through a start; said once when it lasts this long.
    /// </summary>
    internal static readonly TimeSpan NotYetSaid = TimeSpan.FromMinutes(2);

    // Since when each container couldn't be followed yet (its engine's 409), by its ID; and the ones whose wait was said.
    private readonly ConcurrentDictionary<string, DateTime> _notYet = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _notYetSaid = new(StringComparer.Ordinal);

    private readonly Channel<PendingLine> _queue = Channel.CreateBounded<PendingLine>(new BoundedChannelOptions(QueueSize)
    {
        FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true,
    });
    private readonly ConcurrentDictionary<string, Follower> _followers = new(StringComparer.Ordinal);
    // The newest line each container had when its follower ended, by ID: where a restarted container is read from.
    private readonly ConcurrentDictionary<string, DateTime> _seen = new(StringComparer.Ordinal);
    // Containers whose logs Docker can't give (a log driver without reading), by ID: tried again after a while.
    private readonly ConcurrentDictionary<string, DateTime> _unreadable = new(StringComparer.Ordinal);
    // The start (State.StartedAt) each followed container had when Gitberth last looked, by ID: a new one is a restart.
    // Guarded by itself.
    private readonly Dictionary<string, DateTime> _starts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lost> _lost = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _trimGate = new(1, 1);
    private Dictionary<string, DateTime> _cursors = new(StringComparer.Ordinal);
    private DateTime _pruned;
    private bool _lookFailing, _writeFailing;
    // What the queue's lines take in memory; the text written since the last trim, in bytes; 1 while a trim the writer
    // started waits or runs.
    private long _queuedBytes, _writtenSinceTrim;
    private int _trimStarted;
    private CancellationToken _stopping;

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
        _stopping = stoppingToken;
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
            while (true)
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

    // A container started: looked at now, not at the next round. One started again while its old follow still reads (a
    // quick restart: Docker ends that follow only once it has read the file to its end) gets its marker from here.
    private void OnStarted(string container)
    {
        if (_followers.Values.FirstOrDefault(f => f.Name == container) is { } running) _ = Task.Run(() => MarkRestartAsync(running), CancellationToken.None);
        if (_wake.CurrentCount > 0) return;
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task MarkRestartAsync(Follower f)
    {
        // Started from the event watcher's flow: the call is the collector's all the same.
        using var caller = DockerCalls.As("logs");
        try
        {
            // Kept since the container's last event (this start made what was kept before it stale).
            var api = f.Api ?? _docker;
            if (await api.Containers.InspectAsync(f.Id, ContainerSnapshot.Followed, api.InspectContainerAsync, _stopping) is { } inspect && Time(inspect["State"]?["StartedAt"]) is { } started
                && Restarted(f.Id, started, cursor: null))
            {
                Mark(f, started, "The container started again.");
                lock (f) f.SignIns = signIns?.Begin(f.Source, started);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogDebug(ex, "Couldn't look at how {Container} started", f.Name);
        }
    }

    /// <summary>
    /// Whether the container started again since Gitberth last looked at it: its start time changed, or, when this
    /// Gitberth hasn't seen it start (Gitberth itself restarted), it started after its last line kept. The start time is
    /// what says it after a quick restart, when the old follow read the new run's first lines, so the last line kept is
    /// later than the new start. Each start is said once, whichever of the follow and the start event sees it first.
    /// </summary>
    internal bool Restarted(string id, DateTime started, DateTime? cursor)
    {
        lock (_starts)
        {
            var known = _starts.TryGetValue(id, out var before);
            _starts[id] = started;
            return known ? before != started : cursor is { } last && started > last;
        }
    }

    /// <summary>
    /// A container's source (<see cref="LogSources.For"/>), marked as Gitberth's own when it's <paramref name="own"/>
    /// (<see cref="GitberthOptions.OwnContainer"/>: its ID, short ID or name), so a destination for every app leaves its lines out.
    /// </summary>
    internal static LogSource SourceOf(string id, string name, IReadOnlyDictionary<string, string> labels, string? own)
    {
        var source = LogSources.For(name, labels);
        return own is { Length: > 0 } self && (id.StartsWith(self, StringComparison.Ordinal) || name == self) ? source with { Own = true } : source;
    }

    /// <summary>One look at the containers: a follower for each running one that has none, and the skipped lines' markers due.</summary>
    internal async Task LookAsync(CancellationToken ct)
    {
        // The followers it starts count as the collector's too.
        using var caller = DockerCalls.As("logs");
        // The shared list, kept since the last change (a start wakes the look at once): a look costs Docker nothing while
        // nothing changes.
        var listed = await _docker.Containers.ListAsync(ContainerSnapshot.Followed, ct);
        var now = DateTime.UtcNow;
        foreach (var c in listed)
        {
            if (HostScanHelper.IsHelper(c.Labels, c.Name) || c.State is not ("running" or "paused")) continue;
            if (_followers.ContainsKey(c.Id)) continue;
            if (_unreadable.TryGetValue(c.Id, out var retry) && retry > now) continue;
            var follower = new Follower(c.Id, c.Name, SourceOf(c.Id, c.Name, c.Labels, options?.OwnContainer), ct);
            if (_followers.TryAdd(c.Id, follower)) _ = Task.Run(() => FollowAsync(follower), CancellationToken.None);
        }
        var (others, everyEngine) = await OtherEnginesAsync(now, ct);
        foreach (var f in _followers.Values) Skipped(f, now, force: false);
        // What's kept of containers that are gone is let go of only when every engine was read: one that wasn't may still have them.
        if (now - _pruned > TimeSpan.FromMinutes(10) && everyEngine)
        {
            _pruned = now;
            var ids = listed.Select(c => c.Id).Concat(others).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _seen.Keys.Where(id => !ids.Contains(id)).ToList()) _seen.TryRemove(gone, out _);
            foreach (var gone in _unreadable.Keys.Where(id => !ids.Contains(id)).ToList()) _unreadable.TryRemove(gone, out _);
            foreach (var gone in _notYet.Keys.Where(id => !ids.Contains(id)).ToList())
            {
                _notYet.TryRemove(gone, out _);
                _notYetSaid.TryRemove(gone, out _);
            }
            lock (_starts)
                foreach (var gone in _starts.Keys.Where(id => !ids.Contains(id)).ToList()) _starts.Remove(gone);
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

    /// <summary>
    /// The other engines' part of a look: a follower, through its own engine, for each running container there that the
    /// engine says gives its logs (Gitberth's agent's, in Gitberth's own apps' containers). Each engine's list is waited for
    /// up to <see cref="EngineWait"/>; one that doesn't come by then, or fails, is looked at again at the next look. Returns
    /// the IDs of every container the engines listed, and whether every engine was read.
    /// </summary>
    private async Task<(IReadOnlyList<string> Ids, bool Every)> OtherEnginesAsync(DateTime now, CancellationToken ct)
    {
        var ids = new List<string>();
        var every = true;
        foreach (var engine in engines.All.Where(e => !ReferenceEquals(e, engines.Home) && e.Id != Engines.HomeEngine.HomeId))
        {
            IReadOnlyList<RunningContainer> theirs;
            // Not cut short by this look: the engine's list is shared, and kept for the next one.
            var reading = engine.Containers.ListAsync(ContainerSnapshot.Followed, CancellationToken.None);
            try
            {
                theirs = await reading.WaitAsync(EngineWait, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _ = reading.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                logger.LogDebug(ex, "Couldn't list the containers of {Engine} to follow their logs", engine.Name);
                every = false;
                continue;
            }
            foreach (var c in theirs)
            {
                ids.Add(c.Id);
                if (c.State is not ("running" or "paused"))
                {
                    // Stopped: a wait for its address starts again at its next start.
                    if (_notYet.TryRemove(c.Id, out _)) _notYetSaid.TryRemove(c.Id, out _);
                    continue;
                }
                if (_followers.ContainsKey(c.Id)) continue;
                if (_unreadable.TryGetValue(c.Id, out var retry) && retry > now) continue;
                if (!(await engine.CanForAsync(c.Labels, ct)).HasFlag(Engines.EngineCan.Logs)) continue;
                var follower = new Follower(c.Id, c.Name, SourceOf(c.Id, c.Name, c.Labels, own: null), ct) { Api = engine.Api };
                if (_followers.TryAdd(c.Id, follower)) _ = Task.Run(() => FollowAsync(follower), CancellationToken.None);
            }
        }
        return (ids, every);
    }

    private async Task FollowAsync(Follower f)
    {
        var token = f.Token;
        // This host's Docker, or the other engine the container runs on.
        var api = f.Api ?? _docker;
        try
        {
            if (await api.Containers.InspectAsync(f.Id, ContainerSnapshot.Followed, api.InspectContainerAsync, token) is not { } inspect) return;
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
                // It stopped and started again since Gitberth last looked: the History shows where.
                if (started is { } s && Restarted(f.Id, s, cursor))
                {
                    Mark(f, s, "The container started again.");
                    f.SignIns = signIns?.Begin(f.Source, s);
                }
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
                // Its start is known from here on: the next one is a restart.
                if (started is { } first)
                {
                    Restarted(f.Id, first, cursor: null);
                    if (!before) f.SignIns = signIns?.Begin(f.Source, first);
                }
            }
            using var response = await api.FollowLogsAsync(f.Id, since, token);
            // Followed: a wait for its start (below) is over.
            if (_notYet.TryRemove(f.Id, out _) && _notYetSaid.TryRemove(f.Id, out _))
                logger.LogInformation("Gitberth follows the logs of {Container} again", f.Name);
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
        catch (DockerApiException ex) when (ex.Status == 409)
        {
            // Not running any more, or on a server started without its address on the LAN yet (its agent can't be reached
            // until it has one): looked at again at the next look, quietly through a start, and said once when it lasts.
            var waiting = _notYet.GetOrAdd(f.Id, DateTime.UtcNow);
            if (DateTime.UtcNow - waiting >= NotYetSaid)
            {
                if (_notYetSaid.TryAdd(f.Id, true))
                    logger.LogInformation("Gitberth can't follow the logs of {Container} yet, for {Minutes} minutes now: {Reason}", f.Name,
                        (int)NotYetSaid.TotalMinutes, ex.Message);
                // From then on it's looked at once a minute, not at every look.
                _unreadable[f.Id] = DateTime.UtcNow + TimeSpan.FromMinutes(1);
            }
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
    /// A line read: kept unless it's one kept before (a follow starts again at its cursor), or over a limit. Lines of one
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
                f.BytesInSecond = 0;
            }
            // By lines and by bytes: neither a loop of short lines nor a flood of long ones fills the disk or the memory.
            f.BytesInSecond += Encoding.UTF8.GetByteCount(line.Text);
            if (++f.InSecond > LinesPerSecond || f.BytesInSecond > BytesPerSecond)
            {
                if (f.Skipped == 0) f.SkippedForBytes = f.InSecond <= LinesPerSecond;
                f.Skipped++;
                f.SkippedAt = line.Time;
                return;
            }
        }
        var pending = new PendingLine(f.Source, f.Id, line.Time, line.Stream, line.Text);
        Enqueue(pending);
        shipper.Offer(pending);
        if (f.SignIns is not { } start || start.Read(line)) return;
        // Its first lines are read. A restart may have begun a new start meanwhile, which goes on.
        lock (f)
            if (ReferenceEquals(f.SignIns, start)) f.SignIns = null;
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
        var limit = f.SkippedForBytes
            ? $"{(BytesPerSecond / 1024).ToString(CultureInfo.InvariantCulture)} KB"
            : $"{LinesPerSecond.ToString("N0", CultureInfo.InvariantCulture)} lines";
        Enqueue(new PendingLine(f.Source, f.Id, f.SkippedAt, LogStreamKind.Marker,
            $"Gitberth skipped {f.Skipped.ToString("N0", CultureInfo.InvariantCulture)} lines here: {f.Name} wrote more than {limit} a second."));
        f.Skipped = 0;
    }

    private void Mark(Follower f, DateTime at, string text) => Enqueue(new PendingLine(f.Source, f.Id, at, LogStreamKind.Marker, text));

    // Queued while there's room by lines and by memory; else counted as lost, and a marker says how many.
    private void Enqueue(PendingLine line)
    {
        var size = line.Memory;
        if (Interlocked.Add(ref _queuedBytes, size) <= QueueBytes && _queue.Writer.TryWrite(line)) return;
        Interlocked.Add(ref _queuedBytes, -size);
        _lost.AddOrUpdate(line.Source.Key, _ => new Lost(line.Source, line.ContainerId, 1, line.Time), (_, l) => l with { Count = l.Count + 1, Last = line.Time });
    }

    // The next line waiting, its memory given back; null when none is.
    private PendingLine? Next(ChannelReader<PendingLine> reader)
    {
        if (!reader.TryRead(out var line)) return null;
        Interlocked.Add(ref _queuedBytes, -line.Memory);
        return line;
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
                while (batch.Count < BatchSize && Next(reader) is { } line) batch.Add(line);
                await WriteAsync(batch, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        // Gitberth stops: what's queued is written all the same.
        while (Next(reader) is { } line)
        {
            batch.Add(line);
            if (batch.Count >= BatchSize) await WriteAsync(batch, CancellationToken.None);
        }
        await WriteAsync(batch, CancellationToken.None);
    }

    internal async Task WriteAsync(List<PendingLine> batch, CancellationToken ct)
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
            // The size is held from here too, not only every 10 minutes: a flood can't take more than a little past it.
            long written = 0;
            foreach (var line in batch) written += Encoding.UTF8.GetByteCount(line.Text);
            if (Interlocked.Add(ref _writtenSinceTrim, written) >= (long)(settings.MaxBytes * TrimAfterShare)) TrimSoon();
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
            await Task.Delay(FirstTrimAfter, ct);
            while (true)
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

    // A trim in the background, as the writer asks for one: one at a time, and none while Gitberth stops.
    private void TrimSoon()
    {
        if (_stopping.IsCancellationRequested || Interlocked.Exchange(ref _trimStarted, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await TrimNowAsync(_stopping);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Trimming the logs failed; it's tried again in a while");
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Volatile.Write(ref _trimStarted, 0);
            }
        }, CancellationToken.None);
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
            // What's written from here on counts toward the next one.
            Interlocked.Exchange(ref _writtenSinceTrim, 0);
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
        Data.DeployTrigger.BaseImage => "a new build of a base image",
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

        /// <summary>The engine's API it's followed through, when it isn't this host's Docker (a Proxmox server's); null for this host's.</summary>
        public IDockerApi? Api { get; init; }

        /// <summary>What reads the first lines of its start for the app's sign-in details; null once they're read.</summary>
        public Notes.SignInWatch? SignIns;

        /// <summary>The cursor the follow started from: a line at or before it was kept before.</summary>
        public DateTime Resume;

        /// <summary>The newest line read (or its marker), where a restart of the container is read from.</summary>
        public DateTime Last;
        public long Second;
        public int InSecond;
        public long BytesInSecond;
        public long Skipped;
        public DateTime SkippedAt;

        /// <summary>The lines skipped since the last marker went over <see cref="BytesPerSecond"/> first, not over <see cref="LinesPerSecond"/>.</summary>
        public bool SkippedForBytes;

        public void Stop()
        {
            // _cts is never disposed, so Cancel can't throw the ObjectDisposedException a catch here used to wait for.
            _cts.Cancel();
        }
    }

    /// <summary>The wait before the first timed trim (a minute after Gitberth starts); shorter in tests.</summary>
    internal TimeSpan FirstTrimAfter { get; init; } = TimeSpan.FromMinutes(1);
}
