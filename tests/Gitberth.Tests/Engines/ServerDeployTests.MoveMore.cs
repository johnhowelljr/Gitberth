using System.Net;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Domains;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;
using Gitberth.Services;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The rest of a move's paths (<see cref="ServerMove"/>), both ways: a move started from its page runs in the background as its
/// deploy; one refused once it holds the app's lock ends its deploy in a sentence; what it had (its Redis, its previews, its
/// domains) is stopped first and let go of once it works; a move that fails says what it couldn't undo; what keeps an app where
/// it is is said before anything happens; and what a cut-short move left is cleared at Gitberth's start, or left for later.
/// </summary>
public sealed partial class ServerDeployTests
{
    // A fill that does something first (a server that stops answering), then fails.
    private sealed class FailingFill(Action first, string why) : IServerFill
    {
        public bool Holds(string? member) => member is null;

        public Task<string> PutBackAsync(string? member, IEngineDeploys deploys, ServerAppRef app, ServerContainer made, CancellationToken ct)
        {
            first();
            throw new InvalidOperationException(why);
        }
    }

    private Gitberth.Apps.ActivityLog Activity() => new(_db, new Gitberth.Health.StatsStore(_options));

    private DomainService Domains() => new(_db, new SettingsService(_db, _protector), new CloudflareApi(new Factory(new Nothing())), new TunnelLocator(_engines.Home),
        _engines.Home, NullLogger<DomainService>.Instance);

