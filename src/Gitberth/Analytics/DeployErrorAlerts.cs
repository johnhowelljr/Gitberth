using System.Globalization;
using Gitberth.Data;
using Gitberth.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Analytics;

/// <summary>
/// The alert after a deploy: once a deploy's first <see cref="Window"/> on its app's domains are counted, their share of 5xx
/// answers is set against the hour before it (<see cref="Baseline"/>, the version before). When it jumped
/// (<see cref="Jumped"/>), Gitberth tells Settings › Notifications' destinations (<see cref="NotifyEvent.ErrorsAfterDeploy"/>)
/// and the app's page shows a banner with Roll back. Each deploy is judged once, and what was found is kept
/// (<see cref="AnalyticsStore.RecordCheckAsync"/>), so a restart neither judges it again nor forgets its banner.
/// </summary>
public sealed class DeployErrorAlerts(AnalyticsStore store, IDbContextFactory<GitberthDb> dbFactory, Notifier? notifier = null, ILogger<DeployErrorAlerts>? logger = null)
    : BackgroundService
{
    /// <summary>How long after a deploy its answers are counted for the alert: the whole minutes that start after it ended.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>What they're set against: the hour before the deploy ended, when the version before answered.</summary>
    public static readonly TimeSpan Baseline = TimeSpan.FromHours(1);

    /// <summary>The fewest requests in <see cref="Window"/> that can raise the alert: fewer say too little.</summary>
    public const int MinRequests = 50;

    /// <summary>The fewest 5xx answers in <see cref="Window"/> that can raise it.</summary>
    public const int MinErrors = 5;

    /// <summary>The lowest share of 5xx answers in <see cref="Window"/> that can raise it (5%).</summary>
    public const double MinShare = 0.05;

    /// <summary>How many times the hour before's share it must be.</summary>
    public const double Factor = 3;

    /// <summary>
    /// How long a minute of the alert lasts: a minute, but for the end-to-end rig's (TestTimings). The window is 10 of them
    /// (in whole minutes of counts, at least one), deploys are looked at once each, and a deploy is judged one after its
    /// window ends (at least 10 seconds: the counts are written every 5). What it says stays "10 minutes".
    /// </summary>
    internal TimeSpan MinuteLength { get; set; } = TimeSpan.FromMinutes(1);

    // One whose window ended more than an hour before (Gitberth was down meanwhile) isn't judged any more.
    internal static readonly TimeSpan Late = TimeSpan.FromHours(1);

    private TimeSpan Settle => MinuteLength < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : MinuteLength;

    /// <summary>The window, in seconds: 10 of its minutes, in whole minutes of counts (600 as installed).</summary>
    internal long WindowSeconds => Math.Max(60, (long)Math.Ceiling(MinuteLength.TotalSeconds * Window.TotalMinutes / 60) * 60);

    /// <summary>
    /// Whether the errors jumped: at least <see cref="MinRequests"/> requests and <see cref="MinErrors"/> 5xx answers after
    /// the deploy, at least <see cref="MinShare"/> of them 5xx, and at least <see cref="Factor"/> times the share of the hour
    /// before (no requests before counts as none of them 5xx).
    /// </summary>
    public static bool Jumped(long afterRequests, long afterErrors, long beforeRequests, long beforeErrors)
    {
        if (afterRequests < MinRequests || afterErrors < MinErrors) return false;
        var after = (double)afterErrors / afterRequests;
        var before = beforeRequests == 0 ? 0 : (double)beforeErrors / beforeRequests;
        // A hair of room, so 30% against 10% (0.3 and 0.30000000000000004 in floating point) is 3 times.
        return after >= MinShare && after + 1e-9 >= before * Factor;
    }

    /// <summary>
    /// The minutes a deploy that ended at <paramref name="finished"/> is judged on (unix seconds, [from, to)), and the start
    /// of the hour before them.
    /// </summary>
    public static (long From, long To, long BeforeFrom) Minutes(DateTime finished, long windowSeconds = 600)
    {
        var unix = AnalyticsStore.Unix(finished);
        // The minute it ended in had both versions answering: the window starts with the next.
        var from = unix - unix % 60 + 60;
        return (from, from + windowSeconds, unix - unix % 60 - (long)Baseline.TotalSeconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(MinuteLength);
        try
        {
            do
            {
                try
                {
                    await CheckAsync(DateTime.UtcNow, stop);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "Checking the errors after the latest deploys failed; it's tried again in a minute");
                }
            }
            while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Judges every deploy whose window is counted and that wasn't judged yet: records what it found, and tells about a
    /// jump. The checks found, for tests.
    /// </summary>
    public async Task<IReadOnlyList<DeployCheck>> CheckAsync(DateTime now, CancellationToken ct = default)
    {
        var window = WindowSeconds;
        var earliest = now - Late - TimeSpan.FromSeconds(window + 120);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var deploys = await db.Deployments.AsNoTracking()
            .Where(d => d.Status == DeployStatus.Succeeded && d.SkipReason == null && d.FinishedAt != null && d.FinishedAt > earliest)
            .OrderBy(d => d.Id).ToListAsync(ct);
        if (deploys.Count == 0) return [];
        var done = await store.CheckedAsync(deploys.Select(d => d.Id).ToList(), ct);
        var found = new List<DeployCheck>();
        foreach (var dep in deploys.Where(d => !done.Contains(d.Id)))
        {
            var (from, to, beforeFrom) = Minutes(dep.FinishedAt!.Value, window);
            // Not all counted yet, or too long ago.
            var unixNow = AnalyticsStore.Unix(now);
            if (unixNow < to + (long)Settle.TotalSeconds || unixNow > to + (long)Late.TotalSeconds) continue;
            var scope = $"a:{dep.AppId.ToString(CultureInfo.InvariantCulture)}";
            var after = await store.SumAsync(scope, AnalyticsStore.Minute, from, to, ct);
            var before = await store.SumAsync(scope, AnalyticsStore.Minute, beforeFrom, from - 60, ct);
            var check = new DeployCheck(dep.Id, dep.AppId, now, Jumped(after.Requests, after.S5, before.Requests, before.S5), after.Requests, after.S5, before.Requests, before.S5);
            if (!await store.RecordCheckAsync(check, ct)) continue;
            found.Add(check);
            if (check.Fired) await TellAsync(db, dep, check, ct);
        }
        return found;
    }

    private async Task TellAsync(GitberthDb db, Deployment dep, DeployCheck check, CancellationToken ct)
    {
        var app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == dep.AppId, ct);
        if (app is null) return;
        logger?.LogWarning("{App}'s server errors jumped after deploy #{Deployment}: {After} of its answers in the 10 minutes after it, {Before} in the hour before",
            app.Name, dep.Id, Share(check.AfterShare), Share(check.BeforeShare));
        if (notifier is null) return;
        var link = await notifier.LinkAsync($"apps/{dep.AppId.ToString(CultureInfo.InvariantCulture)}", ct);
        notifier.Publish(new Notice(NotifyEvent.ErrorsAfterDeploy, NoticeLevel.Critical, $"{app.Name}'s errors jumped after its deploy", Text(dep.Id, check),
            link, app.Name, app.ContainerName, check.At)
        {
            AppId = app.Id, DeploymentId = dep.Id, Commit = dep.CommitSha, Trigger = dep.Trigger.ToString(), Preview = app.IsPreview,
        });
    }

    /// <summary>What the alert says of a deploy's first minutes, in the notification and on the app's banner.</summary>
    public static string Text(int deploymentId, DeployCheck check) =>
        $"In the 10 minutes after deploy #{deploymentId.ToString(CultureInfo.InvariantCulture)}, {Share(check.AfterShare)} of its domains' answers were server errors "
        + $"(5xx: {check.AfterErrors.ToString("N0", CultureInfo.InvariantCulture)} of {check.AfterRequests.ToString("N0", CultureInfo.InvariantCulture)}), "
        + (check.BeforeRequests == 0 ? "and it had no requests in the hour before." : $"against {Share(check.BeforeShare)} in the hour before.");

    /// <summary>A share as the alert says it: 12%, 0.4%, 0%.</summary>
    public static string Share(double share) =>
        share == 0 ? "0%" : share >= 0.1 ? (share * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : (share * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";
}
