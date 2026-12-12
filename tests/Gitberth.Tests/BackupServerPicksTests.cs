using System.Reflection;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Services;
using Gitberth.Tests.Engines;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A pick of an app saved on a server (M6d, <see cref="RestoreService.PlanAsync"/>): it comes back on its server when that's
/// in Settings › Engines here, else on this host; what can't be done is refused before anything runs, in a sentence: onto
/// this host without the means to make it here, a Replace onto this host, a Postgres without a Postgres server here, and a
/// Replace of an app that runs on another engine here.
/// </summary>
public sealed class BackupServerPicksTests : IDisposable
{
    private readonly BackupHost _host = new();
    private readonly ProxmoxStandIn _proxmox = new();
    private readonly ProxmoxEngine _engine;
    private readonly ServerApps _servers;

    public BackupServerPicksTests()
    {
        _engine = _proxmox.Engine();
        _servers = new ServerApps(_host.Db, new EngineSet(TestEngines.Home(backup: _host.Engine), _engine), _host.Protector, new AppLocks());
    }

    public void Dispose()
    {
        _engine.Dispose();
        _host.Dispose();
    }

    private RestoreService Restore(bool move, bool databases = false)
    {
        var home = TestEngines.Home(backup: _host.Engine);
        var settings = new SettingsService(_host.Db, _host.Protector);
        return new RestoreService(home, _host.Db, _host.Options, _host.Gate, NullLogger<RestoreService>.Instance, _host.App, _host.Protector,
            databases: databases
                ? new Gitberth.Databases.DatabaseService(_host.Db, home, _host.Protector,
                    new Gitberth.Databases.DatabaseServers(home, settings, _host.Options, NullLogger<Gitberth.Databases.DatabaseServers>.Instance), _host.Options,
                    NullLogger<Gitberth.Databases.DatabaseService>.Instance)
                : null,
            servers: _servers, move: move ? new Lazy<ServerMove>(() => throw new InvalidOperationException("Not made in a plan.")) : null)
        {
            ExitDelay = TimeSpan.Zero,
        };
    }

