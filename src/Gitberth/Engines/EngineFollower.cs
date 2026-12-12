using System.Threading.Channels;

namespace Gitberth.Engines;

/// <summary>
/// Follows each other engine's events (a Proxmox server's, which its engine polls), the way the event watcher follows the
/// home engine's: while one is followed, that engine's container list (<see cref="IEngine.Containers"/>) is kept between
/// asks and made stale by each change it tells of, so the screens and the stats read it without a call of their own and
/// still see a change within a round. A stream that fails (the server down, its token refused) is followed again after
/// a wait that doubles up to <see cref="BackoffMax"/>: said once, then quietly. Servers added, changed or removed in
/// Settings › Engines are followed, followed afresh or let go.
/// <para>
/// The events themselves go nowhere else: nothing acts on another engine's containers by itself, so none of what listens
/// to the home engine's events (keep running, the networks' keeper, AppSync, the alerts) ever hears of them.
/// </para>
/// </summary>
public sealed class EngineFollower(IEngines engines, ILogger<EngineFollower> logger) : BackgroundService
{
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Lock _gate = new();
    // The engines followed now, by ID: the engine itself (the registry makes a new one when its row changes), what stops its
    // following, and the following. What stops one is disposed only once it's let go of (cancelled first), never when its
    // following ends by itself: one whose engine was disposed under it ends before the follower hears it was let go.
    private readonly Dictionary<string, (IEngine Engine, CancellationTokenSource Stop, Task Loop)> _following = new(StringComparer.Ordinal);

    /// <summary>The first wait before a stream that failed is followed again; it doubles while it keeps failing.</summary>
    internal TimeSpan Backoff { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between tries.</summary>
    internal TimeSpan BackoffMax { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The IDs of the engines followed now.</summary>
    internal IReadOnlyList<string> Following
    {
        get
        {
            lock (_gate) return [.. _following.Keys.Order(StringComparer.Ordinal)];
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        engines.Changed += OnChanged;
        try
        {
            Reconcile(stoppingToken);
            while (await ChangedAsync(stoppingToken)) Reconcile(stoppingToken);
        }
        finally
        {
            engines.Changed -= OnChanged;
            List<(CancellationTokenSource Stop, Task Loop)> ending;
            lock (_gate)
            {
                ending = [.. _following.Values.Select(f => (f.Stop, f.Loop))];
                _following.Clear();
            }
            foreach (var (stop, _) in ending) stop.Cancel();
            await Task.WhenAll(ending.Select(f => f.Loop));
            foreach (var (stop, _) in ending) stop.Dispose();
        }
    }

    // The registry read the engines again: the follower looks at them on its own loop.
    private void OnChanged() => _changed.Writer.TryWrite(true);

    // Waits for the engines to change; false once Gitberth stops, and every following ends with it.
    private async Task<bool> ChangedAsync(CancellationToken stopping)
    {
        try
        {
            await _changed.Reader.ReadAsync(stopping);
            return true;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// Follows every other engine that isn't followed yet, follows a changed one afresh (the registry made a new engine
    /// for it), and lets go of one that's gone.
    /// </summary>
    internal void Reconcile(CancellationToken stopping)
    {
        var others = engines.All.Where(e => !ReferenceEquals(e, engines.Home) && e.Id != HomeEngine.HomeId).ToDictionary(e => e.Id, StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var (id, f) in _following.ToList())
            {
                if (others.TryGetValue(id, out var now) && ReferenceEquals(now, f.Engine)) continue;
                // Its following may have ended by itself already (its engine disposed): cancelled all the same, then disposed.
                f.Stop.Cancel();
                f.Stop.Dispose();
                _following.Remove(id);
            }
            foreach (var (id, engine) in others)
            {
                if (_following.ContainsKey(id)) continue;
                var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                _following[id] = (engine, stop, FollowAsync(engine, stop.Token));
            }
        }
    }

    // One engine's events, followed until it's let go of: the stream itself keeps the engine's list while it lasts.
    private async Task FollowAsync(IEngine engine, CancellationToken ct)
    {
        await Task.Yield();
        var wait = Backoff;
        var failing = false;
        while (!ct.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            try
            {
                await foreach (var _ in engine.Api.StreamEventsAsync(started, ct))
                {
                    if (failing) logger.LogInformation("Following the events of {Engine} again", engine.Name);
                    (failing, wait) = (false, Backoff);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                // The registry let go of the engine (its server was removed or changed): so does this.
                return;
            }
            catch (Exception ex)
            {
                // A stream that ran a good while was fine until now: this is a new failure, said again.
                if (failing && DateTime.UtcNow - started > BackoffMax) (failing, wait) = (false, Backoff);
                if (!failing) logger.LogWarning("Following the events of {Engine} stopped ({Reason}); trying again quietly", engine.Name, ex.Message);
                else logger.LogDebug(ex, "Following the events of {Engine} failed again", engine.Name);
                failing = true;
            }
            try
            {
                await Task.Delay(wait, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (failing) wait = wait * 2 < BackoffMax ? wait * 2 : BackoffMax;
        }
    }
}
