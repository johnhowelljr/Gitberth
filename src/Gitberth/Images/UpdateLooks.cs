using Gitberth.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Git;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Images;

/// <summary>What Check for updates found for one app.</summary>
/// <param name="Text">What to say about it, in a sentence or two.</param>
/// <param name="Available">Something newer than what it runs is there.</param>
/// <param name="Problem">It couldn't be looked up; <paramref name="Text"/> says why.</param>
public sealed record UpdateLook(string Text, bool Available = false, bool Problem = false)
{
    /// <summary>It was looked up and nothing newer is there; false when there was nothing to look up (an image pinned to a digest, or gone from this host).</summary>
    public bool UpToDate => !Available && !Problem
        && (Text.StartsWith("Up to date", StringComparison.Ordinal) || Text.StartsWith("Nothing newer", StringComparison.Ordinal));
}

/// <summary>
/// Check for updates in any app's menu: asked now, whatever its Updates setting says and whenever the next check is due.
/// What an update is goes by what the app is made from: a newer image in its registry, a new commit on its branch, a new
/// build of a base image, a newer image of one of a Compose app's services, or a new version of Gitberth for its own
/// container. Nothing is pulled or changed; a new commit of an app that deploys on push is deployed, as it would be a
/// little later anyway.
/// </summary>
public sealed class UpdateLooks(UpdateService updates, UpdateGitberth gitberth, GitClient git, WatchState watch, IDbContextFactory<GitberthDb> dbFactory)
{
    /// <summary>
    /// Whether an app can be checked: every one but another engine's own container, which Gitberth didn't make and whose
    /// image it can't look up.
    /// </summary>
    public static bool Can(AppSummary app) => app.Engine is null || app.OnServer;

    /// <summary>Looks for something newer than what the app runs.</summary>
    /// <exception cref="RightsException">The person acting may not operate apps.</exception>
    public async Task<UpdateLook> LookAsync(AppSummary app, CancellationToken ct = default)
    {
        Rights.Demand(Act.Operate);
        if (app.Role == ContainerRole.Self) return await OwnAsync(ct);
        AppDefinition? row = null;
        if (app.AppId is int id)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            row = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
        }
        if (row is not { Deployed: true } || GitAppSettings.PullsOnServer(row)) return Of(await updates.CheckAsync(app.Key, ct));

