using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Git;
using Gitberth.Previews;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// An app's extra permissions (capabilities beyond Docker's own, security options but no-new-privileges, sysctls and GPUs)
/// reach its previews and environments only when an Owner or Admin gives them (<see cref="AppDefinition.PreviewHostAccess"/>):
/// the code on any of the repo's branches would run with them. A pull request from a fork never gets them.
/// </summary>
public sealed class PreviewHostAccessTests
{
    private static readonly GitExtras Production = new()
    {
        Devices = [new DeviceSetting("/dev/ttyUSB0", "/dev/ttyUSB0")], Privileged = true, CapAdd = ["NET_ADMIN", "NET_BIND_SERVICE"], CapDrop = ["ALL"],
        SecurityOpt = ["seccomp=unconfined", "no-new-privileges:true"], Sysctls = new() { ["net.core.somaxconn"] = "1024" }, Gpus = "all", Init = true,
    };

    // What every preview and environment keeps without the switch: Docker's own capabilities (an app that drops ALL adds back
    // what it needs), what only takes rights away, and the rest of the settings.
    private static readonly string Kept = GitExtras.Write(new GitExtras { CapAdd = ["NET_BIND_SERVICE"], CapDrop = ["ALL"], SecurityOpt = ["no-new-privileges:true"], Init = true })!;

    private const string Devices = "Not given the host's device, because a preview never takes production's: /dev/ttyUSB0.";
    private const string Privileged = "Runs without privileged mode, because it would give the preview every device of the host, and a preview never takes production's.";

    private static AppDefinition Parent(bool hostAccess) => new()
    {
        Id = 1, Name = "orb", Slug = "orb", Owner = "acme", Repo = "orb", Branch = "main", RuntimeExtras = GitExtras.Write(Production), PreviewHostAccess = hostAccess,
    };

    private static PreviewInfo Pull(bool fork) => new() { Kind = PreviewKind.PullRequest, Branch = "patch-1", PullRequest = 13, Ref = "refs/pull/13/head", FromFork = fork };

    private static IEnumerable<PreviewInfo> OwnBranches() =>
    [
        Pull(fork: false),
        new() { Kind = PreviewKind.Branch, Branch = "feature", Ref = "refs/heads/feature" },
        new() { Kind = PreviewKind.Environment, Branch = "staging", Ref = "refs/heads/staging", Environment = "staging" },
    ];

    private static string? Copied(AppDefinition parent, PreviewInfo info)
    {
        var child = new AppDefinition { Slug = "orb-copy", ParentAppId = 1 };
        PreviewCopy.Sync(child, parent, info);
        return child.RuntimeExtras;
    }

    [Fact]
    public void Previews_and_environments_run_without_the_apps_extra_permissions_until_an_owner_or_admin_gives_them()
    {
        foreach (var info in OwnBranches()) Assert.Equal(Kept, Copied(Parent(hostAccess: false), info));
        Assert.Equal(
        [
            Devices, Privileged,
            "Runs without added capabilities (NET_ADMIN), security options (seccomp=unconfined), sysctls (net.core.somaxconn) or GPUs (all), because previews and environments "
            + "get them only when an Owner or Admin turns on Previews and environments get extra permissions in the app's Previews settings.",
        ], PreviewCopy.ExtrasLeftOut(Production, fromFork: false, hostAccess: false));

        // Given: the repo's own branches get them, but never the host's devices or privileged mode.
        foreach (var info in OwnBranches()) Assert.Equal(GitExtras.Write(Production with { Devices = null, Privileged = null }), Copied(Parent(hostAccess: true), info));
        Assert.Equal([Devices, Privileged], PreviewCopy.ExtrasLeftOut(Production, fromFork: false, hostAccess: true));
    }

    [Fact]
    public void A_pull_request_from_a_fork_never_gets_them_and_keeps_dockers_own_capabilities()
    {
        Assert.Equal(Kept, Copied(Parent(hostAccess: true), Pull(fork: true)));
        Assert.Equal(Kept, Copied(Parent(hostAccess: false), Pull(fork: true)));
        Assert.Equal(
        [
            Devices, Privileged,
            "Runs without added capabilities (NET_ADMIN), security options (seccomp=unconfined), sysctls (net.core.somaxconn) or GPUs (all), because the pull request "
            + "comes from a fork and its code mustn't reach the host.",
        ], PreviewCopy.ExtrasLeftOut(Production, fromFork: true, hostAccess: true));

        // Docker's own capabilities, however they're written, aren't extra: nothing to leave out, nothing to say.
        var plain = new GitExtras { CapAdd = ["cap_net_bind_service", "CHOWN"], CapDrop = ["ALL"] };
        Assert.Equal(GitExtras.Write(plain), GitExtras.Write(PreviewCopy.Extras(plain, fromFork: true, hostAccess: false)));
        Assert.Empty(PreviewCopy.ExtrasLeftOut(plain, fromFork: false, hostAccess: false));
    }
}

/// <summary>
/// Giving an app's previews and environments its extra permissions is an Owner's or Admin's (<see cref="Act.Host"/>): a
/// Developer's save is refused, while the rest of the preview settings stay theirs. Given or taken away, the running
/// previews and environments of the repo's own branches get their settings again at once (a deploy without a build); a
/// fork's preview doesn't, as it never gets them. No deploy runs: the rig's queue never starts one.
/// </summary>
public sealed class PreviewHostAccessSaveTests : IDisposable
{
    private const string Main = "1d2948cc693a1d2948cc693a1d2948cc693a1d29";
    private readonly AppsRig _rig = new();
    private readonly AuditLog _audit = new();
    private readonly PreviewService _previews;
    private readonly int _orb;

