using Gitberth.Data;
using Gitberth.Deploy;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Services;

/// <summary>The rolling release under way of an app, as its deploy's page, its app page and the API show it.</summary>
/// <param name="DeploymentId">The deploy that's rolling out.</param>
/// <param name="State">Where the release is (its stages, the stage under way, since when).</param>
/// <param name="Counts">Both versions' answers so far, as the edge counted them.</param>
/// <param name="StageEnds">When the stage under way ends by itself (UTC); null when it waits for Advance.</param>
/// <param name="Asked">What was asked of it and not taken up yet (Advance, Roll back).</param>
public sealed record RolloutView(int DeploymentId, RolloutState State, RolloutCounts Counts, DateTime? StageEnds, RolloutAsk? Asked);

/// <summary>Rolling releases, from the outside: what's under way, what's asked of it, and what start-up and Stop do with one.</summary>
public sealed partial class AppActions
{
    /// <summary>The app's rolling release under way, with both versions' counts; null when there's none.</summary>
    public async Task<RolloutView?> RolloutAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var dep = await db.Deployments.AsNoTracking()
            .Where(d => d.AppId == appId && d.Rollout != null && (d.Status == DeployStatus.RollingOut || d.Status == DeployStatus.Queued || d.Status == DeployStatus.Starting))
            .OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct);
        return dep is null ? null : await ViewAsync(dep, ct);
    }

    /// <summary>A deploy's rolling release (under way or ended), with its counts; null for a deploy without one.</summary>
    public async Task<RolloutView?> RolloutOfAsync(int deploymentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var dep = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deploymentId, ct);
        return dep?.Rollout is null ? null : await ViewAsync(dep, ct);
    }

    private async Task<RolloutView?> ViewAsync(Deployment dep, CancellationToken ct)
    {
        if (RolloutState.FromJson(dep.Rollout) is not { } state) return null;
        var counts = state.Counts ?? RolloutCounts.None;
        if (state.Running && analytics is not null)
        {
            try
            {
                counts = await analytics.RolloutAsync(dep.Id, ct);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
            {
                // The counts are shown as they were last saved.
            }
        }
        return new RolloutView(dep.Id, state, counts, state.Running ? state.StageEnds(RolloutMinute) : null, dep.RolloutAsk);
    }

    /// <summary>How long one of a rolling release's minutes lasts here (the deploy's, which the rig shortens).</summary>
    private TimeSpan RolloutMinute => pipeline?.RolloutMinute ?? TimeSpan.FromMinutes(1);

    /// <summary>
    /// Asks the app's rolling release under way for the next stage now (after the last, everyone), or to roll back. Null once
    /// asked (the deploy takes it up within a few seconds), else why not.
    /// </summary>
    public async Task<string?> AskRolloutAsync(int appId, RolloutAsk ask, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Operate);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is null) return "There's no such app.";
        var dep = await db.Deployments.AsNoTracking()
            .Where(d => d.AppId == appId && d.Status == DeployStatus.RollingOut && d.Rollout != null).OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct);
        if (dep is null || RolloutState.FromJson(dep.Rollout) is not { Running: true } state) return $"{app.Name} has no rolling release under way.";
        if (ask == RolloutAsk.Advance && state.Stage >= state.Stages.Count) return $"Everyone goes to {app.Name}'s new version already.";
        var written = await db.Deployments.Where(d => d.Id == dep.Id && d.Status == DeployStatus.RollingOut)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RolloutAsk, ask), ct).InPlainWords();
        if (written == 0) return $"{app.Name}'s rolling release has just ended.";
        audit?.Record(new Audit.AuditEntry(ask == RolloutAsk.Advance ? "app.rollout.advanced" : "app.rollout.rolled-back",
            ask == RolloutAsk.Advance
                ? (state.Stage + 1 >= state.Stages.Count ? $"Asked {app.Name}'s rolling release to send everyone to the new version (deploy #{Audit.AuditText.N(dep.Id)})."
                    : $"Asked {app.Name}'s rolling release for its next stage, {state.Stages[state.Stage + 1].Percent}% of visitors (deploy #{Audit.AuditText.N(dep.Id)}).")
                : $"Asked {app.Name}'s rolling release to roll back: everyone goes back to the running version (deploy #{Audit.AuditText.N(dep.Id)}).")
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName,
            Target = $"deploy #{Audit.AuditText.N(dep.Id)}",
            Correlation = Audit.AuditCorrelation.ForDeployment(dep.Id),
        });
        return null;
    }

    /// <summary>
    /// After a restart of Gitberth: each deploy whose rolling release was under way goes on where it was (queued again as a
    /// resume: no build, no release command). The deploys, for the log.
    /// </summary>
    public async Task<IReadOnlyList<int>> ResumeRolloutsAsync(DateTime startedAt, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rolling = await db.Deployments.Where(d => d.Status == DeployStatus.RollingOut && d.QueuedAt < startedAt).ToListAsync(ct);
        var resumed = new List<int>();
        foreach (var dep in rolling)
        {
            // Queued again (one statement, only while it's still rolling out), then given to the app's worker.
            var written = await db.Deployments.Where(d => d.Id == dep.Id && d.Status == DeployStatus.RollingOut)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeployStatus.Queued), ct).InPlainWords();
            if (written == 0) continue;
            queue.Enqueue(new DeployRequest(dep.AppId, dep.Id, Build: false, Image: dep.ImageTag, Resume: true));
            resumed.Add(dep.Id);
        }
        return resumed;
    }

    // Whether the app's deploy is rolling out now (Stop rolls it back first; Restart waits for it).
    private async Task<bool> RollingOutAsync(int appId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Deployments.AnyAsync(d => d.AppId == appId && d.Status == DeployStatus.RollingOut);
    }
}
