using System.Globalization;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Health;
using Gitberth.Keeper;
using Gitberth.Notifications;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Gitberth's own apps on a server, as the rest of Gitberth reaches them (ServerApps): the keep-running check starts one
/// that should run and doesn't, through its server (after its grace, and only its own container there); one never
/// deployed, or running, is left alone; deleting one destroys its containers there with their data and its templates, and
/// says so; and none of it ever reaches a container Gitberth didn't make for the app.
/// </summary>
public sealed class ServerAppsTests : IAsyncLifetime
{
    private static readonly DateTime T = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    private readonly AppsRig _rig = new();
    private readonly AuditLog _audit = new();
    private ServerApps _servers = null!;
    private AppActions _actions = null!;
    private AppKeeper _keeper = null!;
    private int _shopId;
    private ServerAppRef _shop = null!;

    public async Task InitializeAsync()
    {
        await _rig.AddServerAsync();
        await using (var db = _rig.Db.CreateDbContext())
        {
            var shop = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222" };
            shop.Ports.Add(new PortMapping { ContainerPort = 8080, IsWeb = true });
            db.Apps.Add(shop);
            await db.SaveChangesAsync();
            _shopId = shop.Id;
        }
        _servers = new ServerApps(_rig.Db, _rig.Engines, _rig.Protector, _rig.AppLocks);
        _actions = new AppActions(_rig.Db, _rig.Queue, _rig.Home, _rig.AppLocks, _rig.Options, _rig.RepoVariables, _rig.Domains, _rig.Restarts, _rig.Apps,
            NullLogger<AppActions>.Instance, _rig.Catalog, previewGate: _rig.PreviewGate, audit: _audit, servers: _servers);
        var choices = new NotificationSettings(_rig.Settings);
        var notifier = new Notifier(choices, new NotificationSender(new ImageKit.NoHttp(), new SmtpMailer()), _rig.Settings, NullLogger<Notifier>.Instance);
        _keeper = new AppKeeper(_rig.Db, TestEngines.Home(recreate: new DockerEngine(_rig.Api)), _actions, _rig.ContainerLocks, _rig.Events, notifier, _rig.Activity, _rig.Settings,
            new KeeperSettings(_rig.Settings, _audit), new AttentionBoard(), _rig.Options, NullLogger<AppKeeper>.Instance, _audit, servers: _servers);
        _shop = new ServerAppRef(_shopId, "shop", await InstallIds.GetAsync(_rig.Db));
    }

