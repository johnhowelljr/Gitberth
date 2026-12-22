using System.Collections.Concurrent;
using Gitberth.Data;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

/// <summary>
/// Rolling releases (<see cref="RollingRelease"/>) inside the swap that keeps visitors on the running version while the new
/// one is checked (<see cref="SwapWithBridgeAsync"/>): once the new version passed its checks, Gitberth's edge splits the
/// app's visitors between the two, stage by stage, each version's answers counted apart; then everyone goes to the new one
/// and the swap ends as it always does, or everyone goes back and the new one is removed. The release is saved on the
/// deploy's row at each change (<see cref="RolloutState"/>): when Gitberth stops in the middle of one, both containers and
/// the split stay, and the deploy goes on from where it was once Gitberth is back (<see cref="DeployRequest.Resume"/>).
/// </summary>
public sealed partial class DeployPipeline
{
    /// <summary>How long one of a rolling release's minutes lasts: a minute, but for the end-to-end rig's (TestTimings).</summary>
    internal TimeSpan RolloutMinute { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How often a rolling release looks at what was asked of it, its counts and its clock.</summary>
    internal TimeSpan RolloutLook { get; set; } = TimeSpan.FromSeconds(2);

    // Each deploy's rolling release as it ended in the swap, for the deploy's row (RunAsync takes it).
    private readonly ConcurrentDictionary<int, RolloutState> _rolledOut = new();

    /// <summary>
    /// The deploys that roll out, when the app's settings say so: the ones that bring a new version (a push, a deploy by hand
    /// or a hook, a promote, an upload, a base image's rebuild). A rollback, a start, a scheduled restart, a settings change
    /// and a recovery go live for everyone at once.
    /// </summary>
    public static bool Rolls(DeployTrigger trigger) => trigger is DeployTrigger.Manual or DeployTrigger.Poll or DeployTrigger.Webhook or DeployTrigger.Retry
        or DeployTrigger.Promote or DeployTrigger.Hook or DeployTrigger.Upload or DeployTrigger.BaseImage;

    /// <summary>
    /// The rolling release this deploy runs: the app's, when it has one on, the deploy brings a new version, and the new
    /// version can run next to the old one with the edge splitting the visitors; else null, and the log says why when the
    /// app wanted one.
    /// </summary>
    private async Task<RollingRelease?> RolloutForAsync(AppDefinition app, DeployTrigger trigger, BridgeCheck bridge, DeployLog log)
    {
        if (RollingRelease.FromJson(app.RollingRelease) is not { } release || !Rolls(trigger)) return null;
        var hostnames = await domains.HostnamesAsync(app.Id);
        var why = RolloutRules.WhyNot(app, hostnames.Count > 0)
            ?? (!bridge.Ok ? bridge.Why ?? "the new version can't start next to the running one" : null)
            ?? (!domains.ThroughEdgeNow(app.Id)
                ? "its domains don't go through Gitberth's edge right now" + (domains.EdgeBlocked(app.Id) is { } blocked ? $" ({blocked.TrimEnd('.')})" : app.EdgeHeld is { } held ? $" ({held.TrimEnd('.')})" : "")
                : null);
        if (why is null) return release;
        log.Line($"This deploy goes live for everyone at once, not as a rolling release: {why}.");
        return null;
    }

    /// <summary>How a rolling release ended, for the swap that runs it.</summary>
    /// <param name="End">Done (everyone goes to the new version), rolled back or cancelled; null when Gitberth is stopping.</param>
    private sealed record RolloutVerdict(RolloutEnd? End, RolloutState State, RolloutCounts Counts, string? Why);

    /// <summary>
    /// Runs a rolling release: the edge gives the new version (<paramref name="candidate"/>) each stage's share of visitors;
    /// every <see cref="RolloutLook"/> it reads what was asked (Advance, Roll back), both versions' counts and the clock, and
    /// moves on (<see cref="RolloutState.Next"/>). Returns once everyone is to go to the new version, or back, or the deploy
    /// was cancelled, or Gitberth is stopping (then nothing changes: the release goes on once it's back).
    /// </summary>
    private async Task<RolloutVerdict> RollOutAsync(AppDefinition app, string candidate, RollingRelease? release, int deploymentId, RolloutState? resumed,
        DeployLog log, CancellationToken ct)
    {
        var state = resumed ?? RolloutState.Start(release!, candidate, DateTime.UtcNow);
        await SaveRolloutAsync(deploymentId, state, DeployStatus.RollingOut);
        if (resumed is null) log.Step($"Rolling release: {release!.Words()}.");
        else log.Step("Gitberth restarted during the rolling release: it goes on where it was.");
        await SplitAsync(app, log);
        log.Line(state.StageWords(RolloutMinute));
        var counts = RolloutCounts.None;
        while (true)
        {
            try
            {
                await Task.Delay(RolloutLook, ct);
            }
            catch (OperationCanceledException)
            {
            }
            if (ct.IsCancellationRequested)
                return lifetime.ApplicationStopping.IsCancellationRequested
                    ? new RolloutVerdict(null, state, counts, null)
                    : new RolloutVerdict(RolloutEnd.Cancelled, state, await RolloutCountsAsync(deploymentId), "Cancelled");
            // The new version stopped (or was removed): back. Docker not answering a moment isn't that.
            var seen = await _docker.InspectStateAsync(candidate);
            if (seen is { Running: false } || seen is null && !await _docker.ContainerExistsAsync(candidate))
                return new RolloutVerdict(RolloutEnd.RolledBack, state, await RolloutCountsAsync(deploymentId),
                    $"Rolled back: the new version stopped during the rolling release{(seen is null ? "" : $" (exit code {seen.ExitCode})")}");
            var asked = await TakeAskAsync(deploymentId);
            counts = await RolloutCountsAsync(deploymentId);
            switch (state.Next(DateTime.UtcNow, asked, counts, RolloutMinute))
            {
                case RolloutStep.Stay:
                    continue;
                case RolloutStep.RollBack:
                    return new RolloutVerdict(RolloutEnd.RolledBack, state, counts, asked == RolloutAsk.RollBack
                        ? "Rolled back by hand"
                        : "Rolled back by itself: the new version's share of server errors went well above the running version's");
                case RolloutStep.Next:
                    state = state.Advanced(DateTime.UtcNow);
                    await SaveRolloutAsync(deploymentId, state);
                    log.Step((asked == RolloutAsk.Advance ? "Advanced by hand. " : "") + state.StageWords(RolloutMinute));
                    log.Line($"So far: {counts.Words()}.");
                    await SplitAsync(app, log);
                    continue;
                default:
                    // Everyone: the split ends with this state (its share is 100), and the swap sends them all to the new version.
                    state = state.Advanced(DateTime.UtcNow) with { Counts = counts };
                    await SaveRolloutAsync(deploymentId, state);
                    log.Step((asked == RolloutAsk.Advance ? "Advanced by hand. " : "") + "Everyone goes to the new version.");
                    log.Line($"So far: {counts.Words()}.");
                    return new RolloutVerdict(RolloutEnd.Done, state, counts, "Everyone went to the new version.");
            }
        }
    }

    /// <summary>
    /// A rolling release that didn't reach everyone: saved as ended (so the edge stops splitting), everyone goes back to the
    /// running version, and the new one is removed (<see cref="ComeHomeAsync"/>). The deploy ends rolled back, or cancelled.
    /// </summary>
    private async Task<SwapOutcome> RollBackAsync(AppDefinition app, int deploymentId, RolloutVerdict verdict, DeployLog log)
    {
        var ended = verdict.State with { Ended = verdict.End, EndedAt = DateTime.UtcNow, Why = verdict.Why, Counts = verdict.Counts };
        _rolledOut[deploymentId] = ended;
        await SaveRolloutAsync(deploymentId, ended);
        log.Step(verdict.End == RolloutEnd.Cancelled ? "Cancelled: everyone goes back to the running version." : $"{verdict.Why}. Everyone goes back to the running version.");
        log.Line($"So far: {verdict.Counts.Words()}.");
        await ComeHomeAsync(app, log);
        return verdict.End == RolloutEnd.Cancelled
            ? new SwapOutcome(false, false, "Cancelled", Cancelled: true,
                CancelledHow: "The rolling release was rolled back: everyone is on the running version again, and the new version was removed.")
            : new SwapOutcome(false, true, $"{verdict.Why} ({verdict.Counts.Words()}).", OldKeptRunning: true, RolloutBack: true);
    }

    /// <summary>A rolling release resumed after a restart whose new version isn't running any more: it ends rolled back.</summary>
    private async Task<SwapOutcome> ResumedGoneAsync(AppDefinition app, int deploymentId, RolloutState state, DeployLog log) =>
        await RollBackAsync(app, deploymentId, new RolloutVerdict(RolloutEnd.RolledBack, state, await RolloutCountsAsync(deploymentId),
            "Rolled back: the new version wasn't running when Gitberth came back"), log);

    /// <summary>The rolling release this deploy left when Gitberth stopped, while it's still under way; null for none.</summary>
    private async Task<RolloutState?> ResumedRolloutAsync(int deploymentId)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var json = await db.Deployments.AsNoTracking().Where(d => d.Id == deploymentId).Select(d => d.Rollout).FirstOrDefaultAsync(CancellationToken.None);
        return RolloutState.FromJson(json) is { Running: true } state ? state : null;
    }

