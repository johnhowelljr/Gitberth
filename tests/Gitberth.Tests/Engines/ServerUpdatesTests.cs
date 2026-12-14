using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Images;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Image updates of an image app on a Proxmox server (M6a2): what it runs there is a template made from the image its last
/// deploy that worked pulled here, with Gitberth's agent added, so the registry's newest digest of its tag is compared with
/// the digest that deploy kept (Deployment.ImageDigest), never with what the tag names on this host now. Tell me shows the
/// badge, the watcher checks it with the rest and says a newer one once; Automatically deploys it (its deploy pulls the tag
/// again and ships it), and one whose deploy fails goes back to Tell me; Roll back deploys an earlier deploy's image again,
/// by its digest, while it's on this host. The change engine's update and rollback are refused for it, in words.
/// </summary>
public sealed class ServerUpdatesTests : IAsyncLifetime
{
    private static readonly string Shipped = ImageKit.Digest('a');
    private static readonly string Newer = ImageKit.Digest('b');
    private static readonly string Earlier = ImageKit.Digest('c');
    private static readonly string ShippedId = ImageKit.Id('1');
    private static readonly string EarlierId = ImageKit.Id('2');

    private readonly ImageKit.Db _db = new();
    private readonly ImageKit.Engine _engine = new();
    private readonly ImageKit.UpdateSteps _steps;
    private readonly ImageKit.Clock _clock = new(new DateTimeOffset(2026, 12, 11, 4, 0, 0, TimeSpan.Zero));
    private readonly UpdateService _updates;
    private AppDefinition _app = null!;

    public ServerUpdatesTests()
    {
        _steps = new ImageKit.UpdateSteps(_db);
        _updates = new UpdateService(_steps, ImageKit.Images(_engine, _db), _db, NullLogger<UpdateService>.Instance) { Time = _clock, DeployPoll = TimeSpan.FromMilliseconds(1) };
        // What the last deploy pulled here, and the one before it's: still here.
        _engine.Add(ImageKit.Image(ShippedId, ["nginx:1.29"], ["nginx@" + Shipped]));
        _engine.Add(ImageKit.Image(EarlierId, [], ["nginx@" + Earlier]));
    }

    public async Task InitializeAsync()
    {
        _app = await _db.AddAsync(new AppDefinition
        {
            Name = "Web", Slug = "web", Source = AppSource.Registry, ImageRef = "nginx:1.29", CurrentImage = "nginx:1.29", EngineId = "pve-1",
            UpdatePolicy = UpdatePolicy.Notify, Owner = "", Repo = "",
        });
        await DeployedAsync(EarlierId, Earlier);
        await DeployedAsync(ShippedId, Shipped);
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        return Task.CompletedTask;
    }

    private async Task<int> DeployedAsync(string? imageId, string? digest, DeployStatus status = DeployStatus.Succeeded, int? appId = null, string tag = "nginx:1.29")
    {
        await using var db = _db.CreateDbContext();
        var dep = new Deployment
        {
            AppId = appId ?? _app.Id, Trigger = DeployTrigger.Manual, Status = status, ImageTag = tag, ImageId = imageId, ImageDigest = digest,
            QueuedAt = _clock.Now.UtcDateTime,
        };
        db.Deployments.Add(dep);
        await db.SaveChangesAsync();
        return dep.Id;
    }

