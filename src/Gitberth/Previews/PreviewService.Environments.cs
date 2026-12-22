using System.Collections.Concurrent;
using System.Globalization;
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

/// <summary>One environment, as its parent's Environments tab lists it.</summary>
/// <param name="Key">Its own page's key: its container's name.</param>
/// <param name="Branch">The branch it follows now (for a glob, the one it deployed last; empty while none matches yet).</param>
/// <param name="Pattern">The glob it follows (release/*), when it follows one.</param>
/// <param name="Variables">How many of the parent's variables are its own (scoped to it).</param>
/// <param name="BranchUrl">The branch's page on its host; empty when it has none.</param>
public sealed record EnvironmentRow(int AppId, string Key, string Name, string Environment, string Branch, string? Pattern, PreviewState State, string StateText,
    string? Commit, string? CommitMessage, string? Domain, string? LanUrl, int? DeploymentId, bool CanPromote, bool Running, PreviewDatabaseMode Databases,
    DateTime CreatedAt, int Variables, string BranchUrl)
{
    /// <summary>What it follows, as the list says it: the branch, or the glob.</summary>
    public string Follows => Pattern ?? Branch;
}

/// <summary>What Add environment asks: its name, the branch (or glob) it follows, and what it gets for its database.</summary>
public sealed record EnvironmentRequest(string Name, string Branch, PreviewDatabaseMode Databases = PreviewDatabaseMode.Empty);

/// <summary>What adding an environment did: its app's number, or why it wasn't added; Warning: added, but something of it wasn't (its site name).</summary>
public sealed record EnvironmentAdded(int? AppId, string? Problem, string? Warning = null);

/// <summary>
/// Environments that last (staging, qa), like Vercel's custom environments: each is a preview that never expires, follows a
/// branch (or the newest of a glob's), and deploys on every push to it as production does (the watcher's: build filters,
/// ignored build step, Wait for checks). Its own container, address, variables (scoped to it on the parent's Environment
/// tab) and database choice; Promote takes its commit to production.
/// </summary>
public sealed partial class PreviewService
{
    /// <summary>The most environments an app has: each is a container that runs all the time.</summary>
    public const int MaxEnvironments = 10;

    // The matching branches' commits at the last look, by a glob environment's app: which one moved is the one it follows.
    private readonly ConcurrentDictionary<int, Dictionary<string, string>> _globTips = new();