    // A server that doesn't answer one call (its containers' list: "GET nodes/pve/lxc").
    private static HttpResponseMessage? Busy(string call, string which) =>
        call == which ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "the node is busy") : null;

    private async Task AddAsync(params object[] rows)
    {
        await using var db = _db.CreateDbContext();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private AppDefinition Preview(int number) => new()
    {
        Name = $"Shop #{number}", Slug = $"shop-pr-{number}", Owner = "acme", Repo = "shop", ParentAppId = _appId, VercelVariables = false,
    };

    private ManagedDatabase RedisHere() => new()
    {
        AppId = _appId, Kind = DatabaseKind.Redis, Server = "gb-shop_redis", Name = "shop-redis", ProtectedPassword = _protector.Protect("redis-secret"),
        Variable = "REDIS_URL", Created = true,
    };

    // What a move here that a restart cut short left: a container of its name, labelled as the move's.
    private static JsonObject Leftover() =>
        new() { ["Id"] = "abc", ["Config"] = new JsonObject { ["Labels"] = new JsonObject { ["gitberth.app"] = "shop", [ServerMove.MovedLabel] = "3" } } };

    private async Task<string> LogOfAsync(int id) => await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));

    private static void Says(string log, string text) => Assert.True(log.Contains(text, StringComparison.Ordinal), $"Not in the log: {text}\n{log}");

    private async Task<Deployment> DeploymentAsync(int id)
    {
        await using var db = _db.CreateDbContext();
        return await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id);
    }

    // A move run in the background, waited for: the app where it went, and the move over (its note gone, its run ended).
    private async Task MovedAsync(ServerMove move, string? engine)
    {
        for (var i = 0; i < 400; i++)
        {
            await using (var db = _db.CreateDbContext())
                if ((await db.Apps.AsNoTracking().SingleAsync(a => a.Id == _appId)).EngineId == engine && !move.IsMoving(_appId)
                    && !await db.Settings.AnyAsync(s => s.Key == ServerMove.MoveKey(_appId)))
                    return;
            await Task.Delay(50);
        }
        Assert.Fail("The move didn't end.");
    }

    [Fact]
    public async Task A_move_started_from_its_page_runs_in_the_background_as_its_own_deploy_both_ways()
    {
        await OnThisHostAsync();
        var (move, here, _) = Mover(new Fill());

        var id = await move.StartAsync(_appId, "pve-1");
        await MovedAsync(move, "pve-1");
        var dep = await DeploymentAsync(id);
        Assert.Equal((DeployStatus.Succeeded, DeployTrigger.Manual, "gitberth/shop:2"), (dep.Status, dep.Trigger, dep.ImageTag));

        // And back from there, as an image app: its deploy's image is the one it runs there.
        await ChangeAppAsync(a =>
        {
            a.Source = Gitberth.Apps.AppSource.Registry;
            a.ImageRef = "acme/shop:2";
            a.CurrentImage = "acme/shop:2";
        });
        here.Container = null;
        move.Agents = d => new Answering(d);
        move.FreePort = (_, _, _) => Task.FromResult<int?>(8085);
        var back = await move.StartAsync(_appId, "home");
        await MovedAsync(move, null);
        Assert.Equal((DeployStatus.Succeeded, "acme/shop:2"), ((await DeploymentAsync(back)).Status, (await DeploymentAsync(back)).ImageTag));
    }

    [Fact]
    public async Task A_move_refused_once_it_holds_the_apps_lock_ends_its_deploy_in_a_sentence_and_touches_nothing_both_ways()
    {
        await ChangeAppAsync(a =>
        {
            a.EngineId = null;
            a.CurrentImage = "gitberth/shop:2";
            a.DesiredState = DesiredState.Stopped;
        });
        var (move, here, _) = Mover();

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "pve-1", id));
        var dep = await DeploymentAsync(id);
        Assert.Equal((DeployStatus.Failed, "Shop is stopped: start it first, so the move can check that it works there."), (dep.Status, dep.Error));
        Says(await LogOfAsync(id), "Not moved: Shop is stopped");

        // On its server, stopped there: refused the same way.
        await ChangeAppAsync(a => a.EngineId = "pve-1");
        var again = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "home", again));
        Assert.StartsWith("Shop is stopped: start it first, so its data can be read", (await DeploymentAsync(again)).Error, StringComparison.Ordinal);
        Says(await LogOfAsync(again), "Not moved: Shop is stopped");
        Assert.Empty(here.Calls);
        Assert.Empty(_server.Guests);
    }

    [Fact]
    public async Task A_move_to_a_server_clears_first_what_a_move_cut_short_left_there()
    {
        // A move that a restart cut short left the app's container on the server; its row still says this host.
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        await OnThisHostAsync();
        var (move, _, _) = Mover(new Fill());

        var id = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "pve-1", id));

        Says(await LogOfAsync(id), "Left on Rack by a move that didn't finish, gone first: ");
        Assert.Single(_server.Guests.Values, g => g.Hostname == "gb-shop");
    }

    [Fact]
    public async Task A_move_to_a_server_stops_its_redis_here_with_it_and_once_it_works_lets_go_of_its_redis_previews_and_domains_here()
    {
        await OnThisHostAsync();
        await AddAsync(Preview(7), Preview(8), RedisHere(), new CustomDomain { AppId = _appId, Hostname = "shop.example.com" });
        var (move, here, audit) = Mover(new Fill(), Activity(), Domains());

        var plan = await move.PlanAsync(_appId);
        Assert.True(plan.CanMove, string.Join(" ", plan.Refused));
        Assert.Contains("Its 2 previews are removed, and come back on Rack at their next commit.", plan.Happens);
        Assert.Contains("Its domains follow it: shop.example.com lead to its new address once it works there.", plan.Happens);
        Assert.Contains("Its databases become containers of its own on Rack, with their data: its Redis.", plan.Happens);

        var id = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "pve-1", id));

        // Its Redis was stopped with it, so its files are read as they last were; never started here again.
        Assert.Equal(["stop gb-shop", "stop gb-shop_redis"], here.Calls.Take(2));
        Assert.DoesNotContain("start gb-shop_redis", here.Calls);
        var log = await LogOfAsync(id);
        Says(log, "Stopping its Redis here (gb-shop_redis) too, so its files are read as they last were.");
        Assert.Contains("Its Redis here (gb-shop_redis)", log.Replace("warning: ", "Its Redis here (gb-shop_redis) ", StringComparison.Ordinal), StringComparison.Ordinal);
        Says(log, "Its preview (app ");
        Says(log, ") is removed: it comes back on Rack at its next commit.");
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(log, "Its domains lead to .* now: shop.example.com.|its domains couldn't be routed to it yet"), log);
        Assert.Equal("pve-1", (await AppAsync()).EngineId);
        Assert.Equal(Gitberth.Audit.AuditOutcome.Succeeded, Assert.Single(audit.Entries, e => e.Action == "app.moved").Outcome);
        // Its database row is its own container there now.
        await using var db = _db.CreateDbContext();
        Assert.Equal("gb-shop--redis", (await db.ManagedDatabases.AsNoTracking().SingleAsync(d => d.AppId == _appId)).Server);
    }

    [Fact]
    public async Task A_move_to_a_server_that_fails_after_its_redis_stopped_starts_both_again_here_and_says_what_it_couldnt_undo()
    {
        await OnThisHostAsync();
        await AddAsync(RedisHere());
        var (move, here, audit) = Mover(activity: Activity());
        // It fails once both are stopped here; by then the server doesn't list what's there.
        move.Fill = _ =>
        {
            _server.Answer = (_, call) => Busy(call, "GET nodes/pve/lxc");
            throw new InvalidOperationException("the copy broke off");
        };
        // Its Redis doesn't start here again; Docker doesn't answer for the app.
        here.Starts = c => c == "gb-shop" ? throw new InvalidOperationException("Docker isn't answering") : $"{c} didn't start here: it exited at once.";

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "pve-1", id));
        _server.Answer = null;

        Assert.Equal(["stop gb-shop", "stop gb-shop_redis", "start gb-shop_redis", "start gb-shop"], here.Calls);
        var log = await LogOfAsync(id);
        Says(log, "The move didn't work, so Shop stays on this host: the copy broke off.");
        Says(log, "warning: what was made on Rack couldn't all be removed: ");
        Says(log, "warning: gb-shop_redis didn't start here: it exited at once.");
        Says(log, "warning: Docker isn't answering");
        Assert.Equal((DeployStatus.Failed, "the copy broke off"), ((await DeploymentAsync(id)).Status, (await DeploymentAsync(id)).Error));
        Assert.Null((await AppAsync()).EngineId);
        Assert.Equal(Gitberth.Audit.AuditOutcome.Failed, Assert.Single(audit.Entries, e => e.Action == "app.moved").Outcome);
    }

    [Fact]
    public async Task A_move_whose_postgres_here_cant_be_read_stays_here_started_again()
    {
        await OnThisHostAsync();
        await AddAsync(new ManagedDatabase
        {
            AppId = _appId, Kind = DatabaseKind.Postgres, Server = "gitberth-postgres", Name = "shop", Role = "shop",
            ProtectedPassword = _protector.Protect("role-secret"), Variable = "DATABASE_URL", Created = true,
        });
        var (move, here, _) = Mover(new Fill());

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "pve-1", id));

        Assert.Equal(["stop gb-shop", "start gb-shop"], here.Calls);
        Assert.Contains("gitberth-postgres", (await DeploymentAsync(id)).Error, StringComparison.Ordinal);
        Assert.Null((await AppAsync()).EngineId);
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname.StartsWith("gb-shop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_database_it_took_over_and_what_a_server_cant_carry_keep_an_app_here()
    {
        await OnThisHostAsync();
        await AddAsync(new ManagedDatabase
        {
            AppId = _appId, Kind = DatabaseKind.Postgres, Server = "legacy-postgres", Name = "legacy", ProtectedPassword = _protector.Protect("x"),
            Variable = "DATABASE_URL", Created = false,
        });
        var (move, here, _) = Mover();
        Assert.Contains("Its database legacy was taken over, not made by Gitberth, so Gitberth doesn't move it: let go of it in Settings › Databases first.",
            (await move.PlanAsync(_appId)).Refused);

        // An image app whose container here is privileged and on a network of its own.
        await ChangeAppAsync(a =>
        {
            a.Source = Gitberth.Apps.AppSource.Registry;
            a.ImageRef = "acme/shop:2";
        });
        here.Container = JsonNode.Parse("""
            {"Id":"abc","Image":"sha256:2222","Name":"/gb-shop","State":{"Running":true},
             "Config":{"Image":"acme/shop:2","Env":[],"Labels":{}},
             "HostConfig":{"Privileged":true,"NetworkMode":"gitberth","RestartPolicy":{"Name":"unless-stopped"}},
             "Mounts":[],
             "NetworkSettings":{"Networks":{"gitberth":{},"backend":{}}}}
            """)!.AsObject();
        var refused = (await move.PlanAsync(_appId)).Refused;
        Assert.Contains(refused, r => r.StartsWith("Shop has security settings, which Rack can't run yet", StringComparison.Ordinal));
        Assert.Contains(ServerRules.Refusal("Shop", "networks of its own", "Rack", "take it off them in its Network settings, then move it"), refused);
    }

    [Fact]
    public async Task What_keeps_an_app_on_its_server_is_said_before_anything_happens()
    {
        var (move, here, _, agents) = await OnServerMoverAsync();
        await AddAsync(Preview(7), Preview(8));
        // A container of its name here that isn't a move's, and a volume of its name.
        here.Container = JsonNode.Parse("""{"Id":"abc","Config":{"Labels":{"made-by":"someone"}}}""")!.AsObject();
        here.Volumes["gb-shop-data"] = [1];
        // No free port of this host to give it (Gitberth's host ports aren't here).
        move.FreePort = null;
        var plan = await move.PlanAsync(_appId, "home");
        Assert.Contains("There's a container called gb-shop on this host already: remove it first, then move Shop here.", plan.Refused);
        Assert.Contains("There's a volume called gb-shop-data on this host already, and the move would put Shop's data into it: remove it first, then move it.", plan.Refused);
        Assert.Contains("Its 2 previews are removed, and come back here at their next commit.", plan.Happens);
        Assert.Contains(plan.Happens, h => h.StartsWith("It's reached at this host's address again, and its address on Rack stops answering", StringComparison.Ordinal));

        // Its container there doesn't run.
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        guest.Status = "stopped";
        _server.Refresh();
        Assert.Contains("Shop's container on Rack doesn't run, and its files can only be read while it does: start it first, then move it.",
            (await move.PlanAsync(_appId, "home")).Refused);

        // Its server doesn't answer.
        _server.Answer = (_, call) => Busy(call, "GET nodes/pve/lxc");
        Assert.Contains((await move.PlanAsync(_appId, "home")).Refused, r => r.StartsWith("Rack didn't answer, so Shop's data there can't be read now: ", StringComparison.Ordinal));
        _server.Answer = null;

        // Its server isn't in Settings › Engines any more.
        await ChangeAppAsync(a => a.EngineId = "pve-9");
        Assert.Contains((await move.PlanAsync(_appId, "home")).Refused, r => r.Contains("which isn't in Settings › Engines here, so its data there can't be read", StringComparison.Ordinal));
        Assert.Null(agents());
    }

    [Fact]
    public async Task A_move_here_clears_what_a_cut_short_move_left_here_and_once_it_works_says_what_it_couldnt_remove_on_its_server()
    {
        var (move, here, _, _) = await OnServerMoverAsync();
        var domains = Domains();
        var activity = Activity();
        move = new ServerMove(_db, _engines, _pipeline, _servers, _locks, _protector, new LiveLogHub(), _options, NullLogger<ServerMove>.Instance, _databases,
            activity: activity, domains: domains) { Here = here, FreeHere = () => 1L << 40, Agents = d => new Answering(d), FreePort = (_, _, _) => Task.FromResult<int?>(8085) };
        await AddAsync(Preview(7), new CustomDomain { AppId = _appId, Hostname = "shop.example.com" });
        // What a move here that a restart cut short left: a container of its name, labelled as the move's.
        here.Container = Leftover();
        // Once it's made here, its server stops listing what it has.
        here.Made = _ => _server.Answer = (_, call) => Busy(call, "GET nodes/pve/lxc");

        var id = await MoveDeploymentAsync();
        Assert.True(await move.RunAsync(_appId, "home", id));
        _server.Answer = null;

        Assert.Equal("remove gb-shop", here.Calls[0]);
        var log = await LogOfAsync(id);
        Says(log, "Left here by a move that didn't finish, gone first: gb-shop.");
        Says(log, "warning: what it had on Rack couldn't all be removed: ");
        Says(log, ") is removed: it comes back here at its next commit.");
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(log, "Its domains lead to port 8085 of this host now: shop.example.com.|its domains couldn't be routed to it yet"), log);
        Says(log, "Moved Shop from Rack to this host. It's at port 8085 of this host now.");
        Assert.Null((await AppAsync()).EngineId);
    }

    [Fact]
    public async Task A_git_app_moved_here_from_its_server_is_built_here_at_the_commit_it_ran_and_one_that_doesnt_build_stays_there()
    {
        var (move, here, _, _) = await OnServerMoverAsync(image: false);
        await ChangeAppAsync(a => a.CurrentCommit = "0123456789abcdef0123456789abcdef01234567");
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "home", id));

        // Its volume was filled here, then went again; it runs on its server again as it was.
        Assert.Equal(["fill gb-shop-data /data", "remove volume gb-shop-data"], here.Calls);
        Assert.Equal("pve-1", (await AppAsync()).EngineId);
        Assert.True(guest.Running);
        var dep = await DeploymentAsync(id);
        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.False(string.IsNullOrEmpty(dep.Error));
    }

    [Fact]
    public async Task A_move_between_servers_reads_its_databases_there_and_one_that_fails_puts_their_addresses_back_and_says_what_it_couldnt_undo()
    {
        var shelf = new ProxmoxStandIn();
        using var second = new ProxmoxEngine(ProxmoxServer.Of(ProxmoxStandIn.Row("pve-2", "Shelf")), shelf.Api()) { PollEvery = TimeSpan.FromMilliseconds(1) };
        ((ProxmoxDeploys)second.Deploys).LeftoverWaits = [];
        ((EngineSet)_engines).Set(_engine, second);
        var postgres = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        var redis = await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        var (_, _, _, _) = await OnServerMoverAsync(image: false);
        var audit = new Gitberth.Audit.AuditLog();
        var addresses = (await _databases.AddressAsync(postgres.Id), await _databases.AddressAsync(redis.Id));
        Assert.NotNull(addresses.Item1);
        // Its Postgres's dump fails on the new server; by then the new server doesn't list what it has, and the old one doesn't start it again.
        var fill = new FailingFill(() =>
        {
            shelf.Answer = (_, call) => Busy(call, "GET nodes/pve/lxc");
            _server.Answer = (_, call) => call.StartsWith("POST ", StringComparison.Ordinal) && call.Contains("/status/start", StringComparison.Ordinal)
                ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "the node is busy") : null;
        }, "pg_restore broke off");
        var move = new ServerMove(_db, _engines, _pipeline, _servers, _locks, _protector, new LiveLogHub(), _options, NullLogger<ServerMove>.Instance, _databases,
            activity: Activity(), audit: audit) { Here = new MoveHere(), FreeHere = () => 1L << 40, Fill = _ => fill };
        Answering? reads = null;
        move.Agents = d => reads = new Answering(d);

        var id = await MoveDeploymentAsync();
        Assert.False(await move.RunAsync(_appId, "pve-2", id));
        shelf.Answer = null;
        _server.Answer = null;

        // Its data was read on the old one: its Postgres dumped, its Redis's files read with Redis paused.
        Assert.Contains("exec postgres pg_dump", reads!.Reads);
        Assert.Contains(reads.Reads, r => r.StartsWith("read redis /data paused", StringComparison.Ordinal));
        var log = await LogOfAsync(id);
        Says(log, "Its Postgres database shop is dumped.");
        Says(log, "Its Redis's files (/data) are read.");
        Says(log, "warning: what was made on Shelf couldn't all be removed: ");
        Says(log, "warning: it didn't start on Rack again: ");
        Assert.Equal("pve-1", (await AppAsync()).EngineId);
        // Its databases' addresses are the old server's again.
        Assert.Equal(addresses, (await _databases.AddressAsync(postgres.Id), await _databases.AddressAsync(redis.Id)));
        Assert.Equal(Gitberth.Audit.AuditOutcome.Failed, Assert.Single(audit.Entries, e => e.Action == "app.moved").Outcome);
    }

    [Fact]
    public async Task What_a_cut_short_move_left_that_cant_be_read_or_cleared_now_is_left_for_later_and_what_it_made_here_goes()
    {
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var (move, here, _) = Mover();

        // A note that can't be read says nothing to clear, and goes.
        await move.NoteMoveAsync(_appId, new ServerMove.MoveNote("home", []));
        await using (var db = _db.CreateDbContext())
        {
            (await db.Settings.SingleAsync(s => s.Key == ServerMove.MoveKey(_appId))).Value = "{not json";
            await db.SaveChangesAsync();
        }
        Assert.Empty(await move.SettleCutShortAsync());
        await using (var db = _db.CreateDbContext())
            Assert.False(await db.Settings.AnyAsync(s => s.Key == ServerMove.MoveKey(_appId)));

        // On its way here: the container a move made here, its Redis, and the databases it made on this host's Postgres go.
        here.Container = Leftover();
        here.Others["gb-shop_redis"] = JsonNode.Parse("""{"Id":"def"}""")!.AsObject();
        await move.NoteMoveAsync(_appId, new ServerMove.MoveNote("home", ["shop@gitberth-postgres", "junk"]));
        var said = await move.SettleCutShortAsync();
        Assert.Contains("gb-shop, made here by a move of Shop that didn't finish, went.", said);
        Assert.Contains("remove gb-shop", here.Calls);

        // On its way to a server, which doesn't answer now: kept for the next start.
        await OnThisHostAsync();
        await move.NoteMoveAsync(_appId, new ServerMove.MoveNote("pve-1", []));
        _server.Answer = (_, call) => Busy(call, "GET nodes/pve/lxc");
        Assert.Empty(await move.SettleCutShortAsync());
        _server.Answer = null;
        await using (var db = _db.CreateDbContext())
            Assert.True(await db.Settings.AnyAsync(s => s.Key == ServerMove.MoveKey(_appId)));
    }
}
