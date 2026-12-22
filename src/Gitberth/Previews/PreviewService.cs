using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Previews;

/// <summary>A Git app's preview settings, as its Settings tab edits them.</summary>
/// <param name="Limit">How many previews may run at once.</param>
/// <param name="ExpiryDays">A preview with no new commit for this many days is removed.</param>
/// <param name="Forks">Also preview pull requests from forks.</param>
/// <param name="Protect">Put previews' domains behind Cloudflare Access.</param>
/// <param name="Databases">What each preview gets for its database: none of its own, an empty one, or a copy of production's.</param>
/// <param name="ForkSecrets">Previews of pull requests from forks get the app's secret variables too (only with <paramref name="Forks"/>).</param>
/// <param name="HostAccess">
/// Previews and environments of the repo's own branches get the app's extra permissions (<see cref="AppDefinition.PreviewHostAccess"/>):
/// only an Owner or Admin changes it.
/// </param>
public sealed record PreviewSettings(PreviewMode Mode, int Limit, int ExpiryDays, bool Forks, bool Protect, PreviewDatabaseMode Databases = PreviewDatabaseMode.Empty,
    bool ForkSecrets = false, bool HostAccess = false)
{
    public static PreviewSettings Of(AppDefinition app) =>
        new(app.PreviewMode, app.PreviewLimit, app.PreviewExpiryDays, app.PreviewForks, app.ProtectPreviews, app.PreviewDatabases, app.PreviewForkSecrets, app.PreviewHostAccess);

    /// <summary>Why they can't be saved, or null.</summary>
    public string? Problem =>
        Limit is < 1 or > 20 ? "Between 1 and 20 previews can run at once."
        : ExpiryDays is < 1 or > 365 ? "Previews are removed after 1 to 365 days without a new commit."
        : null;
}

/// <summary>A variable each preview gets a database of its own for, and where that database goes.</summary>
/// <param name="Server">Postgres: the server; Redis: a container of the preview's own.</param>
public sealed record PreviewDatabaseOf(string Variable, DatabaseKind Kind, string Server);

/// <summary>What an app's previews get for their databases (<see cref="PreviewService.DatabasesAsync"/>).</summary>
/// <param name="Shared">Variables that would still give them production's database: a preview's deploy stops for them.</param>
/// <param name="Own">Variables each preview gets a database of its own for.</param>
public sealed record PreviewDatabasesView(IReadOnlyList<PreviewDatabases.Shared> Shared, IReadOnlyList<PreviewDatabaseOf> Own)
{
    public static readonly PreviewDatabasesView None = new([], []);
}

/// <summary>What saving a Git app's preview settings did.</summary>
/// <param name="Problem">Why nothing was saved; null when the settings were.</param>
/// <param name="Warning">They were saved, but the previews' domains didn't follow in Cloudflare yet: why.</param>
public sealed record PreviewSave(string? Problem, string? Warning = null);

/// <summary>One preview, as its parent's Previews tab lists it.</summary>
/// <param name="Key">Its own page's key: its container's name.</param>
/// <param name="Url">The pull request on GitHub, or the branch.</param>
/// <param name="Domain">Its domain, when it has one.</param>
/// <param name="LanUrl">Where the LAN reaches its web port.</param>
/// <param name="DeploymentId">Its newest deploy, for its log.</param>
/// <param name="CanPromote">It runs a commit production can build.</param>
/// <param name="Host">Its repo's host: a GitLab merge request's preview is "MR !12".</param>
/// <param name="HeadRepo">A Bitbucket pull request's fork, which its commits come from (production can't build them).</param>
public sealed record PreviewRow(int AppId, string Key, string Name, PreviewKind Kind, string Branch, int? PullRequest, string? Title, string Url,
    PreviewState State, string StateText, string? Commit, string? CommitMessage, string? Domain, string? LanUrl, DateTime LastActivityAt, DateTime ExpiresAt,
    int? DeploymentId, bool CanPromote, bool FromFork, bool Running, GitHost Host = GitHost.GitHub, string? HeadRepo = null)
{
    public string Label => PreviewNames.Label(Kind, Branch, PullRequest, Host);
}

/// <summary>What a preview's own page says about it.</summary>
/// <param name="ParentKey">The parent's page's key.</param>
/// <param name="LeftOut">The parent's host folders, which the preview doesn't mount.</param>
/// <param name="Host">Its repo's host.</param>
public sealed record PreviewOf(PreviewInfo Info, int ParentId, string ParentName, string ParentKey, IReadOnlyList<string> LeftOut, string Url, GitHost Host = GitHost.GitHub)
{
    public string Label => PreviewNames.Label(Info.Kind, Info.Branch, Info.PullRequest, Host);
}

