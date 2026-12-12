using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Services;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// An app on a server's databases (Settings › Databases, M6b): each a container of its own on the app's server, made by the
/// app's deploy before the app's own (the image this host's databases run, pulled here for linux/amd64, the agent added,
/// shipped as a template that goes once it's made), with its own card and address and its data in a volume of its own; the
/// app's variable points at that address. The app's own swap never sees it; a stopped one is started; removing it, or
/// deleting the app, destroys it with its data; an address that changes is followed.
/// </summary>
public sealed partial class ServerDeployTests
{
    private async Task<ManagedDatabase> AddDatabaseAsync(DatabaseKind kind, string variable)
    {
        var done = await _databases.AddAsync("gb-shop", new DatabaseRequest(kind, variable));
        Assert.True(done.Ok, done.Message);
        await using var db = _db.CreateDbContext();
        return await db.ManagedDatabases.AsNoTracking().SingleAsync(d => d.Id == done.DatabaseId);
    }

    private ProxmoxStandIn.Guest GuestNamed(string hostname) => _server.Guests.Values.Single(g => g.Hostname == hostname);

    private string[] EnvOf(int vmid) => _server.Forms.Last(f => f.Call == $"PUT nodes/pve/lxc/{vmid}/config" && f.Form.ContainsKey("env")).Form["env"].Split('\0');

    [Fact]
    public async Task A_postgres_of_its_own_is_made_on_the_server_before_the_app_and_the_app_reaches_it_at_its_address()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        Assert.Equal(("gb-shop--postgres", "shop", "shop", true), (row.Server, row.Name, row.Role, row.Created));
        var password = _protector.TryUnprotect(row.ProtectedPassword);

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        // Pulled here for the server's platform, the agent added alone (none of the app's config files), shipped, made.
        Assert.Contains(_home.Commands, c => c is ["pull", "--platform", "linux/amd64", "postgres:18"]);
        Assert.Contains(_home.Commands, c => c[0] == "build" && c.Contains($"gitberth-server/shop--postgres:{dep.Id}"));
        var database = GuestNamed("gb-shop--postgres");
        Assert.True(database.Running);
        var create = _server.Forms.First(f => f.Call == "POST nodes/pve/lxc" && f.Form["hostname"] == "gb-shop--postgres").Form;
        var labels = ProxmoxNotes.Read(create["description"]).Labels;
        Assert.Equal(("postgres", (await AppAsync()).Id.ToString(System.Globalization.CultureInfo.InvariantCulture)), (labels[ServerNames.MemberLabel], labels[ServerNames.AppLabel]));
        // A card of its own, never the app's.
        Assert.DoesNotContain((await AppAsync()).LanMac!, create["net0"], StringComparison.Ordinal);
        // Its user, password and database from its environment (the image's entrypoint makes them), its data in a volume of its own.
        var key = _servers.KeyOf(await AppAsync())!;
        var env = EnvOf(database.Vmid);
        Assert.Contains("POSTGRES_USER=shop", env);
        Assert.Contains("POSTGRES_PASSWORD=" + password, env);
        Assert.Contains("POSTGRES_DB=shop", env);
        Assert.Contains("GITBERTH_AGENT_KEY=" + key, env);
        Assert.StartsWith("local-lvm:", (string)database.Config["mp0"]!, StringComparison.Ordinal);
        Assert.Contains("mp=/var/lib/postgresql", (string)database.Config["mp0"]!, StringComparison.Ordinal);
        // It starts when the server boots, and its template went once it was made.
        Assert.Contains(_server.Forms, f => f.Call == $"PUT nodes/pve/lxc/{database.Vmid}/config" && f.Form.GetValueOrDefault("onboot") == "1");
        Assert.DoesNotContain(_server.Templates.Keys, t => t.Contains("--postgres", StringComparison.Ordinal));

