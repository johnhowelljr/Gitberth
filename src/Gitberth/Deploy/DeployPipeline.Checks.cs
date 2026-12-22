using Gitberth.Data;
using Gitberth.Git;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

public sealed partial class DeployPipeline
{
    /// <summary>
    /// Wait for checks before going live (<see cref="ChecksGate"/>): once its image is built, an automatic deploy of a new
    /// commit (or one asked to) waits for the commit's checks on its Git host before anything that runs is touched. While
    /// it waits, the deploy's row says what the checks are now (<see cref="Deployment.WaitingFor"/>), for its page and the
    /// app's. A preview waits under its parent's gate (copied onto it before each deploy) when that says previews wait too; an
    /// environment that lasts (staging) waits as production does.
    /// </summary>
    /// <param name="environment">The deploy is an environment's (staging): it waits whenever production's would.</param>
    /// <exception cref="DeployException">A wanted check failed, or they weren't done in time: the deploy ends Failed, and the running version stays.</exception>
    private async Task WaitForChecksAsync(AppDefinition app, Deployment dep, DeployRequest request, DeployLog log, CancellationToken ct, bool environment = false)
    {
        if (checksWaiter is null || !request.Build || !app.FromRepo || dep.CommitSha is not { Length: > 0 } sha) return;
        var gate = ChecksGate.FromJson(app.ChecksGate);
        if (!ChecksGate.Waits(gate, dep.Trigger, preview: app.IsPreview && !environment, asked: request.WaitForChecks)) return;
        // A plain Git server has no API to read checks from: Settings never lets it wait, so one that does goes on as before.
        if (RepoRef.Of(app.Owner, app.Repo) is PlainGitRepoRef)
        {
            log.Line("warning: a plain Git server has no checks Gitberth can read, so this deploy doesn't wait for any.");
            return;
        }
        log.Step(ChecksWaiter.Starting(gate, sha, app.Name));
        try
        {
            await checksWaiter.WaitAsync(gate, app.Owner, app.Repo, sha, line => SetWaitingAsync(dep, line), log, ct);
        }
        finally
        {
            await SetWaitingAsync(dep, null);
        }
    }

    // What the deploy waits for, on its row: written at once (one statement), so its page shows it while the deploy runs.
    private async Task SetWaitingAsync(Deployment dep, string? line)
    {
        dep.WaitingFor = line;
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        await db.Deployments.Where(d => d.Id == dep.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.WaitingFor, line), CancellationToken.None).InPlainWords();
    }
}
