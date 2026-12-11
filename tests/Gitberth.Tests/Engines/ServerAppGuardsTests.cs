using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Network;
using Gitberth.Notifications;
using Gitberth.Previews;
using Gitberth.Services;
using Gitberth.Workbench;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// What a server can't run yet is never added to an app on a server, whichever way it's asked for (its page's sections are
/// hidden; an agent's tool and the API go through these services): a release command, scheduled commands, config files,
/// previews, Docker networks, an own LAN address from this host and databases are refused in one sentence, so its next
/// deploy is never refused for them. Taking a release command or previews out stays possible. An app on this host is as
/// it was.
/// </summary>
public sealed class ServerAppGuardsTests : IDisposable
{
    private readonly AppsRig _rig = new();
    private readonly Notifier _notifier;

    public ServerAppGuardsTests()
    {
        _notifier = new Notifier(new NotificationSettings(_rig.Settings), new NotificationSender(new ImageKit.NoHttp(), new SmtpMailer()), _rig.Settings,
            NullLogger<Notifier>.Instance);
    }

    public void Dispose()
    {
        _notifier.Dispose();
        _rig.Dispose();
    }

    // Gitberth's Git app shop on the stand-in server Rack.
    private async Task<int> ShopAsync()
    {
        await _rig.AddServerAsync();
        var shop = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222" };
        shop.Ports.Add(new PortMapping { ContainerPort = 8080, Access = PortAccess.Internal, IsWeb = true });
        return await _rig.AddAsync(shop);
    }

    private OneOffRunner Runner() => new(_rig.Cli, _rig.Options, NullLogger<OneOffRunner>.Instance, _rig.Api);

    [Fact]
    public async Task A_release_command_scheduled_commands_and_config_files_are_refused_for_an_app_on_a_server()
    {
        var id = await ShopAsync();
        var release = new ReleaseCommands(_rig.Db, Runner(), NullLogger<ReleaseCommands>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));
        var jobs = new CommandJobs(_rig.Db, Runner(), _rig.Api, _rig.Activity, _notifier, NullLogger<CommandJobs>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));
        var files = new ConfigFiles(_rig.Db, _rig.Protector, new SelfContainer(_rig.Cli, _rig.Options, NullLogger<SelfContainer>.Instance), _rig.Options,
            NullLogger<ConfigFiles>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));

        var saved = await release.SaveAsync("gb-shop", "./migrate", null, null);
        Assert.Equal((false, "Shop runs on a server, and release commands don't reach a server yet."), (saved.Ok, saved.Message));
        // Taking one out stays possible (here there's none to take).
        Assert.True((await release.SaveAsync("gb-shop", "", null, null)).Ok);

        var job = await jobs.AddAsync("gb-shop", new JobInput("Nightly", "0 3 * * *", "./cleanup", CommandPlace.Exec, null, 10));
        Assert.Equal((false, "Shop runs on a server, and scheduled commands don't reach a server yet."), (job.Ok, job.Message));

        var file = await files.SaveAsync("gb-shop", null, new ConfigFileInput("/etc/shop.conf", "port=8080\n", false, "644", null));
        Assert.Equal((false, "Shop runs on a server, and config files don't reach a server yet."), (file.Ok, file.Message));

        await using var db = await _rig.Db.CreateDbContextAsync();
        Assert.Null((await db.Apps.SingleAsync(a => a.Id == id)).ReleaseCommand);
        Assert.False(await db.ScheduledCommands.AnyAsync(c => c.AppId == id));
        Assert.False(await db.ConfigFiles.AnyAsync(f => f.AppId == id));
    }

    [Fact]
    public async Task Previews_docker_networks_an_own_lan_address_and_databases_are_refused_for_an_app_on_a_server()
    {
        var id = await ShopAsync();
        var previews = new PreviewService(_rig.Db, _rig.Actions, _rig.Apps, _rig.Domains, new GitHubPulls(new ImageKit.NoHttp(), _rig.Settings),
            new GitClient(_rig.Options, _rig.Settings), _rig.Cli, _rig.Activity, new WatchState(), NullLogger<PreviewService>.Instance, gate: _rig.PreviewGate);

        var on = await previews.SaveSettingsAsync(id, new PreviewSettings(PreviewMode.PullRequests, 3, 7, false, true));
        Assert.Equal("Shop runs on a server, and previews don't reach a server yet.", on.Problem);
        // Off is what it has: saving it is fine.
        Assert.Null((await previews.SaveSettingsAsync(id, new PreviewSettings(PreviewMode.Off, 3, 7, false, true))).Problem);

        var joined = await _rig.Network.JoinAsync("gb-shop", "bridge");
        Assert.Equal("Shop runs on a server, and Docker networks don't reach a server yet.", joined.Error);
        var lan = await _rig.Network.SetLanAddressAsync("gb-shop", "192.0.2.50");
        Assert.Equal("Shop runs on a server, where its container has an address of its own on your LAN already.", lan.Error);

        var database = await _rig.Databases.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        Assert.Equal((false, "Shop runs on a server, and databases from Settings › Databases don't reach a server yet."), (database.Ok, database.Message));

        await using var db = await _rig.Db.CreateDbContextAsync();
        Assert.Equal(PreviewMode.Off, (await db.Apps.SingleAsync(a => a.Id == id)).PreviewMode);
        Assert.False(await db.AppNetworks.AnyAsync(n => n.AppId == id));
        Assert.False(await db.ManagedDatabases.AnyAsync(d => d.AppId == id));
    }

    [Fact]
    public async Task Jobs_from_vercel_json_arent_called_for_an_app_on_a_server_and_say_so()
    {
        var id = await ShopAsync();
        var crons = new CronScheduler(_rig.Db, _rig.Cli, new ImageKit.NoHttp(), _rig.Options, NullLogger<CronScheduler>.Instance);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => crons.RunNowAsync(id, "/cron", "* * * * *"));
        Assert.Equal("Jobs from vercel.json don't reach an app on a server yet.", refused.Message);
        // The minute's tick never asks this host's Docker about it.
        Assert.Empty(await crons.TickAsync(new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc), CancellationToken.None));
    }

    [Fact]
    public async Task An_app_on_this_host_takes_a_release_command_and_scheduled_commands_as_before()
    {
        var release = new ReleaseCommands(_rig.Db, Runner(), NullLogger<ReleaseCommands>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));
        var jobs = new CommandJobs(_rig.Db, Runner(), _rig.Api, _rig.Activity, _notifier, NullLogger<CommandJobs>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));

        Assert.True((await release.SaveAsync("gb-orb", "./migrate", null, null)).Ok);
        Assert.True((await jobs.AddAsync("gb-orb", new JobInput("Nightly", "0 3 * * *", "./cleanup", CommandPlace.Exec, null, 10))).Ok);
        await jobs.WhenIdleAsync();
    }
}
