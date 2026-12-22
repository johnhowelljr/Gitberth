using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Git;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Deploy;

public sealed record WatchInfo(DateTime CheckedAt, string? RemoteSha, string? Error);

/// <summary>What the watcher last saw for each app, shared with the UI, plus a way to ask for an immediate check.</summary>
public sealed class WatchState
{
    private readonly ConcurrentDictionary<int, WatchInfo> _apps = new();
    private readonly ConcurrentDictionary<string, DateTime> _retryAfter = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _defaultBranches = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The repo's default branch as Gitberth last saw it, or null when it hasn't looked yet.</summary>
    public string? DefaultBranch(string owner, string repo) => _defaultBranches.TryGetValue($"{owner}/{repo}", out var branch) ? branch : null;

    internal void RecordDefaultBranch(string owner, string repo, string? branch)
    {
        if (branch is not null) _defaultBranches[$"{owner}/{repo}"] = branch;
    }
    private readonly SemaphoreSlim _wake = new(0, 1);

    public int IntervalSeconds { get; internal set; } = RepoWatcher.DefaultIntervalSeconds;

    public WatchInfo? Get(int appId) => _apps.TryGetValue(appId, out var info) ? info : null;

    /// <summary>Wake the watcher now and forget any error back-off; its pass looks at every repo, a webhook's too.</summary>
    public void CheckNow()
    {
        Interlocked.Exchange(ref _everyRepo, 1);
        _retryAfter.Clear();
        Wake();
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    // ---- Repos whose pushes come in by a webhook ----

    /// <summary>
    /// How often the watcher looks at a repo whose webhook works anyway: its pushes reach Gitberth at once through the
    /// webhook, so this only makes sure none was lost.
    /// </summary>
    public static readonly TimeSpan WebhookSafetyNet = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long WebhookKeeper's word that a repo's webhook works holds: it says so again at each of its looks (every 10
    /// minutes), so this is two of them and a margin. One it no longer says it of (its host name gone, the webhooks turned
    /// off) is back on the watcher's own interval by then.
    /// </summary>
    public static readonly TimeSpan WebhookWordHolds = TimeSpan.FromMinutes(25);

    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    // The repos whose webhook Gitberth set up and its host accepted, and when WebhookKeeper last said so (by owner/repo).
    private readonly ConcurrentDictionary<string, DateTime> _hooked = new(StringComparer.OrdinalIgnoreCase);
    // When the watcher last asked each repo for its branches (by owner/repo).
    private readonly ConcurrentDictionary<string, DateTime> _looked = new(StringComparer.OrdinalIgnoreCase);
    // The branches each repo's last look found (a hash of their names and commits), by owner/repo.
    private readonly ConcurrentDictionary<string, string> _branches = new(StringComparer.OrdinalIgnoreCase);
    // Repos a look no delivery asked for found changed: their webhook missed a push, so they're polled until it delivers again.
    private readonly ConcurrentDictionary<string, byte> _missed = new(StringComparer.OrdinalIgnoreCase);
    // CheckNow asked for a pass over every repo.
    private int _everyRepo;

    /// <summary>WebhookKeeper's word on a repo's webhook: set up and accepted by its host (pushes come in by it), or not.</summary>
    public void WebhookWorks(string owner, string repo, bool works)
    {
        if (works) _hooked[$"{owner}/{repo}"] = Now();
        else _hooked.TryRemove($"{owner}/{repo}", out _);
    }

    /// <summary>The webhooks are off, or on another host name now: no repo's word holds any more.</summary>
    public void ForgetWebhooks() => _hooked.Clear();

    /// <summary>
    /// Whether the repo's pushes come in by a webhook that works: then it's looked at every WebhookSafetyNet. Not while the
    /// keeper's word is older than WebhookWordHolds, nor once the watcher found a push the webhook didn't bring
    /// (<see cref="MissedPush"/>), until a delivery about the repo comes.
    /// </summary>
    public bool HasWebhook(string owner, string repo) =>
        _hooked.TryGetValue($"{owner}/{repo}", out var said) && Now() - said < WebhookWordHolds && !_missed.ContainsKey($"{owner}/{repo}");

    /// <summary>Whether a look the webhook didn't ask for found the repo's branches moved since its last delivery.</summary>
    public bool MissedPush(string owner, string repo) => _missed.ContainsKey($"{owner}/{repo}");

    // The apps each repo was last looked at for (their IDs and branches), by owner/repo.
    private readonly ConcurrentDictionary<string, string> _lookedFor = new(StringComparer.OrdinalIgnoreCase);

    internal void Looked(string repo, string apps)
    {
        _looked[repo] = Now();
        _lookedFor[repo] = apps;
    }

    /// <summary>
    /// Whether what a repo is watched for changed since its last look: an app made, started, set to deploy on push or moved
    /// to another branch is looked at the next pass, a webhook's repo too, as before there was a safety net.
    /// </summary>
    internal bool AppsChanged(string repo, string apps) => !_lookedFor.TryGetValue(repo, out var before) || before != apps;

    /// <summary>
    /// The branches a look found (<paramref name="branches"/>, a hash of their names and commits). A look a delivery asked
    /// for says the webhook delivers. One it didn't ask for that finds them moved since the last look means the webhook
    /// missed that push (lost, refused, or never sent): the repo is polled at the watcher's interval until a delivery
    /// about it comes. Gitberth's first look at a repo has nothing to compare with.
    /// </summary>
    internal void Saw(string repo, string branches, bool delivered)
    {
        if (delivered) _missed.TryRemove(repo, out _);
        else if (_branches.TryGetValue(repo, out var before) && before != branches) _missed[repo] = 0;
        _branches[repo] = branches;
    }

    // Whether a repo with a working webhook is due its safety-net look.
    internal bool SafetyNetDue(string repo) => !_looked.TryGetValue(repo, out var at) || Now() - at >= WebhookSafetyNet;

    // Whether CheckNow asked for every repo since the last pass; asking clears it.
    internal bool TakeEveryRepo() => Interlocked.Exchange(ref _everyRepo, 0) == 1;

    // A pass that took CheckNow's ask failed before it was through: the next pass looks at every repo again.
    internal void EveryRepoAgain() => Interlocked.Exchange(ref _everyRepo, 1);

    // Repos GitHub told about through the webhook since the watcher's last pass, by owner/repo.
    private readonly ConcurrentDictionary<string, byte> _webhookRepos = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub said something changed in a repo (a push, a pull request, a branch deleted): the watcher looks now, and the
    /// deploys that pass starts for that repo are counted as started by GitHub (<see cref="DeployTrigger.Webhook"/>).
    /// </summary>
    public void CheckNowFromWebhook(string owner, string repo, string? sender = null)
    {
        if (!string.IsNullOrWhiteSpace(sender)) _webhookSenders[$"{owner}/{repo}"] = sender.Trim();
        _webhookRepos[$"{owner}/{repo}"] = 0;
        // It delivers again: the safety net takes over from the interval once more.
        _missed.TryRemove($"{owner}/{repo}", out _);
        // That repo now, and every repo out of its back-off; a webhook's other repos wait for their own deliveries.
        _retryAfter.Clear();
        Wake();
    }

    // Where GitHub's last delivery about each repo came from, for the audit log's "GitHub, from 140.82.115.1".
    private readonly ConcurrentDictionary<string, string> _webhookSenders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether GitHub told about this repo since the last time it was asked; asking clears it.</summary>
    public bool TakeWebhookPoke(string owner, string repo) => _webhookRepos.TryRemove($"{owner}/{repo}", out _);

    /// <summary>The address GitHub's last delivery about this repo came from, once; null when there was none.</summary>
    public string? TakeWebhookSender(string owner, string repo) => _webhookSenders.TryRemove($"{owner}/{repo}", out var sender) ? sender : null;

    internal void Record(int appId, string? sha, string? error) => _apps[appId] = new WatchInfo(DateTime.UtcNow, sha, error);

    internal bool InBackoff(string repo) => _retryAfter.TryGetValue(repo, out var until) && DateTime.UtcNow < until;

    internal void Failed(string repo) => _retryAfter[repo] = DateTime.UtcNow.AddMinutes(5);

    internal void Succeeded(string repo) => _retryAfter.TryRemove(repo, out _);

    internal Task WaitAsync(TimeSpan delay, CancellationToken ct) => _wake.WaitAsync(delay, ct);
}

/// <summary>The latest deployment of an app, and how often its commit has failed on this Gitberth build.</summary>
public sealed record LastAttempt(string? CommitSha, DeployStatus Status, DeployTrigger Trigger, string? GitberthBuild, DateTime? FinishedAt, int FailuresOnThisBuild);

/// <summary>
/// Polls each watched repo with one `git ls-remote` and deploys apps whose branch moved.
/// A commit that was already tried isn't deployed again as if it were new, so a broken commit doesn't loop and
/// a manual rollback isn't undone. A failed build is retried a bounded number of times; see <see cref="ShouldRetry"/>.
/// </summary>
/// <param name="previews">Makes, removes and deploys the watched apps' previews; without it (in tests) there are none.</param>
public sealed class RepoWatcher(
    IDbContextFactory<GitberthDb> dbFactory,
    GitClient git,
    AppActions actions,
    DeployPipeline pipeline,
    SettingsService settings,
    WatchState state,
    ILogger<RepoWatcher> logger,
    Previews.PreviewService? previews = null,
    Backup.RestoreGate? restoreGate = null) : BackgroundService
{
    public const int DefaultIntervalSeconds = 30;

    /// <summary>
    /// The apps whose repos are watched: Git apps (no other has a repo) set to deploy by themselves and meant to run. A
    /// preview is never one: its deploys are its parent's previews' (<see cref="Previews.PreviewService"/>). An environment
    /// that lasts (staging) is: a push to its branch deploys it as one to production's deploys production.
    /// </summary>
    internal static IQueryable<AppDefinition> Watched(IQueryable<AppDefinition> apps, IQueryable<PreviewInfo>? previews = null) =>
        previews is null
            ? apps.Where(a => a.Source == AppSource.Git && a.AutoDeploy && a.DesiredState == DesiredState.Running && a.ParentAppId == null)
            : apps.Where(a => a.Source == AppSource.Git && a.AutoDeploy && a.DesiredState == DesiredState.Running
                && (a.ParentAppId == null || previews.Any(p => p.AppId == a.Id && p.Kind == PreviewKind.Environment)));

    /// <summary>
    /// Whether production stays on a promoted preview's commit: the branch's commit is still the one it was promoted over.
    /// Any other commit (a new one on the branch) is deployed as usual, and production follows its branch again. So does
    /// the same commit once the promote is known not to hold (<see cref="ForgetUnheldPromotionAsync"/>).
    /// </summary>
    public static bool StaysPromoted(AppDefinition app, string remoteSha) =>
        app.PromotedOverCommit is { } promoted && string.Equals(promoted, remoteSha, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Clears the app's PromotedOverCommit unless its newest Promote deploy is queued, under way or worked: a promote that
    /// never ran (Gitberth restarted, a newer deploy took its place, the app was stopped) or failed doesn't keep production
    /// off its branch. One statement, so a promote saved meanwhile (its deploy is queued with it) stays. Returns whether it
    /// cleared it.
    /// </summary>
    internal static async Task<bool> ForgetUnheldPromotionAsync(GitberthDb db, int appId, CancellationToken ct = default) =>
        await db.Apps.Where(a => a.Id == appId && a.PromotedOverCommit != null
                // No promote that's queued, under way or worked and has no newer promote after it.
                && !db.Deployments.Any(d => d.AppId == a.Id && d.Trigger == DeployTrigger.Promote
                    && (d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning || d.Status == DeployStatus.Building
                        || d.Status == DeployStatus.Starting || d.Status == DeployStatus.Succeeded)
                    && !db.Deployments.Any(e => e.AppId == a.Id && e.Trigger == DeployTrigger.Promote && e.Id > d.Id)))
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.PromotedOverCommit, (string?)null), ct).InPlainWords() > 0;

    /// <summary>Deploy when the branch tip is neither what's running nor the commit that was last tried.</summary>
    public static bool ShouldDeploy(AppDefinition app, string remoteSha, bool deployInProgress) =>
        !deployInProgress
        && !string.Equals(remoteSha, app.CurrentCommit, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(remoteSha, app.LastAttemptedCommit, StringComparison.OrdinalIgnoreCase);

    /// <summary>How long after a failed build the same commit is tried once more, in case it was a network or registry hiccup.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Whether to try the branch tip again after its build failed: once, <see cref="RetryDelay"/> after a failure that
    /// wasn't itself a retry, and once after each Gitberth update, which may have changed how the repo is built. Only
    /// failed builds are retried: a deploy that started and was rolled back would take the running app down again, and
    /// a manual rollback is never undone. A skipped commit (build filters, or its message) isn't either: nothing failed,
    /// and building it would undo the skip.
    /// </summary>
    public static bool ShouldRetry(AppDefinition app, string remoteSha, LastAttempt? last, string build, DateTime now) =>
        last is { Status: DeployStatus.Failed } && last.Trigger != DeployTrigger.Rollback
        && string.Equals(last.CommitSha, remoteSha, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(app.CurrentCommit, remoteSha, StringComparison.OrdinalIgnoreCase)
        && (last.GitberthBuild != build
            || (last.Trigger != DeployTrigger.Retry && last.FailuresOnThisBuild < 2 && last.FinishedAt is { } finished && now - finished >= RetryDelay));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // What the watcher starts is Gitberth's own, through the watcher; a pass GitHub asked for is GitHub's (CheckAsync).
        using var actor = Audit.AuditScope.Begin(Audit.AuditActor.System(Audit.AuditVia.Watcher));
        try
        {
            await Task.Delay(FirstLook, stoppingToken);
            while (true) // each pass ends waiting on stoppingToken, which throws once it's cancelled: the loop ends in the catch below
            {
                try
                {
                    var interval = await settings.GetIntAsync(SettingKeys.WatchIntervalSeconds, DefaultIntervalSeconds, stoppingToken);
                    state.IntervalSeconds = Math.Clamp(interval, 10, 3600);
                    // While a restore deploys each app at the commit it ran, no newer commit is deployed in its place.
                    if (restoreGate?.Holding != true)
                    {
                        await CheckAsync(stoppingToken);
                        // Previews whose parent is gone or has previews turned off go.
                        if (previews is not null) await previews.TidyAsync(stoppingToken);
                        // A temporary container a deploy couldn't move visitors off goes as soon as the tunnel can be changed.
                        await pipeline.TidyBridgesAsync(stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Checking repositories for changes failed");
                }
                await state.WaitAsync(TimeSpan.FromSeconds(state.IntervalSeconds), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        List<AppDefinition> apps;
        HashSet<int> busy;
        Dictionary<int, (string Pattern, string ProductionBranch)> globs;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            // An app a restore is bringing back is deployed by the restore, at the commit it ran.
            apps = (await Watched(db.Apps.AsNoTracking(), db.Previews.AsNoTracking()).ToListAsync(ct)).Where(a => restoreGate?.Holds(a) != true).ToList();
            // An environment that follows a glob (release/*): which branch it follows is worked out at each look.
            var ids = apps.Where(a => a.ParentAppId != null).Select(a => a.Id).ToList();
            globs = new();
            if (ids.Count > 0)
                foreach (var x in await db.Previews.AsNoTracking().Where(p => ids.Contains(p.AppId) && p.Pattern != null)
                             .Join(db.Apps.AsNoTracking(), p => p.ParentAppId, a => a.Id, (p, a) => new { p.AppId, p.Pattern, a.Branch }).ToListAsync(ct))
                    globs[x.AppId] = (x.Pattern!, x.Branch);
            busy = (await db.Deployments
                .Where(d => d.Status == DeployStatus.Queued || d.Status == DeployStatus.Cloning || d.Status == DeployStatus.Building || d.Status == DeployStatus.Starting)
                .Select(d => d.AppId)
                .ToListAsync(ct)).ToHashSet();
        }

        // Settings asked to check now (the interval or a token saved, a Git host changed): every repo, a webhook's too.
        var everyRepo = state.TakeEveryRepo();
        try
        {
            await CheckReposAsync(apps, busy, everyRepo, ct, globs);
        }
        catch
        {
            // Failed part-way (its database, say): the next pass looks at every repo, so neither Check now's ask nor a
            // delivery whose look this pass took waits for a safety net.
            state.EveryRepoAgain();
            throw;
        }
    }

    // A repo's branches as one value, a hash of their names and commits: a branch moved, made or deleted changes it.
    internal static string BranchesOf(RemoteInfo remote) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', remote.Branches.Select(b => $"{b.Name} {b.Sha}").Order(StringComparer.Ordinal)))));

    private async Task CheckReposAsync(List<AppDefinition> apps, HashSet<int> busy, bool everyRepo, CancellationToken ct,
        IReadOnlyDictionary<int, (string Pattern, string ProductionBranch)>? globs = null)
    {
        foreach (var repo in apps.GroupBy(a => $"{a.Owner}/{a.Repo}", StringComparer.OrdinalIgnoreCase))
        {
            var first = repo.First();
            // GitHub told about this repo: it's looked at now, even while in back-off, and what this pass starts is GitHub's.
            var poked = state.TakeWebhookPoke(first.Owner, first.Repo);
            if (state.InBackoff(repo.Key) && !poked) continue;
            // What it's watched for: its apps and their branches.
            var watchedFor = string.Join(',', repo.Select(a => $"{a.Id}:{a.Branch}").Order(StringComparer.Ordinal));
            // Its pushes come in by a webhook that works: looked at only every WebhookSafetyNet, in case one was lost, or at
            // this pass when what it's watched for changed (an app made, started, set to deploy on push, on another branch).
            if (!poked && !everyRepo && state.HasWebhook(first.Owner, first.Repo) && !state.SafetyNetDue(repo.Key)
                && !state.AppsChanged(repo.Key, watchedFor)) continue;
            state.Looked(repo.Key, watchedFor);
            var trigger = poked ? DeployTrigger.Webhook : DeployTrigger.Poll;
            var sender = state.TakeWebhookSender(first.Owner, first.Repo);
            // GitHub (or GitLab) asked for this look: what it starts (deploys, previews) is the host's, through its webhook.
            using var asked = poked ? Audit.AuditScope.Begin(WebhookActor(RepoRef.HostOf(first.Owner), sender, first.Owner)) : null;
            RemoteInfo remote;
            try
            {
                remote = await git.LsRemoteAsync(RepoRef.Of(first.Owner, first.Repo), ct);
                state.Succeeded(repo.Key);
                state.RecordDefaultBranch(first.Owner, first.Repo, remote.DefaultBranch);
                // Its branches moved since the last look without a delivery saying so: its webhook, if any, missed a push.
                state.Saw(repo.Key, BranchesOf(remote), delivered: poked);
            }
            catch (GitException ex)
            {
                state.Failed(repo.Key);
                foreach (var app in repo) state.Record(app.Id, null, ex.Message);
                logger.LogWarning("Can't check {Repo} for changes: {Error} Retrying in 5 minutes.", repo.Key, ex.Message);
                continue;
            }

            foreach (var app in repo)
            {
                // An environment that follows a glob deploys the matching branch that got a new commit last.
                if (globs is not null && previews is not null && globs.TryGetValue(app.Id, out var glob))
                {
                    var followed = await previews.FollowAsync(app.Id, glob.Pattern, app.Branch, glob.ProductionBranch, remote.Branches, ct);
                    if (followed is null)
                    {
                        state.Record(app.Id, null, $"No branch matches {glob.Pattern} yet.");
                        continue;
                    }
                    app.Branch = followed;
                }
                var sha = remote.Branches.FirstOrDefault(b => b.Name == app.Branch)?.Sha;
                state.Record(app.Id, sha, sha is null ? $"Branch '{app.Branch}' doesn't exist anymore." : null);
                if (sha is null || busy.Contains(app.Id)) continue;
                switch (await NextDeployAsync(dbFactory, app, sha, trigger, logger, ct))
                {
                    case DeployTrigger.Retry:
                        logger.LogInformation("Retrying {App} at {Sha}, whose last build failed", app.Name, sha[..7]);
                        await actions.DeployWatchedAsync(app.Id, DeployTrigger.Retry, sha, ct);
                        break;
                    case { } why:
                        logger.LogInformation("New commit {Sha} on {Repo} ({Branch}); deploying {App}", sha[..7], repo.Key, app.Branch, app.Name);
                        // Not when it was stopped (or is being deleted) since this pass read it.
                        await actions.DeployWatchedAsync(app.Id, why, sha, ct);
                        break;
                }
            }

            // The repo's branches and pull requests, for the previews of its apps that have them on.
            if (previews is not null) await previews.CheckRepoAsync(first.Owner, first.Repo, remote, poked, repo.ToList(), busy, ct);
        }
    }

    /// <summary>
    /// Who a look a host's webhook asked for is told against: GitHub, GitLab, or a Git host by its name (a plain Git server
    /// by its host name: "Push on git.example.com"), through its webhook, from where the delivery came.
    /// </summary>
    internal static Audit.AuditActor WebhookActor(GitHost host, string? sender, string? owner = null) => host switch
    {
        GitHost.GitLab => new Audit.AuditActor(Audit.AuditActorKind.GitLab, "GitLab", Audit.AuditVia.Webhook, sender),
        GitHost.Plain when owner is not null && RepoRef.Of(owner, "") is PlainGitRepoRef { Server.Length: > 0 } plain =>
            new Audit.AuditActor(Audit.AuditActorKind.GitHost, plain.Server, Audit.AuditVia.Webhook, sender),
        GitHost.Gitea or GitHost.Bitbucket or GitHost.Plain => new Audit.AuditActor(Audit.AuditActorKind.GitHost, GitHostWords.NameOf(owner), Audit.AuditVia.Webhook, sender),
        _ => new Audit.AuditActor(Audit.AuditActorKind.GitHub, "GitHub", Audit.AuditVia.Webhook, sender),
    };

    /// <summary>
    /// What the watcher starts for an app whose branch is at <paramref name="sha"/>: a deploy of a new commit
    /// (<paramref name="trigger"/>), a retry of one whose build failed (<see cref="DeployTrigger.Retry"/>), or nothing
    /// (null). Promoted, production stays on the preview's commit while its branch is still at the commit it was promoted
    /// over and that promote is queued, under way or worked. Otherwise it follows its branch again (a new commit there,
    /// or a promote that never ran or failed), and the branch's commit is deployed like any other.
    /// </summary>
    internal static async Task<DeployTrigger?> NextDeployAsync(IDbContextFactory<GitberthDb> dbFactory, AppDefinition app, string sha, DeployTrigger trigger,
        ILogger logger, CancellationToken ct)
    {
        if (app.PromotedOverCommit is { } promoted)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // The branch moved on: production follows it again, unless a newer promote was saved meanwhile.
            if (!StaysPromoted(app, sha))
                await db.Apps.Where(a => a.Id == app.Id && a.PromotedOverCommit == promoted).ExecuteUpdateAsync(s => s.SetProperty(a => a.PromotedOverCommit, (string?)null), ct).InPlainWords();
            else if (await ForgetUnheldPromotionAsync(db, app.Id, ct))
                logger.LogInformation("The promote of {App} never ran or failed, so it follows {Branch} again", app.Name, app.Branch);
            else
                return null;
        }
        if (ShouldDeploy(app, sha, deployInProgress: false)) return trigger;
        // Tried already: again only when its build failed and is due another try.
        return !string.Equals(sha, app.CurrentCommit, StringComparison.OrdinalIgnoreCase)
            && ShouldRetry(app, sha, await LastAttemptAsync(dbFactory, app.Id, sha, ct), BuildStamp.Current, DateTime.UtcNow)
            ? DeployTrigger.Retry
            : null;
    }

    /// <summary>
    /// The latest build of this commit of the app, for <see cref="ShouldRetry"/> (previews' too). Settings changes in between
    /// (which recreate the running container) don't hide it, but a manual rollback afterwards means it's left alone. When
    /// the commit was skipped, that's what it says, so it's never retried.
    /// </summary>
    internal static async Task<LastAttempt?> LastAttemptAsync(IDbContextFactory<GitberthDb> dbFactory, int appId, string sha, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var last = await db.Deployments.AsNoTracking()
            .Where(d => d.AppId == appId && d.CommitSha == sha && d.Trigger != DeployTrigger.Rollback)
            .OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct);
        if (last is null) return null;
        if (await db.Deployments.AnyAsync(d => d.AppId == appId && d.Id > last.Id && d.Trigger == DeployTrigger.Rollback, ct)) return null;
        var failures = await db.Deployments.CountAsync(
            d => d.AppId == appId && d.CommitSha == sha && d.GitberthBuild == BuildStamp.Current && d.Status == DeployStatus.Failed, ct);
        return new LastAttempt(last.CommitSha, last.Status, last.Trigger, last.GitberthBuild, last.FinishedAt, failures);
    }

    /// <summary>How long the watcher waits after Gitberth starts before its first look; shorter in tests.</summary>
    internal TimeSpan FirstLook { get; init; } = TimeSpan.FromSeconds(5);
}