    public PreviewHostAccessSaveTests()
    {
        _previews = new PreviewService(_rig.Db, _rig.Actions, _rig.Apps, _rig.Domains, new GitHubPulls(new ImageKit.NoHttp(), _rig.Settings), new GitClient(_rig.Options, _rig.Settings),
            _rig.Home, _rig.Activity, new WatchState(), NullLogger<PreviewService>.Instance, gate: _rig.PreviewGate, audit: _audit);
        _orb = _rig.OrbId;
    }

    public void Dispose() => _rig.Dispose();

    private async Task OrbAsync(GitExtras extras)
    {
        await using var db = _rig.Db.CreateDbContext();
        await db.Apps.Where(a => a.Id == _orb).ExecuteUpdateAsync(s => s.SetProperty(a => a.Owner, "acme").SetProperty(a => a.PreviewMode, PreviewMode.PullRequests)
            .SetProperty(a => a.PreviewForks, true).SetProperty(a => a.RuntimeExtras, GitExtras.Write(extras)));
    }

    // A preview or an environment that runs (its own row, its container up).
    private async Task<int> RunningAsync(string slug, PreviewInfo info)
    {
        var id = await _rig.AddAsync(new AppDefinition
        {
            Name = $"orb · {slug}", Slug = slug, Owner = "acme", Repo = "orb", ParentAppId = _orb, AutoDeploy = false, CurrentImage = $"gitberth/{slug}:1", CurrentCommit = Main,
        });
        info.AppId = id;
        info.ParentAppId = _orb;
        info.HeadSha = Main;
        info.LastActivityAt = info.CreatedAt = DateTime.UtcNow;
        await _rig.AddAsync(info);
        _rig.Engine.AddLike("gb-kanban", $"gb-{slug}");
        return id;
    }

    private async Task<List<(int AppId, DeployTrigger Trigger)>> QueuedAsync()
    {
        await using var db = _rig.Db.CreateDbContext();
        return (await db.Deployments.AsNoTracking().OrderBy(d => d.Id).ToListAsync()).Select(d => (d.AppId, d.Trigger)).ToList();
    }

    private async Task<AppDefinition> OrbRowAsync() => (await _rig.RowAsync(a => a.Id == _orb))!;

    [Fact]
    public async Task Only_an_owner_or_admin_gives_them_and_the_running_ones_of_the_repos_own_branches_get_them_at_once()
    {
        await OrbAsync(new GitExtras { CapAdd = ["SYS_TIME"] });
        var own = await RunningAsync("orb-pr-8", new PreviewInfo { Kind = PreviewKind.PullRequest, Branch = "feature", PullRequest = 8, Ref = "refs/pull/8/head" });
        var fork = await RunningAsync("orb-pr-7", new PreviewInfo { Kind = PreviewKind.PullRequest, Branch = "patch-1", PullRequest = 7, Ref = "refs/pull/7/head", FromFork = true });
        var staging = await RunningAsync("orb-staging", new PreviewInfo { Kind = PreviewKind.Environment, Branch = "staging", Ref = "refs/heads/staging", Environment = "staging" });
        var current = PreviewSettings.Of(await OrbRowAsync());
        Assert.False(current.HostAccess);

        using (Rights.Begin(new Who(6, "dev", UserRole.Developer)))
        {
            var refused = await Assert.ThrowsAsync<RightsException>(() => _previews.SaveSettingsAsync(_orb, current with { HostAccess = true }));
            Assert.Equal("Developers can't give an app access to the host, or change one that has it. An Owner or Admin can do it, or give you the Admin role.", refused.Message);
            // The rest stays theirs, the switch as it is.
            Assert.Null((await _previews.SaveSettingsAsync(_orb, current with { Limit = 5 })).Problem);
        }
        Assert.Equal((false, 5), ((await OrbRowAsync()).PreviewHostAccess, (await OrbRowAsync()).PreviewLimit));
        Assert.Empty(await QueuedAsync());

        using (Rights.Begin(new Who(2, "ada", UserRole.Admin)))
            Assert.Null((await _previews.SaveSettingsAsync(_orb, current with { Limit = 5, HostAccess = true })).Problem);
        Assert.True((await OrbRowAsync()).PreviewHostAccess);
        Assert.Equal([(own, DeployTrigger.ConfigChange), (staging, DeployTrigger.ConfigChange)], await QueuedAsync());
        Assert.DoesNotContain(fork, (await QueuedAsync()).Select(q => q.AppId));
        var change = Assert.Single(_audit.Entries, e => e.Action == "app.previews.changed" && e.Changes?.Any(c => c.Field == "Previews and environments get extra permissions") == true);
        Assert.Contains(change.Changes!, c => c is { Field: "Previews and environments get extra permissions", From: "off", To: "on" });
    }

    [Fact]
    public async Task An_app_without_extra_permissions_still_asks_an_owner_or_admin_but_has_nothing_to_give_again()
    {
        await OrbAsync(new GitExtras { CapAdd = ["NET_BIND_SERVICE"], Init = true });
        await RunningAsync("orb-pr-8", new PreviewInfo { Kind = PreviewKind.PullRequest, Branch = "feature", PullRequest = 8, Ref = "refs/pull/8/head" });
        var current = PreviewSettings.Of(await OrbRowAsync());

        using (Rights.Begin(new Who(6, "dev", UserRole.Developer)))
            await Assert.ThrowsAsync<RightsException>(() => _previews.SaveSettingsAsync(_orb, current with { HostAccess = true }));
        Assert.Null((await _previews.SaveSettingsAsync(_orb, current with { HostAccess = true })).Problem);
        Assert.True((await OrbRowAsync()).PreviewHostAccess);
        // Docker's own capabilities only: the previews' settings don't change, so nothing is deployed.
        Assert.Empty(await QueuedAsync());
    }
}
