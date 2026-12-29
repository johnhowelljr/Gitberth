using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Images;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>Check for updates in an app's menu: what it says for an app of each kind, whatever its update is.</summary>
public sealed class UpdateLooksTests : IDisposable
{
    private static readonly string Tip = "abc1234" + new string('0', 33);
    private static readonly string Older = new('1', 40);
    private static readonly string Ran = ImageKit.Digest('a');
    private static readonly string Newer = ImageKit.Digest('b');

    private readonly AppsRig _rig = new();
    private readonly ImageKit.Db _db = new();
    private readonly ImageKit.Engine _engine = new();
    private readonly ImageKit.UpdateSteps _steps;
    private readonly WatchState _watch = new();
    private readonly UpdateLooks _looks;
    private string _refs = $"ref: refs/heads/main\tHEAD\n{Tip}\tHEAD\n{Tip}\trefs/heads/main\n";
    private string? _refusal;
    private GitberthRelease? _release = new("1.21.0", "v1.21.0", null, null, null, null);

    public UpdateLooksTests()
    {
        _steps = new ImageKit.UpdateSteps(_db);
        var updates = new UpdateService(_steps, ImageKit.Images(_engine, _db, ImageKit.Protector()), _db, NullLogger<UpdateService>.Instance);
        var git = new GitClient(_rig.Options, _rig.Settings)
        {
            Runner = (args, _, _) => Task.FromResult(_refusal is { } no ? new ProcessResult(128, "", no) : new ProcessResult(0, _refs, "")),
        };
        var gitberth = new UpdateGitberth(_rig.Settings, new ImageKit.NoHttp(), TestEngines.Home(), _rig.Options, null!, _rig.Db, null!, null!, null!, null!, NullLogger<UpdateGitberth>.Instance)
        {
            Latest = _ => Task.FromResult(_release), Version = "1.21.0",
        };
        _looks = new UpdateLooks(updates, gitberth, git, _watch, _db);
    }

    public void Dispose()
    {
        _rig.Dispose();
        _db.Dispose();
    }

    private static AppSummary Summary(AppDefinition app, ContainerRole role = ContainerRole.App) =>
        new(app.ContainerName, app.Id == 0 ? null : app.Id, app.Name, app.ContainerName, app.Source, role, ImageOrigin.Registry, "", null, AppState.Running, "Running", null, [],
            null, null, null, false, false, null);

    private Task<UpdateLook> LookAsync(AppDefinition app) => _looks.LookAsync(Summary(app));

    // What a registry says a tag is now.
    private void Registry(string reference, string digest) =>
        _engine.Distribution[reference] = () => new JsonObject { ["Descriptor"] = new JsonObject { ["digest"] = digest } };

    private Task<AppDefinition> SiteAsync(Action<AppDefinition>? change = null)
    {
        var site = new AppDefinition { Name = "site", Slug = "site", Owner = "acme", Repo = "site", Branch = "main", CurrentCommit = Older, LastAttemptedCommit = Older };
        change?.Invoke(site);
        return _db.AddAsync(site);
    }

    private async Task DeployedAsync(AppDefinition app, DeployStatus status, string? commit = null, string? images = null)
    {
        await using var db = _db.CreateDbContext();
        db.Deployments.Add(new Deployment { AppId = app.Id, Status = status, CommitSha = commit, Images = images });
        await db.SaveChangesAsync();
    }

