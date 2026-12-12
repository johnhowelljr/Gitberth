using Gitberth.Agent;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;
using Xunit.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// What an idle Gitberth asks of a Proxmox server and of its apps' agents, round by round of each background loop, with
/// one of its apps running there (M6a2): the server's changes followed (Proxmox's list read every 5 seconds), the stats
/// (every 5 seconds), the shared list read again once a minute, the keep-running check's look (every 30 seconds), and the
/// look at the apps' health (every 30 seconds), which asks each running app's agent once and the server's API nothing,
/// and an agent whose image has no health check only once. The counts are written to the test's output.
/// </summary>
public sealed class ServerCallsTests(ITestOutputHelper output) : IDisposable
{
    private readonly AppsRig _rig = new();
    private readonly AgentStandIn _agent = new();
    private readonly DockerCalls _agentCalls = new();

    public void Dispose()
    {
        _agent.Dispose();
        _rig.Dispose();
    }

    [Fact]
    public async Task An_idle_round_of_each_loop_and_the_health_look_asks_each_running_apps_agent_once_and_the_server_nothing()
    {
        _rig.AgentClient = (_, key) => DockerApi.ForAgent("127.0.0.1", key, _agent.Server.Port, _agentCalls);
        await _rig.AddServerAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var shop = new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2",
            ProtectedAgentKey = _rig.Protector.Protect(AgentStandIn.Key),
        };
        var id = await _rig.AddAsync(shop);
        _rig.Proxmox.App(9001, "gb-shop", notes: ServerAgents.Notes(id, "shop", install));
        // The owner's own containers beside it.
        _rig.Proxmox.App(101, "web", notes: EngineAppsTests.ShopNotes);
        _rig.Proxmox.App(102, "cache", running: false);
        var monitor = new HealthMonitor(new HealthConfig { Test = ["CMD", "true"] }, _ => new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 0, ""), DateTime.UtcNow);
        monitor.Record(new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 0, "fine"));
        _agent.Health = monitor;
        var engine = (ProxmoxEngine)_rig.Engines.Get("pve-1")!;
        // Its changes followed, as Gitberth follows them: the shared list is kept until a change, or a minute.
        engine.Containers.StartedFollowing();
        var app = (await _rig.RowAsync(a => a.Id == id))!;

        // Every cache filled, as after Gitberth's first minute.
        await engine.PollAsync(CancellationToken.None);
        await _rig.Stats.SampleEnginesAsync(CancellationToken.None);
        await _rig.Servers.CurrentAsync(app);
        await _rig.ServerHealth.LookAsync(CancellationToken.None);

        var poll = await CostAsync(() => engine.PollAsync(CancellationToken.None));
        // The stats' round with no list of the poll's within 2 seconds to share (the worst case).
        await Task.Delay(ProxmoxEngine.StatsAge + TimeSpan.FromMilliseconds(200));
        var stats = await CostAsync(() => _rig.Stats.SampleEnginesAsync(CancellationToken.None));
        var list = await CostAsync(async () =>
        {
            engine.Containers.Touched();
            await engine.Containers.ListAsync(ContainerSnapshot.Followed);
        });
        var keeper = await CostAsync(() => _rig.Servers.CurrentAsync(app));
        var health = await CostAsync(() => _rig.ServerHealth.LookAsync(CancellationToken.None));

        output.WriteLine($"A round, calls to the server's API and to agents: events poll {poll}, stats {stats}, the list again {list}, keep-running look {keeper}, health look {health}.");
        output.WriteLine($"An idle minute before M6a2: {12 * poll.Api + 12 * stats.Api + list.Api + 2 * keeper.Api} to the API (and configurations and addresses read again every 5 minutes), {12 * poll.Agent + 12 * stats.Agent + list.Agent + 2 * keeper.Agent} to agents.");
        output.WriteLine($"What the health look adds a minute: {2 * health.Api} to the API, {2 * health.Agent} to agents.");
        Assert.Equal((0, 1L), health);
        Assert.Equal(1, poll.Api);
        Assert.Equal("healthy", _rig.ServerHealth.Of(id)!.Status);

        // An image without a health check: its agent asked once, then not again for that container for 10 minutes.
        _agent.Health = null;
        Assert.Equal((0, 1L), await CostAsync(() => _rig.ServerHealth.LookAsync(CancellationToken.None)));
        Assert.Equal((0, 0L), await CostAsync(() => _rig.ServerHealth.LookAsync(CancellationToken.None)));
    }

    // What a round costs: the calls the server's API got, and the calls its apps' agents got.
    private async Task<(int Api, long Agent)> CostAsync(Func<Task> round)
    {
        var (api, agent) = (_rig.Proxmox.CallsNow.Count, _agentCalls.Current.Total);
        await round();
        return (_rig.Proxmox.CallsNow.Count - api, _agentCalls.Current.Total - agent);
    }
}
