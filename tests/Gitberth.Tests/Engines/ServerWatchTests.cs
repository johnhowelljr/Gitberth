using Gitberth.Agent;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Disk;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Health;
using Gitberth.Keeper;
using Gitberth.Network;
using Gitberth.Notifications;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Watching Gitberth's apps on a Proxmox server (M6a2), over the stand-in server and Gitberth's agent in the app's container
/// there: their health, read by one background look that asks each running app's agent once (an image without a health
/// check once in 10 minutes), shows in the Apps list as this host's apps' does; an app whose health check keeps failing is
/// restarted through its server, 3 times in an hour at most, then given up on, never while something has it; their CPU and
/// memory from the server's readings start and end health alerts against their own CPUs and memory, else the server's; and
/// the daily clean-up deletes this install's templates no app keeps there, never another install's or any other.
/// </summary>
public sealed class ServerWatchTests : IDisposable
{
    private readonly AppsRig _rig = new();
    private readonly AgentStandIn _agent = new();
    private readonly Notifier _notifier;
    private readonly AttentionBoard _board = new();
    private readonly AuditLog _audit = new();
    private readonly HealthRules _rules;
    private readonly NotificationSettings _choices;

    public ServerWatchTests()
    {
        _rig.AgentClient = _agent.ClientFor;
        _choices = new NotificationSettings(_rig.Settings);
        _notifier = new Notifier(_choices, new NotificationSender(new ImageKit.NoHttp(), new SmtpMailer()), _rig.Settings,
            NullLogger<Notifier>.Instance);
        // Somewhere to tell, so notices are published.
        _choices.SaveDestinationAsync(new Destination { Id = "d1", Kind = DestinationKind.Webhook, Name = "Ops", Url = "https://hooks.example.com/gitberth" })
            .GetAwaiter().GetResult();
        _rules = new HealthRules(_rig.Settings, _audit);
        _rules.LoadAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _notifier.Dispose();
        _agent.Dispose();
        _rig.Dispose();
    }