    private async Task NewestAsync(string digest)
    {
        await using var db = _db.CreateDbContext();
        db.ImageChecks.RemoveRange(db.ImageChecks);
        db.ImageChecks.Add(new ImageCheck { Reference = "docker.io/library/nginx:1.29", RemoteDigest = digest, CheckedAt = _clock.Now.UtcDateTime });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Its_registrys_newest_digest_is_compared_with_the_one_its_last_deploy_shipped_never_with_the_tag_here()
    {
        await NewestAsync(Shipped);
        var status = await _updates.StatusAsync("gb-web");
        Assert.Equal((ImageOrigin.Registry, "nginx:1.29", false, Shipped, Shipped, true), (status.Origin, status.Tracked, status.Available, status.RunningDigest, status.LatestDigest, status.OnServer));
        Assert.Equal("Up to date (nginx:1.29).", status.Text);

        await NewestAsync(Newer);
        status = await _updates.StatusAsync("gb-web");
        Assert.Equal((true, Shipped, Newer), (status.Available, status.RunningDigest, status.LatestDigest));
        Assert.Equal("Update available: nginx:1.29 (bbbb…)", status.Text);

        // Its badge in the Apps list, from what the deploys kept.
        Dictionary<int, UpdateService.Shipped> shipped;
        await using (var db = _db.CreateDbContext()) shipped = await UpdateService.ShippedAsync(db, [_app.Id], default);
        var subject = UpdateService.ServerSubject(_app, shipped[_app.Id]);
        Assert.Equal(("gb-web", "nginx:1.29", ShippedId, false, true), (subject.Key, subject.Tracked, subject.RunningImageId, subject.Git, subject.OnServer));
        Assert.Equal([Shipped], subject.ServerDigests);
        Assert.True((await _updates.BadgesAsync([subject]))["gb-web"].Available);

        // The image gone from this host (cleaned up): its digest still says what it runs.
        _engine.Images.Clear();
        Assert.True((await _updates.StatusAsync("gb-web")).Available);
        // Set to When I ask: no badge.
        Assert.Empty(await _updates.BadgesAsync([subject with { Policy = UpdatePolicy.Off }]));
    }

    [Fact]
    public async Task Check_for_update_asks_its_registry_and_keeps_what_it_says()
    {
        _engine.Distribution["docker.io/library/nginx:1.29"] = () => new JsonObject { ["Descriptor"] = new JsonObject { ["digest"] = Newer } };

        var status = await _updates.CheckAsync("gb-web");

        Assert.Equal((true, Newer), (status.Available, status.LatestDigest));
        Assert.Contains("distribution docker.io/library/nginx:1.29", _engine.Calls);
        await using var db = _db.CreateDbContext();
        Assert.Equal(Newer, (await db.ImageChecks.SingleAsync()).RemoteDigest);
    }

    [Fact]
    public async Task Roll_back_goes_to_the_last_earlier_deploy_of_another_image_while_that_image_is_on_this_host()
    {
        await NewestAsync(Newer);
        var earlier = (await _db.CreateDbContext().Deployments.AsNoTracking().OrderBy(d => d.Id).FirstAsync()).Id;

        var status = await _updates.StatusAsync("gb-web");

        Assert.Equal((true, "nginx:1.29 (cccc…)", earlier), (status.CanRollBack, status.Previous, status.RollBackTo));
        Assert.Equal("nginx@" + Earlier, ServerImages.Pinned("nginx:1.29", Earlier));

        // Gone from this host: nothing to roll back to.
        _engine.Images.RemoveAll(i => (string)i["Id"]! == EarlierId);
        status = await _updates.StatusAsync("gb-web");
        Assert.Equal((false, null, null), (status.CanRollBack, status.Previous, (int?)status.RollBackTo));
    }

    [Fact]
    public async Task The_change_engines_update_and_rollback_are_refused_for_it_in_words()
    {
        var update = await _updates.PrepareAsync("gb-web");
        Assert.Equal("Web runs on a server: Update deploys it there, which pulls nginx:1.29 again and ships it. Use Update or Deploy on its page.", update.Blocked);
        var back = await _updates.PrepareRollbackAsync("gb-web");
        Assert.Equal("Web runs on a server: Roll back deploys the image an earlier deploy shipped there again, from its Activity or its Updates card.", back.Blocked);
        Assert.Empty(_steps.Requests);
    }

    [Fact]
    public async Task The_watcher_checks_a_server_apps_tag_with_the_rest_and_says_a_newer_image_once()
    {
        await NewestAsync(Shipped);
        await using (var db = _db.CreateDbContext())
            await db.ImageChecks.ExecuteUpdateAsync(s => s.SetProperty(c => c.CheckedAt, _clock.Now.UtcDateTime.AddHours(-7)));
        _engine.Distribution["docker.io/library/nginx:1.29"] = () => new JsonObject { ["Descriptor"] = new JsonObject { ["digest"] = Newer } };

        var asked = await _updates.CheckDueAsync(TimeSpan.FromHours(6), default);

        Assert.Equal(["docker.io/library/nginx:1.29"], asked);
        var found = Assert.Single(_steps.Activity);
        Assert.Equal(("gb-web", ActivityKind.UpdateFound, "nginx:1.29 has a newer image (bbbb…)."), (found.Container, found.Kind, found.Text));
        // Asked again within the hours: nothing.
        Assert.Empty(await _updates.CheckDueAsync(TimeSpan.FromHours(6), default));
    }

    [Fact]
    public async Task Automatically_deploys_it_there_and_a_deploy_that_fails_sets_it_back_to_tell_me()
    {
        await NewestAsync(Newer);
        await using (var db = _db.CreateDbContext())
            await db.Apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.UpdatePolicy, UpdatePolicy.Auto));
        var deployed = new List<int>();
        Task<int> Deploy(int appId, CancellationToken ct, DeployStatus ends)
        {
            deployed.Add(appId);
            return DeployedAsync(ShippedId, Newer, ends);
        }