    public Task DisposeAsync()
    {
        _audit.Dispose();
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private IEngineDeploys Deploys => _rig.Engines.Get("pve-1")!.Deploys!;

    private static string TemplateOf(int deployment) => $"local:vztmpl/gitberth-shop-x-{deployment.ToString("D12", CultureInfo.InvariantCulture)}.tar";

    // The app's container there, as a deploy left it.
    private async Task<ServerContainer> ContainerAsync(string name, bool running, int deployment, params string[] volumes)
    {
        var template = $"local:vztmpl/{ServerNames.TemplatePrefix(_shop)}{deployment.ToString("D12", CultureInfo.InvariantCulture)}.tar";
        _rig.Proxmox.Templates[template] = 1;
        var made = await Deploys.CreateAsync(_shop, new ServerContainerSpec(name, template, "BC:24:11:0A:0B:0C", ["A=1"],
            new Dictionary<string, string> { [ServerNames.DeploymentLabel] = deployment.ToString(CultureInfo.InvariantCulture), [ServerNames.TemplateLabel] = template },
            [(8080, "tcp")], "gitberth/shop:2", 2, 256, null, [.. volumes.Select(v => new NewVolume(v, false, 1))], [], "Shop."));
        if (running) await Deploys.StartAsync(_shop, made.Vmid);
        return made;
    }

    private int Starts(int vmid) => _rig.Proxmox.CallsNow.Count(c => c == $"POST nodes/pve/lxc/{vmid}/status/start");

    [Fact]
    public async Task The_keep_running_check_starts_an_app_on_a_server_that_should_run_once_its_grace_is_over()
    {
        var shop = await ContainerAsync("gb-shop", running: false, 41, "/data");
        // Someone else's container of the same name beside it, stopped too: never started.
        _rig.Proxmox.App(9050, "gb-shop", running: false);

        await _keeper.PassAsync(T);
        Assert.Equal(0, Starts(shop.Vmid));
        Assert.Equal(KeepState.Soon, _keeper.StatusOf(_shopId).State);

        await _keeper.PassAsync(T.AddSeconds(31));

        Assert.Equal(1, Starts(shop.Vmid));
        Assert.True(_rig.Proxmox.Guests[shop.Vmid].Running);
        Assert.False(_rig.Proxmox.Guests[9050].Running);
        Assert.Equal(0, Starts(9050));
        await using (var db = _rig.Db.CreateDbContext())
        {
            var tried = await db.Activity.AsNoTracking().SingleAsync(a => a.AppId == _shopId);
            Assert.Equal("Gitberth started it again: its container on its server wasn't running. Try 1 of 4.", tried.Text);
        }
        // Running now: nothing more to do.
        await _keeper.PassAsync(T.AddMinutes(2));
        Assert.Equal(1, Starts(shop.Vmid));
        // Nothing of this host's was asked to start.
        Assert.DoesNotContain(_rig.Engine.Writes, w => w.StartsWith("docker start", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_keep_running_check_starts_an_apps_stopped_database_on_its_server_while_the_app_runs()
    {
        // M6b: the app runs; its own Postgres there (a container of its own, the app's labels and the member postgres) doesn't.
        var shop = await ContainerAsync("gb-shop", running: true, 41, "/data");
        var member = _shop with { Member = "postgres" };
        var template = $"local:vztmpl/{ServerNames.TemplatePrefix(member)}000000000001.tar";
        _rig.Proxmox.Templates[template] = 1;
        var database = await Deploys.CreateAsync(member, new ServerContainerSpec(ServerNames.Member("shop", "postgres"), template, "BC:24:11:0A:0B:0D", ["A=1"],
            new Dictionary<string, string>(), [(5432, "tcp")], "postgres:18", 2, 256, null, [new NewVolume("/var/lib/postgresql", false, 1)], [], "Shop's Postgres."));
        // The app's own face never sees it.
        Assert.Equal(shop.Vmid, Assert.Single(await Deploys.ContainersAsync(_shop)).Vmid);

        await _keeper.PassAsync(T);
        Assert.Equal(0, Starts(database.Vmid));
        await _keeper.PassAsync(T.AddSeconds(31));

        Assert.Equal(1, Starts(database.Vmid));
        Assert.True(_rig.Proxmox.Guests[database.Vmid].Running);
        // The app itself was running: never started again.
        Assert.Equal(1, Starts(shop.Vmid));
    }

    [Fact]
    public async Task A_replace_sets_its_containers_aside_and_brings_them_back_as_they_were_or_lets_them_go_once_the_restored_app_works()
    {
        // M6d2: the app runs with its data, its Postgres runs, and the one before is kept stopped.
        var shop = await ContainerAsync("gb-shop", running: true, 41, "/data");
        var previous = await ContainerAsync("gb-shop--prev", running: false, 40);
        var member = _shop with { Member = "postgres" };
        var template = $"local:vztmpl/{ServerNames.TemplatePrefix(member)}000000000001.tar";
        _rig.Proxmox.Templates[template] = 1;
        var database = await Deploys.CreateAsync(member, new ServerContainerSpec(ServerNames.Member("shop", "postgres"), template, "BC:24:11:0A:0B:0D", ["A=1"],
            new Dictionary<string, string>(), [(5432, "tcp")], "postgres:18", 2, 256, null, [new NewVolume("/var/lib/postgresql", false, 1)], [], "Shop's Postgres."));
        await Deploys.StartAsync(member, database.Vmid);
        await Deploys.RenameAsync(member, database.Vmid, database.Name, startsAtBoot: true);
        await Deploys.RenameAsync(_shop, shop.Vmid, shop.Name, startsAtBoot: true);
        AppDefinition app;
        await using (var db = _rig.Db.CreateDbContext())
            app = await db.Apps.AsNoTracking().SingleAsync(a => a.Id == _shopId);

        var aside = await _servers.SetAsideAsync(app);

        Assert.Equal(3, aside.Count);
        // Stopped, out of the app's faces and its databases', called --aside, never started at boot, their volumes kept.
        Assert.Empty(await Deploys.ContainersAsync(_shop));
        Assert.Empty(await Deploys.ContainersAsync(member));
        Assert.Empty(await _servers.DatabasesAsync(app));
        foreach (var vmid in new[] { shop.Vmid, previous.Vmid, database.Vmid })
        {
            Assert.False(_rig.Proxmox.Guests[vmid].Running);
            Assert.Equal("gb-shop--aside", _rig.Proxmox.Guests[vmid].Hostname);
            Assert.Equal(0, _rig.Proxmox.Guests[vmid].Config["onboot"]!.GetValue<int>());
        }
        Assert.Contains("mp0", _rig.Proxmox.Guests[shop.Vmid].Config.Select(p => p.Key));
        // The restore's own container takes the app's card address beside the ones set aside.
        var made = await ContainerAsync("gb-shop", running: true, 50, "/data");

        // The restore failed: what it made goes, the rest comes back with its names, its start at boot and its data, and what
        // ran starts again (its database first).
        var back = await _servers.BringBackAsync(app, deployed: true);

        Assert.Equal(3, back.Count);
        Assert.False(_rig.Proxmox.Guests.ContainsKey(made.Vmid));
        var now = (await Deploys.ContainersAsync(_shop)).ToDictionary(c => c.Name);
        Assert.Equal((shop.Vmid, true, "/data"), (now["gb-shop"].Vmid, now["gb-shop"].Running, now["gb-shop"].Volumes.Single().Path));
        Assert.Equal((previous.Vmid, false), (now["gb-shop--prev"].Vmid, now["gb-shop--prev"].Running));
        Assert.Equal(1, _rig.Proxmox.Guests[shop.Vmid].Config["onboot"]!.GetValue<int>());
        Assert.Equal(0, _rig.Proxmox.Guests[previous.Vmid].Config["onboot"]!.GetValue<int>());
        var pg = Assert.Single(await Deploys.ContainersAsync(member));
        Assert.Equal((database.Vmid, "gb-shop--postgres", true), (pg.Vmid, pg.Name, pg.Running));
        Assert.False(pg.Labels.ContainsKey(ServerNames.AsideLabel));
        var starts = _rig.Proxmox.CallsNow.Where(c => c.EndsWith("/status/start", StringComparison.Ordinal)).ToList();
        Assert.True(starts.LastIndexOf($"POST nodes/pve/lxc/{database.Vmid}/status/start") < starts.LastIndexOf($"POST nodes/pve/lxc/{shop.Vmid}/status/start"));

        // Set aside again, and the app was saved stopped, so no deploy ran: they come back, its own container stopped and not
        // started at boot, its database running as it did.
        await _servers.SetAsideAsync(app);
        var kept = await _servers.BringBackAsync(app, deployed: false, appStopped: true);
        Assert.Equal(3, kept.Count);
        Assert.False(_rig.Proxmox.Guests[shop.Vmid].Running);
        Assert.Equal(0, _rig.Proxmox.Guests[shop.Vmid].Config["onboot"]!.GetValue<int>());
        Assert.True(_rig.Proxmox.Guests[database.Vmid].Running);
        Assert.Equal(["gb-shop", "gb-shop--prev"], (await Deploys.ContainersAsync(_shop)).Select(c => c.Name).Order(StringComparer.Ordinal));

        // Set aside again, and the restored app works: they go, with their volumes; nothing of it is left aside.
        await _servers.SetAsideAsync(app);
        var gone = await _servers.DropAsideAsync(app);
        Assert.Equal(3, gone.Count(g => g.StartsWith("container", StringComparison.Ordinal)));
        Assert.False(_rig.Proxmox.Guests.ContainsKey(shop.Vmid));
        Assert.DoesNotContain(_rig.Proxmox.Disks, d => d.Contains($"vm-{shop.Vmid}-", StringComparison.Ordinal) || d.Contains($"vm-{database.Vmid}-", StringComparison.Ordinal));
        Assert.Empty(await _servers.BringBackAsync(app, deployed: true));
    }

    // M6e1 (M6d2's leftover): a Replace that Gitberth stopped in the middle left the app's containers set aside.
    private async Task<(AppDefinition App, ServerContainer Aside)> LeftAsideAsync(bool restoredWorks)
    {
        var old = await ContainerAsync("gb-shop", running: true, 40, "/data");
        await using (var db = _rig.Db.CreateDbContext())
        {
            db.Deployments.Add(new Deployment { Id = 40, AppId = _shopId, Status = DeployStatus.Succeeded });
            db.Deployments.Add(new Deployment { Id = 41, AppId = _shopId, Status = restoredWorks ? DeployStatus.Succeeded : DeployStatus.Failed });
            await db.SaveChangesAsync();
        }
        AppDefinition app;
        await using (var db = _rig.Db.CreateDbContext())
            app = await db.Apps.AsNoTracking().SingleAsync(a => a.Id == _shopId);
        Assert.Single(await _servers.SetAsideAsync(app));
        // The restore's own container: one that works, or one its deploy kept stopped because it didn't.
        await ContainerAsync("gb-shop", running: restoredWorks, 41, "/data");
        return (app, old);
    }

    [Fact]
    public async Task What_a_restore_that_didnt_finish_set_aside_goes_with_its_data_at_the_next_settle_when_the_app_works()
    {
        var (app, aside) = await LeftAsideAsync(restoredWorks: true);
        // While a restore holds them, a settle leaves them alone.
        using (_servers.KeepAside(_shopId))
            Assert.Empty(await _servers.SettleAsideAsync(app));
        Assert.True(_rig.Proxmox.Guests.ContainsKey(aside.Vmid));

        var said = new List<string>();
        using (await _servers.LockAsync(_shopId))
            Assert.Equal((true, null), await _servers.PowerAsync(app, ContainerAction.Start, 10, said.Add));

        Assert.False(_rig.Proxmox.Guests.ContainsKey(aside.Vmid));
        Assert.DoesNotContain(_rig.Proxmox.Disks, d => d.Contains($"vm-{aside.Vmid}-", StringComparison.Ordinal));
        Assert.Contains(said, s => s.StartsWith("A restore that didn't finish had set containers aside, and the app works without them", StringComparison.Ordinal));
        Assert.Equal("gb-shop", Assert.Single(await Deploys.ContainersAsync(_shop)).Name);
    }

    [Fact]
    public async Task What_a_restore_that_didnt_finish_set_aside_comes_back_when_nothing_of_the_app_works_without_it()
    {
        var (app, aside) = await LeftAsideAsync(restoredWorks: false);

        var said = new List<string>();
        using (await _servers.LockAsync(_shopId))
            await _servers.PowerAsync(app, ContainerAction.Start, 10, said.Add);

        var back = Assert.Single(await Deploys.ContainersAsync(_shop));
        Assert.Equal((aside.Vmid, "gb-shop", true), (back.Vmid, back.Name, _rig.Proxmox.Guests[aside.Vmid].Running));
        Assert.Contains(said, s => s.Contains("nothing of the app works without them", StringComparison.Ordinal));
        Assert.Empty(await Deploys.ContainersAsync(_shop with { Member = ServerNames.Aside }));
    }

    [Fact]
    public async Task Deleting_the_app_takes_what_a_restore_left_aside_with_it()
    {
        var (_, aside) = await LeftAsideAsync(restoredWorks: true);

        await _actions.DeleteAsync(_shopId, removeImages: false, removeVolumes: true);

        Assert.False(_rig.Proxmox.Guests.ContainsKey(aside.Vmid));
        Assert.Empty(await Deploys.ContainersAsync(_shop with { Member = ServerNames.Aside }));
    }

    [Fact]
    public async Task The_check_settles_what_a_swap_left_before_it_starts_the_app()
    {
        // A crash after the renames: the new one has the app's name and its volume, its deploy never said it works.
        await ContainerAsync("gb-shop", running: false, 42, "/data");
        await ContainerAsync("gb-shop--prev", running: false, 41);
        await using (var db = _rig.Db.CreateDbContext())
        {
            db.Deployments.Add(new Deployment { Id = 42, AppId = _shopId, Status = DeployStatus.Failed, Error = "Gitberth restarted during this deploy." });
            await db.SaveChangesAsync();
        }

        await _keeper.PassAsync(T);
        await _keeper.PassAsync(T.AddSeconds(31));

        // The one before is the app's again, with its volume, and runs.
        var shop = Assert.Single(await Deploys.ContainersAsync(_shop));
        Assert.Equal(("gb-shop", 9001, true, "/data"), (shop.Name, shop.Vmid, shop.Running, Assert.Single(shop.Volumes).Path));
    }

    [Fact]
    public async Task An_app_never_deployed_there_or_running_there_is_left_alone()
    {
        await ContainerAsync("gb-shop", running: true, 41);
        var before = _rig.Proxmox.CallsNow.Count(c => !c.StartsWith("GET", StringComparison.Ordinal));

        await _keeper.PassAsync(T);
        await _keeper.PassAsync(T.AddMinutes(1));

        Assert.Equal(before, _rig.Proxmox.CallsNow.Count(c => !c.StartsWith("GET", StringComparison.Ordinal)));
        Assert.Equal(KeepState.None, _keeper.StatusOf(_shopId).State);

        // Never deployed: no container, no image, nothing to do.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _shopId).ExecuteUpdateAsync(s => s.SetProperty(a => a.CurrentImage, (string?)null));
        await Deploys.DestroyAsync(_shop, 9000, withVolumes: true);
        await _keeper.PassAsync(T.AddMinutes(2));
        await _keeper.PassAsync(T.AddMinutes(3));
        Assert.Equal(KeepState.None, _keeper.StatusOf(_shopId).State);
    }

    [Fact]
    public async Task Deleting_an_app_on_a_server_destroys_its_containers_with_their_data_and_its_templates_and_says_so()
    {
        await ContainerAsync("gb-shop", running: true, 41, "/data");
        await ContainerAsync("gb-shop--prev", running: false, 40);
        _rig.Proxmox.App(9050, "gb-shop", running: true);
        _rig.Proxmox.Templates["local:vztmpl/debian-13-standard_13.1-2_amd64.tar.zst"] = 1;

        Assert.Equal("Shop runs on Rack: deleting it destroys its containers there, and the data in its volumes goes with them for good.",
            _actions.OnServerDeletes((await _rig.RowAsync(a => a.Id == _shopId))!));
        var removed = await _actions.RemoveAsync("gb-shop", new RemoveOptions(Volumes: true, Image: false));

        Assert.True(removed.Ok);
        Assert.Equal("Shop is deleted. Its containers on Rack went, and the data in their volumes with them.", removed.Message);
        Assert.Equal([9050], _rig.Proxmox.Guests.Keys.Order());
        Assert.True(_rig.Proxmox.Guests[9050].Running);
        Assert.Equal(["local:vztmpl/debian-13-standard_13.1-2_amd64.tar.zst"], _rig.Proxmox.Templates.Keys);
        Assert.DoesNotContain(_rig.Proxmox.Disks, d => d.Contains("vm-9000-", StringComparison.Ordinal) || d.Contains("vm-9001-", StringComparison.Ordinal));
        Assert.Null(await _rig.RowAsync(a => a.Id == _shopId));
        var entry = Assert.Single(_audit.Entries, e => e.Action == "app.deleted");
        Assert.Equal("Deleted Shop: its containers on Rack, with the data in their volumes and its templates there went with it.", entry.Summary);
        // Nothing of this host's was removed for it.
        Assert.DoesNotContain(_rig.Engine.Writes, w => w.StartsWith("docker rm", StringComparison.Ordinal) || w.StartsWith("docker volume rm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_persons_stop_start_and_restart_reach_its_container_on_the_server_and_whether_it_starts_at_boot()
    {
        var shop = await ContainerAsync("gb-shop", running: true, 41);
        await Deploys.RenameAsync(_shop, shop.Vmid, "gb-shop", startsAtBoot: true);
        var guest = _rig.Proxmox.Guests[shop.Vmid];

        Assert.Null(await _actions.StopAsync(_shopId));
        Assert.False(guest.Running);
        Assert.Equal(0, (int)guest.Config["onboot"]!);
        // A clean shutdown, within Docker's 10 seconds (the app sets no stop timeout of its own).
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "10", ["forceStop"] = "1" },
            _rig.Proxmox.Forms.Last(f => f.Call == $"POST nodes/pve/lxc/{shop.Vmid}/status/shutdown").Form);

        Assert.Null(await _actions.StartAsync(_shopId));
        Assert.True(guest.Running);
        Assert.Equal(1, (int)guest.Config["onboot"]!);

        var before = _rig.Proxmox.CallsNow.Count;
        Assert.Null(await _actions.RestartAsync(_shopId));
        Assert.Equal([$"POST nodes/pve/lxc/{shop.Vmid}/status/shutdown", $"POST nodes/pve/lxc/{shop.Vmid}/status/start", $"PUT nodes/pve/lxc/{shop.Vmid}/config"],
            _rig.Proxmox.CallsNow.Skip(before).Where(c => !c.StartsWith("GET", StringComparison.Ordinal)));
        Assert.True(guest.Running);
        // Nothing of this host's was asked.
        Assert.DoesNotContain(_rig.Engine.Writes, w => w.StartsWith("docker start", StringComparison.Ordinal) || w.StartsWith("docker stop", StringComparison.Ordinal)
            || w.StartsWith("docker restart", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Its_domains_show_the_down_page_only_while_its_container_on_the_server_isnt_running()
    {
        await _rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await _rig.AddAsync(new CustomDomain { AppId = _shopId, Hostname = "shop.example.com" });
        var states = new Gitberth.Domains.DownStates();
        var clock = new HeldClock();
        var watcher = new Gitberth.Domains.DownWatcher(states, _rig.Domains, _rig.Home, _rig.Events, _rig.Db, NullLogger<Gitberth.Domains.DownWatcher>.Instance, clock,
            servers: _servers);
        var shop = await ContainerAsync("gb-shop", running: true, 41);

        // Running there (nothing of this host's is called gb-shop): its domain goes to it.
        await watcher.EvaluateAsync(CancellationToken.None);
        clock.Advance(Gitberth.Domains.DownWatcher.Grace + TimeSpan.FromSeconds(1));
        await watcher.EvaluateAsync(CancellationToken.None);
        Assert.Null(states.For(_shopId));

        // Stopped there: the down page, once its grace is over.
        await Deploys.StopAsync(_shop, shop.Vmid, 0);
        await watcher.EvaluateAsync(CancellationToken.None);
        Assert.Null(states.For(_shopId));
        clock.Advance(Gitberth.Domains.DownWatcher.Grace + TimeSpan.FromSeconds(1));
        await watcher.EvaluateAsync(CancellationToken.None);
        Assert.Equal(Gitberth.Domains.DownReason.NotRunning, states.For(_shopId));
    }

    [Fact]
    public async Task Its_address_is_its_containers_own_found_by_its_labels_not_its_name()
    {
        // Someone else's gb-shop runs there too.
        _rig.Proxmox.App(9050, "gb-shop", running: true);
        Assert.Null(await _servers.AddressAsync((await _rig.RowAsync(a => a.Id == _shopId))!));

        var shop = await ContainerAsync("gb-shop", running: true, 41);

        var app = (await _rig.RowAsync(a => a.Id == _shopId))!;
        Assert.Equal(_rig.Proxmox.Guests[shop.Vmid].Address, await _servers.AddressAsync(app));
        Assert.Equal(new Dictionary<int, string> { [_shopId] = _rig.Proxmox.Guests[shop.Vmid].Address! }, await _servers.AddressesAsync([app]));
        // An app on this host has none there.
        Assert.Null(await _servers.ContainerAsync(new AppDefinition { Id = 99, Name = "Here", Slug = "shop" }));
    }

    [Fact]
    public async Task A_template_apps_values_made_before_it_had_an_address_are_made_again_once_with_the_one_its_container_has()
    {
        // M6b2: its first deploy made its values before its container had an address there (APP_URL said localhost).
        var key = Gitberth.Templates.TemplateBuiltIns.AddressKey(_shopId);
        await using (var db = _rig.Db.CreateDbContext())
        {
            await db.Apps.Where(a => a.Id == _shopId).ExecuteUpdateAsync(s => s.SetProperty(a => a.TemplateId, "it-tools"));
            db.Settings.Add(new Setting { Key = key, Value = "" });
            await db.SaveChangesAsync();
        }
        var shop = await ContainerAsync("gb-shop", running: true, 41);
        var address = _rig.Proxmox.Guests[shop.Vmid].Address!;

        await _keeper.PassAsync(T);

        // A deploy without a build gives it its address.
        int[] Deploys()
        {
            using var db = _rig.Db.CreateDbContext();
            return [.. db.Deployments.AsNoTracking().Where(d => d.AppId == _shopId && d.Trigger == DeployTrigger.ConfigChange).Select(d => d.Id)];
        }
        var deploy = Assert.Single(Deploys());
        // Once for that address, never in a loop: the next look (the deploy done, its values not kept yet) queues none.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Deployments.Where(d => d.Id == deploy).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeployStatus.Succeeded));
        await _keeper.PassAsync(T.AddSeconds(31));
        Assert.Single(Deploys());

        // Made with it (or with its domain): nothing to follow.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Settings.Where(s => s.Key == key).ExecuteUpdateAsync(s => s.SetProperty(x => x.Value, Gitberth.Templates.TemplateBuiltIns.ByDomain));
        await _keeper.PassAsync(T.AddSeconds(62));
        Assert.Single(Deploys());
        Assert.NotNull(address);
    }

    // ---- What an independent review found (M4b) ----

    [Fact]
    public async Task An_app_on_a_server_isnt_deleted_without_its_volumes_whose_data_would_go_with_its_containers()
    {
        await ContainerAsync("gb-shop", running: true, 41, "/data");
        var before = _rig.Proxmox.CallsNow.Count;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _actions.DeleteAsync(_shopId, removeImages: false, removeVolumes: false));

        Assert.Equal("Shop runs on Rack: deleting it destroys its containers there, and the data in its volumes goes with them for good. Delete it with its volumes, or keep it.",
            refused.Message);
        Assert.DoesNotContain(_rig.Proxmox.CallsNow.Skip(before), c => !c.StartsWith("GET", StringComparison.Ordinal));
        Assert.True(_rig.Proxmox.Guests[9000].Running);
        var app = await _rig.RowAsync(a => a.Id == _shopId);
        Assert.Equal(DesiredState.Running, app!.DesiredState);
    }

    [Fact]
    public async Task A_deploy_under_way_goes_on_with_the_engine_settings_make_again_when_its_servers_row_changes()
    {
        var shop = await ContainerAsync("gb-shop", running: true, 41);
        var deploys = _servers.Of((await _rig.RowAsync(a => a.Id == _shopId))!)!.Value.Deploys;
        // Its server renamed in Settings › Engines: the registry makes its engine again and lets the old one go.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Engines.Where(e => e.Id == "pve-1").ExecuteUpdateAsync(s => s.SetProperty(e => e.Name, "Rack two"));
        await _rig.Engines.LoadAsync();

        Assert.Equal(shop.Vmid, Assert.Single(await deploys.ContainersAsync(_shop)).Vmid);
        Assert.Equal("Rack two", deploys.Name);
    }

    [Fact]
    public async Task A_start_stop_or_restart_while_a_deploy_is_still_recording_its_swap_never_undoes_it()
    {
        // A swap that passed: the new container (deploy 42) runs under the app's name, the one before (41) is stopped; deploy
        // 42 is still under way (it hasn't recorded how it went yet).
        var made = await ContainerAsync("gb-shop", running: true, 42, "/data");
        var before = await ContainerAsync("gb-shop--prev", running: false, 41);
        await using (var db = _rig.Db.CreateDbContext())
        {
            db.Deployments.Add(new Deployment { Id = 41, AppId = _shopId, Status = DeployStatus.Succeeded });
            db.Deployments.Add(new Deployment { Id = 42, AppId = _shopId, Status = DeployStatus.Starting });
            await db.SaveChangesAsync();
        }

        Assert.Null(await _actions.RestartAsync(_shopId));

        var after = (await Deploys.ContainersAsync(_shop)).ToDictionary(c => c.Name);
        Assert.Equal((made.Vmid, true, "/data"), (after["gb-shop"].Vmid, after["gb-shop"].Running, Assert.Single(after["gb-shop"].Volumes).Path));
        Assert.Equal((before.Vmid, false), (after["gb-shop--prev"].Vmid, after["gb-shop--prev"].Running));
    }

    [Fact]
    public async Task The_check_leaves_alone_an_image_apps_first_container_that_failed_its_deploys_checks()
    {
        // An image app whose first deploy there failed its checks: its container stays, stopped, with its volume.
        await using (var db = _rig.Db.CreateDbContext())
        {
            await db.Apps.Where(a => a.Id == _shopId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Source, Gitberth.Apps.AppSource.Registry)
                .SetProperty(a => a.ImageRef, "nginx:1.29-alpine").SetProperty(a => a.Owner, "").SetProperty(a => a.Repo, "")
                .SetProperty(a => a.CurrentImage, (string?)null).SetProperty(a => a.CurrentCommit, (string?)null));
            db.Deployments.Add(new Deployment { Id = 41, AppId = _shopId, Status = DeployStatus.Failed, Error = "Its health URL answered 500." });
            await db.SaveChangesAsync();
        }
        var shop = await ContainerAsync("gb-shop", running: false, 41, "/data");

        await _keeper.PassAsync(T);
        await _keeper.PassAsync(T.AddSeconds(31));
        await _keeper.PassAsync(T.AddMinutes(2));

        Assert.Equal(0, Starts(shop.Vmid));
        Assert.False(_rig.Proxmox.Guests[shop.Vmid].Running);
        Assert.Equal(0, (int?)_rig.Proxmox.Guests[shop.Vmid].Config["onboot"] ?? 0);
    }

    [Fact]
    public async Task The_check_starts_nothing_that_never_worked_even_where_a_cut_short_swap_left_two_and_an_earlier_deploy_of_the_app_worked()
    {
        // Deploy 40 worked once (its container is long gone); 41 failed its checks; 42's swap was cut short after the
        // renames, and a restart of Gitberth recorded it as failed. Neither container there ever worked.
        await using (var db = _rig.Db.CreateDbContext())
        {
            db.Deployments.Add(new Deployment { Id = 40, AppId = _shopId, Status = DeployStatus.Succeeded });
            db.Deployments.Add(new Deployment { Id = 41, AppId = _shopId, Status = DeployStatus.Failed });
            db.Deployments.Add(new Deployment { Id = 42, AppId = _shopId, Status = DeployStatus.Failed });
            await db.SaveChangesAsync();
        }
        var made = await ContainerAsync("gb-shop", running: false, 42, "/data");
        var before = await ContainerAsync("gb-shop--prev", running: false, 41);

        await _keeper.PassAsync(T);
        await _keeper.PassAsync(T.AddSeconds(31));
        await _keeper.PassAsync(T.AddMinutes(2));

        Assert.Equal(0, Starts(made.Vmid));
        Assert.Equal(0, Starts(before.Vmid));
        await using var read = _rig.Db.CreateDbContext();
        Assert.True(await _servers.NeverWorkedAsync((await read.Apps.FindAsync(_shopId))!));
    }
}