    // Gitberth's app shop on the stand-in server Rack, its container 9001 there (its agent the stand-in).
    private async Task<int> ShopAsync(bool running = true, double? cpus = null, int? memoryMb = null, string? template = null)
    {
        if (_rig.Engines.Get("pve-1") is null) await _rig.AddServerAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var shop = new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222",
            ProtectedAgentKey = _rig.Protector.Protect(AgentStandIn.Key), CpuLimit = cpus, MemoryLimitMb = memoryMb,
        };
        shop.Ports.Add(new PortMapping { ContainerPort = 8080, Access = PortAccess.Internal, IsWeb = true });
        var id = await _rig.AddAsync(shop);
        var labels = new Dictionary<string, string>(ServerNames.LabelsOf(new ServerAppRef(id, "shop", install))) { [ServerNames.DeploymentLabel] = "4" };
        if (template is not null) labels[ServerNames.TemplateLabel] = template;
        _rig.Proxmox.App(9001, "gb-shop", running, notes: ProxmoxNotes.Write("Shop, deployed by Gitberth.", "gitberth/shop:2", labels, [(8080, "tcp")]));
        return id;
    }

    // The image's health check as the agent runs it: healthy after a run that passed, unhealthy after 3 that failed, starting before any.
    private static HealthMonitor Check(params int[] exits)
    {
        var monitor = new HealthMonitor(new HealthConfig { Test = ["CMD", "true"] }, _ => new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, 0, ""), DateTime.UtcNow);
        foreach (var exit in exits) monitor.Record(new ProbeResult(DateTime.UtcNow, DateTime.UtcNow, exit, exit == 0 ? "fine" : "down"));
        return monitor;
    }

    // What was published since the last look.
    private List<Notice> Notices()
    {
        var list = new List<Notice>();
        while (_notifier.Queued.TryRead(out var n)) list.Add(n);
        return list;
    }

    private static HealthMonitor Healthy() => Check(0);

    private static HealthMonitor Unhealthy() => Check(1, 1, 1);

    private async Task<AppSummary> RowAsync() => (await _rig.Catalog.ListAsync("10.1.1.80")).Apps.Single(a => a.Key == "gb-shop");

    // ---- Item 4: its health, read in one look and shown in the list ----

    [Fact]
    public async Task One_look_asks_a_running_server_apps_agent_for_its_health_and_the_list_shows_it_as_this_hosts_apps_do()
    {
        var id = await ShopAsync();
        _agent.Health = Healthy();

        // Before any look, the list says it runs, as before: nothing is asked of its agent for a page.
        Assert.Equal((AppState.Running, "Running"), ((await RowAsync()).State, (await RowAsync()).StateText));
        await _rig.ServerHealth.LookAsync(CancellationToken.None);

        var seen = _rig.ServerHealth.Of(id)!;
        Assert.Equal(("gb-shop", "gb-shop", "healthy", true, "Rack"), (seen.Key, seen.ContainerName, seen.Status, seen.Known, seen.EngineName));
        Assert.NotNull(seen.StartedAt);
        Assert.Equal((AppState.Healthy, "Healthy"), ((await RowAsync()).State, (await RowAsync()).StateText));
        // Its page has it too (the same entry), and asking for the list or the page asks the server nothing more than its list.
        Assert.Equal(AppState.Healthy, (await _rig.Catalog.GetAsync("gb-shop", "10.1.1.80"))!.Summary.State);

        _agent.Health = Unhealthy();
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Equal((AppState.Unhealthy, "Unhealthy"), ((await RowAsync()).State, (await RowAsync()).StateText));

        _agent.Health = Check();
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Equal((AppState.Starting, "Starting"), ((await RowAsync()).State, (await RowAsync()).StateText));
    }

    [Fact]
    public async Task A_busy_servers_agents_are_asked_four_at_a_time_so_its_last_apps_are_known_within_its_limit_with_one_call_each()
    {
        await _rig.AddServerAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var ids = new List<int>();
        for (var i = 1; i <= 8; i++)
        {
            var app = new AppDefinition
            {
                Name = $"App {i}", Slug = $"app{i}", Owner = "acme", Repo = $"app{i}", EngineId = "pve-1", CurrentImage = $"gitberth/app{i}:2",
                ProtectedAgentKey = _rig.Protector.Protect(AgentStandIn.Key),
            };
            var id = await _rig.AddAsync(app);
            ids.Add(id);
            var labels = new Dictionary<string, string>(ServerNames.LabelsOf(new ServerAppRef(id, app.Slug, install))) { [ServerNames.DeploymentLabel] = "4" };
            _rig.Proxmox.App(9000 + i, $"gb-app{i}", running: true, notes: ProxmoxNotes.Write($"{app.Name}, deployed by Gitberth.", app.CurrentImage, labels, [(8080, "tcp")]));
        }
        // Each agent takes half a second to answer, and the server's part of a look has three: one after another, the last
        // two would stay unknown.
        var (calls, now, most) = (0, 0, 0);
        _rig.ServerHealth.EngineWait = TimeSpan.FromSeconds(3);
        _rig.ServerHealth.Ask = async (_, _, ct) =>
        {
            var at = Interlocked.Increment(ref now);
            Interlocked.Increment(ref calls);
            lock (ids) most = Math.Max(most, at);
            try
            {
                await Task.Delay(500, ct);
                return new EngineHealth("healthy", DateTime.UtcNow);
            }
            finally
            {
                Interlocked.Decrement(ref now);
            }
        };

        await _rig.ServerHealth.LookAsync(CancellationToken.None);

        Assert.All(ids, id => Assert.Equal(("healthy", true), (_rig.ServerHealth.Of(id)!.Status, _rig.ServerHealth.Of(id)!.Known)));
        Assert.Equal((8, ServerHealth.AgentsAtOnce), (calls, most));
    }

    [Fact]
    public async Task An_image_without_a_health_check_is_asked_once_in_ten_minutes_and_a_stopped_app_isnt_asked()
    {
        var id = await ShopAsync();
        _agent.Health = null;

        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Equal((null, true), (_rig.ServerHealth.Of(id)!.Status, _rig.ServerHealth.Of(id)!.Known));
        Assert.Equal(AppState.Running, (await RowAsync()).State);

        // Its agent isn't asked again for 10 minutes (what it would say now isn't read): one call in 10 minutes at most.
        _agent.Health = Unhealthy();
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Null(_rig.ServerHealth.Of(id)!.Status);
        _rig.ServerHealthClock.Ahead = TimeSpan.FromMinutes(9.5);
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Null(_rig.ServerHealth.Of(id)!.Status);
        // Then it is.
        _rig.ServerHealthClock.Ahead = TimeSpan.FromMinutes(10);
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Equal("unhealthy", _rig.ServerHealth.Of(id)!.Status);

        // Stopped: not looked at, and its health is nobody's.
        _rig.Proxmox.Guests[9001].Status = "stopped";
        _rig.Proxmox.Refresh();
        foreach (var engine in _rig.Engines.All) engine.Containers.Touched();
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Null(_rig.ServerHealth.Of(id));
        Assert.Empty(_rig.ServerHealth.All);
    }

    [Fact]
    public async Task An_agent_that_doesnt_answer_leaves_its_health_unknown_and_the_list_says_it_runs()
    {
        var id = await ShopAsync();
        _rig.AgentClient = (_, key) => DockerApi.ForAgent("127.0.0.1", key, 9);

        await _rig.ServerHealth.LookAsync(CancellationToken.None);

        Assert.Equal((null, false), (_rig.ServerHealth.Of(id)!.Status, _rig.ServerHealth.Of(id)!.Known));
        Assert.Equal((AppState.Running, "Running"), ((await RowAsync()).State, (await RowAsync()).StateText));
    }

    [Fact]
    public async Task An_agents_no_health_check_said_during_a_release_doesnt_hide_the_check_for_the_containers_life()
    {
        // An agent from before agents said "starting" (in an older template, or a container kept to go back to) answers that
        // the image has no health check until its app has started: while a deploy's release command runs, the look may ask it
        // then. The stand-in serves the agent's API with no monitor yet, as such an agent does.
        var id = await ShopAsync();
        _agent.Health = null;
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Equal((null, true), (_rig.ServerHealth.Of(id)!.Status, _rig.ServerHealth.Of(id)!.Known));

        // The release command ended, the app started, and its health check keeps failing: within 10 minutes the look asks
        // again, shows it, and the app is restarted through its server.
        _agent.Health = Unhealthy();
        var restarts = Restarts();
        _rig.ServerHealthClock.Ahead = TimeSpan.FromMinutes(10);
        await LookThenPassAsync(restarts);

        Assert.Equal("unhealthy", _rig.ServerHealth.Of(id)!.Status);
        Assert.Equal(AppState.Unhealthy, (await RowAsync()).State);
        Assert.Equal(1, Reboots());
    }

    [Fact]
    public async Task An_agent_that_refuses_a_kept_key_is_asked_again_with_the_apps_key_read_afresh()
    {
        // The app's key changed since the engine kept it (the agent in the container has the new one): the look reads the
        // key again at once, rather than leaving the health unknown until the kept key is read again (5 minutes).
        var id = await ShopAsync();
        using var renewed = new AgentStandIn("fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210") { Health = Healthy() };
        _rig.AgentClient = renewed.ClientFor;
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Equal((null, false), (_rig.ServerHealth.Of(id)!.Status, _rig.ServerHealth.Of(id)!.Known));

        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.ProtectedAgentKey,
                _rig.Protector.Protect("fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210")));
        await _rig.ServerHealth.LookAsync(CancellationToken.None);

        Assert.Equal(("healthy", true), (_rig.ServerHealth.Of(id)!.Status, _rig.ServerHealth.Of(id)!.Known));
    }

    // ---- Item 3: unhealthy restarts through its server ----

    private UnhealthyRestarts Restarts() =>
        new(_rig.Home, _rules, _rig.Actions, _rig.ContainerLocks, _rig.Db, _notifier, _rig.Activity, _board, _rig.Titles, _rig.Options,
            NullLogger<UnhealthyRestarts>.Instance, _audit, serverHealth: _rig.ServerHealth, servers: _rig.Servers, appLocks: _rig.AppLocks);

    private int Reboots() => _rig.Proxmox.CallsNow.Count(c => c == "POST nodes/pve/lxc/9001/status/shutdown");

    private async Task LookThenPassAsync(UnhealthyRestarts restarts)
    {
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        await restarts.PassAsync(CancellationToken.None);
    }

    [Fact]
    public async Task An_unhealthy_server_app_is_restarted_through_its_server_three_times_in_an_hour_then_given_up_on()
    {
        var id = await ShopAsync();
        _agent.Health = Unhealthy();
        var restarts = Restarts();

        await LookThenPassAsync(restarts);

        // Restarted as Restart does there: a clean shutdown, then a start; said in its Activity, the audit log and a notice.
        Assert.Equal(1, Reboots());
        Assert.Contains("POST nodes/pve/lxc/9001/status/start", _rig.Proxmox.CallsNow);
        var said = await _rig.Activity.ForAsync("gb-shop", id, 20);
        Assert.Contains(said, a => a.Kind == ActivityKind.Restarted && a.Text == "Restarted by Gitberth on Rack: its health check said it was unhealthy (1 of at most 3 in an hour).");
        var entry = Assert.Single(_audit.Entries, e => e.Action == "app.restarted");
        Assert.Equal(("Restarted Shop on Rack: its health check said it was unhealthy (1 of at most 3 in an hour).", AuditOutcome.Succeeded, "gb-shop"),
            (entry.Summary, entry.Outcome, entry.Container));
        Assert.Contains(Notices(), n => n.Event == NotifyEvent.UnhealthyRestarted && n.Title == "Shop was unhealthy, so Gitberth restarted it");

        // What the look read before the restart is from before it: no second restart on it.
        await restarts.PassAsync(CancellationToken.None);
        Assert.Equal(1, Reboots());

        // Still unhealthy after it: twice more, then it stops trying and says so.
        await LookThenPassAsync(restarts);
        await LookThenPassAsync(restarts);
        Assert.Equal(3, Reboots());
        await LookThenPassAsync(restarts);
        Assert.Equal(3, Reboots());
        Assert.Equal(["gb-shop"], restarts.GaveUp);
        var item = Assert.Single(_board.Items, i => i.Source == UnhealthyRestarts.Source);
        Assert.Equal(("Shop stays unhealthy", "apps/gb-shop"), (item.Title, item.Href));
        Assert.Contains(await _rig.Activity.ForAsync("gb-shop", id, 20), a => a.Kind == ActivityKind.GaveUp && a.Text == UnhealthyRestarts.GaveUpText);
        Assert.Contains(_audit.Entries, e => e.Action == "app.unhealthy.stopped" && e.Summary == "Stopped restarting Shop on Rack: it turned unhealthy again after 3 restarts in an hour.");
        await LookThenPassAsync(restarts);
        Assert.Equal(3, Reboots());

        // Healthy again: forgiven, and the board's item goes.
        _agent.Health = Healthy();
        await LookThenPassAsync(restarts);
        Assert.Empty(restarts.GaveUp);
        Assert.DoesNotContain(_board.Items, i => i.Source == UnhealthyRestarts.Source);
    }

    // The server's guest as its list says it now: Proxmox's list read again, and the engine's kept list let go of.
    private void Now(string status)
    {
        _rig.Proxmox.Guests[9001].Status = status;
        _rig.Proxmox.Refresh();
        foreach (var engine in _rig.Engines.All) engine.Containers.Touched();
    }

    [Fact]
    public async Task A_preview_on_a_server_gets_its_health_and_is_restarted_when_unhealthy_as_any_app_there()
    {
        // M6d2: the branch feature's preview of shop, its own container 9002 there.
        var shop = await ShopAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var preview = new AppDefinition
        {
            Name = "Shop · feature", Slug = "shop-feature", Owner = "acme", Repo = "shop", Branch = "feature", EngineId = "pve-1", ParentAppId = shop,
            CurrentImage = "gitberth/shop-feature:1", ProtectedAgentKey = _rig.Protector.Protect(AgentStandIn.Key),
        };
        var id = await _rig.AddAsync(preview);
        var labels = new Dictionary<string, string>(ServerNames.LabelsOf(new ServerAppRef(id, "shop-feature", install))) { [ServerNames.DeploymentLabel] = "5" };
        _rig.Proxmox.App(9002, "gb-shop-feature", true, notes: ProxmoxNotes.Write("Shop · feature, deployed by Gitberth.", "gitberth/shop-feature:1", labels, [(8080, "tcp")]));
        _agent.Health = Healthy();

        await _rig.ServerHealth.LookAsync(CancellationToken.None);

        Assert.Equal(("gb-shop-feature", "healthy", true), (_rig.ServerHealth.Of(id)!.Key, _rig.ServerHealth.Of(id)!.Status, _rig.ServerHealth.Of(id)!.Known));

        _agent.Health = Unhealthy();
        await LookThenPassAsync(Restarts());

        Assert.Equal("unhealthy", _rig.ServerHealth.Of(id)!.Status);
        Assert.Equal(1, _rig.Proxmox.CallsNow.Count(c => c == "POST nodes/pve/lxc/9002/status/shutdown"));
        Assert.Contains("POST nodes/pve/lxc/9002/status/start", _rig.Proxmox.CallsNow);
    }

    [Fact]
    public async Task A_look_that_saw_it_stopped_halfway_through_a_restart_doesnt_start_its_count_afresh()
    {
        var id = await ShopAsync();
        _agent.Health = Unhealthy();
        var restarts = Restarts();
        await LookThenPassAsync(restarts);
        Assert.Equal(1, Reboots());

        // The look in the middle of a restart: it saw the container stopped, so the app isn't among the ones it saw run.
        Now("stopped");
        await LookThenPassAsync(restarts);
        Assert.Equal(1, Reboots());

        // Up again and still unhealthy: its second restart, counted as the second.
        Now("running");
        await LookThenPassAsync(restarts);
        Assert.Equal(2, Reboots());
        Assert.Contains(await _rig.Activity.ForAsync("gb-shop", id, 20), a => a.Text.EndsWith("(2 of at most 3 in an hour).", StringComparison.Ordinal));

        // Meant to be stopped meanwhile: what was counted goes.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
        Now("stopped");
        await LookThenPassAsync(restarts);
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Running));
        Now("running");
        await LookThenPassAsync(restarts);
        Assert.Contains(await _rig.Activity.ForAsync("gb-shop", id, 20), a => a.Text.EndsWith("(1 of at most 3 in an hour).", StringComparison.Ordinal)
            && a.At > DateTime.UtcNow.AddSeconds(-5));
        Assert.Equal(3, Reboots());
    }

    [Fact]
    public async Task An_unhealthy_server_app_isnt_restarted_while_a_deploy_its_lock_or_its_own_rule_says_no()
    {
        var id = await ShopAsync();
        _agent.Health = Unhealthy();
        var restarts = Restarts();

        // A deploy queued for it.
        var queued = new Deployment { AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Queued };
        await _rig.AddAsync(queued);
        await LookThenPassAsync(restarts);
        Assert.Equal(0, Reboots());
        await using (var db = _rig.Db.CreateDbContext())
            await db.Deployments.Where(d => d.Id == queued.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeployStatus.Succeeded));

        // Its lock held (a deploy's swap, a person's Stop): it waits, uncounted.
        using (await _rig.AppLocks.AcquireAsync(id))
            await LookThenPassAsync(restarts);
        Assert.Equal(0, Reboots());

        // Stopped by a person meanwhile (read again under the lock): never restarted.
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
        await LookThenPassAsync(restarts);
        Assert.Equal(0, Reboots());
        await using (var db = _rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Running));

        // Left out on its own Settings tab.
        await _rules.SetAppAsync("gb-shop", new AppHealthRules { RestartUnhealthy = false });
        await LookThenPassAsync(restarts);
        Assert.Equal(0, Reboots());

        // Let in again, it's restarted, once.
        await _rules.SetAppAsync("gb-shop", new AppHealthRules());
        await LookThenPassAsync(restarts);
        Assert.Equal(1, Reboots());
    }

    // ---- Item 2: health alerts from the server's readings ----

    private ResourceAlerts Alerts() =>
        new(_rig.Stats, _rules, _rig.Home, _notifier, _rig.Activity, _board, _rig.Titles, _rig.Settings, _rig.Db, NullLogger<ResourceAlerts>.Instance,
            serverHealth: _rig.ServerHealth, engines: _rig.Engines);

    // The server's readings as the sampler keeps them (pve-1~gb-shop), every 5 seconds over the last 11 minutes, at this CPU and memory.
    private static HealthSnapshot Readings(string containerId, DateTime now, double cpu, double memory, ulong limit, string engineId = "pve-1") =>
        new(now, null, new DockerHostInfo("nas", 4, 8UL << 30, "29.1.0"), [])
        {
            Engines =
            [
                new EngineReadings(engineId, "Rack", EngineKind.ProxmoxLxc, now, null,
                [
                    new ContainerHealth("pve-1~gb-shop", "gitberth/shop:2", "running", "Up 2 hours", null, null, true, (ulong)memory, limit,
                        [.. Enumerable.Range(0, 133).Select(i => new StatsPoint(now.AddSeconds(-5 * (132 - i)), cpu, 0, 0, memory))], [], [], []) { Id = containerId },
                ]),
            ],
        };

    [Fact]
    public async Task A_server_apps_memory_and_cpu_start_and_end_alerts_against_its_own_limits_and_its_servers()
    {
        var id = await ShopAsync(memoryMb: 512);
        _agent.Health = null;
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        var container = _rig.ServerHealth.Of(id)!.ContainerId;
        var alerts = Alerts();
        var now = DateTime.UtcNow;

        // Memory at 95% of its own 512 MB, CPU at 19 of the server's 20 CPUs (no CPU limit of its own): both, under its key.
        await alerts.LookAsync(Readings(container, now, cpu: 1900, memory: 510_000_000, limit: 512UL << 20), CancellationToken.None);

        Assert.Equal([ResourceKind.Cpu, ResourceKind.Memory], alerts.Alerting["gb-shop"].Order());
        var said = (await _rig.Activity.ForAsync("gb-shop", id, 20)).Select(a => a.Text).ToList();
        Assert.Contains(said, t => t.StartsWith("It used 95% of Rack's 20 CPUs on average over 10 minutes, above its alert's 90%.", StringComparison.Ordinal));
        Assert.Contains(said, t => t.StartsWith("It used 95% of its 512 MiB limit on average over 5 minutes, above its alert's 90%.", StringComparison.Ordinal));
        Assert.Contains(Notices(), n => n.Event == NotifyEvent.HighMemory && n.Title == "Shop's memory is high" && n.AppId == id);
        var item = Assert.Single(_board.Items, i => i.Source == ResourceAlerts.Source);
        Assert.Equal(("Shop's CPU and memory is high", "apps/gb-shop"), (item.Title, item.Href));
        Assert.Contains(item.Actions!, a => a.Href == "health#hc-title-pve-1~gb-shop");

        // Back under: told, and the item goes.
        await alerts.LookAsync(Readings(container, now.AddMinutes(11), cpu: 100, memory: 100_000_000, limit: 512UL << 20), CancellationToken.None);
        Assert.Empty(alerts.Alerting);
        Assert.DoesNotContain(_board.Items, i => i.Source == ResourceAlerts.Source);
        Assert.Contains(Notices(), n => n.Event == NotifyEvent.ResourcesOk && n.Title == "Shop's memory is back under its line");
    }

    [Fact]
    public async Task A_server_apps_own_cpus_are_its_line_and_the_servers_own_containers_are_never_watched()
    {
        var id = await ShopAsync(cpus: 0.5);
        _agent.Health = null;
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        var container = _rig.ServerHealth.Of(id)!.ContainerId;
        var alerts = Alerts();
        var now = DateTime.UtcNow;
        var snapshot = Readings(container, now, cpu: 48, memory: 100_000_000, limit: 32UL << 30);
        // The owner's own container on the server, busy: never watched.
        var owner = snapshot.Engines[0].Containers[0] with { Name = "pve-1~postgres" };
        snapshot = snapshot with { Engines = [snapshot.Engines[0] with { Containers = [snapshot.Engines[0].Containers[0], owner with { Recent = [.. owner.Recent.Select(p => p with { Cpu = 2000 })] }] }] };

        await alerts.LookAsync(snapshot, CancellationToken.None);

        Assert.Equal([ResourceKind.Cpu], alerts.Alerting["gb-shop"]);
        Assert.Contains(await _rig.Activity.ForAsync("gb-shop", id, 20), a => a.Text.StartsWith("It used 96% of its 0.5-CPU limit", StringComparison.Ordinal));
        Assert.DoesNotContain(alerts.Alerting.Keys, k => k.Contains("postgres", StringComparison.Ordinal));

        // Alerts off for it: what it had goes quietly.
        await _rules.SetAppAsync("gb-shop", new AppHealthRules { Alerts = AppAlertMode.Off });
        await alerts.LookAsync(snapshot, CancellationToken.None);
        Assert.Empty(alerts.Alerting);
    }

    // The server's readings as the sampler keeps them when its last round couldn't read it: what it read before, said stale.
    private static HealthSnapshot Unreadable(HealthSnapshot before, DateTime now) =>
        before with { SampledAt = now, Engines = [before.Engines[0] with { Error = "Rack didn't answer within 10 seconds." }] };

    [Fact]
    public async Task A_server_apps_alerts_stay_as_they_are_while_its_server_cant_be_read_and_arent_told_again_once_its_back()
    {
        var id = await ShopAsync(memoryMb: 512);
        _agent.Health = null;
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        var container = _rig.ServerHealth.Of(id)!.ContainerId;
        var alerts = Alerts();
        var now = DateTime.UtcNow;
        await alerts.LookAsync(Readings(container, now, cpu: 100, memory: 510_000_000, limit: 512UL << 20), CancellationToken.None);
        Assert.Equal([ResourceKind.Memory], alerts.Alerting["gb-shop"]);
        Assert.Single(Notices(), n => n.Event == NotifyEvent.HighMemory);

        // The server can't be read: the look at its apps can't list them, and its readings are stale.
        _rig.Proxmox.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? Proxmox.ProxmoxStandIn.Fail(System.Net.HttpStatusCode.ServiceUnavailable, "pveproxy is restarting")
            : null;
        foreach (var engine in _rig.Engines.All) engine.Containers.Touched();
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        Assert.Null(_rig.ServerHealth.Of(id));
        await alerts.LookAsync(Unreadable(Readings(container, now, cpu: 100, memory: 510_000_000, limit: 512UL << 20), now.AddMinutes(1)), CancellationToken.None);
        // Read again by the health look alone, its readings still stale: the same.
        _rig.Proxmox.Answer = null;
        foreach (var engine in _rig.Engines.All) engine.Containers.Touched();
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        await alerts.LookAsync(Unreadable(Readings(container, now, cpu: 100, memory: 510_000_000, limit: 512UL << 20), now.AddMinutes(2)), CancellationToken.None);

        Assert.Equal([ResourceKind.Memory], alerts.Alerting["gb-shop"]);
        Assert.Contains(_board.Items, i => i.Source == ResourceAlerts.Source);

        // Back, and still high: nothing is told again.
        await alerts.LookAsync(Readings(container, now.AddMinutes(3), cpu: 100, memory: 510_000_000, limit: 512UL << 20), CancellationToken.None);
        Assert.Equal([ResourceKind.Memory], alerts.Alerting["gb-shop"]);
        Assert.Empty(Notices());
        Assert.Single((await _rig.Activity.ForAsync("gb-shop", id, 20)).Where(a => a.Text.StartsWith("It used ", StringComparison.Ordinal)));

        // Stopped (the look reads its server, and it doesn't run): what it had goes quietly, as before.
        Now("stopped");
        await _rig.ServerHealth.LookAsync(CancellationToken.None);
        await alerts.LookAsync(Readings(container, now.AddMinutes(4), cpu: 100, memory: 510_000_000, limit: 512UL << 20), CancellationToken.None);
        Assert.Empty(alerts.Alerting);
    }

    // ---- Item 6: a server's templates in the disk clean-up ----

    private ServerTemplates Templates() => new(_rig.Db, _rig.Engines, _rig.Servers, _rig.AppLocks, NullLogger<ServerTemplates>.Instance, _rig.Actions);

    [Fact]
    public async Task The_clean_up_deletes_this_installs_templates_no_app_keeps_and_never_another_installs_or_the_owners()
    {
        await _rig.AddServerAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var mine = install.Replace("-", "", StringComparison.Ordinal)[..8];
        var running = $"local:vztmpl/gitberth-shop-{mine}-aaaaaaaaaaaa.tar";
        await ShopAsync(template: running);
        string[] stays =
        [
            running,
            // Another Gitberth's, of an app with the same slug; the owner's own; one of this install's not as Gitberth names them.
            "local:vztmpl/gitberth-shop-11111111-dddddddddddd.tar",
            "local:vztmpl/debian-13-standard_13.1-2_amd64.tar.zst",
            "local:vztmpl/nginx_1.29-alpine.tar",
            $"local:vztmpl/gitberth-shop-{mine}.tar",
        ];
        string[] goes = [$"local:vztmpl/gitberth-shop-{mine}-bbbbbbbbbbbb.tar", $"local:vztmpl/gitberth-gone-app-{mine}-cccccccccccc.tar"];
        foreach (var t in stays.Concat(goes)) _rig.Proxmox.Templates[t] = 1000;

        var (removed, problem) = await Templates().CleanAsync();

        Assert.Null(problem);
        Assert.Equal([$"Rack: gitberth-gone-app-{mine}-cccccccccccc.tar", $"Rack: gitberth-shop-{mine}-bbbbbbbbbbbb.tar"], removed.Order(StringComparer.Ordinal));
        Assert.Equal(stays.Order(StringComparer.Ordinal), _rig.Proxmox.Templates.Keys.Order(StringComparer.Ordinal));
        // Only the two were ever asked to go.
        Assert.Equal(2, _rig.Proxmox.CallsNow.Count(c => c.StartsWith("DELETE nodes/pve/storage/local/content/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_apps_own_templates_stay_while_a_deploy_or_its_lock_has_it_and_a_deleted_apps_go_all_the_same()
    {
        await _rig.AddServerAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var mine = install.Replace("-", "", StringComparison.Ordinal)[..8];
        var id = await ShopAsync(template: $"local:vztmpl/gitberth-shop-{mine}-aaaaaaaaaaaa.tar");
        var shipped = $"local:vztmpl/gitberth-shop-{mine}-bbbbbbbbbbbb.tar";
        var leftover = $"local:vztmpl/gitberth-old-{mine}-cccccccccccc.tar";
        _rig.Proxmox.Templates[shipped] = 1000;
        _rig.Proxmox.Templates[leftover] = 1000;
        // A deploy that shipped its template and hasn't made its container yet.
        await _rig.AddAsync(new Deployment { AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Starting });

        var (removed, _) = await Templates().CleanAsync();

        Assert.Equal([$"Rack: gitberth-old-{mine}-cccccccccccc.tar"], removed);
        Assert.True(_rig.Proxmox.Templates.ContainsKey(shipped));

        await using (var db = _rig.Db.CreateDbContext())
            await db.Deployments.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeployStatus.Succeeded));
        using (await _rig.AppLocks.AcquireAsync(id))
            Assert.Empty((await Templates().CleanAsync()).Removed);
        Assert.Equal([$"Rack: gitberth-shop-{mine}-bbbbbbbbbbbb.tar"], (await Templates().CleanAsync()).Removed);
    }

    [Fact]
    public async Task The_clean_up_on_one_server_leaves_the_templates_of_apps_that_run_elsewhere_on_a_template_storage_they_share()
    {
        // Two servers whose template storage is the same (two nodes of one cluster, each added in Settings › Engines, sharing
        // a storage for templates): the stand-in serves both. Rack runs shop, Shelf runs blog, and notes runs on this host.
        await _rig.AddServerAsync();
        await _rig.AddServerAsync("pve-2", "Shelf");
        var install = await InstallIds.GetAsync(_rig.Db);
        var mine = install.Replace("-", "", StringComparison.Ordinal)[..8];
        var shopTemplate = $"local:vztmpl/gitberth-shop-{mine}-aaaaaaaaaaaa.tar";
        await ShopAsync(template: shopTemplate);
        var blog = await _rig.AddAsync(new AppDefinition
        {
            Name = "Blog", Slug = "blog", Owner = "acme", Repo = "blog", EngineId = "pve-2", CurrentImage = "gitberth/blog:1", CurrentCommit = "1111111",
            ProtectedAgentKey = _rig.Protector.Protect(AgentStandIn.Key),
        });
        await _rig.AddAsync(new AppDefinition { Name = "Notes", Slug = "notes", Owner = "acme", Repo = "notes", CurrentImage = "gitberth/notes:1", CurrentCommit = "3333333" });
        var blogTemplate = $"local:vztmpl/gitberth-blog-{mine}-bbbbbbbbbbbb.tar";
        var labels = new Dictionary<string, string>(ServerNames.LabelsOf(new ServerAppRef(blog, "blog", install)))
        {
            [ServerNames.DeploymentLabel] = "7", [ServerNames.TemplateLabel] = blogTemplate,
        };
        _rig.Proxmox.App(9002, "gb-blog", true, notes: ProxmoxNotes.Write("Blog, deployed by Gitberth.", "gitberth/blog:1", labels, [(8080, "tcp")]));
        string[] stay =
        [
            shopTemplate, blogTemplate,
            // Blog's own spare one (its own server's run sees to it), and one of notes' from when it ran on a server.
            $"local:vztmpl/gitberth-blog-{mine}-dddddddddddd.tar", $"local:vztmpl/gitberth-notes-{mine}-eeeeeeeeeeee.tar",
        ];
        var gone = $"local:vztmpl/gitberth-gone-app-{mine}-cccccccccccc.tar";
        foreach (var t in stay.Append(gone)) _rig.Proxmox.Templates[t] = 1000;

        var (removed, problem) = await Templates().CleanAsync();

        // Only what no app of this install has anywhere, by the first server that listed it; and each server's own app's
        // spare one, by that server's run under that app's lock: blog's by Shelf's.
        Assert.Null(problem);
        Assert.Equal([$"Rack: gitberth-gone-app-{mine}-cccccccccccc.tar", $"Shelf: gitberth-blog-{mine}-dddddddddddd.tar"], removed.Order(StringComparer.Ordinal));
        Assert.Equal(stay.Where(t => !t.Contains("-dddd", StringComparison.Ordinal)).Order(StringComparer.Ordinal), _rig.Proxmox.Templates.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_deploy_queued_while_the_clean_up_reads_an_apps_containers_keeps_a_template_it_may_use_again()
    {
        await _rig.AddServerAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var mine = install.Replace("-", "", StringComparison.Ordinal)[..8];
        var running = $"local:vztmpl/gitberth-shop-{mine}-aaaaaaaaaaaa.tar";
        var id = await ShopAsync(template: running);
        // One no container uses: a deploy of the same image finds it there and uses it again ("Rack has it already").
        var spare = $"local:vztmpl/gitberth-shop-{mine}-bbbbbbbbbbbb.tar";
        _rig.Proxmox.Templates[running] = 1000;
        _rig.Proxmox.Templates[spare] = 1000;
        // A deploy queued while the clean-up reads shop's containers there (the node's list, then each one's configuration).
        var queued = false;
        _rig.Proxmox.Answer = (_, call) =>
        {
            if (call == "GET nodes/pve/lxc" && !queued)
            {
                queued = true;
                using var db = _rig.Db.CreateDbContext();
                db.Deployments.Add(new Deployment { AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Queued });
                db.SaveChanges();
            }
            return null;
        };

        var (removed, _) = await Templates().CleanAsync();

        Assert.True(queued);
        Assert.Empty(removed);
        Assert.True(_rig.Proxmox.Templates.ContainsKey(spare));
    }

    [Fact]
    public async Task Without_a_server_or_an_install_id_the_clean_up_asks_no_server_anything()
    {
        var (none, problem) = await Templates().CleanAsync();
        Assert.Empty(none);
        Assert.Null(problem);
        await _rig.AddServerAsync();
        _rig.Proxmox.Templates["local:vztmpl/gitberth-shop-11111111-dddddddddddd.tar"] = 1;
        var calls = _rig.Proxmox.CallsNow.Count;

        Assert.Empty((await Templates().CleanAsync()).Removed);
        Assert.Equal(calls, _rig.Proxmox.CallsNow.Count);
        await using var db = _rig.Db.CreateDbContext();
        Assert.False(await db.Settings.AnyAsync(s => s.Key == SettingKeys.InstallId));
    }

    [Theory]
    [InlineData("local:vztmpl/gitberth-shop-3f2a9c1d-0123456789ab.tar", "shop")]
    [InlineData("gitberth-my-shop-2-3f2a9c1d-0123456789ab.tar", "my-shop-2")]
    [InlineData("gitberth-shop-3f2a9c1d-0123.tar", "shop")]
    [InlineData("gitberth-shop-11111111-0123456789ab.tar", null)]
    [InlineData("gitberth-shop-3f2a9c1d-0123456789abc.tar", null)]
    [InlineData("gitberth-shop-3f2a9c1d-0123456789AB.tar", null)]
    [InlineData("gitberth--3f2a9c1d-0123456789ab.tar", null)]
    [InlineData("gitberth-shop--x-3f2a9c1d-0123456789ab.tar", null)]
    [InlineData("gitberth-3f2a9c1d-0123456789ab.tar", null)]
    [InlineData("gitberth-shop-3f2a9c1d-0123456789ab.tar.zst", null)]
    [InlineData("debian-13-standard_13.1-2_amd64.tar.zst", null)]
    public void A_template_is_this_installs_only_by_the_name_gitberth_gives_it(string template, string? slug) =>
        Assert.Equal(slug, ServerNames.TemplateSlug(template, "3f2a9c1d-5b6e-4c7d-8e9f-0a1b2c3d4e5f"));

    [Fact]
    public void Settings_disk_says_the_templates_the_last_run_removed_on_servers()
    {
        var now = new DateTime(2026, 12, 11, 4, 12, 0, DateTimeKind.Utc);
        var run = new DiskResult(now, DiskTier.Routine, "Gitberth", 0, 0, null, null, [], 50L << 30, 50L << 30, 100L << 30,
            ServerTemplates: ["Rack: gitberth-old-3f2a9c1d-cccccccccccc.tar", "Rack: gitberth-shop-3f2a9c1d-bbbbbbbbbbbb.tar"]);

        Assert.True(run.Removed);
        Assert.EndsWith(": nothing to clean up on this host. 50.0 GB free after. On servers: removed 2 templates no app keeps "
            + "(Rack: gitberth-old-3f2a9c1d-cccccccccccc.tar, Rack: gitberth-shop-3f2a9c1d-bbbbbbbbbbbb.tar).", DiskText.Last(run, now));
        Assert.Equal("Cleaned up: 2 templates no app keeps removed on servers.", DiskText.Cleaned(run));
        Assert.Equal("Cleaned up Docker's disk: removed 2 templates on servers no app keeps. 50.0 GB free now.", DiskText.Audit(run, 7));
        // A run that removed none there says nothing of servers, as before.
        Assert.Equal("Today 04:12, by Gitberth: nothing to clean up. 50.0 GB free after.", DiskText.Last(run with { ServerTemplates = [] }, now).Replace(DiskText.When(now, now), "Today 04:12"));
    }

    // ---- Item 1 in the list and in its deploys: its badge, its tag, and a roll back by its digest ----

    private async Task<int> WebAsync(string runs)
    {
        if (_rig.Engines.Get("pve-1") is null) await _rig.AddServerAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var id = await _rig.AddAsync(new AppDefinition
        {
            Name = "Web", Slug = "web", Source = AppSource.Registry, ImageRef = "nginx:1.29", CurrentImage = runs, EngineId = "pve-1", UpdatePolicy = UpdatePolicy.Notify,
            Owner = "", Repo = "", ProtectedAgentKey = _rig.Protector.Protect(AgentStandIn.Key),
        });
        _rig.Proxmox.App(9002, "gb-web", notes: ProxmoxNotes.Write("Web, deployed by Gitberth.", runs,
            new Dictionary<string, string>(ServerNames.LabelsOf(new ServerAppRef(id, "web", install))), [(80, "tcp")]));
        return id;
    }

    [Fact]
    public async Task A_server_image_apps_row_has_its_update_badge_and_shows_the_tag_it_follows_after_a_roll_back()
    {
        var a = ImageKit.Digest('a');
        var id = await WebAsync("nginx@" + a);
        await _rig.AddAsync(new Deployment { AppId = id, Trigger = DeployTrigger.Rollback, Status = DeployStatus.Succeeded, ImageTag = "nginx@" + a, ImageId = ImageKit.Id('1'), ImageDigest = a });
        await _rig.AddAsync(new ImageCheck { Reference = "docker.io/library/nginx:1.29", RemoteDigest = ImageKit.Digest('b'), CheckedAt = DateTime.UtcNow });
        var engine = new ImageKit.Engine();
        var images = new Gitberth.Images.ImageService(engine, new Gitberth.Images.RegistryService(_rig.Db, _rig.Protector, engine), _rig.Options, new ImageKit.NoHttp(),
            NullLogger<Gitberth.Images.ImageService>.Instance, _rig.Db) { ReadDisk = () => ImageKit.Plenty };
        using var spare = new ImageKit.Db();
        _rig.Updates = new Gitberth.Images.UpdateService(new ImageKit.UpdateSteps(spare), images, _rig.Db, NullLogger<Gitberth.Images.UpdateService>.Instance);

        var row = (await _rig.Catalog.ListAsync("10.1.1.80")).Apps.Single(a => a.Key == "gb-web");

        Assert.Equal((true, "Update available: nginx:1.29 (bbbb…)"), (row.Update?.Available, row.Update?.Text));
        // Rolled back to an earlier digest, it's shown by the tag it follows, never a 70-character digest.
        Assert.Equal(("nginx:1.29", ImageOrigin.Registry), (row.Image, row.Origin));
        // The menu's list asks for no badge.
        Assert.Null((await _rig.Catalog.ListAsync("10.1.1.80", badges: false)).Apps.Single(a => a.Key == "gb-web").Update);
    }

    [Fact]
    public async Task A_roll_back_of_a_server_image_app_deploys_that_deploys_image_by_its_digest_whatever_its_tag_names_now()
    {
        var id = await WebAsync("nginx:1.29");
        var first = new Deployment { AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, ImageTag = "nginx:1.29", ImageId = ImageKit.Id('1'), ImageDigest = ImageKit.Digest('a') };
        await _rig.AddAsync(first);
        await _rig.AddAsync(new Deployment { AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, ImageTag = "nginx:1.29", ImageId = ImageKit.Id('2'), ImageDigest = ImageKit.Digest('b') });

        var queued = await _rig.Actions.RollbackAsync(id, first.Id);

        await using var db = _rig.Db.CreateDbContext();
        var dep = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == queued);
        Assert.Equal((DeployTrigger.Rollback, "nginx@" + ImageKit.Digest('a')), (dep.Trigger, dep.ImageTag));
    }
}