    // A backup of one app, Shop, saved on the server pve-1 with its files and its Postgres's dump.
    private static (BackupManifest Manifest, Dictionary<int, SavedAppRows> Saved) Backup(string engine = "pve-1")
    {
        var manifest = new BackupManifest
        {
            Items = [new BackupItem("app:7", BackupItemKind.App, "Shop", null, null, false, true, null)],
            AppsOnServers =
            [
                new SavedServerApp
                {
                    AppId = 7, Engine = engine, Server = "pve-test", Volumes = [new SavedServerFiles("/data", "server/7/files0")],
                    Postgres = new SavedServerFiles("", "server/7/postgres", "pg_dumpall -U shop"),
                },
            ],
        };
        var rows = new SavedAppRows
        {
            App = new AppDefinition { Id = 7, Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", DesiredState = DesiredState.Running },
            Databases = [new ManagedDatabase { AppId = 7, Kind = DatabaseKind.Postgres, Server = "gb-shop--postgres", Name = "shop", Role = "shop", Variable = "DATABASE_URL", Created = true }],
        };
        return (manifest, new Dictionary<int, SavedAppRows> { [7] = rows });
    }

    private static async Task<string> RefusedAsync(RestoreService restore, BackupManifest manifest, Dictionary<int, SavedAppRows> saved, RestorePick pick) =>
        (await Assert.ThrowsAsync<InvalidOperationException>(() => restore.PlanAsync(manifest, saved, [pick], default))).Message;

    private async Task ShopHereAsync(string? engine)
    {
        await using var db = _host.Db.CreateDbContext();
        db.Apps.Add(new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = engine });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task It_comes_back_on_its_server_when_thats_here_and_onto_this_host_only_when_that_can_be_done()
    {
        var (manifest, saved) = Backup();

        // Its server is here: it comes back there.
        var plan = Assert.Single(await Restore(move: false).PlanAsync(manifest, saved, [new RestorePick("app:7", RestoreAction.Restore)], default));
        Assert.Equal(("pve-1", false), (plan.OnServer!.Engine, plan.Here));

        // Onto this host, picked so: refused without the means to make it here.
        Assert.Equal("Shop was saved on pve-test, and this Gitberth can't make it on this host.",
            await RefusedAsync(Restore(move: false), manifest, saved, new RestorePick("app:7", RestoreAction.Restore, Here: true)));
        // With them, its Postgres needs a Postgres server here.
        var noServer = await RefusedAsync(Restore(move: true, databases: true), manifest, saved, new RestorePick("app:7", RestoreAction.Restore, Here: true));
        Assert.StartsWith("There's no Postgres server on this host that Gitberth can use for its database", noServer, StringComparison.Ordinal);
        Assert.EndsWith("create one in Settings › Databases (or choose one there for new databases), then restore Shop.", noServer, StringComparison.Ordinal);
        // Without its Postgres, it can.
        saved[7].Databases.Clear();
        Assert.True(Assert.Single(await Restore(move: true, databases: true).PlanAsync(manifest, saved, [new RestorePick("app:7", RestoreAction.Restore, Here: true)], default)).Here);
    }

    [Fact]
    public async Task A_replace_comes_back_only_where_the_app_runs_here()
    {
        var (manifest, saved) = Backup();
        await ShopHereAsync(engine: null);

        // Onto this host: a Replace brings it back where it runs.
        Assert.StartsWith("Shop was saved on pve-test: a Replace brings it back where it runs, so it doesn't come onto this host.",
            await RefusedAsync(Restore(move: true), manifest, saved, new RestorePick("app:7", RestoreAction.Replace, Here: true)), StringComparison.Ordinal);
        // On its server, while it runs on this host here.
        Assert.StartsWith($"Shop runs on this host here, and was saved on {_engine.Name}: replacing it would bring it back on another engine than the one it runs on.",
            await RefusedAsync(Restore(move: true), manifest, saved, new RestorePick("app:7", RestoreAction.Replace)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_saved_on_a_server_that_isnt_here_any_more_is_refused_by_name()
    {
        // Its row says pve-1 (here), what was saved of it says a server that isn't.
        var (manifest, saved) = Backup(engine: "pve-9");
        await ShopHereAsync(engine: "pve-1");

        Assert.Equal(RestoreService.MissingServer("Shop", manifest.AppsOnServers![0]),
            await RefusedAsync(Restore(move: true), manifest, saved, new RestorePick("app:7", RestoreAction.Replace)));
    }

    // A picked app's rows written as its restore's step writes them, from its plan.
    private static async Task WriteRowsAsync(RestoreService restore, PickPlan plan) =>
        await (Task<string>)typeof(RestoreService).GetMethod("PickRowsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(restore, [plan, CancellationToken.None])!;

    [Fact]
    public async Task Its_rows_come_back_on_its_server_with_its_card_and_its_databases_there_and_no_saved_agent_key()
    {
        var (manifest, saved) = Backup();
        saved[7].App.LanMac = "BC:24:11:0A:0B:0C";
        saved[7].App.ProtectedAgentKey = "the saved Gitberth's";
        saved[7].Databases.Add(new ManagedDatabase { AppId = 7, Kind = DatabaseKind.Redis, Server = "gb-shop--redis", Name = "gb-shop--redis", Variable = "REDIS_URL", Created = true });
        var restore = Restore(move: false);
        var plan = Assert.Single(await restore.PlanAsync(manifest, saved, [new RestorePick("app:7", RestoreAction.Restore)], default));

        await WriteRowsAsync(restore, plan);

        await using var db = _host.Db.CreateDbContext();
        var app = await db.Apps.AsNoTracking().SingleAsync(a => a.Slug == "shop");
        Assert.Equal(("pve-1", "BC:24:11:0A:0B:0C", (string?)null), (app.EngineId, app.LanMac, app.ProtectedAgentKey));
        var databases = await db.ManagedDatabases.AsNoTracking().Where(d => d.AppId == app.Id).ToListAsync();
        Assert.Equal(["gb-shop--postgres", "gb-shop--redis"], databases.Select(d => d.Server).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Its_rows_come_back_on_this_host_when_its_picked_so_without_its_server_or_key()
    {
        var (manifest, saved) = Backup();
        saved[7].App.ProtectedAgentKey = "the saved Gitberth's";
        var restore = Restore(move: true);
        var plan = Assert.Single(await restore.PlanAsync(manifest, saved, [new RestorePick("app:7", RestoreAction.Restore, Here: true)], default));

        await WriteRowsAsync(restore, plan);

        await using var db = _host.Db.CreateDbContext();
        var app = await db.Apps.AsNoTracking().SingleAsync(a => a.Slug == "shop");
        Assert.Equal(((string?)null, (string?)null), (app.EngineId, app.ProtectedAgentKey));
    }
}
