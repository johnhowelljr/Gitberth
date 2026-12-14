using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Previews;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The previews of an app on a server (M6c): each one an app on the same server, made with its parent's engine and its web
/// port reached at its own address there (nothing published on this host); its settings take previews, but not a copy of
/// production's database; the Previews tab finds it running at its own address; and it goes with its branch or pull
/// request as an app's deletion does there: its containers, its databases' and its templates.
/// </summary>
public sealed class ServerPreviewsTests : IAsyncLifetime
{
    private readonly AppsRig _rig = new();
    private AppActions _actions = null!;
    private PreviewService _previews = null!;
    private int _shopId;

    public async Task InitializeAsync()
    {
        await _rig.AddServerAsync();
        var shop = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222" };
        shop.Ports.Add(new PortMapping { ContainerPort = 8080, Access = PortAccess.Internal, IsWeb = true });
        shop.Volumes.Add(new VolumeMount { Source = "data", Target = "/data" });
        _shopId = await _rig.AddAsync(shop);
        _actions = new AppActions(_rig.Db, _rig.Queue, _rig.Home, _rig.AppLocks, _rig.Options, _rig.RepoVariables, _rig.Domains, _rig.Restarts, _rig.Apps,
            NullLogger<AppActions>.Instance, _rig.Catalog, previewGate: _rig.PreviewGate, databases: new Lazy<DatabaseService>(() => _rig.Databases), servers: _rig.Servers);
        _previews = new PreviewService(_rig.Db, _actions, _rig.Apps, _rig.Domains, new GitHubPulls(new ImageKit.NoHttp(), _rig.Settings),
            new GitClient(_rig.Options, _rig.Settings), _rig.Home, _rig.Activity, new WatchState(), NullLogger<PreviewService>.Instance, gate: _rig.PreviewGate,
            databases: _rig.Databases, protector: _rig.Protector, serverApps: _rig.Servers);
    }

    public Task DisposeAsync()
    {
        _rig.Dispose();
        return Task.CompletedTask;
    }

