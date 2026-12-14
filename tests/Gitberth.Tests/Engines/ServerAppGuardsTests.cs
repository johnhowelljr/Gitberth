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
/// hidden; an agent's tool and the API go through these services): a copy of production's database for its previews (which
/// run on its server, M6c), Docker networks and an own LAN address from this host are refused in one sentence, so its next
/// deploy is never refused for them; a database is its own there. A release command, scheduled commands and config files are kept for it (M6a1: ServerRunsTests). An app on
/// this host is as it was.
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

    private OneOffRunner Runner() => new(_rig.Home, _rig.Options, NullLogger<OneOffRunner>.Instance);

    [Fact]
    public async Task Docker_networks_and_an_own_lan_address_are_refused_for_an_app_on_a_server_and_a_database_is_its_own_there_while_previews_take_a_copy_of_productions()
    {
        var id = await ShopAsync();
        var previews = new PreviewService(_rig.Db, _rig.Actions, _rig.Apps, _rig.Domains, new GitHubPulls(new ImageKit.NoHttp(), _rig.Settings),
            new GitClient(_rig.Options, _rig.Settings), _rig.Home, _rig.Activity, new WatchState(), NullLogger<PreviewService>.Instance, gate: _rig.PreviewGate);

        // Previews run on its server too (M6c), a copy of production's database with them (M6d2).
        var copy = await previews.SaveSettingsAsync(id, new PreviewSettings(PreviewMode.PullRequests, 3, 7, false, true, PreviewDatabaseMode.CopyOfProduction));
        Assert.Null(copy.Problem);
        Assert.Null((await previews.SaveSettingsAsync(id, new PreviewSettings(PreviewMode.PullRequests, 3, 7, false, true))).Problem);
        Assert.Null((await previews.SaveSettingsAsync(id, new PreviewSettings(PreviewMode.Off, 3, 7, false, true))).Problem);

        var joined = await _rig.Network.JoinAsync("gb-shop", "bridge");
        Assert.Equal("Shop runs on a server, and Docker networks don't reach a server yet.", joined.Error);
        var lan = await _rig.Network.SetLanAddressAsync("gb-shop", "192.0.2.50");
        Assert.Equal("Shop runs on a server, where its container has an address of its own on your LAN already.", lan.Error);

        // A database is its own on the server: kept now, its container made by the app's next deploy there (never this host's).
        var database = await _rig.Databases.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL"));
        Assert.True(database.Ok, database.Message);
        Assert.StartsWith("Added a Postgres of its own on ", database.Message, StringComparison.Ordinal);

        await using var db = await _rig.Db.CreateDbContextAsync();
        Assert.Equal(PreviewMode.Off, (await db.Apps.SingleAsync(a => a.Id == id)).PreviewMode);
        Assert.False(await db.AppNetworks.AnyAsync(n => n.AppId == id));
        var row = await db.ManagedDatabases.SingleAsync(d => d.AppId == id);
        Assert.Equal(("gb-shop--postgres", "shop", "shop", "DATABASE_URL"), (row.Server, row.Name, row.Role, row.Variable));
    }

    [Fact]
    public async Task A_restart_schedule_on_an_app_on_a_server_is_never_asked_of_this_hosts_docker()
    {
        await ShopAsync();
        // A container of this host's under the app's name: never taken for the app's, nor restarted for it.
        _rig.Engine.AddLike("sample-index", "gb-shop");
        await _rig.Restarts.SetAsync("gb-shop", RestartInterval.FromMinutes(60));
        var scheduler = new RestartScheduler(_rig.Db, _rig.Home, _rig.Restarts, _rig.Actions, _rig.AppLocks, NullLogger<RestartScheduler>.Instance);
        var commands = _rig.Engine.Commands.Count;

        Assert.Empty(await scheduler.TickAsync(DateTime.UtcNow.AddYears(1)));
        Assert.DoesNotContain(_rig.Engine.Commands.Skip(commands), c => c.Contains("gb-shop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_app_on_a_servers_details_never_look_for_its_container_among_this_hosts()
    {
        var id = await ShopAsync();
        var commands = _rig.Engine.Commands.Count;

        var detail = await _rig.Apps.GetDetailAsync(id);

        Assert.NotNull(detail);
        Assert.Null(detail.Container);
        Assert.Null(detail.DockerError);
        Assert.DoesNotContain(_rig.Engine.Commands.Skip(commands), c => c.StartsWith("ps", StringComparison.Ordinal));
        // An app of this host's still has its container read.
        Assert.Equal("gb-orb", (await _rig.Apps.GetDetailAsync(_rig.OrbId))!.Container?.Name);
    }

    [Fact]
    public async Task An_app_on_this_host_takes_a_release_command_and_scheduled_commands_as_before()
    {
        var release = new ReleaseCommands(_rig.Db, Runner(), NullLogger<ReleaseCommands>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));
        var jobs = new CommandJobs(_rig.Db, Runner(), _rig.Home, _rig.Activity, _notifier, NullLogger<CommandJobs>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));

        Assert.True((await release.SaveAsync("gb-orb", "./migrate", null, null)).Ok);
        Assert.True((await jobs.AddAsync("gb-orb", new JobInput("Nightly", "0 3 * * *", "./cleanup", CommandPlace.Exec, null, 10))).Ok);
        await jobs.WhenIdleAsync();
    }
}