/// <summary>
/// Preview deployments: each branch or pull request of a Git app that gets one runs as an app of its own (its own slug,
/// container, image repository, queue slot, lock, volumes and domain) with its parent's settings and its parent's
/// variables for previews. The watcher hands every pass's view of a repo to <see cref="CheckRepoAsync"/>, which makes,
/// updates and removes previews (<see cref="PreviewPlanner"/>) and starts their deploys within the parent's limit. The
/// Previews tab lists them and acts on them; Promote builds a preview's commit as production.
/// </summary>
/// <param name="hostPorts">Picks a preview's host port; without it (in tests) the first one no saved port has from its container port up.</param>
/// <param name="gate">One change to previews at a time, shared with deleting an app (AppActions); without it, one of its own.</param>
/// <param name="gitLab">GitLab's API, for a GitLab project's merge requests; without it (in older tests) a GitLab app's previews have none.</param>
/// <param name="home">This host's engine, where the previews of its apps run; an app on a server's run on the same server, each a container of its own there.</param>
/// <param name="serverApps">Where a preview on a server runs and is reached (its container there, its address); without it (in older tests) none is read.</param>
public sealed partial class PreviewService(
    IDbContextFactory<GitberthDb> dbFactory,
    AppActions actions,
    AppService apps,
    DomainService domains,
    GitHubPulls pulls,
    GitClient git,
    Engines.HomeEngine home,
    ActivityLog activity,
    WatchState watch,
    ILogger<PreviewService> logger,
    HostPortMap? hostPorts = null,
    PreviewGate? gate = null,
    RepoVariables? repoVariables = null,
    Security.SecretProtector? protector = null,
    Audit.AuditLog? audit = null,
    Databases.DatabaseService? databases = null,
    GitLabApi? gitLab = null,
    Backup.RestoreGate? restoreGate = null,
    GiteaApi? gitea = null,
    BitbucketApi? bitbucket = null,
    ServerApps? serverApps = null)
{
    /// <summary>How often a repo's pull requests are asked for at most when nothing says they changed.</summary>
    internal TimeSpan PullsEvery { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The clock the planner reads; tests move it.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    // One change to previews at a time: the watcher's pass, a removal by hand, a settings save, a promote, and an app
    // being deleted with its previews.
    private readonly PreviewGate _gate = gate ?? new PreviewGate();
    private readonly IDockerCli _docker = home.Cli;

    /// <summary>A repo's open pull requests as GitHub last listed them, and the heads the repo listed then.</summary>
    /// <param name="Forks">Pull requests from forks are in it with their heads (a Bitbucket fork's read from the fork), for an app that previews them.</param>
    /// <param name="Soon">Some Bitbucket forks weren't read in this look (<see cref="ForkReadsPerLook"/>): the list is asked for again at the next pass.</param>
    private sealed record PullCache(DateTime At, IReadOnlyList<PullRequestInfo>? Pulls, IReadOnlyDictionary<int, string> Heads, string? Error, bool Forks = true,
        bool Soon = false);

    // A fork Gitberth couldn't read, by fork and why: said once in Gitberth's log, not at every look.
    private readonly ConcurrentDictionary<string, string> _forkProblems = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The most Bitbucket forks one look at a repo reads with git (ls-remote), however many pull requests come from forks.
    /// A fork whose pull requests still name the commits read before isn't read again, so this counts only new pull requests
    /// and new commits; the rest are read at the next passes, the longest waiting first. It keeps one repo's look, inline in
    /// the watcher's pass, from holding up every app's.
    /// </summary>
    internal int ForkReadsPerLook { get; set; } = 8;

    // A Bitbucket fork's branches as its last ls-remote read them (null when it couldn't be read), and when, by the repo
    // whose pull requests come from it and the fork.
    private sealed record ForkTips(RemoteInfo? Tips, DateTime At);

    private readonly ConcurrentDictionary<string, ForkTips> _forkTips = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, PullCache> _pulls = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The Settings key that keeps the commits a parent's previews aren't made for: every branch's commit when branch
    /// previews were turned on, and a preview's commit when it expired or was removed by hand. Not a setting anyone edits.
    /// </summary>
    public static string SkipsKey(int parentId) => $"previews.skip.{parentId.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Why GitHub's pull requests of the repo couldn't be read last time, or null.</summary>
    public string? PullsProblem(string owner, string repo) => _pulls.TryGetValue($"{owner}/{repo}", out var cache) ? cache.Error : null;

    // ---- The watcher's pass ----

    /// <summary>
    /// One repo's previews, on a watcher pass: for each parent that has previews on, the planner's changes (new previews,
    /// new commits, removals), then the deploys that are due, within the parent's limit.
    /// </summary>
    /// <param name="watched">The repo's watched apps (Git apps that deploy by themselves and are meant to run).</param>
    /// <param name="poked">GitHub told about the repo: its pull requests are asked for now, and deploys count as GitHub's.</param>
    /// <param name="busy">Apps with a deploy queued or under way.</param>
    public async Task CheckRepoAsync(string owner, string repo, RemoteInfo remote, bool poked, IReadOnlyList<AppDefinition> watched,
        IReadOnlySet<int> busy, CancellationToken ct = default)
    {
        // While a restore runs, previews wait: they're made again once their parents are back.
        if (restoreGate?.Holding == true) return;
        var parents = watched.Where(a => a.ParentAppId is null && a.PreviewMode != PreviewMode.Off).ToList();
        if (parents.Count == 0) return;
        var open = await PullsAsync(owner, repo, remote.PullHeads, poked, parents.Any(p => p.PreviewForks), ct);
        // Bitbucket shortens a pull request's commit, and has no refs of its own for one: its head is its branch's tip here
        // (a fork's was read from the fork).
        if (open is not null && RepoRef.HostOf(owner) == GitHost.Bitbucket)
            open = [.. open.Select(p => !p.FromFork && remote.Branches.FirstOrDefault(b => b.Name == p.HeadRef) is { } branch ? p with { HeadSha = branch.Sha } : p)];
        // A Forgejo or Gitea pull request is from this repo only when its head is one of the repo's branches: one pushed for
        // review (AGit) needs only read access, so it's previewed only as a fork's is, when the app allows forks.
        if (open is not null && RepoRef.HostOf(owner) == GitHost.Gitea)
            open = [.. open.Select(p => !p.FromFork && !remote.Branches.Any(b => b.Name == p.HeadRef) ? p with { FromFork = true } : p)];
        var trigger = poked ? DeployTrigger.Webhook : DeployTrigger.Poll;
        foreach (var parent in parents)
        {
            try
            {
                await _gate.WaitAsync(ct);
                try
                {
                    await CheckParentAsync(parent.Id, remote, open, ct);
                    await DeployDueAsync(parent.Id, trigger, busy, ct);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Checking the previews of {App} failed", parent.Name);
            }
        }
    }

    /// <summary>
    /// Previews whose parent is gone or has previews turned off: removed on any pass, whatever their repo, so turning
    /// previews off finishes even when the removal was cut short.
    /// </summary>
    public async Task TidyAsync(CancellationToken ct = default)
    {
        if (restoreGate?.Holding == true) return;
        List<(int Id, int? Parent)> orphans;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var previews = await db.Apps.AsNoTracking().Where(a => a.ParentAppId != null).Select(a => new { a.Id, a.ParentAppId }).ToListAsync(ct);
            if (previews.Count == 0) return;
            var on = (await db.Apps.AsNoTracking().Where(a => a.ParentAppId == null && a.PreviewMode != PreviewMode.Off).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
            // An environment lasts whatever the previews: it goes only with its parent.
            var parents = (await db.Apps.AsNoTracking().Where(a => a.ParentAppId == null).Select(a => a.Id).ToListAsync(ct)).ToHashSet();
            var lasting = (await db.Previews.AsNoTracking().Where(p => p.Kind == PreviewKind.Environment).Select(p => p.AppId).ToListAsync(ct)).ToHashSet();
            orphans = previews.Where(p => lasting.Contains(p.Id) ? !parents.Contains(p.ParentAppId!.Value) : !on.Contains(p.ParentAppId!.Value))
                .Select(p => (p.Id, p.ParentAppId)).ToList();
        }
        if (orphans.Count == 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var (id, _) in orphans) await RemoveCoreAsync(id, "previews were turned off", ct, unlessEnvironment: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // The open pull requests: asked for again when the repo lists a new or moved pull request head, when GitHub told about
    // the repo, when an app previews forks now and the list was made without their heads, or every PullsEvery; null when
    // GitHub hasn't answered yet.
    private async Task<IReadOnlyList<PullRequestInfo>?> PullsAsync(string owner, string repo, IReadOnlyList<RemotePull> heads, bool poked, bool forks, CancellationToken ct)
    {
        var key = $"{owner}/{repo}";
        var now = Now();
        var current = heads.GroupBy(h => h.Number).ToDictionary(g => g.Key, g => g.Last().Sha);
        _pulls.TryGetValue(key, out var cache);
        var changed = cache is null || cache.Heads.Count != current.Count || current.Any(h => !cache.Heads.TryGetValue(h.Key, out var sha) || sha != h.Value);
        if (cache is not null && !poked && !changed && !cache.Soon && now - cache.At < PullsEvery && (cache.Forks || !forks)) return cache.Pulls;
        try
        {
            // A GitLab project's merge requests, through GitLab's API; a GitHub repo's pull requests through GitHub's; and so on.
            // A plain Git server has none: its branches get previews. A Bitbucket pull request from a fork has its commits in the
            // fork: its head is read from there, and the forks this look left are read at the next pass.
            var more = false;
            async Task<List<PullRequestInfo>> BitbucketAsync(BitbucketRepoRef bitbucketRepo)
            {
                var (found, left) = await BitbucketPullsAsync(bitbucketRepo, forks, ct);
                more = left;
                return found;
            }
            var list = RepoRef.Of(owner, repo) switch
            {
                GitLabRepoRef project => gitLab is not null ? await gitLab.ListOpenMergeRequestsAsync(project, ct) : throw new GitLabApiException("GitLab isn't set up in this Gitberth."),
                GiteaRepoRef giteaRepo => gitea is not null ? await gitea.ListOpenPullsAsync(giteaRepo, ct) : [],
                BitbucketRepoRef bitbucketRepo => bitbucket is not null ? await BitbucketAsync(bitbucketRepo) : [],
                PlainGitRepoRef => [],
                _ => await pulls.ListOpenAsync(owner, repo, ct),
            };
            _pulls[key] = new PullCache(now, list, current, null, forks, more);
            return list;
        }
        catch (HostApiException ex)
        {
            if (cache?.Error != ex.Message) logger.LogWarning("Can't list the pull requests of {Repo}: {Error}", key, ex.Message);
            // Asked again in PullsEvery, or sooner when the repo's pull requests change again.
            _pulls[key] = new PullCache(now, cache?.Pulls, current, ex.Message, cache?.Forks ?? true);
            return cache?.Pulls;
        }
    }

    /// <summary>
    /// A Bitbucket repo's open pull requests. One of the repo's own branches takes its whole SHA from the repo's ls-remote
    /// (<see cref="CheckRepoAsync"/>); one from a fork from the fork's, read with Bitbucket's sign-in, when an app here
    /// previews forks (else it's left out, and no fork is asked). A fork is read again only when a pull request from it names
    /// a commit it didn't have then (Bitbucket's short hash), at most <see cref="ForkReadsPerLook"/> forks a look, one never
    /// read first, then the longest waiting (More: some are left for the next pass); one Gitberth couldn't read is tried
    /// again after <see cref="PullsEvery"/>. A fork Gitberth can't read, whose branch is gone, or that waits its turn, gives
    /// its pull request no head: it's still open, but gets no preview yet, and one it has stays as it is.
    /// </summary>
    private async Task<(List<PullRequestInfo> Pulls, bool More)> BitbucketPullsAsync(BitbucketRepoRef repo, bool forks, CancellationToken ct)
    {
        var list = await bitbucket!.ListOpenPullsAsync(repo, ct);
        if (!forks) return (list.Where(p => !p.FromFork).ToList(), false);
        var now = Now();
        string Key(BitbucketRepoRef fork) => $"{repo.FullName}|{fork.FullName}";
        // The pull request's whole head, as its fork's last read gave it, while that's still the commit Bitbucket names.
        string? Known(PullRequestInfo p, BitbucketRepoRef fork) =>
            p.HeadSha.Length > 0 && _forkTips.TryGetValue(Key(fork), out var t) && t.Tips?.Branches.FirstOrDefault(b => b.Name == p.HeadRef)?.Sha is { } sha
            && sha.StartsWith(p.HeadSha, StringComparison.OrdinalIgnoreCase) ? sha : null;
        var fromForks = list.Where(p => p.FromFork).Select(p => (Pull: p, Fork: PreviewNames.BitbucketFork(p.HeadRepo))).ToList();
        var due = fromForks.Where(x => x.Fork is not null && Known(x.Pull, x.Fork) is null)
            .Select(x => (x.Fork!, x.Pull.Number)).DistinctBy(x => x.Item1.FullName, StringComparer.OrdinalIgnoreCase)
            .Where(x => !_forkTips.TryGetValue(Key(x.Item1), out var t) || t.Tips is not null || now - t.At >= PullsEvery)
            .OrderBy(x => _forkTips.TryGetValue(Key(x.Item1), out var t) ? t.At : DateTime.MinValue)
            .ToList();
        var readNow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fork, number) in due.Take(ForkReadsPerLook))
        {
            RemoteInfo? tip;
            try
            {
                tip = await git.LsRemoteAsync(fork, ct);
                _forkProblems.TryRemove(fork.FullName, out _);
            }
            catch (GitException ex)
            {
                tip = null;
                if (!_forkProblems.TryGetValue(fork.FullName, out var said) || said != ex.Message)
                    logger.LogWarning("Can't read {Fork}, the fork pull request #{Number} of {Repo} comes from, so it gets no preview: {Error}",
                        fork.FullName, number, repo.FullName, ex.Message);
                _forkProblems[fork.FullName] = ex.Message;
            }
            _forkTips[Key(fork)] = new ForkTips(tip, now);
            readNow.Add(Key(fork));
        }
        // A fork no open pull request comes from any more is forgotten.
        var sources = fromForks.Where(x => x.Fork is not null).Select(x => Key(x.Fork!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _forkTips.Keys.Where(k => k.StartsWith(repo.FullName + "|", StringComparison.OrdinalIgnoreCase) && !sources.Contains(k)).ToList())
            _forkTips.TryRemove(gone, out _);
        var all = new List<PullRequestInfo>();
        foreach (var p in list)
        {
            if (!p.FromFork)
            {
                all.Add(p);
                continue;
            }
            var fork = PreviewNames.BitbucketFork(p.HeadRepo);
            // Read in this look: its branch's tip now; else the one read before, while it's still the pull request's commit.
            var sha = fork is null ? ""
                : readNow.Contains(Key(fork)) ? _forkTips[Key(fork)].Tips?.Branches.FirstOrDefault(b => b.Name == p.HeadRef)?.Sha ?? ""
                : Known(p, fork) ?? "";
            all.Add(p with { HeadSha = sha, HeadRepo = fork?.FullName });
        }
        return (all, due.Count > ForkReadsPerLook);
    }

    private async Task CheckParentAsync(int parentId, RemoteInfo remote, IReadOnlyList<PullRequestInfo>? open, CancellationToken ct)
    {
        AppDefinition? parent;
        List<PreviewInfo> infos;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            parent = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Volumes).Include(a => a.Networks).AsSplitQuery()
                .FirstOrDefaultAsync(a => a.Id == parentId, ct);
            infos = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == parentId).ToListAsync(ct);
        }
        if (parent is null) return;
        // The branches its environments follow get no preview of their own: they're the environments'.
        var lasting = infos.Where(i => i.IsEnvironment).Select(i => i.Pattern ?? i.Branch).Where(b => b.Length > 0).ToList();
        infos = infos.Where(i => !i.IsEnvironment).ToList();
        var skips = await LoadSkipsAsync(parentId, ct);
        var host = RepoRef.HostOf(parent.Owner);
        var existing = infos.Select(i => new ExistingPreview(i.AppId, i.Kind, i.Branch, i.PullRequest, i.Title, i.HeadSha, i.FromFork, i.LastActivityAt, host)).ToList();
        var plan = PreviewPlanner.Plan(new PreviewSettingsFacts(parent.PreviewMode, parent.Branch, parent.PreviewForks, parent.PreviewExpiryDays,
                Detection.VercelGit.FromJson(parent.VercelSwitches), lasting),
            remote.Branches, open, remote.PullHeads, existing, skips, Now());

        foreach (var removal in plan.Remove)
        {
            var reason = removal.Reason;
            // Closed or merged: GitHub (or GitLab) says which, when it can.
            if (reason == PreviewPlanner.ClosedReason && infos.FirstOrDefault(i => i.AppId == removal.AppId)?.PullRequest is int number)
                reason = await MergedAsync(parent, number, ct) switch
                {
                    true => "the pull request was merged",
                    false => "the pull request was closed",
                    null => reason,
                };
            await RemoveCoreAsync(removal.AppId, reason, ct);
        }
        List<PreviewInfo> forked = [];
        if (plan.Update.Count > 0)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var now = Now();
            foreach (var u in plan.Update)
            {
                var row = await db.Previews.FirstOrDefaultAsync(p => p.AppId == u.AppId, ct);
                if (row is null) continue;
                row.HeadSha = u.HeadSha;
                row.Title = u.Title;
                if (u.NewCommit) row.LastActivityAt = now;
                if (u.BecameFork && !row.FromFork)
                {
                    row.FromFork = true;
                    forked.Add(row);
                }
            }
            await db.SaveChangesAsync(ct);
        }
        // A preview put right as a fork's (one made before Gitberth told a Forgejo or Gitea AGit pull request for one): what
        // reaches the host, and the app's secrets unless it gives them, leave its container now, with a deploy without a
        // build; one with a new commit gets them with that commit's deploy.
        foreach (var info in forked)
        {
            var label = PreviewNames.Label(info.Kind, info.Branch, info.PullRequest, host);
            logger.LogWarning("{Host} says the pull request of the preview of {App} for {Preview} is someone else's code: it's a fork's preview from now on",
                GitHostWords.NameOf(parent.Owner), parent.Name, label);
            await activity.AddAsync(parent.ContainerName, parent.Id, ActivityKind.Event,
                $"Preview {label} is a fork's from now on: {GitHostWords.NameOf(parent.Owner)} says its code is someone else's.", ActivityTone.Warning, ct);
            audit?.Record(new Audit.AuditEntry("preview.fork", $"Marked the preview of {parent.Name} for {label} as a fork's: {GitHostWords.NameOf(parent.Owner)} says its pull request is someone else's code, so it runs as one from now on.")
            {
                AppId = parent.Id, AppName = parent.Name, Container = parent.ContainerName,
                Target = PreviewNames.Name(parent.Name, info.Kind, info.Branch, info.PullRequest, host),
                Changes = [new("From a fork", "no", "yes")],
            });
        }
        await ApplyAgainAsync(forked.Where(f => plan.Update.First(u => u.AppId == f.AppId) is { NewCommit: false }).Select(f => f.AppId).ToList(), ct);
        foreach (var target in plan.Create)
        {
            try
            {
                await CreateAsync(parent, target, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or DockerApiException or HttpRequestException or TimeoutException)
            {
                logger.LogWarning(ex, "Couldn't make the preview of {App} for {Preview}", parent.Name, PreviewNames.Label(target.Kind, target.Branch, target.PullRequest, host));
            }
        }
        if (!SameSkips(skips, plan.Skips)) await SaveSkipsAsync(parentId, plan.Skips, ct);
    }

    // Whether a pull request (or a GitLab merge request) that isn't open any more was merged; null when its host can't say.
    private async Task<bool?> MergedAsync(AppDefinition parent, int number, CancellationToken ct) => RepoRef.Of(parent.Owner, parent.Repo) switch
    {
        GitLabRepoRef project => gitLab is null ? null : await gitLab.MergedAsync(project, number, ct),
        GiteaRepoRef repo => gitea is null ? null : await gitea.MergedAsync(repo, number, ct),
        BitbucketRepoRef repo => bitbucket is null ? null : await bitbucket.MergedAsync(repo, number, ct),
        PlainGitRepoRef => null,
        _ => await pulls.MergedAsync(parent.Owner, parent.Repo, number, ct),
    };

    // A reason as the parent's host says it: a GitLab project's previews are of merge requests.
    private static string Worded(string reason, AppDefinition? parent) =>
        parent is not null && RepoRef.IsGitLab(parent.Owner) ? reason.Replace("pull request", "merge request", StringComparison.Ordinal) : reason;

    // The previews whose newest commit hasn't been tried (or whose failed build is due a retry), started oldest first while
    // the parent has room: one that runs already keeps its place, one that doesn't waits for one.
    private async Task DeployDueAsync(int parentId, DeployTrigger trigger, IReadOnlySet<int> busy, CancellationToken ct)
    {
        int limit;
        List<(AppDefinition Row, PreviewInfo Info)> mine;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            limit = await db.Apps.AsNoTracking().Where(a => a.Id == parentId).Select(a => a.PreviewLimit).FirstOrDefaultAsync(ct);
            // An environment is deployed by the watcher, as production is: it takes no preview's place.
            var infos = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == parentId && p.Kind != PreviewKind.Environment).ToListAsync(ct);
            var ids = infos.Select(i => i.AppId).ToList();
            var rows = await db.Apps.AsNoTracking().Where(a => ids.Contains(a.Id)).ToListAsync(ct);
            mine = infos.Join(rows, i => i.AppId, r => r.Id, (i, r) => (r, i)).ToList();
        }
        if (mine.Count == 0) return;
        var runs = mine.Select(m => new PreviewPlanner.Run(m.Row.Id, m.Row.CurrentImage, m.Row.DesiredState, busy.Contains(m.Row.Id), m.Info.CreatedAt)).ToList();
        var wanting = new Dictionary<int, (DeployTrigger Trigger, string Sha)>();
        foreach (var (row, info) in mine)
        {
            if (info.HeadSha is not { } sha || busy.Contains(row.Id) || row.DesiredState != DesiredState.Running) continue;
            if (RepoWatcher.ShouldDeploy(row, sha, deployInProgress: false)) wanting[row.Id] = (trigger, sha);
            else if (!string.Equals(sha, row.CurrentCommit, StringComparison.OrdinalIgnoreCase)
                && RepoWatcher.ShouldRetry(row, sha, await RepoWatcher.LastAttemptAsync(dbFactory, row.Id, sha, ct), BuildStamp.Current, DateTime.UtcNow))
                wanting[row.Id] = (DeployTrigger.Retry, sha);
        }
        foreach (var id in PreviewPlanner.Admit(runs, wanting.Keys, limit))
        {
            var (why, sha) = wanting[id];
            logger.LogInformation("Deploying preview {Preview} at {Sha}", mine.First(m => m.Row.Id == id).Row.Name, sha[..Math.Min(7, sha.Length)]);
            await actions.DeployAsync(id, why, ct, expectedSha: sha);
        }
    }

    // ---- Making, removing, promoting ----

    /// <summary>
    /// A new preview of <paramref name="parent"/>: its row (settings copied, a host port of its own for its web port, its
    /// own domain under the parent's main one when domains are on) and what it previews. Its first deploy is the watcher's.
    /// </summary>
    internal async Task<int> CreateAsync(AppDefinition parent, PreviewTarget target, CancellationToken ct)
    {
        // A GitLab merge request's preview is "MR !12", and fetches refs/merge-requests/12/head.
        var host = RepoRef.HostOf(parent.Owner);
        // An environment is named by its name (staging), wherever it's called: its slug, its app's name, its label.
        var named = target.Environment ?? target.Branch;
        var label = target.Environment is { } environment ? $"environment {environment}" : PreviewNames.Label(target.Kind, target.Branch, target.PullRequest, host);
        // Its named volumes are named after its slug (gb-<slug>-<name>): a slug that gives one of them the name of another
        // app's volume, or of one Docker has already, would have the preview use, and its removal delete, someone else's data.
        var volumes = PreviewCopy.Volumes(parent.Volumes).Select(v => v.Source).ToList();
        var takenVolumes = volumes.Count == 0 ? null : await VolumesTakenAsync(ct);
        string? slug = null;
        // The usual name first; when it's taken (another app, a container, a route, a volume), another hash of what it previews.
        for (var salt = 0; salt < 5 && slug is null; salt++)
        {
            var candidate = PreviewNames.Slug(parent.Slug, target.Kind, named, target.PullRequest, salt);
            if (takenVolumes is not null && volumes.Any(v => takenVolumes.Contains(VolumeNames.Resolve(candidate, v)))) continue;
            if (await apps.ChooseSlugAsync(candidate, ct) is { Taken: null } chosen && chosen.Slug == candidate) slug = candidate;
        }
        if (slug is null) throw new InvalidOperationException($"No free name was found for the preview of {parent.Name} for {label}.");

        var now = Now();
        var info = new PreviewInfo
        {
            ParentAppId = parent.Id, Kind = target.Kind, Branch = target.Branch, PullRequest = target.PullRequest, Title = target.Title,
            Ref = PreviewNames.Ref(target.Kind, target.Branch, target.PullRequest, host),
            HeadSha = target.HeadSha.Length > 0 ? target.HeadSha : null, FromFork = target.FromFork, HeadRepo = target.HeadRepo, LastActivityAt = now, CreatedAt = now,
            Environment = target.Environment, Pattern = target.Pattern, Databases = target.Environment is null ? null : target.Databases ?? PreviewDatabaseMode.Empty,
        };
        var row = new AppDefinition
        {
            Name = PreviewNames.Name(parent.Name, target.Kind, named, target.PullRequest, host),
            Slug = slug,
            ParentAppId = parent.Id,
            DesiredState = DesiredState.Running,
            DetectedKind = parent.DetectedKind,
            DetectedSummary = parent.DetectedSummary,
            DetectedFunctions = parent.DetectedFunctions,
            VercelSwitches = parent.VercelSwitches,
            DetectedPort = parent.DetectedPort,
            // A preview of an app on a server runs on the same server, in a container of its own at its own address there
            // (its own card and agent key, made by its first deploy), and stays there: it isn't moved with its parent.
            EngineId = parent.EngineId,
        };
        PreviewCopy.Sync(row, parent, info);
        // On a server its web port is reached at its own address: nothing is published on this host.
        if (!row.OnServer && PortRules.WebOf(row.Ports) is { } web) web.HostPort = await HostPortAsync(web.ContainerPort, ct);
        var hostname = await domains.EnabledAsync(ct) && await domains.MainHostnameAsync(parent.Id, ct) is { } main
            ? target.Environment is { } envName ? EnvironmentNames.Hostname(main, parent.Slug, envName) : PreviewNames.Hostname(main, parent.Slug, target.Kind, target.Branch, target.PullRequest)
            : null;

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (hostname is not null && PortRules.WebOf(row.Ports) is not null)
            {
                if (await db.Domains.AsNoTracking().AnyAsync(d => d.Hostname == hostname, ct))
                    logger.LogWarning("{Hostname} belongs to another app, so the preview of {App} for {Preview} has no domain", hostname, parent.Name, label);
                else
                {
                    var domain = new CustomDomain { Hostname = hostname, Protected = parent.ProtectPreviews };
                    // Still on its way out from an earlier preview: its old route is this one's to replace.
                    if (await db.DomainRemovals.FindAsync([hostname], ct) is { } removal)
                    {
                        domain.Service = removal.Service;
                        db.DomainRemovals.Remove(removal);
                    }
                    // Once GitHub's webhook host, it's the preview's now (see DomainService.ForgetEarlierHostsAsync).
                    await DomainService.ForgetEarlierHostsAsync(db, [hostname], ct);
                    row.Domains.Add(domain);
                }
            }
            db.Apps.Add(row);
            await db.SaveChangesAsync(ct);
            info.AppId = row.Id;
            db.Previews.Add(info);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        hostPorts?.ForgetSaved();
        if (target.Environment is { } added)
        {
            var follows = target.Pattern ?? target.Branch;
            await activity.AddAsync(parent.ContainerName, parent.Id, ActivityKind.Event, $"Environment {added} added: it follows {follows}.", ActivityTone.Neutral, ct);
            audit?.Record(new Audit.AuditEntry("environment.created", $"Added the environment {added} to {parent.Name}: it follows {follows} and deploys on every push to it.")
            {
                AppId = parent.Id, AppName = parent.Name, Container = parent.ContainerName, Target = row.Name,
                Changes =
                [
                    new("Environment", null, row.ContainerName),
                    new("Follows", null, follows),
                    new("Database", null, DatabaseWords(info.Databases ?? PreviewDatabaseMode.Empty).Replace("their own", "its own", StringComparison.Ordinal).Replace("one each", "one", StringComparison.Ordinal)),
                    .. row.Domains.Select(d => new Audit.AuditChange("Domain", null, d.Hostname)),
                ],
            });
            return row.Id;
        }
        await activity.AddAsync(parent.ContainerName, parent.Id, ActivityKind.Event,
            $"Preview {label} added{(target.Title is { Length: > 0 } title ? $": {title}" : "")}.", ActivityTone.Neutral, ct);
        audit?.Record(new Audit.AuditEntry("preview.created", $"Made a preview of {parent.Name} for {label}{(target.Title is { Length: > 0 } t ? $": {t}" : "")}.")
        {
            AppId = parent.Id, AppName = parent.Name, Container = parent.ContainerName, Target = row.Name,
            Changes =
            [
                new("Preview", null, row.ContainerName),
                .. target.HeadSha is { Length: >= 7 } head ? new[] { new Audit.AuditChange("Commit", null, head[..7]) } : [],
                .. row.Domains.Select(d => new Audit.AuditChange("Domain", null, d.Hostname)),
                .. target.FromFork ? new[] { new Audit.AuditChange("From a fork", null, "yes") } : [],
            ],
        });
        return row.Id;
    }

    // Every volume name an app's row gives (gb-<slug>-<name>), and every volume Docker has. Never guessed: without
    // Docker's list, the preview waits for the next look. Later changes are checked where they're made (VolumeOwners).
    private async Task<HashSet<string>> VolumesTakenAsync(CancellationToken ct)
    {
        var taken = new HashSet<string>(await _docker.VolumeNamesAsync(ct)
            ?? throw new InvalidOperationException("Docker didn't say which volumes it has, so the preview's volumes can't be checked yet."), StringComparer.Ordinal);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        taken.UnionWith((await VolumeOwners.LoadAsync(db, ct)).Names);
        return taken;
    }

    // The host port for a preview's web port: the map's suggestion (its container port when free, else the next free one).
    private async Task<int> HostPortAsync(int containerPort, CancellationToken ct)
    {
        if (hostPorts is not null) return await hostPorts.SuggestAsync(containerPort, "tcp", null, [], ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var taken = (await db.Ports.AsNoTracking().Where(p => p.HostPort != null).Select(p => p.HostPort!.Value).ToListAsync(ct)).ToHashSet();
        var port = containerPort;
        while (taken.Contains(port) || HostPortMap.Reserved.Contains(port)) port++;
        return port;
    }

    /// <summary>
    /// Removes a preview by hand: its container, images, own volumes, domain (its route and DNS record go through the usual
    /// removal) and rows. It isn't made again for the same commit; a new commit on its branch or pull request brings it back.
    /// </summary>
    public async Task RemoveAsync(int previewId, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        await _gate.WaitAsync(ct);
        try
        {
            PreviewInfo? info;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
                info = await db.Previews.AsNoTracking().FirstOrDefaultAsync(p => p.AppId == previewId, ct);
            if (info is null) throw new InvalidOperationException("That preview doesn't exist any more.");
            if (info.HeadSha is { } sha)
            {
                var skips = new Dictionary<string, string>(await LoadSkipsAsync(info.ParentAppId, ct), StringComparer.Ordinal)
                {
                    [PreviewPlanner.SkipKeyOf(info.Kind, info.Branch, info.PullRequest)] = sha,
                };
                await SaveSkipsAsync(info.ParentAppId, skips, ct);
            }
            await RemoveCoreAsync(previewId, null, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Removes the preview and notes it on its parent's Activity ("Preview PR #12 removed: the pull request was closed or merged").
    // An environment is never removed by what removes previews (unlessEnvironment): only by hand, or with its parent.
    private async Task RemoveCoreAsync(int previewId, string? reason, CancellationToken ct, bool unlessEnvironment = true)
    {
        PreviewInfo? info;
        AppDefinition? parent;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            info = await db.Previews.AsNoTracking().FirstOrDefaultAsync(p => p.AppId == previewId, ct);
            var parentId = info?.ParentAppId ?? await db.Apps.AsNoTracking().Where(a => a.Id == previewId).Select(a => a.ParentAppId).FirstOrDefaultAsync(ct);
            parent = parentId is int id ? await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct) : null;
        }
        if (unlessEnvironment && info is { IsEnvironment: true } && reason is not null) return;
        if (info is { IsEnvironment: true, Environment: { } environment })
        {
            await RemoveEnvironmentCoreAsync(previewId, environment, parent, reason, ct);
            return;
        }
        var report = await actions.DeleteAsync(previewId, removeImages: true, removeVolumes: true);
        foreach (var problem in report.Notes.Where(n => n.Problem)) logger.LogWarning("Removing the domain of preview {Preview}: {Problem}", previewId, problem.Text);
        if (parent is not null && info is not null)
        {
            var host = RepoRef.HostOf(parent.Owner);
            var label = PreviewNames.Label(info.Kind, info.Branch, info.PullRequest, host);
            var why = reason is null ? null : Worded(reason, parent);
            await activity.AddAsync(parent.ContainerName, parent.Id, ActivityKind.Removed, $"Preview {label} removed{(why is null ? "" : ": " + why)}.",
                ActivityTone.Neutral, ct);
            audit?.Record(new Audit.AuditEntry("preview.removed", $"Removed the preview of {parent.Name} for {label}{(why is null ? "" : ": " + why)}, with its container, images, volumes and domain.")
            {
                AppId = parent.Id, AppName = parent.Name, Container = parent.ContainerName,
                Target = PreviewNames.Name(parent.Name, info.Kind, info.Branch, info.PullRequest, host),
                Changes = [new("Why", null, why ?? "removed by hand")],
            });
        }
    }

    /// <summary>
    /// Production builds the preview's commit with its own (production's) variables, and stays on it: the watcher doesn't
    /// deploy the production branch's commit of this moment, only a newer one, and a manual Deploy builds the branch
    /// again. Returns the production deploy.
    /// </summary>
    /// <exception cref="InvalidOperationException">The preview hasn't run yet, or the production branch can't be read.</exception>
    public async Task<int> PromoteAsync(int previewId, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Operate);
        PreviewInfo info;
        AppDefinition preview, parent;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            info = await db.Previews.AsNoTracking().FirstOrDefaultAsync(p => p.AppId == previewId, ct) ?? throw new InvalidOperationException("That preview doesn't exist any more.");
            preview = await db.Apps.AsNoTracking().FirstAsync(a => a.Id == previewId, ct);
            parent = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == info.ParentAppId, ct)
                ?? throw new InvalidOperationException("The app this previews doesn't exist any more.");
        }
        if (preview.CurrentCommit is not { } commit)
            throw new InvalidOperationException(info.IsEnvironment ? $"The {info.Environment} environment hasn't been deployed yet, so there's nothing to promote."
                : "The preview hasn't been deployed yet, so there's nothing to promote.");
        // Production builds from its own repo, and Bitbucket keeps a fork's commits in the fork only.
        if (info.HeadRepo is { } fork)
            throw new InvalidOperationException($"This preview's commit is in {fork}, the fork the pull request comes from, and production builds from {parent.RepoFullName} only. Merge the pull request, and production deploys it.");
        var head = await (ProductionHead ?? BranchHeadAsync)(parent, ct);
        if (head is null)
            throw new InvalidOperationException($"Gitberth can't see the newest commit on {parent.Branch} right now, so production can't be kept on the preview's. Try again in a moment.");
        // The branch's commit production stays off is saved with the promote's deploy, never without it.
        var deployment = await actions.DeployAsync(parent.Id, DeployTrigger.Promote, ct, expectedSha: commit, gitRef: info.Ref, commit: commit, promotedOver: head);
        var label = PreviewNames.Label(info.Kind, info.Branch, info.PullRequest, RepoRef.HostOf(parent.Owner));
        var shortSha = commit[..Math.Min(7, commit.Length)];
        await activity.AddAsync(parent.ContainerName, parent.Id, ActivityKind.Event,
            info.Environment is { } promotedEnv
                ? $"Environment {promotedEnv} promoted: production builds {shortSha} and stays on it until the next commit on {parent.Branch}."
                : $"Preview {label} promoted: production builds {shortSha} and stays on it until the next commit on {parent.Branch}.",
            ActivityTone.Neutral, ct);
        audit?.Record(new Audit.AuditEntry(info.IsEnvironment ? "environment.promoted" : "preview.promoted",
            info.Environment is { } env
                ? $"Promoted the {env} environment of {parent.Name}: production builds {shortSha} and stays on it until the next commit on {parent.Branch}."
                : $"Promoted the preview of {parent.Name} for {label}: production builds {shortSha} and stays on it until the next commit on {parent.Branch}.")
        {
            AppId = parent.Id, AppName = parent.Name, Container = parent.ContainerName, Target = preview.Name,
            Correlation = Audit.AuditCorrelation.ForDeployment(deployment),
            Changes = [new("Commit", parent.CurrentCommit is { Length: >= 7 } now ? now[..7] : null, commit[..Math.Min(7, commit.Length)])],
        });
        return deployment;
    }

    /// <summary>Stands in for reading the production branch's newest commit from GitHub, in tests.</summary>
    internal Func<AppDefinition, CancellationToken, Task<string?>>? ProductionHead { get; set; }

    // The production branch's newest commit: GitHub's (or GitLab's) now, else what the watcher saw last.
    private async Task<string?> BranchHeadAsync(AppDefinition parent, CancellationToken ct)
    {
        try
        {
            return (await git.LsRemoteAsync(RepoRef.Of(parent.Owner, parent.Repo), ct)).Branches.FirstOrDefault(b => b.Name == parent.Branch)?.Sha;
        }
        catch (GitException)
        {
            return watch.Get(parent.Id)?.RemoteSha;
        }
    }

    // ---- Settings ----

    /// <summary>
    /// Saves a Git app's preview settings. Turning previews off removes its previews (the page asks first), and turning
    /// forks off removes the previews of pull requests from forks; turning the protection of their domains on or off
    /// follows on every preview's domain, and what the tunnel didn't take yet is said (<see cref="PreviewSave.Warning"/>):
    /// above all a domain that may still be open while protection is on.
    /// </summary>
    public async Task<PreviewSave> SaveSettingsAsync(int parentId, PreviewSettings wanted, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.ChangeApps);
        if (wanted.Problem is { } problem) return new(problem);
        // Forks off takes their secrets with them: turned on again later, forks' previews start without them.
        if (!wanted.Forks) wanted = wanted with { ForkSecrets = false };
        string? warning = null;
        List<int> resecret = [];
        // The repo's own previews and environments that run with the app's extra permissions, or now without them.
        List<int> rehost = [];
        var extras = false;
        await _gate.WaitAsync(ct);
        try
        {
            PreviewSettings before;
            List<int> previewIds, forkIds;
            List<string> hostnames = [];
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == parentId, ct);
                if (app is null) return new("That app doesn't exist any more.");
                if (!app.FromRepo || app.IsPreview) return new($"{app.Name} isn't deployed from a repo, so it has no previews.");
                before = PreviewSettings.Of(app);
                // Giving its previews and environments the app's extra permissions, or taking them away, is an Owner's or Admin's:
                // the code on any branch that gets one would run with them.
                if (wanted.HostAccess != before.HostAccess) Security.Rights.Demand(Security.Act.Host);
                extras = PreviewCopy.ExtraPermissions(GitExtras.Parse(app.RuntimeExtras)).Count > 0;
                (app.PreviewMode, app.PreviewLimit, app.PreviewExpiryDays, app.PreviewForks, app.ProtectPreviews, app.PreviewDatabases, app.PreviewForkSecrets, app.PreviewHostAccess) =
                    (wanted.Mode, wanted.Limit, wanted.ExpiryDays, wanted.Forks, wanted.Protect, wanted.Databases, wanted.ForkSecrets, wanted.HostAccess);
                app.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                AuditSettings(app, before, wanted);
                // Its environments' domains follow the protection too (they're protected as previews are), but they stay whatever the previews.
                var childIds = await db.Apps.AsNoTracking().Where(a => a.ParentAppId == parentId).Select(a => a.Id).ToListAsync(ct);
                var environmentIds = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == parentId && p.Kind == PreviewKind.Environment).Select(p => p.AppId).ToListAsync(ct);
                previewIds = childIds.Except(environmentIds).ToList();
                forkIds = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == parentId && p.FromFork).Select(p => p.AppId).ToListAsync(ct);
                if (wanted.HostAccess != before.HostAccess && extras)
                    rehost = childIds.Except(forkIds).Where(id => wanted.Mode != PreviewMode.Off || environmentIds.Contains(id)).Order().ToList();
                if (wanted.Protect != before.Protect && childIds.Count > 0)
                {
                    await db.Domains.Where(d => childIds.Contains(d.AppId)).ExecuteUpdateAsync(s => s.SetProperty(d => d.Protected, wanted.Protect), ct).InPlainWords();
                    // The domains of the previews that stay: a fork's that goes below is no one's to warn about.
                    var staying = wanted.Forks ? childIds : childIds.Except(forkIds).ToList();
                    hostnames = await db.Domains.AsNoTracking().Where(d => staying.Contains(d.AppId)).Select(d => d.Hostname).ToListAsync(ct);
                }
            }
            if (wanted.Mode == PreviewMode.Off && before.Mode != PreviewMode.Off)
            {
                foreach (var id in previewIds) await RemoveCoreAsync(id, "previews were turned off", ct);
                await SaveSkipsAsync(parentId, new Dictionary<string, string>(), ct);
            }
            else
            {
                // Forks turned off: their previews go now, so none of their code is built or run again.
                if (!wanted.Forks)
                    foreach (var id in forkIds) await RemoveCoreAsync(id, PreviewPlanner.ForksOffReason, ct);
                // Their secrets given or taken away: each fork's preview that runs gets its variables again now, without a build.
                else if (wanted.ForkSecrets != before.ForkSecrets) resecret = forkIds;
                if (wanted.Protect != before.Protect && hostnames.Count > 0)
                {
                    // The tunnel and Cloudflare Access follow the domains' new protection; what didn't is said, not dropped.
                    try
                    {
                        if (await domains.EnabledAsync(ct)) warning = DomainsWarning(await domains.SyncAsync(ct), hostnames, wanted.Protect);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "The previews' domains couldn't be synced after their protection changed");
                        warning = $"Gitberth couldn't update the previews' domains in Cloudflare ({ex.Message}).";
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
        }
        await ApplyAgainAsync(resecret.Concat(rehost).Distinct().ToList(), ct);
        watch.CheckNow();
        return new(null, warning);
    }

    // A fork's preview whose variables changed (its app's secrets given or taken away, or it's known to be a fork's now), or
    // a preview or environment whose settings did (the app's extra permissions given or taken away), gets them at once: a
    // deploy without a build when it runs; one that doesn't takes them with its next deploy.
    private async Task ApplyAgainAsync(IReadOnlyList<int> previewIds, CancellationToken ct)
    {
        foreach (var id in previewIds)
        {
            try
            {
                await actions.ApplyIfRunningAsync(id, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
            {
                logger.LogWarning(ex, "Couldn't give preview {Preview} its settings and variables again", id);
            }
        }
    }

    // A change of the preview settings in the audit log, field by field.
    private void AuditSettings(AppDefinition app, PreviewSettings before, PreviewSettings after)
    {
        if (audit is null) return;
        var changes = new List<Audit.AuditChange>();
        if (before.Mode != after.Mode) changes.Add(new("Previews", Mode(before.Mode), Mode(after.Mode)));
        if (before.Limit != after.Limit) changes.Add(new("At most", Audit.AuditText.N(before.Limit), Audit.AuditText.N(after.Limit)));
        if (before.ExpiryDays != after.ExpiryDays) changes.Add(new("Removed after", Days(before.ExpiryDays), Days(after.ExpiryDays)));
        if (before.Forks != after.Forks) changes.Add(new("Pull requests from forks", Audit.AuditText.OnOff(before.Forks), Audit.AuditText.OnOff(after.Forks)));
        if (before.ForkSecrets != after.ForkSecrets) changes.Add(new("Forks' previews get secrets", Audit.AuditText.OnOff(before.ForkSecrets), Audit.AuditText.OnOff(after.ForkSecrets)));
        if (before.HostAccess != after.HostAccess)
            changes.Add(new("Previews and environments get extra permissions", Audit.AuditText.OnOff(before.HostAccess), Audit.AuditText.OnOff(after.HostAccess)));
        if (before.Protect != after.Protect) changes.Add(new("Protect their domains", Audit.AuditText.OnOff(before.Protect), Audit.AuditText.OnOff(after.Protect)));
        if (before.Databases != after.Databases) changes.Add(new("Their databases", DatabaseWords(before.Databases), DatabaseWords(after.Databases)));
        if (changes.Count == 0) return;
        audit.Record(new Audit.AuditEntry("app.previews.changed", after.Mode == PreviewMode.Off && before.Mode != PreviewMode.Off
            ? $"Turned off {app.Name}'s previews: they're removed."
            : $"Changed {app.Name}'s preview settings: {Audit.AuditText.Join(changes.Select(c => c.Field.ToLowerInvariant()).ToList())}.")
        {
            AppId = app.Id, AppName = app.Name, Container = app.ContainerName, Changes = changes,
        });

        static string Mode(PreviewMode mode) => mode switch
        {
            PreviewMode.PullRequests => "pull requests",
            PreviewMode.PullRequestsAndBranches => "pull requests and branches",
            _ => "off",
        };

        static string Days(int? days) => days is int d ? (d == 1 ? "1 day" : $"{Audit.AuditText.N(d)} days") : "never";
    }

    /// <summary>What previews get for their database, in the words of the Previews section's choice.</summary>
    public static string DatabaseWords(PreviewDatabaseMode mode) => mode switch
    {
        PreviewDatabaseMode.Off => "none of their own",
        PreviewDatabaseMode.CopyOfProduction => "a copy of production's",
        _ => "an empty one each",
    };

    // What the sync left undone for the previews' domains: one that may still be open while they're to be protected, or
    // still behind Access while they're not, else its first problem.
    private static string? DomainsWarning(SyncReport report, List<string> hostnames, bool protect) =>
        (protect ? DomainService.NotProtectedYet(report, hostnames) : DomainService.NotOpenYet(report, hostnames))
        ?? report.For(hostnames).Notes.FirstOrDefault(n => n.Problem)?.Text;

    // ---- What the pages show ----

    /// <summary>The parent's previews, newest activity first, with their state, addresses and when they expire.</summary>
    public async Task<IReadOnlyList<PreviewRow>> ListAsync(int parentId, string lanHost, CancellationToken ct = default)
    {
        AppDefinition? parent;
        List<(AppDefinition Row, PreviewInfo Info)> mine;
        Dictionary<int, Deployment> latest;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            parent = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == parentId, ct);
            if (parent is null) return [];
            var infos = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == parentId && p.Kind != PreviewKind.Environment).ToListAsync(ct);
            var ids = infos.Select(i => i.AppId).ToList();
            var rows = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Domains).AsSplitQuery().Where(a => ids.Contains(a.Id)).ToListAsync(ct);
            mine = infos.Join(rows, i => i.AppId, r => r.Id, (i, r) => (r, i)).ToList();
            // A skipped commit left the preview as it was: its state, commit and log are its newest real deploy's.
            var newest = await db.Deployments.AsNoTracking().Where(d => ids.Contains(d.AppId) && d.Status != DeployStatus.Skipped)
                .GroupBy(d => d.AppId).Select(g => g.Max(d => d.Id)).ToListAsync(ct);
            latest = (await db.Deployments.AsNoTracking().Where(d => newest.Contains(d.Id)).ToListAsync(ct)).ToDictionary(d => d.AppId);
        }
        if (mine.Count == 0) return [];
        var (containers, _) = await _docker.ListContainersAsync(managedOnly: true, ct);
        var running = containers.Where(c => c.State == "running").Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        // Previews on a server: whether each runs there, and its own address, from the server's list kept while its events
        // are followed (no call). A server that can't be read leaves them not running for now.
        var onServer = new Dictionary<int, (bool Running, string? Address)>();
        foreach (var (row, _) in mine.Where(m => m.Row.OnServer))
        {
            try
            {
                if (serverApps is not null && await serverApps.ContainerAsync(row, ct) is { } c) onServer[row.Id] = (c.Running, c.Running ? ServerApps.AddressOf(c) : null);
            }
            catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException or DockerApiException)
            {
                logger.LogDebug(ex, "Couldn't read the preview {Preview} on its server", row.Slug);
            }
        }
        var runs = mine.Select(m => new PreviewPlanner.Run(m.Row.Id, m.Row.CurrentImage, m.Row.DesiredState, latest.GetValueOrDefault(m.Row.Id)?.IsActive == true, m.Info.CreatedAt)).ToList();
        var occupied = runs.Count(PreviewPlanner.Occupies);
        var host = RepoRef.HostOf(parent.Owner);
        var instance = await GitLabInstanceAsync(parent, ct);
        return mine.Select(m =>
            {
                var (row, info) = m;
                var deploy = latest.GetValueOrDefault(row.Id);
                var there = onServer.GetValueOrDefault(row.Id);
                var isRunning = row.OnServer ? there.Running : running.Contains(row.ContainerName);
                var (state, text) = PreviewStates.Of(new PreviewFacts(deploy, isRunning, row.DesiredState, row.CurrentImage, occupied, parent.PreviewLimit));
                var web = PortRules.WebOf(row.Ports);
                var domain = DomainService.MainOf(row.Domains);
                var commitMessage = deploy?.CommitSha == row.CurrentCommit ? deploy?.CommitMessage : null;
                return new PreviewRow(row.Id, row.ContainerName, row.Name, info.Kind, info.Branch, info.PullRequest, info.Title, UrlOf(parent, info, instance),
                    state, text, row.CurrentCommit is { Length: >= 7 } sha ? sha[..7] : info.HeadSha is { Length: >= 7 } head ? head[..7] : null, commitMessage,
                    domain, row.OnServer ? (web is not null && there.Address is { } address ? $"http://{Host(address)}:{web.ContainerPort.ToString(CultureInfo.InvariantCulture)}" : null)
                        : web?.HostPort is int port ? $"http://{Host(lanHost)}:{port.ToString(CultureInfo.InvariantCulture)}" : null,
                    info.LastActivityAt, info.LastActivityAt.AddDays(parent.PreviewExpiryDays), deploy?.Id, row.CurrentCommit is not null && info.HeadRepo is null,
                    info.FromFork, isRunning, host, info.HeadRepo);
            })
            .OrderByDescending(r => r.LastActivityAt).ToList();
    }

    // An IPv6 host goes in brackets in a URL.
    private static string Host(string host) => host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    // Gitberth's GitLab's address, for a GitLab app's links; gitlab.com's when it can't be read.
    private async Task<string> GitLabInstanceAsync(AppDefinition parent, CancellationToken ct) =>
        RepoRef.IsGitLab(parent.Owner) && gitLab is not null ? await gitLab.InstanceAsync(ct) : GitLabRepoRef.DefaultInstance;

    // The pull request on GitHub, or the branch's code: UrlOf below, with Gitberth's GitLab's address for a GitLab
    // project (GitLabInstanceAsync).

    /// <summary>
    /// The pull request on its host (a merge request on Gitberth's GitLab, at <paramref name="gitLabInstance"/>), or the
    /// branch's code; empty for a plain Git server's branch, which has no page.
    /// </summary>
    public static string UrlOf(AppDefinition parent, PreviewInfo info, string gitLabInstance) =>
        GitHostWords.PullOrBranchUrl(parent.Owner, parent.Repo, gitLabInstance, info.Kind == PreviewKind.PullRequest, info.PullRequest, info.Branch) ?? "";

    /// <summary>How many previews the app has (its environments aren't counted: <see cref="CountEnvironmentsAsync"/>).</summary>
    public async Task<int> CountAsync(int parentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var environments = await db.Previews.AsNoTracking().CountAsync(p => p.ParentAppId == parentId && p.Kind == PreviewKind.Environment, ct);
        return await db.Apps.AsNoTracking().CountAsync(a => a.ParentAppId == parentId, ct) - environments;
    }

    // The variables that would give the app's previews production's database (PreviewDatabases) are DatabasesAsync's
    // Shared: the Previews section reads them with the rest, before a preview is refused for one. Its GitHub variables as
    // last read when GitHub can't be asked.
    //
    //
    //

    /// <summary>
    /// What the app's previews get for their databases with <paramref name="mode"/> (its saved one when null): the variables
    /// each gets a database of its own for (Gitberth makes it), and those that would still give them production's database,
    /// which stop a preview's deploy (<see cref="PreviewDatabases"/>). Its GitHub variables as last read when GitHub can't
    /// be asked.
    /// </summary>
    public async Task<PreviewDatabasesView> DatabasesAsync(int appId, PreviewDatabaseMode? mode = null, CancellationToken ct = default)
    {
        if (protector is null) return PreviewDatabasesView.None;
        AppDefinition? app;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            app = await db.Apps.AsNoTracking().Include(a => a.EnvVars).FirstOrDefaultAsync(a => a.Id == appId, ct);
        if (app is null || !app.FromRepo || app.IsPreview) return PreviewDatabasesView.None;
        IReadOnlyList<RepoVariable> github = [];
        // What a preview gets from the repo, which may give it production's database: a GitHub repo's variables, the same as
        // production's; a GitLab project's for previews.
        IReadOnlyList<RepoVariable> previewGets = [];
        if (repoVariables is not null)
        {
            try
            {
                var read = await repoVariables.ForDeployAsync(app.Owner, app.Repo, ct);
                github = read.Variables;
                previewGets = read.All is { } all ? RepoVariables.Scoped(all, preview: true).Used : github;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Couldn't read {Repo}'s GitHub variables for its Previews section", $"{app.Owner}/{app.Repo}");
            }
        }
        IReadOnlyList<(string Variable, DatabaseKind Kind, string Server)> own = [];
        if (databases is not null)
        {
            // What production gets, as a deploy works it out: the app's own values for every deploy and for production, over GitHub's.
            var production = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in github.Where(v => v.Value.Length > 0)) production[v.Name] = v.Value;
            foreach (var v in EnvScopes.ForDeploy(app.EnvVars, preview: false))
                if (protector.TryUnprotect(v.ProtectedValue) is { Length: > 0 } value) production[v.Key] = value;
            var forPreviews = app.EnvVars.Where(v => v.Scope == EnvScope.Preview && protector.TryUnprotect(v.ProtectedValue).Length > 0)
                .Select(v => v.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            try
            {
                own = await databases.PreviewVariablesAsync(app, mode ?? app.PreviewDatabases, production, forPreviews, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Couldn't work out the databases of {App}'s previews", app.Slug);
            }
        }
        var shared = PreviewDatabases.Find(app.EnvVars.Select(v => (v.Key, protector.TryUnprotect(v.ProtectedValue), v.Scope)), previewGets.Select(v => (v.Name, v.Value)),
            own.Select(o => o.Variable));
        return new PreviewDatabasesView(shared, own.Select(o => new PreviewDatabaseOf(o.Variable, o.Kind, o.Server)).ToList());
    }

    /// <summary>What a preview previews and of which app, for its own page's banner; null when the app isn't a preview.</summary>
    public async Task<PreviewOf?> OfAsync(int appId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var info = await db.Previews.AsNoTracking().FirstOrDefaultAsync(p => p.AppId == appId, ct);
        if (info is null) return null;
        var parent = await db.Apps.AsNoTracking().Include(a => a.Volumes).FirstOrDefaultAsync(a => a.Id == info.ParentAppId, ct);
        if (parent is null) return null;
        return new PreviewOf(info, parent.Id, parent.Name, parent.ContainerName, PreviewCopy.LeftOut(parent.Volumes).Select(v => v.Source).ToList(),
            UrlOf(parent, info, await GitLabInstanceAsync(parent, ct)), RepoRef.HostOf(parent.Owner));
    }

    // ---- What's remembered ----

    private async Task<IReadOnlyDictionary<string, string>> LoadSkipsAsync(int parentId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var key = SkipsKey(parentId);
        var json = await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(json)) return new Dictionary<string, string>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    private async Task SaveSkipsAsync(int parentId, IReadOnlyDictionary<string, string> skips, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var key = SkipsKey(parentId);
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (skips.Count == 0)
        {
            if (row is not null) db.Settings.Remove(row);
        }
        else
        {
            var json = JsonSerializer.Serialize(new SortedDictionary<string, string>(skips.ToDictionary(), StringComparer.Ordinal));
            if (row is null) db.Settings.Add(new Setting { Key = key, Value = json });
            else row.Value = json;
        }
        await db.SaveChangesAsync(ct);
    }

    private static bool SameSkips(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