    private async Task<AppDefinition> ShopAsync()
    {
        await using var db = _rig.Db.CreateDbContext();
        return await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Volumes).Include(a => a.Networks).AsSplitQuery().SingleAsync(a => a.Id == _shopId);
    }

    private IEngineDeploys Deploys => _rig.Engines.Get("pve-1")!.Deploys!;

    // A container of an app's on the server, as its deploy leaves it (made from a template of its own, which stays there).
    private async Task<ServerContainer> OnServerAsync(ServerAppRef r, string name, bool running, params string[] volumes)
    {
        var template = $"local:vztmpl/{ServerNames.TemplatePrefix(r)}000000000007.tar";
        _rig.Proxmox.Templates[template] = 1;
        var made = await Deploys.CreateAsync(r, new ServerContainerSpec(name, template, ServerNames.DrawMac(), ["A=1"],
            new Dictionary<string, string> { [ServerNames.DeploymentLabel] = "7", [ServerNames.TemplateLabel] = template },
            [(8080, "tcp")], "gitberth/shop:2", 2, 256, null, [.. volumes.Select(v => new NewVolume(v, false, 1))], [], "Made by the test."));
        if (running) await Deploys.StartAsync(r, made.Vmid);
        return made;
    }

    [Fact]
    public async Task A_preview_of_an_app_on_a_server_is_made_on_the_same_server_with_its_web_port_at_its_own_address()
    {
        var id = await _previews.CreateAsync(await ShopAsync(), new PreviewTarget(PreviewKind.Branch, "feature", null, null, new string('a', 40), false), CancellationToken.None);

        await using var db = _rig.Db.CreateDbContext();
        var preview = await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Volumes).SingleAsync(a => a.Id == id);
        Assert.Equal(("shop-feature", "pve-1", _shopId), (preview.Slug, preview.EngineId, preview.ParentAppId!.Value));
        // Its web port is reached at its container's own address there, as its parent's: nothing is published on this host.
        var web = Assert.Single(preview.Ports);
        Assert.Equal((8080, PortAccess.Internal, (int?)null, true), (web.ContainerPort, web.Access, web.HostPort, web.IsWeb));
        // Its own volume (gb-shop-feature-data there), never the parent's; its card and agent key are made by its first deploy.
        Assert.Equal("/data", Assert.Single(preview.Volumes).Target);
        Assert.Null(preview.LanMac);
        // An app on this host's preview still gets a host port of its own.
        Assert.Equal(PortAccess.Lan, Assert.Single(PreviewCopy.Ports((await ShopAsync()).Ports, [], null)).Access);
    }

    [Fact]
    public async Task An_app_on_a_server_takes_previews_and_a_copy_of_productions_database_for_them()
    {
        var copy = await _previews.SaveSettingsAsync(_shopId, new PreviewSettings(PreviewMode.PullRequests, 3, 7, false, true, PreviewDatabaseMode.CopyOfProduction));
        Assert.Null(copy.Problem);
        Assert.Equal((PreviewMode.PullRequests, PreviewDatabaseMode.CopyOfProduction), ((await ShopAsync()).PreviewMode, (await ShopAsync()).PreviewDatabases));
        Assert.Null(await _rig.Pipeline.WhyNotOnServerAsync(_shopId));

        Assert.Null((await _previews.SaveSettingsAsync(_shopId, new PreviewSettings(PreviewMode.PullRequestsAndBranches, 2, 7, true, true, PreviewDatabaseMode.Empty))).Problem);
        var shop = await ShopAsync();
        Assert.Equal((PreviewMode.PullRequestsAndBranches, 2, true, PreviewDatabaseMode.Empty), (shop.PreviewMode, shop.PreviewLimit, shop.PreviewForks, shop.PreviewDatabases));
        // Its next deploy goes ahead with previews on.
        Assert.Null(await _rig.Pipeline.WhyNotOnServerAsync(_shopId));
    }

    [Fact]
    public async Task A_preview_on_a_server_is_listed_running_at_its_own_address_and_goes_with_its_containers_databases_and_templates_there()
    {
        await _previews.SaveSettingsAsync(_shopId, new PreviewSettings(PreviewMode.PullRequestsAndBranches, 3, 7, false, true));
        var id = await _previews.CreateAsync(await ShopAsync(), new PreviewTarget(PreviewKind.Branch, "feature", null, null, new string('a', 40), false), CancellationToken.None);
        var install = await InstallIds.GetAsync(_rig.Db);
        var shop = await OnServerAsync(new ServerAppRef(_shopId, "shop", install), "gb-shop", running: true, "/data");
        var mine = new ServerAppRef(id, "shop-feature", install);
        var preview = await OnServerAsync(mine, "gb-shop-feature", running: true, "/data");
        var postgres = await OnServerAsync(mine with { Member = "postgres" }, ServerNames.Member("shop-feature", "postgres"), running: true, "/var/lib/postgresql");
        await using (var db = _rig.Db.CreateDbContext())
        {
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                AppId = id, Kind = DatabaseKind.Postgres, Server = "gb-shop-feature--postgres", Name = "shop_feature", Role = "shop_feature",
                ProtectedPassword = _rig.Protector.Protect("pw"), Variable = "DATABASE_URL", Created = true,
            });
            await db.SaveChangesAsync();
        }
        _rig.Proxmox.Refresh();

        // Its row on the Previews tab: running there, reached at its own address on the LAN.
        var row = Assert.Single(await _previews.ListAsync(_shopId, "192.0.2.10"));
        var address = _rig.Proxmox.Guests[preview.Vmid].Address;
        Assert.NotNull(address);
        Assert.True(row.Running);
        Assert.Equal($"http://{address}:8080", row.LanUrl);
        Assert.Equal("gb-shop-feature", row.Key);

        await _previews.RemoveAsync(id);

        // Its container, its database's and their templates went from the server; its parent's stayed.
        Assert.False(_rig.Proxmox.Guests.ContainsKey(preview.Vmid));
        Assert.False(_rig.Proxmox.Guests.ContainsKey(postgres.Vmid));
        Assert.True(_rig.Proxmox.Guests[shop.Vmid].Running);
        Assert.DoesNotContain(_rig.Proxmox.Templates.Keys, t => t.Contains(ServerNames.TemplatePrefix(mine), StringComparison.Ordinal));
        Assert.Contains(_rig.Proxmox.Templates.Keys, t => t.Contains(ServerNames.TemplatePrefix(new ServerAppRef(_shopId, "shop", install)), StringComparison.Ordinal));
        await using var after = _rig.Db.CreateDbContext();
        Assert.False(await after.Apps.AnyAsync(a => a.Id == id));
        Assert.False(await after.ManagedDatabases.AnyAsync(d => d.AppId == id));
    }
}
