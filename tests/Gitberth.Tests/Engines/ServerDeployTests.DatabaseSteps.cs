using System.Net;
using System.Text;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The rest of a server deploy's database step (<see cref="DeployPipeline"/>, M6b) and of a move from a server: a server that
/// doesn't list its containers stops the step in a sentence; a template that can't be deleted is said and the deploy goes on;
/// a held database's agent is waited for, and its data that can't go back fails the deploy; and a move from a server says
/// what it finds where it goes, what isn't there, and what the server it goes to can't answer.
/// </summary>
public sealed partial class ServerDeployTests
{
    private static HttpResponseMessage NodeBusy() => ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "the node is busy");

    [Fact]
    public async Task A_server_that_doesnt_list_its_containers_stops_the_database_step_in_a_sentence()
    {
        await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc" ? NodeBusy() : null;

        var (dep, log) = await DeployAsync();
        _server.Answer = null;

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Says(log, "warning: what a restore that didn't finish set aside couldn't be settled yet: ");
        Says(dep.Error + log, "Its Redis on Rack isn't ready: ");
        Assert.Empty(_server.Guests);
    }

    [Fact]
    public async Task A_databases_template_that_cant_be_deleted_is_said_and_the_deploy_goes_on()
    {
        await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        _server.Answer = (_, call) => call.StartsWith("DELETE nodes/pve/storage/", StringComparison.Ordinal) && call.Contains("--redis", StringComparison.Ordinal) ? NodeBusy() : null;

        var (dep, log) = await DeployAsync();
        _server.Answer = null;

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Says(log, "couldn't be deleted yet: ");
        Assert.True(GuestNamed("gb-shop--redis").Running);
    }

    [Fact]
    public async Task A_held_databases_agent_is_waited_for_and_data_that_cant_go_back_into_it_fails_the_deploy()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        // Its agent answers at the second ask.
        var asks = 0;
        _pipeline.Agent = (_, _, _) => Task.FromResult(new DeployPipeline.AgentAnswer(Interlocked.Increment(ref asks) > 1, null));
        var fill = new Fill(redis: true);
        Deployment dep;
        using (_servers.FillNextDeploy(_appId, fill))
            (dep, _) = await DeployAsync();
        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Equal("redis", fill.Calls[0].Member);
        Assert.True(asks > 2);

        // Its Redis's files can't go back: nothing of the app is made on half its data.
        var redis = GuestNamed("gb-shop--redis").Vmid;
        _server.Guests.Remove(redis);
        await _databases.ForgetAddressesAsync([row.Id]);
        using (_servers.FillNextDeploy(_appId, new Fill(redis: true, fails: "Its Redis's files aren't in the file.")))
            (dep, _) = await DeployAsync("gitberth/shop:1");
        Assert.NotEqual(DeployStatus.Succeeded, dep.Status);
        Assert.Contains("Its Redis's files aren't in the file", dep.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_move_from_its_server_says_what_it_had_no_volume_for_there_what_it_finds_where_it_goes_and_a_server_that_doesnt_answer()
    {
        var shelf = new ProxmoxStandIn();
        using var second = new ProxmoxEngine(ProxmoxServer.Of(ProxmoxStandIn.Row("pve-2", "Shelf")), shelf.Api()) { PollEvery = TimeSpan.FromMilliseconds(1) };
        ((ProxmoxDeploys)second.Deploys).LeftoverWaits = [];
        ((EngineSet)_engines).Set(_engine, second);
        var (move, here, _, _) = await OnServerMoverAsync(new Fill(), image: false);

        // Where it goes doesn't answer: the move can't check it now.
        shelf.Answer = (_, call) => call == "GET nodes/pve/lxc" ? NodeBusy() : null;
        Assert.Contains((await move.PlanAsync(_appId, "pve-2")).Refused, r => r.StartsWith("Shelf didn't answer, so the move can't check it now: ", StringComparison.Ordinal));
        shelf.Answer = null;

        // What a move cut short left there goes first.
        var r = new ServerAppRef(_appId, "shop", await InstallIds.GetAsync(_db));
        var template = $"local:vztmpl/{ServerNames.TemplatePrefix(r)}000000000001.tar";
        shelf.Templates[template] = 1;
        await second.Deploys!.CreateAsync(r, new ServerContainerSpec("gb-shop", template, "BC:24:11:0A:0B:0C", ["A=1"], new Dictionary<string, string>(),
            [(8080, "tcp")], "gitberth/shop:1", 2, 256, null, [new NewVolume("/data", false, 1)], [], "Shop."));
        var id = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "pve-2", id));
        Says(await LogOfAsync(id), "Left on Shelf by a move that didn't finish, gone first: ");
        Assert.Single(shelf.Guests.Values, g => g.Hostname == "gb-shop");

        // Back here from a container there without its volume: it starts empty here.
        var guest = shelf.Guests.Values.Single(g => g.Hostname == "gb-shop");
        foreach (var key in guest.Config.Select(c => c.Key).Where(k => k.StartsWith("mp", StringComparison.Ordinal)).ToList()) guest.Config.Remove(key);
        here.Container = null;
        move.FreePort = (_, _, _) => Task.FromResult<int?>(8087);
        move.Agents = d => new Answering(d);
        var back = await MoveDeploymentAsync();
        await move.RunAsync(_appId, "home", back);
        Says(await LogOfAsync(back), "/data: it had no volume on Shelf, so gb-shop-data starts empty.");
        Assert.Empty(here.Volumes);
    }

    [Fact]
    public async Task A_second_postgres_on_its_server_is_refused_and_one_its_server_cant_remove_now_stays_and_says_so()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        var second = await _databases.AddAsync("gb-shop", new Gitberth.Databases.DatabaseRequest(DatabaseKind.Postgres, "OTHER_URL"));
        Assert.False(second.Ok);
        Assert.Equal("It has a Postgres of its own on Rack already, in DATABASE_URL: give its other variables the same connection string.", second.Message);
        Assert.Equal("On Rack its data is in its container's volume, which goes with the container: removing it deletes its data.",
            Gitberth.Databases.DatabaseService.OnServerRemoves("Rack"));

        await DeployAsync();
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc" ? NodeBusy() : null;
        var removed = await _databases.RemoveAsync(_appId, row.Id, deleteData: true);
        _server.Answer = null;
        Assert.False(removed.Ok);
        Assert.StartsWith("Rack didn't remove its container gb-shop--postgres: ", removed.Message, StringComparison.Ordinal);
        Assert.True(GuestNamed("gb-shop--postgres").Running);
    }

    [Fact]
    public async Task A_restore_onto_this_host_makes_its_redis_here_with_its_data_and_one_that_doesnt_work_here_lets_go_of_it_again()
    {
        // As a restore writes it: on this host, an image app with its Redis as it was on its server.
        await ChangeAppAsync(a =>
        {
            a.EngineId = null;
            a.Source = Gitberth.Apps.AppSource.Registry;
            a.ImageRef = "acme/shop:2";
            a.CurrentImage = "acme/shop:2";
        });
        await AddAsync(new ManagedDatabase
        {
            AppId = _appId, Kind = DatabaseKind.Redis, Server = "gb-shop--redis", Name = "gb-shop--redis", ProtectedPassword = _protector.Protect("redis-secret"),
            Variable = "REDIS_URL", Created = true,
        });
        // This host's docker makes and runs its Redis, which answers.
        _home.Answer = a => a[0] is "network" or "info" or "run" or "exec" ? new ProcessResult(0, "PONG\n", "") : null;
        var (move, here, _) = Mover();
        here.Container = null;
        move.FreePort = (_, _, _) => Task.FromResult<int?>(8088);
        var dir = Directory.CreateTempSubdirectory("gb-restore-here-").FullName;
        File.WriteAllText(Path.Combine(dir, "part0.tar"), "saved files of /data");
        File.WriteAllText(Path.Combine(dir, "redis.tar"), "saved files of its Redis");
        var staged = new ServerMove.Staged([("/data", Path.Combine(dir, "part0.tar"))], Path.Combine(dir, "redis.tar"), null);

        var said = await move.RestoreHereAsync(_appId, staged, "what was saved on Rack");

        Assert.StartsWith("Made on this host with its data (deploy #", said, StringComparison.Ordinal);
        Assert.Contains(_home.Commands, c => c[0] == "run");
        Assert.Equal("saved files of its Redis", Encoding.UTF8.GetString(here.Volumes[Gitberth.Databases.DatabaseNames.RedisVolume("gb-shop")]));
        await using (var db = _db.CreateDbContext())
        {
            var redis = await db.ManagedDatabases.AsNoTracking().SingleAsync(d => d.AppId == _appId);
            Assert.Equal(Gitberth.Databases.DatabaseNames.RedisContainer("gb-shop"), redis.Server);
        }

        // One that doesn't start here: its Redis made here goes again.
        await ChangeAppAsync(a => a.Volumes.Single().Source = "data");
        await using (var db = _db.CreateDbContext())
        {
            var row = await db.ManagedDatabases.SingleAsync(d => d.AppId == _appId);
            row.Server = "gb-shop--redis";
            await db.SaveChangesAsync();
        }
        here.CreateFails = "gb-shop didn't start here: it exited at once.";
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => move.RestoreHereAsync(_appId, staged, "what was saved on Rack"));
        Assert.Contains("it exited at once", failed.Message, StringComparison.Ordinal);
        Assert.Contains(_home.Commands, c => c is ["rm", "-f", var name] && name == Gitberth.Databases.DatabaseNames.RedisContainer("gb-shop"));
        _home.Answer = null;
        Directory.Delete(dir, recursive: true);
    }
}