        // The app reaches it at its address on the LAN, and that address is kept.
        var app = GuestNamed("gb-shop");
        Assert.True(app.Running);
        Assert.Contains($"DATABASE_URL=postgres://shop:{password}@{database.Address}:5432/shop", EnvOf(app.Vmid));
        Assert.Equal(database.Address, await _databases.AddressAsync(row.Id));
        Assert.Equal(database.Address, Assert.Single(await _databases.ListAsync((await AppAsync()).Id)).Host);
        // Its password never reaches the log; what was done does.
        Assert.DoesNotContain(password, log, StringComparison.Ordinal);
        Assert.Contains("==> Making its Postgres on Rack: postgres:18, in a container of its own (gb-shop--postgres)", log);
        Assert.Contains($"Its Postgres answers at {database.Address}:5432.", log);
        Assert.Contains("DATABASE_URL (its own Postgres (gb-shop--postgres))", log);
        // The app's own swap leaves it alone.
        Assert.DoesNotContain("holds volumes", log);
    }

    [Fact]
    public async Task A_database_made_before_that_is_out_of_sight_now_fails_the_deploy_and_is_never_made_again_empty()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var database = GuestNamed("gb-shop--postgres");
        var app = GuestNamed("gb-shop");
        // Out of the server's view (moved to another node of the cluster, or out of the VMID range), not gone.
        _server.Guests.Remove(database.Vmid);

        var (second, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Failed, second.Status);
        Assert.StartsWith("Its Postgres's container (gb-shop--postgres) isn't among Shop's on Rack, so it isn't made again empty", second.Error, StringComparison.Ordinal);
        Assert.Contains("Check the node and the VMID range of the server in Settings › Engines, and whether the container was moved to another node of the cluster.", second.Error,
            StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname == "gb-shop--postgres");
        Assert.DoesNotContain("making it again", log, StringComparison.Ordinal);
        // The app runs on as it was, still pointed at its own; its address is kept.
        Assert.True(app.Running);
        Assert.Equal(database.Address, await _databases.AddressAsync(row.Id));

        // A restore's or a move's deploy brings its data: that one makes it again.
        using (_servers.FillNextDeploy(_appId, new Fill(app: false)))
        {
            var (third, filled) = await DeployAsync();
            Assert.Equal(DeployStatus.Succeeded, third.Status);
            Assert.Contains("Its Postgres's container on Rack (gb-shop--postgres) isn't there: making it again from postgres:18, for the data this deploy puts back", filled,
                StringComparison.Ordinal);
        }
        Assert.True(GuestNamed("gb-shop--postgres").Running);
    }

    [Fact]
    public async Task A_later_deploy_uses_the_redis_there_and_a_stopped_one_is_started_first()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        var password = _protector.TryUnprotect(row.ProtectedPassword);
        await DeployAsync();
        var redis = GuestNamed("gb-shop--redis");
        Assert.Contains("REDIS_PASSWORD=" + password, EnvOf(redis.Vmid));
        redis.Status = "stopped";
        _server.Refresh();

        var (dep, log) = await DeployAsync("gitberth/shop:1");

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Single(_server.Forms, f => f.Call == "POST nodes/pve/lxc" && f.Form["hostname"] == "gb-shop--redis");
        Assert.True(redis.Running);
        Assert.Contains("==> Starting its Redis on Rack (gb-shop--redis", log);
        Assert.Contains($"REDIS_URL={DatabaseUrls.Redis(password, redis.Address!, 6379)}", EnvOf(GuestNamed("gb-shop").Vmid));

        // Started with its app too (the keep-running check's start, a person's Start).
        redis.Status = "stopped";
        _server.Refresh();
        var (found, error) = await _servers.PowerAsync(await AppAsync(), ContainerAction.Start, 10);
        Assert.Equal((true, (string?)null), (found, error));
        Assert.True(redis.Running);
    }

    [Fact]
    public async Task Removing_it_destroys_its_container_with_its_data_and_keeping_the_data_there_is_refused()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        await DeployAsync();
        var appId = (await AppAsync()).Id;
        var vmid = GuestNamed("gb-shop--postgres").Vmid;

        var kept = await _databases.RemoveAsync(appId, row.Id, deleteData: false);
        Assert.False(kept.Ok);
        Assert.Equal("On Rack the data of the Postgres database shop is in its container's volume, which goes with the container: it's removed only with its data.", kept.Message);
        Assert.True(_server.Guests.ContainsKey(vmid));

        var deleted = await _databases.RemoveAsync(appId, row.Id, deleteData: true);
        Assert.True(deleted.Ok, deleted.Message);
        Assert.False(_server.Guests.ContainsKey(vmid));
        Assert.True(GuestNamed("gb-shop").Running);
        Assert.Null(await _databases.AddressAsync(row.Id));
        await using var db = _db.CreateDbContext();
        Assert.False(await db.ManagedDatabases.AnyAsync(d => d.Id == row.Id));
    }

    [Fact]
    public async Task Removing_it_waits_for_the_apps_lock_so_a_deploy_at_its_database_step_never_makes_it_again()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        await DeployAsync();
        var appId = (await AppAsync()).Id;
        var vmid = GuestNamed("gb-shop--postgres").Vmid;

        // Something has the app (a deploy at its database step, its swap, a Start): the removal waits for it.
        Task<DatabaseDone> removing;
        using (await _locks.AcquireAsync(appId))
        {
            removing = _databases.RemoveAsync(appId, row.Id, deleteData: true);
            await Task.Delay(300);
            Assert.False(removing.IsCompleted);
            Assert.True(_server.Guests.ContainsKey(vmid));
        }
        var removed = await removing.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(removed.Ok, removed.Message);
        Assert.False(_server.Guests.ContainsKey(vmid));

        // A deploy's database step takes it too, and reads the app's databases under it: none is made again.
        Task<(Deployment Deployment, string Log)> deploying;
        using (await _locks.AcquireAsync(appId))
        {
            deploying = DeployAsync();
            await Task.Delay(300);
            Assert.False(deploying.IsCompleted);
        }
        var (dep, _) = await deploying.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname == "gb-shop--postgres");
    }

    [Fact]
    public async Task Deleting_the_app_takes_its_databases_there_with_it()
    {
        await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        await DeployAsync();
        Assert.Equal(3, _server.Guests.Count);

        await _databases.DeleteWithAppAsync((await AppAsync()).Id, deleteData: false);

        Assert.Equal("gb-shop", Assert.Single(_server.Guests.Values).Hostname);
    }

    [Fact]
    public async Task When_its_address_changes_the_app_is_given_the_new_one()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        await DeployAsync();
        var database = GuestNamed("gb-shop--postgres");
        var was = database.Address!;
        // The server's kept list as the keep-running check's look gives it: its labels, its state and its address there.
        _server.Refresh();
        var seen = await _servers.DatabasesAsync(await AppAsync());
        var listed = Assert.Single(seen);
        Assert.Equal(("gb-shop--postgres", true, was), (listed.Name, listed.Running, ServerApps.AddressOf(listed)));
        // Nothing changed: nothing to do.
        Assert.False(await _databases.FollowAddressesAsync(await AppAsync(), seen));

        database.Address = "10.1.1.250";
        var moved = listed with { Networks = [.. listed.Networks.Select(n => n with { IpAddress = "10.1.1.250" })] };
        Assert.True(await _databases.FollowAddressesAsync(await AppAsync(), [moved]));
        // Said once: the same list again finds nothing new.
        Assert.False(await _databases.FollowAddressesAsync(await AppAsync(), [moved]));

        Assert.Equal("10.1.1.250", await _databases.AddressAsync(row.Id));
        // No deploy could start here (no app actions in this rig): its next start or deploy takes it.
        Assert.True((await AppAsync()).ConfigChangePending);
        var (dep, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        var password = _protector.TryUnprotect(row.ProtectedPassword);
        Assert.Contains($"DATABASE_URL=postgres://shop:{password}@10.1.1.250:5432/shop", EnvOf(GuestNamed("gb-shop").Vmid));
        Assert.NotEqual(was, "10.1.1.250");
    }
}