    /// <summary>
    /// Adds an environment to a Git app: its row (settings copied, a host port of its own, its own domain under the parent's
    /// main one when domains are on) and what it follows. Its first deploy is the watcher's, asked to look now.
    /// </summary>
    public async Task<EnvironmentAdded> AddEnvironmentAsync(int parentId, EnvironmentRequest request, CancellationToken ct = default)
    {
        var name = EnvironmentNames.Normalize(request.Name);
        if (EnvironmentNames.Problem(name) is { } bad) return new(null, bad);
        var branch = (request.Branch ?? "").Trim();
        if (branch.StartsWith("refs/heads/", StringComparison.Ordinal)) branch = branch["refs/heads/".Length..];
        if (EnvironmentNames.BranchProblem(branch) is { } badBranch) return new(null, badBranch);
        var pattern = EnvironmentNames.IsPattern(branch) ? branch : null;
        int id;
        await _gate.WaitAsync(ct);
        try
        {
            AppDefinition? parent;
            List<PreviewInfo> lasting;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                parent = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Volumes).Include(a => a.Networks).AsSplitQuery()
                    .FirstOrDefaultAsync(a => a.Id == parentId, ct);
                lasting = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == parentId && p.Kind == PreviewKind.Environment).ToListAsync(ct);
            }
            if (parent is null) return new(null, "That app doesn't exist any more.");
            if (!parent.FromRepo || parent.IsPreview) return new(null, $"{parent.Name} isn't deployed from a repo, so it has no environments.");
            if (lasting.Any(e => e.Environment == name)) return new(null, $"{parent.Name} has an environment called {name} already.");
            if (lasting.Count >= MaxEnvironments) return new(null, $"{parent.Name} has {MaxEnvironments} environments already, the most an app has.");
            if (pattern is null && branch == parent.Branch) return new(null, $"{branch} is production's branch: an environment follows another one, such as staging.");
            if (pattern is null && lasting.FirstOrDefault(e => e.Pattern is null && e.Branch == branch) is { } same)
                return new(null, $"The {same.Environment} environment follows {branch} already.");
            try
            {
                id = await CreateAsync(parent, new PreviewTarget(PreviewKind.Environment, pattern is null ? branch : "", null, null, "", FromFork: false,
                    Environment: name, Pattern: pattern, Databases: request.Databases), ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or DockerApiException or HttpRequestException or TimeoutException)
            {
                logger.LogWarning(ex, "Couldn't add the environment {Environment} to {App}", name, parent.Name);
                return new(null, SaveProblem.Say(ex));
            }
        }
        finally
        {
            _gate.Release();
        }
        // Its first deploy: the watcher looks at the repo now, and deploys its branch's newest commit.
        watch.CheckNow();
        return new(id, null);
    }

    /// <summary>The app's environments, by name, with their state, addresses and what they follow.</summary>
    public async Task<IReadOnlyList<EnvironmentRow>> ListEnvironmentsAsync(int parentId, string lanHost, CancellationToken ct = default)
    {
        AppDefinition? parent;
        List<(AppDefinition Row, PreviewInfo Info)> mine;
        Dictionary<int, Deployment> latest;
        List<EnvVar> scoped;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            parent = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == parentId, ct);
            if (parent is null) return [];
            var infos = await db.Previews.AsNoTracking().Where(p => p.ParentAppId == parentId && p.Kind == PreviewKind.Environment).ToListAsync(ct);
            if (infos.Count == 0) return [];
            var ids = infos.Select(i => i.AppId).ToList();
            var rows = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Domains).AsSplitQuery().Where(a => ids.Contains(a.Id)).ToListAsync(ct);
            mine = infos.Join(rows, i => i.AppId, r => r.Id, (i, r) => (r, i)).ToList();
            var newest = await db.Deployments.AsNoTracking().Where(d => ids.Contains(d.AppId) && d.Status != DeployStatus.Skipped)
                .GroupBy(d => d.AppId).Select(g => g.Max(d => d.Id)).ToListAsync(ct);
            latest = (await db.Deployments.AsNoTracking().Where(d => newest.Contains(d.Id)).ToListAsync(ct)).ToDictionary(d => d.AppId);
            scoped = await db.EnvVars.AsNoTracking().Where(v => v.AppId == parentId && v.Scope == EnvScope.Environment).ToListAsync(ct);
        }
        var (containers, _) = await _docker.ListContainersAsync(managedOnly: true, ct);
        var running = containers.Where(c => c.State == "running").Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var onServer = new Dictionary<int, (bool Running, string? Address)>();
        foreach (var (row, _) in mine.Where(m => m.Row.OnServer))
        {
            try
            {
                if (serverApps is not null && await serverApps.ContainerAsync(row, ct) is { } c) onServer[row.Id] = (c.Running, c.Running ? ServerApps.AddressOf(c) : null);
            }
            catch (Exception ex) when (ex is EngineException or InvalidOperationException or HttpRequestException or TimeoutException or DockerApiException)
            {
                logger.LogDebug(ex, "Couldn't read the environment {Environment} on its server", row.Slug);
            }
        }
        var instance = await GitLabInstanceAsync(parent, ct);
        return mine.Select(m =>
            {
                var (row, info) = m;
                var deploy = latest.GetValueOrDefault(row.Id);
                var there = onServer.GetValueOrDefault(row.Id);
                var isRunning = row.OnServer ? there.Running : running.Contains(row.ContainerName);
                var (state, text) = PreviewStates.Of(new PreviewFacts(deploy, isRunning, row.DesiredState, row.CurrentImage, 0, int.MaxValue));
                if (state == PreviewState.Waiting && info.Pattern is { } glob && info.Branch.Length == 0) text = $"Waiting for a push to a branch that matches {glob}";
                var web = PortRules.WebOf(row.Ports);
                var commitMessage = deploy?.CommitSha == row.CurrentCommit ? deploy?.CommitMessage : null;
                var name = info.Environment ?? row.Slug;
                return new EnvironmentRow(row.Id, row.ContainerName, row.Name, name, info.Branch, info.Pattern, state, text,
                    row.CurrentCommit is { Length: >= 7 } sha ? sha[..7] : null, commitMessage, DomainService.MainOf(row.Domains),
                    row.OnServer ? (web is not null && there.Address is { } address ? $"http://{Host(address)}:{web.ContainerPort.ToString(CultureInfo.InvariantCulture)}" : null)
                        : web?.HostPort is int port ? $"http://{Host(lanHost)}:{port.ToString(CultureInfo.InvariantCulture)}" : null,
                    deploy?.Id, row.CurrentCommit is not null, isRunning, info.Databases ?? PreviewDatabaseMode.Empty, info.CreatedAt,
                    scoped.Count(v => v.Environment == name),
                    info.Branch.Length == 0 ? "" : GitHostWords.PullOrBranchUrl(parent.Owner, parent.Repo, instance, false, null, info.Branch) ?? "");
            })
            .OrderBy(r => r.Environment, StringComparer.Ordinal).ToList();
    }

    /// <summary>How many environments the app has.</summary>
    public async Task<int> CountEnvironmentsAsync(int parentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Previews.AsNoTracking().CountAsync(p => p.ParentAppId == parentId && p.Kind == PreviewKind.Environment, ct);
    }

    /// <summary>How many of the app's variables are the environment's own (scoped to it).</summary>
    public async Task<int> EnvironmentVariablesAsync(int parentId, string environment, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.EnvVars.AsNoTracking().CountAsync(v => v.AppId == parentId && v.Scope == EnvScope.Environment && v.Environment == environment, ct);
    }

    /// <summary>The names of the app's environments (staging, qa), for its variables' scopes.</summary>
    public async Task<IReadOnlyList<string>> EnvironmentNamesAsync(int parentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return (await db.Previews.AsNoTracking().Where(p => p.ParentAppId == parentId && p.Kind == PreviewKind.Environment && p.Environment != null)
            .Select(p => p.Environment!).ToListAsync(ct)).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Removes an environment by hand: its container, images, own volumes, own databases, domain (its route and DNS record go
    /// through the usual removal), its rows, and the parent's variables scoped to it.
    /// </summary>
    public async Task RemoveEnvironmentAsync(int environmentId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            PreviewInfo? info;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
                info = await db.Previews.AsNoTracking().FirstOrDefaultAsync(p => p.AppId == environmentId, ct);
            if (info is not { IsEnvironment: true }) throw new InvalidOperationException("That environment doesn't exist any more.");
            await RemoveCoreAsync(environmentId, null, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // The environment's app goes (DeleteAsync), then the parent's variables for it, and both are said.
    private async Task RemoveEnvironmentCoreAsync(int environmentId, string environment, AppDefinition? parent, string? reason, CancellationToken ct)
    {
        _globTips.TryRemove(environmentId, out _);
        string name;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            name = await db.Apps.AsNoTracking().Where(a => a.Id == environmentId).Select(a => a.Name).FirstOrDefaultAsync(ct) ?? environment;
        var report = await actions.DeleteAsync(environmentId, removeImages: true, removeVolumes: true);
        foreach (var problem in report.Notes.Where(n => n.Problem)) logger.LogWarning("Removing the domain of environment {Environment}: {Problem}", environmentId, problem.Text);
        if (parent is null) return;
        int variables;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            // Another environment of the parent can't have the name (names are unique per app): its variables go with it.
            variables = await db.Previews.AsNoTracking().AnyAsync(p => p.ParentAppId == parent.Id && p.Environment == environment, ct) ? 0
                : await db.EnvVars.Where(v => v.AppId == parent.Id && v.Scope == EnvScope.Environment && v.Environment == environment).ExecuteDeleteAsync(ct).InPlainWords();
        }
        var why = reason is null ? null : Worded(reason, parent);
        await activity.AddAsync(parent.ContainerName, parent.Id, ActivityKind.Removed, $"Environment {environment} removed{(why is null ? "" : ": " + why)}.", ActivityTone.Neutral, ct);
        audit?.Record(new Audit.AuditEntry("environment.removed",
            $"Removed the {environment} environment of {parent.Name}{(why is null ? "" : ": " + why)}, with its container, images, volumes, databases and domain"
            + (variables > 0 ? $", and its {(variables == 1 ? "variable" : $"{Audit.AuditText.N(variables)} variables")}." : "."))
        {
            AppId = parent.Id, AppName = parent.Name, Container = parent.ContainerName, Target = name,
            Changes = [new("Why", null, why ?? "removed by hand"), .. variables > 0 ? new[] { new Audit.AuditChange("Variables", Audit.AuditText.N(variables), null) } : []],
        });
    }

    /// <summary>
    /// The branch a glob environment follows now, for the watcher's look at its repo: the matching branch that got a new
    /// commit last (<see cref="EnvironmentNames.Follow"/>). A move to another branch is saved on its rows (what its deploys
    /// fetch) and said on its parent's Activity. Null while no branch matches.
    /// </summary>
    internal async Task<string?> FollowAsync(int environmentId, string pattern, string? current, string productionBranch, IReadOnlyList<RemoteBranch> branches,
        CancellationToken ct = default)
    {
        _globTips.TryGetValue(environmentId, out var seen);
        var (branch, tips) = EnvironmentNames.Follow(pattern, string.IsNullOrEmpty(current) ? null : current, productionBranch, branches, seen);
        _globTips[environmentId] = tips;
        if (branch is null || branch == current) return branch;
        PreviewInfo? info;
        AppDefinition? parent;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            info = await db.Previews.FirstOrDefaultAsync(p => p.AppId == environmentId, ct);
            if (info is null) return null;
            parent = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == info.ParentAppId, ct);
            info.Branch = branch;
            info.Ref = PreviewNames.Ref(PreviewKind.Branch, branch, null);
            info.LastActivityAt = Now();
            await db.Apps.Where(a => a.Id == environmentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Branch, branch), ct).InPlainWords();
            await db.SaveChangesAsync(ct);
        }
        if (parent is not null)
            await activity.AddAsync(parent.ContainerName, parent.Id, ActivityKind.Event,
                $"Environment {info.Environment} follows {branch} now: it got the newest commit of the branches that match {pattern}.", ActivityTone.Neutral, ct);
        return branch;
    }
}