        var found = new List<UpdateLook>();
        if (row.FromRepo) found.Add(await CommitAsync(row, ct));
        if (row.IsCompose) found.Add(await ServicesAsync(row, ct));
        if (await BasesAsync(row, ct) is { } bases) found.Add(bases);
        return Together(found, row);
    }

    // What's newer comes first, then what couldn't be looked up. With neither, the first says all there is: it's up to date.
    private static UpdateLook Together(List<UpdateLook> found, AppDefinition row)
    {
        var said = found.Where(f => f.Text.Length > 0).ToList();
        var telling = said.Where(f => f.Available).Concat(said.Where(f => f.Problem && !f.Available)).ToList();
        if (telling.Count > 0) return new(string.Join(" ", telling.Select(f => f.Text)), telling.Any(f => f.Available), !telling.Any(f => f.Available));
        return said.FirstOrDefault() ?? new(row.Source == AppSource.Upload
            ? "Nothing newer. Its files were uploaded, so a new upload is its update."
            : "Up to date.");
    }

    // ---- An image ----

    private static UpdateLook Of(UpdateStatus s) => new(s.Error ?? s.Line, s.Available, s.Error is not null);

    // ---- A new commit ----

    private async Task<UpdateLook> CommitAsync(AppDefinition app, CancellationToken ct)
    {
        RemoteInfo remote;
        try
        {
            remote = await git.LsRemoteAsync(RepoRef.Of(app.Owner, app.Repo), ct);
        }
        catch (GitException ex)
        {
            return new($"Can't look for new commits: {ex.Message}", Problem: true);
        }
        if (remote.Branches.FirstOrDefault(b => b.Name == app.Branch)?.Sha is not { } sha)
            return new($"Its branch {app.Branch} isn't in {app.RepoFullName} any more.", Problem: true);

        var commit = $"commit on {app.Branch} ({sha[..Math.Min(7, sha.Length)]})";
        if (string.Equals(sha, app.CurrentCommit, StringComparison.OrdinalIgnoreCase)) return new($"Up to date. It runs the newest {commit}.");
        if (RepoWatcher.StaysPromoted(app, sha)) return new($"Up to date. It stays on the preview you promoted until {app.Branch} gets a new commit.");

        DeployStatus? last;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            if (await db.Deployments.AnyAsync(d => d.AppId == app.Id && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning
                    || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting), ct))
                return new($"There's a new {commit}, and a deploy is under way.", Available: true);
            last = await db.Deployments.AsNoTracking().Where(d => d.AppId == app.Id && d.CommitSha == sha).OrderByDescending(d => d.Id)
                .Select(d => (DeployStatus?)d.Status).FirstOrDefaultAsync(ct);
        }
        if (app is { AutoDeploy: true, DesiredState: DesiredState.Running } && RepoWatcher.ShouldDeploy(app, sha, deployInProgress: false))
        {
            watch.CheckNow();
            return new($"There's a new {commit}. Gitberth is deploying it now.", Available: true);
        }
        return new(last switch
        {
            DeployStatus.Skipped => $"The newest {commit} was skipped. Deploy puts it live anyway.",
            DeployStatus.Failed or DeployStatus.RolledBack => $"The newest {commit} didn't deploy. Deploy tries it again.",
            // It ran before: somebody rolled the app back from it.
            DeployStatus.Succeeded => $"It runs an older version than the newest {commit}. Deploy puts that one live again.",
            _ => $"There's a new {commit}. Deploy puts it live.",
        }, Available: true);
    }

    // ---- A Compose app's services ----

    // The images its services pull, as its last deploy that worked ran them; what it builds itself is its base images' and its repo's.
    private async Task<UpdateLook> ServicesAsync(AppDefinition app, CancellationToken ct)
    {
        string? json;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            json = await db.Deployments.AsNoTracking().Where(d => d.AppId == app.Id && d.Status == DeployStatus.Succeeded).OrderByDescending(d => d.Id)
                .Select(d => d.Images).FirstOrDefaultAsync(ct);
        var ran = ComposeImages.Parse(json);
        var newer = new List<string>();
        var problems = new List<string>();
        var looked = 0;
        foreach (var image in ran.Refs.GroupBy(r => r.Value, StringComparer.Ordinal))
        {
            if (ImageReference.Parse(image.Key) is not { Digest: null } reference || ImageOrigins.NeverAsked(reference)) continue;
            looked++;
            var status = await updates.CheckImageAsync(reference, ran.Ids.GetValueOrDefault(image.First().Key), app.RegistryId, ct);
            if (status.Available) newer.Add(reference.Familiar);
            else if (status.Error is { } error) problems.Add($"{reference.Familiar} couldn't be checked: {error.Replace("Can't check: ", "", StringComparison.Ordinal)}");
        }
        if (newer.Count > 0)
            return new($"{BaseImageWords.NewBuild(BaseImages.Names(newer))}. {(app.FromRepo ? "Deploy without the build cache" : "Deploy")} pulls {(newer.Count == 1 ? "it" : "them")}.", Available: true);
        if (problems.Count > 0) return new(string.Join(" ", problems), Problem: true);
        return new(looked == 0 ? "" : "Up to date. Its services run the newest images of their tags.");
    }

    // ---- The images it's built on ----

    private async Task<UpdateLook?> BasesAsync(AppDefinition app, CancellationToken ct) =>
        await updates.CheckBasesAsync(app.Id, ct) is { Available: true } bases
            ? new($"{BaseImageWords.NewBuild(BaseImages.Names(bases.Newer.Select(l => l.Familiar)))}. Rebuild on its Overview brings {(bases.Newer.Count == 1 ? "it" : "them")} in.", Available: true)
            : null;

    // ---- Gitberth's own container ----

    private async Task<UpdateLook> OwnAsync(CancellationToken ct)
    {
        var state = await gitberth.CheckAsync(ct);
        if (state.CheckProblem is { } problem) return new($"Can't look for a new version: {problem}", Problem: true);
        return state.Latest is { } latest && UpdateGitberthRules.Newer(latest.Version, gitberth.Version)
            ? new($"Gitberth {latest.Version} is out. Settings › Updates installs it.", Available: true)
            : new($"Up to date. Gitberth {gitberth.Version} is the newest version.");
    }
}
