using System.Collections.Concurrent;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Keeper;

/// <summary>One of Gitberth's apps on a server as the health look last saw it, while its container there runs.</summary>
/// <param name="Key">The app's key (gb-&lt;slug&gt;): its page, its settings' rules, its Activity.</param>
/// <param name="ContainerId">Its container on the server, as the server's engine lists it.</param>
/// <param name="ContainerName">That container's name there (gb-&lt;slug&gt;, or numbered when another has its name).</param>
/// <param name="Status">Its health check's: healthy, unhealthy or starting; null when its image has none, or its agent didn't say.</param>
/// <param name="Known">Its agent said (Status is what its health check says); false when the agent couldn't be asked this time.</param>
/// <param name="StartedAt">When its container last started, as the server's list read it.</param>
/// <param name="CpuLimit">The CPUs its container was made with (its settings' CPU limit); null for all of the server's.</param>
/// <param name="MemoryLimitMb">Its memory limit; null for all of the server's.</param>
public sealed record ServerAppHealth(int AppId, string Name, string Key, string EngineId, string EngineName, string ContainerId, string ContainerName,
    string? Status, bool Known, DateTime? StartedAt, DateTime ReadAt, double? CpuLimit = null, int? MemoryLimitMb = null);

/// <summary>
/// The health of Gitberth's apps on servers, looked at in the background and kept, for what shows it and what acts on it:
/// the Apps list and each app's page (healthy, unhealthy or starting, as this host's apps show Docker's), and the restarts
/// of unhealthy apps (<see cref="UnhealthyRestarts"/>). On a server the health check runs in the app's container, in
/// Gitberth's agent, and only the agent can say how it goes: each look asks each running app's agent once (one call), with
/// its container found in the server's list kept while its changes are followed (no call to the server). An agent's "no
/// health check" is kept for its container for <see cref="NoCheckKept"/>, then asked again: an image without one costs
/// one call in 10 minutes, and an agent from before Gitberth said otherwise, which answers "none" until its app has started
/// (a deploy's release command runs first), never hides a check for good. Every 30 seconds, the keep-running check's pace;
/// never per page shown. Each server is looked at beside the others, with a time limit, so one that's slow or down never
/// holds up the rest: its apps' health is unknown until it answers, and the look says which servers it couldn't read
/// (<see cref="Unread"/>), so what follows their apps (health alerts) keeps what it had of them meanwhile.
/// </summary>
public sealed class ServerHealth(IDbContextFactory<GitberthDb> dbFactory, IEngines engines, ServerApps servers, ILogger<ServerHealth> logger,
    TimeProvider? time = null) : BackgroundService
{
    /// <summary>How often the apps' agents are asked: the keep-running check's pace (the end-to-end rig's is shorter).</summary>
    internal TimeSpan PassEvery { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long one server's part of a look may take: past it, its apps' health is unknown until the next.</summary>
    internal TimeSpan EngineWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How many of one server's agents are asked at once: a busy server's last apps are asked within its limit too.</summary>
    internal const int AgentsAtOnce = 4;

    /// <summary>An app's agent asked for its health check (tests give their own).</summary>
    internal Func<IEngine, string, CancellationToken, Task<EngineHealth?>> Ask { get; set; } = (engine, id, ct) => engine.HealthAsync(id, ct);

    /// <summary>
    /// How long an agent's "the image has no health check" stands for its container before it's asked again. An agent from
    /// before Gitberth's agents said "starting" until their app has started answers "none" while a deploy's release command
    /// runs (or a restart's app hasn't started yet), so the answer is never taken for the container's life.
    /// </summary>
    internal static readonly TimeSpan NoCheckKept = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private IReadOnlyDictionary<int, ServerAppHealth> _apps = new Dictionary<int, ServerAppHealth>();
    // Containers whose agent said their image has no health check, by their ID, with when it said so: not asked again for
    // NoCheckKept (a deploy makes another container).
    private readonly ConcurrentDictionary<string, DateTime> _noCheck = new(StringComparer.Ordinal);
    // The servers the last look couldn't read (by their engine IDs), and their apps' keys.
    private IReadOnlySet<string> _unread = new HashSet<string>(StringComparer.Ordinal);
    private IReadOnlySet<string> _unreadApps = new HashSet<string>(StringComparer.Ordinal);
    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>Each app on a server whose container runs, as the last look saw it.</summary>
    public IReadOnlyCollection<ServerAppHealth> All => [.. _apps.Values];

    /// <summary>The app's, as the last look saw it; null when its container doesn't run (or the look hasn't seen it yet).</summary>
    public ServerAppHealth? Of(int appId) => _apps.GetValueOrDefault(appId);

    /// <summary>
    /// The servers (their engine IDs) whose list the last look couldn't read, in time or at all: whether their apps run is
    /// unknown, not "no".
    /// </summary>
    public IReadOnlySet<string> Unread => _unread;

    /// <summary>
    /// The apps (their keys, gb-&lt;slug&gt;) on the servers the last look couldn't read (<see cref="Unread"/>): they're not
    /// in <see cref="All"/> because nothing could be seen of them, not because they've stopped.
    /// </summary>
    public IReadOnlySet<string> UnreadApps => _unreadApps;

    /// <summary>When the last look ended; null before the first.</summary>
    public DateTime? LookedAt { get; private set; }

    /// <summary>Raised after each look, on its thread.</summary>
    public event Action? Updated;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(PassEvery, _time);
            do
            {
                try
                {
                    await LookAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Looking at the health of the apps on servers failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One look: every app on a server whose container runs, its agent asked for its health check.</summary>
    internal async Task LookAsync(CancellationToken ct)
    {
        using var caller = DockerCalls.As("server-health");
        if (!await _one.WaitAsync(0, ct)) return;
        try
        {
            List<AppDefinition> rows;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
                // Previews too: each a container of its own there, watched as any app on a server is.
                rows = await db.Apps.AsNoTracking().Where(a => a.EngineId != null).ToListAsync(ct);
            var found = new Dictionary<int, ServerAppHealth>();
            var unread = new HashSet<string>(StringComparer.Ordinal);
            var unreadApps = new HashSet<string>(StringComparer.Ordinal);
            if (rows.Count > 0)
            {
                var install = await servers.InstallIdAsync(ct);
                var groups = rows.GroupBy(r => r.EngineId!, StringComparer.Ordinal).ToList();
                var looks = await Task.WhenAll(groups.Select(g => LookOnAsync(g.Key, [.. g], install, ct)));
                for (var i = 0; i < groups.Count; i++)
                {
                    foreach (var h in looks[i].Seen) found[h.AppId] = h;
                    if (looks[i].Read) continue;
                    unread.Add(groups[i].Key);
                    foreach (var row in groups[i]) unreadApps.Add(row.ContainerName);
                }
            }
            // What's no longer seen is forgotten: a container another deploy replaced has another ID. A server that couldn't be
            // read keeps what was said of its containers.
            var ids = found.Values.Select(h => h.ContainerId).ToHashSet(StringComparer.Ordinal);
            var unreadIds = _apps.Values.Where(h => unread.Contains(h.EngineId)).Select(h => h.ContainerId).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _noCheck.Keys.Where(id => !ids.Contains(id) && !unreadIds.Contains(id)).ToList()) _noCheck.TryRemove(gone, out _);
            _apps = found;
            (_unread, _unreadApps) = (unread, unreadApps);
            LookedAt = _time.GetUtcNow().UtcDateTime;
        }
        finally
        {
            _one.Release();
        }
        try
        {
            Updated?.Invoke();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Something that follows the apps' health on servers failed");
        }
    }

    // One server's apps: its list as kept (read within the time limit), then each running app's agent, a few at a time,
    // within the same limit. Read: false when its list couldn't be read (in time, or at all), so nothing could be seen of its apps.
    private async Task<(List<ServerAppHealth> Seen, bool Read)> LookOnAsync(string engineId, List<AppDefinition> rows, string install, CancellationToken ct)
    {
        var seen = new List<ServerAppHealth>();
        if (engines.Get(engineId) is not { } engine || engine.Id == HomeEngine.HomeId || engine.Deploys is null) return (seen, true);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(EngineWait);
        IReadOnlyList<NetworkContainer> listed;
        try
        {
            listed = await engine.Containers.ListWithNetworksAsync(ContainerSnapshot.Followed, CancellationToken.None).WaitAsync(limit.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "The apps on {Engine} couldn't be looked at", engine.Name);
            return (seen, false);
        }
        try
        {
            var running = rows.Select(r => (Row: r, Container: ServerApps.ContainerOf(listed, r, install))).Where(x => x.Container is { Running: true }).ToList();
            var asked = new ServerAppHealth[running.Count];
            using var slots = new SemaphoreSlim(AgentsAtOnce);
            await Task.WhenAll(running.Select(async (x, i) =>
            {
                await slots.WaitAsync(CancellationToken.None);
                try
                {
                    asked[i] = await AskAsync(engine, x.Row, x.Container!, limit.Token, ct);
                }
                finally
                {
                    slots.Release();
                }
            }));
            seen.AddRange(asked);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "The apps on {Engine} couldn't all be looked at", engine.Name);
        }
        return (seen, true);
    }

    // One running app's agent asked for its health check (unless its image has none, as said within NoCheckKept).
    private async Task<ServerAppHealth> AskAsync(IEngine engine, AppDefinition row, NetworkContainer c, CancellationToken limit, CancellationToken ct)
    {
        string? status = null;
        DateTime? started = null;
        var known = true;
        var now = _time.GetUtcNow().UtcDateTime;
        if (!_noCheck.TryGetValue(c.Id, out var said) || now - said >= NoCheckKept)
        {
            try
            {
                if (await Ask(engine, c.Id, limit) is { } health)
                {
                    (status, started) = (health.Status, health.StartedAt);
                    if (status is null) _noCheck[c.Id] = now;
                    else _noCheck.TryRemove(c.Id, out _);
                }
                else known = false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Its agent didn't say (it's starting, or can't be reached now): its health is unknown until the next look.
                logger.LogDebug(ex, "{App}'s agent on {Engine} didn't say its health", row.Slug, engine.Name);
                known = false;
            }
        }
        return new ServerAppHealth(row.Id, row.Name, row.ContainerName, engine.Id, engine.Name, c.Id, c.Name, status, known, started,
            _time.GetUtcNow().UtcDateTime, row.CpuLimit, row.MemoryLimitMb);
    }
}