    // Whether the look woke the commit watcher (which deploys the new commit).
    private async Task<bool> WokeAsync()
    {
        using var soon = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        try
        {
            await _watch.WaitAsync(Timeout.InfiniteTimeSpan, soon.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [Fact]
    public async Task An_app_that_runs_the_newest_commit_is_up_to_date_and_a_new_one_is_deployed_when_it_deploys_on_push()
    {
        var current = await LookAsync(await SiteAsync(a => a.CurrentCommit = Tip));
        Assert.Equal(new UpdateLook("Up to date. It runs the newest commit on main (abc1234)."), current);
        Assert.False(await WokeAsync());

        var pushes = await SiteAsync(a => (a.Name, a.Slug) = ("pushes", "pushes"));
        Assert.Equal(new UpdateLook("There's a new commit on main (abc1234). Gitberth is deploying it now.", Available: true), await LookAsync(pushes));
        Assert.True(await WokeAsync());
        await DeployedAsync(pushes, DeployStatus.Building);
        Assert.Equal(new UpdateLook("There's a new commit on main (abc1234), and a deploy is under way.", Available: true), await LookAsync(pushes));
        Assert.False(await WokeAsync());
    }

    [Theory]
    [InlineData(null, "There's a new commit on main (abc1234). Deploy puts it live.")]
    [InlineData(DeployStatus.Skipped, "The newest commit on main (abc1234) was skipped. Deploy puts it live anyway.")]
    [InlineData(DeployStatus.Failed, "The newest commit on main (abc1234) didn't deploy. Deploy tries it again.")]
    [InlineData(DeployStatus.Succeeded, "It runs an older version than the newest commit on main (abc1234). Deploy puts that one live again.")]
    public async Task A_new_commit_gitberth_doesnt_deploy_by_itself_says_what_deploy_does(DeployStatus? before, string expected)
    {
        // Deploy on push is off, or the commit was tried before.
        var site = await SiteAsync(a => (a.AutoDeploy, a.LastAttemptedCommit) = (before is not null, before is null ? Older : Tip));
        if (before is { } status) await DeployedAsync(site, status, Tip);
        Assert.Equal(new UpdateLook(expected, Available: true), await LookAsync(site));
        Assert.False(await WokeAsync());
    }

    [Fact]
    public async Task A_branch_thats_gone_a_repo_that_cant_be_read_and_a_promoted_preview_are_said()
    {
        Assert.Equal(new UpdateLook("Its branch dev isn't in acme/site any more.", Problem: true), await LookAsync(await SiteAsync(a => a.Branch = "dev")));
        Assert.Equal(new UpdateLook("Up to date. It stays on the preview you promoted until main gets a new commit."),
            await LookAsync(await SiteAsync(a => (a.Slug, a.PromotedOverCommit) = ("promoted", Tip))));
        _refusal = "fatal: unable to access 'https://github.com/acme/site/': Could not resolve host: github.com";
        var look = await LookAsync(await SiteAsync(a => a.Slug = "offline"));
        Assert.True(look is { Problem: true, Available: false });
        Assert.StartsWith("Can't look for new commits: ", look.Text);
    }

    [Fact]
    public async Task A_new_build_of_an_image_its_built_on_is_said_with_the_commit_or_without_one()
    {
        const string node = "docker.io/library/node:22-alpine";
        var bases = $$"""[{"reference":"{{node}}","digest":"{{Ran}}"}]""";
        var site = await SiteAsync(a => (a.CurrentCommit, a.BaseImages) = (Tip, bases));
        var upload = await _db.AddAsync(new AppDefinition { Name = "files", Slug = "files", Source = AppSource.Upload, BaseImages = bases });
        Registry(node, Ran);
        Assert.Equal("Up to date. It runs the newest commit on main (abc1234).", (await LookAsync(site)).Text);
        Assert.Equal(new UpdateLook("Nothing newer. Its files were uploaded, so a new upload is its update."), await LookAsync(upload));

        Registry(node, Newer);
        var found = new UpdateLook("node:22-alpine has a new build. Rebuild on its Overview brings it in.", Available: true);
        Assert.Equal(found, await LookAsync(site));
        Assert.Equal(found, await LookAsync(upload));
    }

    [Fact]
    public async Task A_compose_apps_services_are_each_looked_up_but_the_ones_it_builds()
    {
        const string redis = "docker.io/library/redis:8", db = "docker.io/library/postgres:18";
        var images = $$$"""{"images":{"web":"gitberth/shop/web:1","cache":"redis:8","queue":"redis:8","db":"postgres:18"},"ids":{"web":"{{{ImageKit.Id('w')}}}","cache":"{{{ImageKit.Id('r')}}}","queue":"{{{ImageKit.Id('r')}}}","db":"{{{ImageKit.Id('p')}}}"}}""";
        _engine.Add(ImageKit.Image(ImageKit.Id('r'), ["redis:8"], [$"redis@{Ran}"]));
        _engine.Add(ImageKit.Image(ImageKit.Id('p'), ["postgres:18"], [$"postgres@{Ran}"]));
        var shop = await _db.AddAsync(new AppDefinition { Name = "shop", Slug = "shop", Source = AppSource.Compose, WebService = "web" });
        await DeployedAsync(shop, DeployStatus.Succeeded, images: images);
        Registry(redis, Ran);
        Registry(db, Ran);
        Assert.Equal(new UpdateLook("Up to date. Its services run the newest images of their tags."), await LookAsync(shop));

        Registry(redis, Newer);
        Assert.Equal(new UpdateLook("redis:8 has a new build. Deploy pulls it.", Available: true), await LookAsync(shop));
        Registry(db, Newer);
        Assert.Equal(new UpdateLook("redis:8 and postgres:18 have a new build. Deploy pulls them.", Available: true), await LookAsync(shop));

        // From a repo, Deploy keeps the images it has: without the cache, it pulls them. Its commit is looked up too.
        var repo = await SiteAsync(a => (a.ComposeFile, a.WebService, a.CurrentCommit) = ("compose.yaml", "web", Tip));
        await DeployedAsync(repo, DeployStatus.Succeeded, Tip, images);
        Assert.Equal(new UpdateLook("redis:8 and postgres:18 have a new build. Deploy without the build cache pulls them.", Available: true), await LookAsync(repo));

        // One that can't be asked is said.
        Registry(redis, Ran);
        Registry(db, Ran);
        Assert.False((await LookAsync(shop)).Available);
        _engine.Distribution[db] = () => throw new DockerApiException(500, "toomanyrequests: You have reached your pull rate limit.");
        var look = await LookAsync(shop);
        Assert.True(look is { Problem: true, Available: false });
        Assert.StartsWith("postgres:18 couldn't be checked: ", look.Text);
    }

    [Fact]
    public async Task An_app_that_runs_an_image_is_asked_of_its_registry()
    {
        _engine.Add(ImageKit.Image(ImageKit.Id('n'), ["nginx:1.27"], [$"nginx@{Ran}"]));
        _steps.Containers["web"] = ImageKit.Container("web", new string('9', 64), "nginx:1.27", ImageKit.Id('n'));
        var web = new AppDefinition { Name = "web", Slug = "web", Source = AppSource.Existing, Container = "web" };
        Registry("docker.io/library/nginx:1.27", Ran);
        Assert.Equal(new UpdateLook("Up to date (nginx:1.27)."), await LookAsync(web));
        Registry("docker.io/library/nginx:1.27", Newer);
        var look = await LookAsync(web);
        Assert.True(look is { Available: true, Problem: false });
        Assert.StartsWith("Update available: nginx:1.27", look.Text);
    }

    [Fact]
    public async Task Gitberths_own_container_is_about_a_new_version_of_gitberth()
    {
        // Nobody's told about a new version here: the look alone counts.
        await _rig.Settings.SetAsync(UpdateGitberth.StateKey, new GitberthUpdateState { Policy = GitberthUpdatePolicy.Nothing }.ToJson());
        var own = Summary(new AppDefinition { Name = "gitberth", Slug = "gitberth", Source = AppSource.Existing, Container = "gitberth" }, ContainerRole.Self);
        Assert.Equal(new UpdateLook("Up to date. Gitberth 1.21.0 is the newest version."), await _looks.LookAsync(own));
        _release = new GitberthRelease("1.22.0", "v1.22.0", null, null, null, null);
        Assert.Equal(new UpdateLook("Gitberth 1.22.0 is out. Settings › Updates installs it.", Available: true), await _looks.LookAsync(own));
    }

    [Fact]
    public async Task A_viewer_cant_ask_and_a_servers_own_container_cant_be_looked_up()
    {
        var site = await SiteAsync();
        using (Rights.Begin(new Who(2, "vera", UserRole.Viewer)))
            await Assert.ThrowsAsync<RightsException>(() => LookAsync(site));
        var on = new AppEngine("pve", "pve", Gitberth.Engines.EngineKind.ProxmoxLxc, default);
        Assert.True(UpdateLooks.Can(Summary(site)));
        Assert.True(UpdateLooks.Can(Summary(site) with { Engine = on }));
        Assert.False(UpdateLooks.Can(Summary(site) with { Engine = on, AppId = null }));
    }
}
