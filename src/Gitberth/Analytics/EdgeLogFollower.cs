using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Logs;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Analytics;

/// <summary>
/// Follows Gitberth's edge's output (its access log, a JSON line a request: <see cref="EdgeLogLine"/>) and counts each line
/// for its app or site (<see cref="AnalyticsCounter"/>), from where it left off: the stamp of the last line counted is saved
/// with each batch, so a restart of Gitberth or of the edge reads on from there. Only the edge's stdout is read (nginx's
/// own messages go to stderr). Lines for an app that's gone, or whose analytics are off, count nothing.
/// <para>
/// It also keeps the edge up: once every domain goes through it, an edge that's gone or stopped (someone removed it, its
/// engine restarted without it) is made again by a sync, at most once a minute. And a short while after Gitberth starts it
/// syncs the domains once, so apps from before move onto the edge by themselves (<see cref="EdgeMoves"/>). Every few seconds
/// the counts are written; once a day the old ones go (<see cref="AnalyticsStore.CleanupAsync"/>).
/// </para>
/// </summary>
public sealed class EdgeLogFollower(Engines.HomeEngine home, EdgeService edge, DomainService domains, AnalyticsStore store, AnalyticsCounter counter,
    IDbContextFactory<GitberthDb> dbFactory, ILogger<EdgeLogFollower> logger) : BackgroundService
{
    /// <summary>How often the counts are written.</summary>
    public static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(5);

    /// <summary>How far back the edge's output is read the first time (no line counted before).</summary>
    public static readonly TimeSpan FirstLookBack = TimeSpan.FromMinutes(5);

    /// <summary>How long after Gitberth starts the domains are synced once (the move onto the edge).</summary>
    internal TimeSpan FirstSync { get; init; } = TimeSpan.FromSeconds(20);

    // After the edge's output ends, it's followed again in a moment; while there's no edge at all (no domain needs it), less often.
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(3), NoEdge = TimeSpan.FromSeconds(15), KeepUpEvery = TimeSpan.FromMinutes(1),
        ScopesKept = TimeSpan.FromSeconds(30), ScopesMissed = TimeSpan.FromSeconds(5);

    private bool _noEdge;

    private DateTime _keptUp = DateTime.MinValue;
    private (DateTime At, Dictionary<int, bool> Apps, Dictionary<string, int> Sites)? _scopes;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var flushing = Task.Run(() => FlushLoopAsync(stop), CancellationToken.None);
        var first = Task.Run(() => FirstSyncAsync(stop), CancellationToken.None);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await FollowOnceAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Following Gitberth's edge's access log stopped; it's followed again in a moment");
            }
            try
            {
                await Task.Delay(_noEdge ? NoEdge : Retry, stop);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        await Task.WhenAll(flushing, first);
    }

    private async Task FollowOnceAsync(CancellationToken ct)
    {
        var since = await store.CursorAsync(ct) ?? DateTime.UtcNow - FirstLookBack;
        HttpResponseMessage response;
        try
        {
            response = await home.Api.FollowLogsAsync(EdgeService.Container, since, ct);
            _noEdge = false;
        }
        catch (DockerApiException ex) when (ex.NotFound || ex.Status == 409)
        {
            _noEdge = ex.NotFound;
            await KeepUpAsync(ct);
            return;
        }
        using (response)
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var frames = new LogFrames(tty: false);
            var buffer = new byte[64 * 1024];
            var lines = new List<RawLine>();
            while (true)
            {
                var n = await body.ReadAsync(buffer, ct);
                if (n == 0) break;
                frames.Push(buffer.AsSpan(0, n), lines);
                foreach (var line in lines) await AcceptAsync(line, since, ct);
                lines.Clear();
            }
            frames.Flush(lines);
            foreach (var line in lines) await AcceptAsync(line, since, ct);
        }
        // The output ended: the edge stopped, or it's made again.
        await KeepUpAsync(ct);
    }

    /// <summary>A line of the edge's output: counted for its app or site when it's one of its access log's.</summary>
    internal async Task AcceptAsync(RawLine raw, DateTime since, CancellationToken ct)
    {
        if (raw.Stream != LogStreamKind.Stdout || raw.Time <= since) return;
        var line = EdgeLogLine.Parse(raw.Text);
        // A rolling release's line of an app whose analytics are off counts for the release alone.
        if (line is null || line.RolloutOnly || await ScopeOfAsync(line, ct) is not { } scope)
        {
            if (line?.Rollout is not null) await counter.PassAsync(raw.Time, line, ct);
            else await counter.PassAsync(raw.Time, ct);
            return;
        }
        await counter.AddAsync(line, scope, raw.Time, ct);
    }

    /// <summary>
    /// Whose a line is: "a:12" for an app that's there with its analytics on, "s:5" for a site of files under one of the
    /// sites' domains; null for anything else (an app removed since, a name with no site).
    /// </summary>
    internal async Task<string?> ScopeOfAsync(EdgeLogLine line, CancellationToken ct)
    {
        // Read again every 30 seconds, and sooner (every 5) when a line names an app or site not known yet: one just made.
        var missed = _scopes is { } had && DateTime.UtcNow - had.At > ScopesMissed
            && (line.AppId is int named ? !had.Apps.ContainsKey(named) : !had.Sites.ContainsKey(line.Host));
        if (_scopes is not { } known || DateTime.UtcNow - known.At > ScopesKept || missed)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var apps = await db.Apps.AsNoTracking().Select(a => new { a.Id, a.Analytics }).ToDictionaryAsync(a => a.Id, a => a.Analytics, ct);
            var sites = await db.Sites.AsNoTracking().Where(s => s.AppId == null).Select(s => new { s.Id, s.Name, s.Domain }).ToListAsync(ct);
            var under = await domains.SitesDomainsAsync(ct);
            var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in sites)
                if (Sites.SiteDomains.Of(s.Domain, under) is { } domain) byName[$"{s.Name}.{domain}"] = s.Id;
            known = (DateTime.UtcNow, apps, byName);
            _scopes = known;
        }
        if (line.AppId is int id) return known.Apps.TryGetValue(id, out var on) && on ? $"a:{id}" : null;
        // A site of files: its host is its name under the domain it's served under.
        return line.Site is not null && known.Sites.TryGetValue(line.Host, out var site) ? $"s:{site}" : null;
    }

    // The edge should run (the last sync wanted it) but doesn't: a sync makes it again, at most once a minute.
    private async Task KeepUpAsync(CancellationToken ct)
    {
        if (!domains.EdgeWanted || DateTime.UtcNow - _keptUp < KeepUpEvery) return;
        if (await edge.RunningAsync(ct)) return;
        _keptUp = DateTime.UtcNow;
        logger.LogWarning("Gitberth's edge isn't running while the domains go through it: making it again");
        await domains.SyncAsync(ct);
    }

    private async Task FirstSyncAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(FirstSync, stop);
            if (await domains.EnabledAsync(stop)) await domains.SyncAsync(stop);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The first domain sync after Gitberth started failed; the next change or retry syncs them");
        }
    }

    private async Task FlushLoopAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(FlushEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                var now = DateTime.UtcNow;
                await counter.FlushAsync(now, stop);
                await CleanupIfDueAsync(now, stop);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await counter.FlushAsync(DateTime.UtcNow, CancellationToken.None);
        }
    }

    // Once a day, a few minutes into it (so yesterday's last lines are in): the old counts, salts and hashes go.
    private async Task CleanupIfDueAsync(DateTime now, CancellationToken ct)
    {
        try
        {
            var today = AnalyticsStore.DayOf(now);
            if (await store.CleanedAsync(ct) is long done && done >= today) return;
            if (now.TimeOfDay < TimeSpan.FromMinutes(10) && await store.CleanedAsync(ct) is not null) return;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var live = (await db.Apps.AsNoTracking().Select(a => a.Id).ToListAsync(ct)).Select(id => $"a:{id}")
                .Concat((await db.Sites.AsNoTracking().Select(s => s.Id).ToListAsync(ct)).Select(id => $"s:{id}")).ToHashSet(StringComparer.Ordinal);
            await store.CleanupAsync(now, live, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Cleaning up {File} failed; it's tried again later", AnalyticsStore.FileName);
        }
    }
}