        Assert.Equal(["gb-web"], await _updates.ServerAutoUpdateAsync((id, ct) => Deploy(id, ct, DeployStatus.Succeeded), default));
        Assert.Equal([_app.Id], deployed);
        Assert.Contains(_steps.Activity, a => a.Text.StartsWith("Automatic update: deploying the newest nginx:1.29 as deploy #", StringComparison.Ordinal));
        // It runs the newest now: nothing more to do.
        Assert.Empty(await _updates.ServerAutoUpdateAsync((id, ct) => Deploy(id, ct, DeployStatus.Succeeded), default));
        Assert.Single(deployed);

        // A newer one whose deploy fails (the one before runs again): back to Tell me, said.
        await NewestAsync(ImageKit.Digest('d'));
        Assert.Empty(await _updates.ServerAutoUpdateAsync((id, ct) => Deploy(id, ct, DeployStatus.RolledBack), default));
        Assert.Equal(UpdatePolicy.Notify, (await _db.AppAsync(_app.Id)).UpdatePolicy);
        Assert.Contains(_steps.Activity, a => a.Kind == ActivityKind.Updated && a.Tone == ActivityTone.Warning
            && a.Text.StartsWith("Automatic update to nginx:1.29 failed (deploy #", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Automatically_never_deploys_a_database_nor_one_a_deploy_has_already()
    {
        await NewestAsync(Newer);
        await using (var db = _db.CreateDbContext())
            await db.Apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.UpdatePolicy, UpdatePolicy.Auto));
        await DeployedAsync(null, null, DeployStatus.Building);
        Assert.Empty(await _updates.ServerAutoUpdateAsync((_, _) => throw new InvalidOperationException("Not while a deploy has it."), default));

        await using (var db = _db.CreateDbContext())
        {
            await db.Deployments.Where(d => d.Status == DeployStatus.Building).ExecuteDeleteAsync();
            await db.Apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.ImageRef, "postgres:18"));
        }
        Assert.Empty(await _updates.ServerAutoUpdateAsync((_, _) => throw new InvalidOperationException("Never a database."), default));
    }

    [Fact]
    public async Task A_roll_back_there_sets_automatic_updates_back_to_tell_me()
    {
        await using (var db = _db.CreateDbContext())
            await db.Apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.UpdatePolicy, UpdatePolicy.Auto));

        await _updates.RolledBackOnServerAsync(_app.Id);

        Assert.Equal(UpdatePolicy.Notify, (await _db.AppAsync(_app.Id)).UpdatePolicy);
        Assert.Contains(_steps.Activity, a => a.Text.StartsWith("Automatic updates paused after a roll back", StringComparison.Ordinal));
        // Tell me already: nothing changes, nothing said.
        var said = _steps.Activity.Count;
        await _updates.RolledBackOnServerAsync(_app.Id);
        Assert.Equal(said, _steps.Activity.Count);
    }

    [Fact]
    public async Task One_whose_deploys_kept_nothing_compares_with_what_its_tag_names_here()
    {
        await using (var db = _db.CreateDbContext())
            await db.Deployments.ExecuteUpdateAsync(s => s.SetProperty(d => d.ImageId, (string?)null).SetProperty(d => d.ImageDigest, (string?)null));
        await NewestAsync(Newer);

        var status = await _updates.StatusAsync("gb-web");

        Assert.Equal((true, Shipped, false), (status.Available, status.RunningDigest, status.CanRollBack));
    }

    private async Task AutoAsync()
    {
        await using var db = _db.CreateDbContext();
        await db.Apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.UpdatePolicy, UpdatePolicy.Auto));
    }

    [Fact]
    public async Task An_automatic_update_someone_cancelled_isnt_deployed_again_in_that_window_and_the_next_night_tries_again()
    {
        await NewestAsync(Newer);
        await AutoAsync();
        var deployed = new List<int>();
        Task<int> Cancelled(int appId, CancellationToken ct)
        {
            deployed.Add(appId);
            return DeployedAsync(ShippedId, Newer, DeployStatus.Cancelled);
        }

        // 04:00: the watcher's look deploys it, and someone cancels that deploy: said once, still set to Automatically.
        Assert.Empty(await _updates.ServerAutoUpdateAsync(Cancelled, default));
        // 04:15 and 04:30: the watcher's next looks, inside the window (03:00-05:00 by default): not again.
        _clock.Now += UpdateWatcher.Tick;
        Assert.Empty(await _updates.ServerAutoUpdateAsync(Cancelled, default));
        _clock.Now += UpdateWatcher.Tick;
        Assert.Empty(await _updates.ServerAutoUpdateAsync(Cancelled, default));

        Assert.Single(deployed);
        Assert.Single(_steps.Activity, a => a.Text.StartsWith("Automatic update to nginx:1.29 was cancelled (deploy #", StringComparison.Ordinal)
            && a.Text.EndsWith("so Gitberth doesn't try it again before the next window. Updates stay set to Automatically.", StringComparison.Ordinal));
        Assert.Equal(UpdatePolicy.Auto, (await _db.AppAsync(_app.Id)).UpdatePolicy);

        // The next night: tried again.
        _clock.Now = new DateTimeOffset(2026, 12, 12, 3, 10, 0, TimeSpan.Zero);
        Assert.Empty(await _updates.ServerAutoUpdateAsync(Cancelled, default));
        Assert.Equal(2, deployed.Count);
    }

    [Fact]
    public async Task The_window_is_looked_at_before_each_app_and_what_comes_after_it_closes_waits_for_the_next()
    {
        await NewestAsync(Newer);
        var docs = await _db.AddAsync(new AppDefinition
        {
            Name = "Docs", Slug = "docs", Source = AppSource.Registry, ImageRef = "nginx:1.29", CurrentImage = "nginx:1.29", EngineId = "pve-1",
            UpdatePolicy = UpdatePolicy.Auto, Owner = "", Repo = "",
        });
        await DeployedAsync(ShippedId, Shipped, appId: docs.Id);
        await AutoAsync();
        var deployed = new List<int>();
        async Task<int> Slow(int appId, CancellationToken ct)
        {
            deployed.Add(appId);
            // The first deploy (each is waited for) takes it past the window's end.
            _clock.Now = new DateTimeOffset(2026, 12, 11, 5, 0, 0, TimeSpan.Zero);
            return await DeployedAsync(ShippedId, Newer, appId: appId);
        }

        Assert.Single(await _updates.ServerAutoUpdateAsync(Slow, default));

        Assert.Single(deployed);
    }

    [Fact]
    public async Task An_app_whose_server_cant_be_reached_waits_for_the_next_window_still_set_to_automatically_and_says_so_once()
    {
        await NewestAsync(Newer);
        await AutoAsync();
        var asked = 0;
        Task<string?> Down(AppDefinition app, CancellationToken ct)
        {
            asked++;
            return Task.FromResult<string?>("Rack couldn't be reached");
        }
        var deployed = new List<int>();
        Task<int> Deploy(int appId, CancellationToken ct)
        {
            deployed.Add(appId);
            return DeployedAsync(ShippedId, Newer);
        }

        Assert.Empty(await _updates.ServerAutoUpdateAsync(Deploy, default, unreachable: Down));
        _clock.Now += UpdateWatcher.Tick;
        Assert.Empty(await _updates.ServerAutoUpdateAsync(Deploy, default, unreachable: Down));

        // Nothing queued, its server asked once, said once, and still set to Automatically.
        Assert.Empty(deployed);
        Assert.Equal(1, asked);
        Assert.Equal(UpdatePolicy.Auto, (await _db.AppAsync(_app.Id)).UpdatePolicy);
        var said = Assert.Single(_steps.Activity);
        Assert.Equal("Automatic update to nginx:1.29 waits for the next window: Rack couldn't be reached, so nothing was changed. Updates stay set to Automatically.", said.Text);

        // The next night its server answers: it's deployed.
        _clock.Now = new DateTimeOffset(2026, 12, 12, 3, 10, 0, TimeSpan.Zero);
        Assert.Equal(["gb-web"], await _updates.ServerAutoUpdateAsync(Deploy, default, unreachable: (_, _) => Task.FromResult<string?>(null)));
    }

    [Fact]
    public async Task An_image_its_last_deploy_shipped_that_left_this_host_is_looked_for_once_in_five_minutes()
    {
        await NewestAsync(Newer);
        _engine.Images.Clear();
        var looked = new List<string>();
        _engine.OnInspect = name =>
        {
            lock (looked) looked.Add(name);
        };
        int Inspects() => looked.Count(n => n.EndsWith(ShippedId[^12..], StringComparison.Ordinal));

        // The badges are worked out often (Apps, the Dashboard, its page): one inspect of the shipped image, not one each time.
        Assert.True((await _updates.StatusAsync("gb-web")).Available);
        Assert.True((await _updates.StatusAsync("gb-web")).Available);
        Assert.Equal(1, Inspects());

        // Back on this host (a pull): seen within the five minutes.
        _engine.Add(ImageKit.Image(ShippedId, ["nginx:1.29"], ["nginx@" + Shipped]));
        _clock.Now += UpdateService.MissKept;
        await _updates.StatusAsync("gb-web");
        await _updates.StatusAsync("gb-web");
        Assert.Equal(2, Inspects());
    }

    [Fact]
    public async Task Roll_back_to_names_the_image_the_earlier_deploy_shipped_by_its_own_tag()
    {
        // The earlier deploy shipped nginx:1.28; the app follows nginx:1.29 now.
        await using (var db = _db.CreateDbContext())
            await db.Deployments.Where(d => d.ImageDigest == Earlier).ExecuteUpdateAsync(s => s.SetProperty(d => d.ImageTag, "nginx:1.28"));
        await NewestAsync(Newer);

        var status = await _updates.StatusAsync("gb-web");

        Assert.Equal("nginx:1.28 (cccc…)", status.Previous);
        // One that was itself a roll back (by digest): by its repository.
        await using (var db = _db.CreateDbContext())
            await db.Deployments.Where(d => d.ImageDigest == Earlier).ExecuteUpdateAsync(s => s.SetProperty(d => d.ImageTag, "nginx@" + Earlier));
        Assert.Equal("nginx (cccc…)", (await _updates.StatusAsync("gb-web")).Previous);
    }
}