    // The edge takes the release's share now: a sync writes its configuration (DomainService.PlanEdgeAsync reads the deploy's row).
    private async Task SplitAsync(AppDefinition app, DeployLog log)
    {
        try
        {
            var report = await domains.SyncAsync(CancellationToken.None);
            var hostnames = await domains.HostnamesAsync(app.Id);
            foreach (var note in report.Notes.Where(n => n.Problem && (n.Hostname is null || hostnames.Contains(n.Hostname)))) log.Line("warning: " + note.Text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Splitting the visitors of {App} for its rolling release failed", app.Slug);
            log.Line("warning: Gitberth's edge couldn't take the release's share yet: " + ex.Message);
        }
    }

    // Both versions' counts so far; none when analytics.db can't be read (the release goes on by its clock).
    private async Task<RolloutCounts> RolloutCountsAsync(int deploymentId)
    {
        if (analytics is null) return RolloutCounts.None;
        try
        {
            return await analytics.RolloutAsync(deploymentId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Reading the counts of deploy {DeploymentId}'s rolling release failed", deploymentId);
            return RolloutCounts.None;
        }
    }

    // What a person asked of the release (Advance, Roll back), taken: cleared only when it's still the same ask.
    private async Task<RolloutAsk?> TakeAskAsync(int deploymentId)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var ask = await db.Deployments.AsNoTracking().Where(d => d.Id == deploymentId).Select(d => d.RolloutAsk).FirstOrDefaultAsync(CancellationToken.None);
        if (ask is not { } taken) return null;
        await db.Deployments.Where(d => d.Id == deploymentId && d.RolloutAsk == taken)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RolloutAsk, (RolloutAsk?)null), CancellationToken.None).InPlainWords();
        return taken;
    }

    // The release on the deploy's row (one statement), with its status when it starts.
    private async Task SaveRolloutAsync(int deploymentId, RolloutState state, DeployStatus? status = null)
    {
        var json = RolloutState.ToJson(state);
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        if (status is { } now)
            await db.Deployments.Where(d => d.Id == deploymentId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Rollout, json).SetProperty(d => d.Status, now), CancellationToken.None).InPlainWords();
        else
            await db.Deployments.Where(d => d.Id == deploymentId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Rollout, json), CancellationToken.None).InPlainWords();
    }

    /// <summary>
    /// The release as the deploy ended, for its row: how the swap left it (<see cref="_rolledOut"/>), with its end when the
    /// swap went on after it (everyone went to the new version, and the swap worked or didn't).
    /// </summary>
    private RolloutState? RolloutEndOf(int deploymentId, SwapOutcome outcome)
    {
        if (!_rolledOut.TryRemove(deploymentId, out var state)) return null;
        if (state.Ended is not null) return state;
        return state with
        {
            Ended = outcome.Ok ? RolloutEnd.Done : outcome.Cancelled ? RolloutEnd.Cancelled : RolloutEnd.RolledBack,
            EndedAt = DateTime.UtcNow,
            Why = outcome.Ok ? "Everyone went to the new version." : outcome.Error,
        };
    }
}
