using System.Net;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Engines;
using Gitberth.Services;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Nothing acts on another engine's containers (a Proxmox server's) but its owner's own Start, Stop or Restart on that
/// container, through its own engine: every way into this host's Docker by an app's key or name refuses another
/// engine's key (actions, removal, settings, the terminal, schedules), without a call to Docker; the owner's click acts
/// on the very container they saw, there and nowhere else (a container of the same name on this host stays as it is);
/// another engine's events are followed only to keep its list, and reach none of the home engine's listeners; and only
/// the files that show or read other engines' containers can reach them at all.
/// </summary>
public sealed class EngineSafetyTests
{
    private const string Lan = "10.1.1.80";

    // What this host's Docker was asked: by the Engine API and by the docker command.
    private static (int Requests, int Commands, int Writes) Asked(AppsRig rig) => (rig.Engine.Requests.Count, rig.Engine.Commands.Count, rig.Engine.Writes.Count);

    // The calls that changed something on the server: its tasks.
    private static List<string> Changes(ProxmoxStandIn server) => [.. server.CallsNow.Where(c => !c.StartsWith("GET ", StringComparison.Ordinal))];

    [Fact]
    public async Task This_hosts_actions_refuse_another_engines_key_without_a_word_to_docker()
    {
        using var rig = await EngineAppsTests.WithServerAsync();
        var asked = Asked(rig);
        const string Refused = "postgres runs on another engine: start, stop or restart it from its page.";

        Assert.Equal(Refused, await rig.Actions.StartAsync("pve-1~postgres"));
        Assert.Equal(Refused, await rig.Actions.StopAsync("pve-1~postgres"));
        Assert.Equal(Refused, await rig.Actions.RestartAsync("pve-1~postgres"));
        var removed = await rig.Actions.RemoveAsync("pve-1~postgres", new RemoveOptions(Volumes: true, Image: true));
        Assert.Equal((false, Refused), (removed.Ok, removed.Message));
        Assert.Equal([Refused], await rig.Actions.RemoveWarningsAsync("pve-1~postgres", new RemoveOptions(false, false)));
        // Even a key that names no engine, so long as it has a "~": no container of this host's has one.
        Assert.Equal("~x runs on another engine: start, stop or restart it from its page.", await rig.Actions.StopAsync("~x"));
        Assert.Null(AppActions.OtherEngine("postgres"));

        Assert.Equal(asked, Asked(rig));
        Assert.Empty(Changes(rig.Proxmox));
    }

    [Fact]
    public async Task The_owners_click_acts_on_that_container_through_its_own_engine_and_nowhere_else()
    {
        using var rig = await EngineAppsTests.WithServerAsync();
        var audit = new AuditLog();
        var actions = new EngineContainerActions(rig.Engines, audit, NullLogger<EngineContainerActions>.Instance);
        var list = await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true);
        var theirs = list.Apps.Single(a => a.Key == "pve-1~postgres");
        var cache = list.Apps.Single(a => a.Key == "pve-1~cache");
        var asked = Asked(rig);
        var postgres = Network.ContainerPorts.Str(rig.Engine.Inspect("postgres")["State"], "Status");

        // Stop: asked to shut down, as Proxmox's own Shutdown asks, and never stopped at once: Gitberth waits for it (up to 10
        // minutes), and one that doesn't end by then is said, not killed.
        Assert.Null(await actions.RunAsync(theirs, ContainerAction.Stop));
        var stop = Assert.Single(Changes(rig.Proxmox));
        Assert.Equal("POST nodes/pve/lxc/102/status/shutdown", stop);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "600", ["forceStop"] = "0" }, rig.Proxmox.Forms.Single(f => f.Call == stop).Form);
        Assert.Equal("stopped", rig.Proxmox.Guests[102].Status);
        // This host's own postgres: not a word.
        Assert.Equal(asked, Asked(rig));
        Assert.Equal(postgres, Network.ContainerPorts.Str(rig.Engine.Inspect("postgres")["State"], "Status"));

        // Start, the server's own task for that container; restart, the same clean stop and then a start (Proxmox's own
        // reboot would stop it at once once its wait is over).
        Assert.Null(await actions.RunAsync(cache, ContainerAction.Start));
        Assert.Equal("POST nodes/pve/lxc/103/status/start", Changes(rig.Proxmox)[^1]);
        var running = (await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true)).Apps.Single(a => a.Key == "pve-1~cache");
        asked = Asked(rig);
        var before = Changes(rig.Proxmox).Count;
        Assert.Null(await actions.RunAsync(running, ContainerAction.Restart));
        Assert.Equal(["POST nodes/pve/lxc/103/status/shutdown", "POST nodes/pve/lxc/103/status/start"], Changes(rig.Proxmox)[before..]);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "600", ["forceStop"] = "0" },
            rig.Proxmox.Forms.Last(f => f.Call == "POST nodes/pve/lxc/103/status/shutdown").Form);
        Assert.Equal("running", rig.Proxmox.Guests[103].Status);
        Assert.Equal(asked, Asked(rig));

        // Each is in the audit log, by its name and its server, never its key.
        var entries = audit.Entries;
        Assert.Contains(entries, e => e is { Action: "app.stopped", Summary: "Stopped postgres on Rack.", AppName: "postgres", Target: "Rack" });
        Assert.Contains(entries, e => e is { Action: "app.started", Summary: "Started cache on Rack." });
        Assert.Contains(entries, e => e is { Action: "app.restarted", Summary: "Restarted cache on Rack." });
        Assert.DoesNotContain(entries, e => (e.Summary + e.AppName + e.Container + e.Target).Contains('~'));
    }

    [Fact]
    public async Task A_click_acts_only_on_the_container_the_owner_saw_on_a_server_that_is_still_there()
    {
        using var rig = await EngineAppsTests.WithServerAsync();
        var audit = new AuditLog();
        var actions = new EngineContainerActions(rig.Engines, audit);
        var theirs = (await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true)).Apps.Single(a => a.Key == "pve-1~postgres");

        // Made again under the same number meanwhile (another container): nothing is touched.
        var replaced = theirs with { ContainerId = new string('a', 64) };
        Assert.Equal("postgres isn't on Rack as it was: open its page again.", await actions.RunAsync(replaced, ContainerAction.Stop));
        // Gone from its list since: nothing to act on.
        Assert.Equal("postgres isn't on Rack any more.", await actions.RunAsync(theirs with { ContainerId = null }, ContainerAction.Stop));
        // Not another engine's, or only half one's: refused.
        var home = (await rig.Catalog.ListAsync(Lan)).Apps.Single(a => a.Key == "postgres");
        Assert.Equal("postgres isn't on another engine.", await actions.RunAsync(home, ContainerAction.Stop));
        Assert.Equal("postgres isn't on another engine.", await actions.RunAsync(theirs with { Key = "pve-2~postgres" }, ContainerAction.Stop));
        Assert.Equal("Gitberth only starts, stops and restarts containers on Rack.", await actions.RunAsync(theirs, ContainerAction.Remove));
        // A server removed in Settings since the page was read.
        Assert.Equal("Rack isn't in Settings › Engines any more.", await actions.RunAsync(theirs with { Engine = theirs.Engine! with { Id = "pve-2" }, Key = "pve-2~postgres" }, ContainerAction.Stop));
        // The engine's own failure, in its words: a stop that didn't end in time is said, and the container left running.
        rig.Proxmox.TaskExit = "container did not stop";
        var failed = await actions.RunAsync(theirs, ContainerAction.Stop);
        Assert.Contains("container did not stop", failed);
        Assert.Contains(audit.Entries, e => e is { Action: "app.stopped", Outcome: AuditOutcome.Failed } && e.Summary.StartsWith("Couldn't stop postgres on Rack: ", StringComparison.Ordinal));
        // A restart whose stop didn't end: said, and nothing is started over it.
        Assert.Contains("container did not stop", await actions.RunAsync(theirs, ContainerAction.Restart));
        Assert.Contains(audit.Entries, e => e is { Action: "app.restarted", Outcome: AuditOutcome.Failed } && e.Summary.StartsWith("Couldn't restart postgres on Rack: ", StringComparison.Ordinal));

        // Only the stops that failed went to the server, neither of them forced; this host's Docker was never asked.
        Assert.Equal(["POST nodes/pve/lxc/102/status/shutdown", "POST nodes/pve/lxc/102/status/shutdown"], Changes(rig.Proxmox));
        Assert.All(rig.Proxmox.Forms, f => Assert.Equal("0", f.Form["forceStop"]));
        Assert.Equal("running", rig.Proxmox.Guests[102].Status);
        Assert.Empty(rig.Engine.Writes);
    }

    [Fact]
    public async Task No_schedule_settings_change_or_terminal_ever_reaches_another_engines_container()
    {
        using var rig = await EngineAppsTests.WithServerAsync();
        // A schedule for it written by hand (Settings refuses one): the scheduler passes it over, asking Docker nothing.
        await rig.Settings.SetAsync(SettingKeys.RestartSchedules, "{\"pve-1~postgres\":60}");
        await rig.Restarts.LoadAsync();
        Assert.Equal(60, rig.Restarts.All["pve-1~postgres"]);
        var scheduler = new RestartScheduler(rig.Db, rig.Home, rig.Restarts, rig.Actions, rig.AppLocks, NullLogger<RestartScheduler>.Instance, rig.ContainerLocks);
        var asked = Asked(rig);

        Assert.Empty(await scheduler.TickAsync(DateTime.UtcNow.AddDays(30)));
        Assert.Equal(asked, Asked(rig));

        // The terminal (its tab is never offered there): no app by that key.
        var terminals = new Gitberth.Workbench.TerminalSessions(rig.Engines, rig.Catalog, new Gitberth.Workbench.WorkbenchTickets(), rig.Activity,
            NullLogger<Gitberth.Workbench.TerminalSessions>.Instance);
        var ticket = await terminals.IssueAsync("pve-1~postgres", null, root: false, 80, 24, "admin");
        Assert.Null(ticket.Ticket);
        Assert.Equal(asked, Asked(rig));
        Assert.False(Gitberth.Workbench.TerminalSessions.Offered((await rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true)).Apps.Single(a => a.Key == "pve-1~shop")));
        Assert.DoesNotContain(rig.Engine.Requests, r => r.Contains('~'));
        Assert.Empty(rig.Engine.Commands);
        Assert.Empty(Changes(rig.Proxmox));
    }

    [Fact]
    public async Task Settings_and_the_agents_never_see_another_engines_containers()
    {
        await using var page = new PageRig();
        page.Rig.Proxmox.App(101, "shop", notes: EngineAppsTests.ShopNotes);
        await page.Rig.AddServerAsync();
        var settings = page.Services.GetRequiredService<AppSettingsService>();
        var asked = Asked(page.Rig);

        Assert.Null(await settings.LoadAsync("pve-1~shop"));
        var plan = await settings.PlanAsync("pve-1~shop", new SettingsEdit(null, new ContainerSettings(), new ContainerSettings { Image = "nginx:1" }, new AppOptions(), new AppOptions()));
        Assert.Equal("There's no app called pve-1~shop.", plan.Blocked);
        var applied = await settings.ApplyAsync(plan with { Blocked = null, Lines = [new SettingLine(SettingField.Image, "Image", "a", "b", ApplyKind.Recreate)] });
        Assert.False(applied.Ok);
        Assert.Equal(asked, Asked(page.Rig));

        // The agents' tools find apps through the catalogue's own lists: this host's alone, by key or by name.
        var context = page.Services.GetRequiredService<Gitberth.Agents.AgentContext>();
        await Assert.ThrowsAnyAsync<Exception>(() => context.AppAsync("pve-1~shop"));
        await Assert.ThrowsAnyAsync<Exception>(() => context.KeyAsync("shop"));
        Assert.Empty(Changes(page.Rig.Proxmox));
    }

    [Fact]
    public async Task A_servers_events_are_followed_to_keep_its_list_and_reach_nothing_of_this_hosts()
    {
        var server = new ProxmoxStandIn();
        server.App(101, "shop");
        using var engine = server.Engine();
        var engines = new EngineSet(TestEngines.Docker().Home, engine);
        var follower = new EngineFollower(engines, NullLogger<EngineFollower>.Instance) { Backoff = TimeSpan.FromMilliseconds(10), BackoffMax = TimeSpan.FromMilliseconds(40) };
        await follower.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAsync(() => engine.Containers.Following, "the server's events to be followed");
            Assert.Equal(["pve-1"], follower.Following);

            // A change on the server itself: what's kept of its list is stale at once.
            var mark = engine.Containers.Mark;
            server.Guests[101].Status = "stopped";
            await Eventually.UntilAsync(() => engine.Containers.Mark != mark, "the change to be heard");
            // Removed in Settings: let go of.
            engines.Set();
            await Eventually.UntilAsync(() => !engine.Containers.Following && follower.Following.Count == 0, "the server to be let go of");
        }
        finally
        {
            await follower.StopAsync(CancellationToken.None);
        }
        Ended(follower);
        // Its events changed nothing on it.
        Assert.DoesNotContain(server.CallsNow, c => !c.StartsWith("GET ", StringComparison.Ordinal));
    }

    // The follower ended as it should at Gitberth's stop: nothing it did failed (a failure of its own would have stopped Gitberth).
    private static void Ended(EngineFollower follower) =>
        Assert.True(follower.ExecuteTask is { IsCompletedSuccessfully: true }, follower.ExecuteTask?.Exception?.ToString() ?? "it didn't end");

    [Fact]
    public async Task A_server_whose_events_fail_is_tried_again_quietly_and_followed_once_it_answers()
    {
        var server = new ProxmoxStandIn();
        server.App(101, "shop");
        var refusing = true;
        server.Answer = (_, call) => refusing && call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.Unauthorized, "authentication failure")
            : null;
        using var engine = server.Engine();
        var engines = new EngineSet(TestEngines.Docker().Home, engine);
        var log = new ListLogger<EngineFollower>();
        // BackoffMax is also how long a stream must have run for its failure to be a new one (said again): far longer than a
        // refused call takes, even on a busy machine, so every try here is the same failure. The tries still start 5 ms apart.
        var follower = new EngineFollower(engines, log) { Backoff = TimeSpan.FromMilliseconds(5), BackoffMax = TimeSpan.FromSeconds(5) };
        await follower.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAsync(() => server.CallsNow.Count(c => c.StartsWith("GET cluster/resources", StringComparison.Ordinal)) >= 4, "a few tries");
            Assert.False(engine.Containers.Following);
            // Said once, then quietly.
            Assert.Single(log.Lines, l => l.Level == LogLevel.Warning);
            Assert.StartsWith("Following the events of Rack stopped (", log.Lines.Single(l => l.Level == LogLevel.Warning).Text);

            refusing = false;
            await Eventually.UntilAsync(() => engine.Containers.Following, "the server's events to be followed once it answers");
            // A server changed in Settings (the registry makes it a new engine): followed afresh.
            using var again = server.Engine();
            engines.Set(again);
            await Eventually.UntilAsync(() => again.Containers.Following && !engine.Containers.Following, "the changed server to be followed afresh");
        }
        finally
        {
            await follower.StopAsync(CancellationToken.None);
        }
        Assert.False(engine.Containers.Following);
        Ended(follower);
    }

    [Fact]
    public async Task A_disposed_engine_is_let_go_of_without_a_word()
    {
        var server = new ProxmoxStandIn();
        server.App(101, "shop");
        var engine = server.Engine();
        var engines = new EngineSet(TestEngines.Docker().Home, engine);
        var log = new ListLogger<EngineFollower>();
        var follower = new EngineFollower(engines, log) { Backoff = TimeSpan.FromMilliseconds(5) };
        await follower.StartAsync(CancellationToken.None);
        await Eventually.UntilAsync(() => engine.Containers.Following, "the server's events to be followed");
        // The registry disposes a server's engine before it says the engines changed.
        engine.Dispose();
        await Eventually.UntilAsync(() => !engine.Containers.Following, "the follower to stop");
        // Its following has ended by itself well before Gitberth stops.
        await Task.Delay(200);
        await follower.StopAsync(CancellationToken.None);
        Assert.DoesNotContain(log.Lines, l => l.Level >= LogLevel.Warning);
        Ended(follower);
    }

    [Fact]
    public async Task A_server_whose_following_ended_by_itself_is_followed_afresh_once_its_change_is_heard()
    {
        var server = new ProxmoxStandIn();
        server.App(101, "shop");
        var engine = server.Engine();
        using var edited = server.Engine();
        using var added = server.Engine(id: "pve-2");
        var engines = new EngineSet(TestEngines.Docker().Home, engine);
        var follower = new EngineFollower(engines, NullLogger<EngineFollower>.Instance) { Backoff = TimeSpan.FromMilliseconds(5) };
        await follower.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAsync(() => engine.Containers.Following, "the server's events to be followed");
            // Its server edited in Settings: the registry disposes its engine before it says the engines changed, so its
            // following can end by itself (between two of its calls) before the follower hears of the change.
            engine.Dispose();
            await Eventually.UntilAsync(() => !engine.Containers.Following, "its following to end by itself");
            await Task.Delay(200);
            engines.Set(edited);
            await Eventually.UntilAsync(() => edited.Containers.Following || follower.ExecuteTask!.IsCompleted, "the edited server to be followed");
            // The follower goes on: it follows the edited server, and one added next.
            Assert.False(follower.ExecuteTask!.IsCompleted, follower.ExecuteTask.Exception?.ToString());
            Assert.Equal(["pve-1"], follower.Following);
            engines.Set(edited, added);
            await Eventually.UntilAsync(() => added.Containers.Following, "the added server to be followed");
        }
        finally
        {
            await follower.StopAsync(CancellationToken.None);
        }
        Ended(follower);
    }

    [Fact]
    public async Task A_click_without_the_engines_own_actions_or_for_anything_but_power_is_refused_and_a_broken_one_said()
    {
        await using var page = new PageRig();
        page.Rig.Proxmox.App(101, "shop");
        await page.Rig.AddServerAsync();
        var shop = (await page.Rig.Catalog.ListAsync(Lan, badges: false, otherEngines: true)).Apps.Single(a => a.Key == "pve-1~shop");
        var dialogs = page.Services.GetRequiredService<MudBlazor.IDialogService>();

        // Without another engine's own actions (a page that has none), nothing is done, and it says why.
        Assert.False(await Gitberth.Components.Apps.AppCommands.RunAsync(shop, ContainerAction.Restart, page.Rig.Actions, page.Rig.Containers, dialogs, page.Snackbar));
        Assert.Equal((MudBlazor.Severity.Warning, "shop runs on Rack: Gitberth only starts, stops and restarts it from its page."), page.Said[^1]);
        // Removing isn't one of them.
        var actions = new EngineContainerActions(page.Rig.Engines);
        Assert.False(await Gitberth.Components.Apps.AppCommands.RunAsync(shop, ContainerAction.Remove, page.Rig.Actions, page.Rig.Containers, dialogs, page.Snackbar, actions));
        Assert.Equal(MudBlazor.Severity.Warning, page.Said[^1].Severity);
        // An engine whose registry breaks: said, nothing done.
        var broken = new EngineContainerActions(new BrokenEngines(page.Rig.Engines.Home));
        Assert.False(await Gitberth.Components.Apps.AppCommands.RunAsync(shop, ContainerAction.Restart, page.Rig.Actions, page.Rig.Containers, dialogs, page.Snackbar, broken));
        Assert.Equal((MudBlazor.Severity.Error, "The engines can't be read."), page.Said[^1]);
        // A key that names this host's engine is no other engine's.
        var home = shop with { Key = "home~shop", Engine = shop.Engine! with { Id = "home" } };
        Assert.Equal("Rack isn't in Settings › Engines any more.", await actions.RunAsync(home, ContainerAction.Stop));
        Assert.Empty(Changes(page.Rig.Proxmox));
        Assert.Empty(page.Rig.Engine.Writes);
    }

    /// <summary>Engines whose registry can't be read: every lookup fails.</summary>
    private sealed class BrokenEngines(HomeEngine home) : IEngines
    {
        public HomeEngine Home => home;
        public IReadOnlyList<IEngine> All => [home];
        public IEngine? Get(string id) => throw new InvalidOperationException("The engines can't be read.");
        public IEngine For(AppDefinition app) => home;
        public event Action? Changed { add { } remove { } }
    }

    // ---- Only what shows or reads other engines' containers can reach them ----

    [Fact]
    public void Only_the_screens_the_catalogue_the_stats_and_the_owners_own_click_reach_another_engine()
    {
        var src = Path.Combine(HelpTests.RepoRoot, "src", "Gitberth");
        var files = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Select(f => (Path: f, Relative: Path.GetRelativePath(src, f).Replace('\\', '/')))
            .Where(f => !f.Relative.Split('/').Any(part => part is "bin" or "obj") && !f.Relative.StartsWith("Engines/", StringComparison.Ordinal))
            .ToList();
        // What a file says in code: its comments (docs among them) left out.
        static string Code(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"//[^\n]*|/\*[\s\S]*?\*/|@\*[\s\S]*?\*@", "");
        List<string> Using(string pattern) =>
            [.. files.Where(f => System.Text.RegularExpressions.Regex.IsMatch(Code(File.ReadAllText(f.Path)), pattern)).Select(f => f.Relative).Order(StringComparer.Ordinal)];

        // The engines themselves (IEngines, IEngine): the catalogue and the stats read other engines; the app page names one
        // that's gone; Settings › Engines lists them; the owner's click acts there. What only ever works on this host takes the
        // home engine itself (HomeEngine: the builds, the helpers, the edge, the backups...), and Program.cs registers them. A
        // deploy reaches the server its app is on (DeployPipeline.Server), and ServerApps is the one way to Gitberth's own
        // apps on servers. The logs that last, the live log, the agents' read of an app's logs, the terminal and the files
        // reach a container through its own engine, and only one that engine says has Gitberth's agent (IEngine.CanForAsync:
        // the owner's own containers there have none). New app's Runs on (its form, the Git and upload forms, the page) and
        // AppService's check of a new app's server read only the servers' names and what they can do, to offer one: none of
        // them reaches a container. Gitberth's own apps on servers are watched (M6a2): the look at their health asks each one's
        // agent, by its container in its server's list (Keeper/ServerHealth); the alerts read their readings by that container's
        // ID and their server's own CPUs and memory; the disk clean-up lists only this install's templates on each server. The
        // automatic updates ask an app's own server whether it answers (its CPUs and memory, as the alerts read them) before
        // they queue its deploy, and reach no container there. Nothing else that runs by itself is among them: not the
        // keep-running check, the schedules, the update checks, AppSync, domains, the tunnel, the edge, backups or the address book.
        // A move to a server (M6e1) acts on this host's home engine for the app's own container there, and names the servers
        // it can go to; it reaches the server only through ServerApps and a deploy. A move from a server (M6e2) names where it
        // comes from and goes, and reaches both only through ServerApps and a deploy.
        Assert.Equal(
        [
            "Agents/Tools/AppReadTools.cs", "Apps/AppCatalog.cs", "Apps/EngineContainerActions.cs", "Components/Apps/AppFilesTab.razor",
            "Components/NewApp/ConfigureForm.razor", "Components/NewApp/GitSource.razor", "Components/NewApp/NewAppPage.razor", "Components/NewApp/RunsOnField.razor",
            "Components/NewApp/UploadSource.razor", "Components/Pages/AppPage.razor",
            "Components/Shared/ContainerLogs.razor", "Components/Shared/EnginesSection.razor", "Deploy/DeployPipeline.Server.cs", "Deploy/DeployPipeline.cs",
            "Deploy/ServerApps.cs", "Deploy/ServerMove.From.cs", "Deploy/ServerMove.cs", "Disk/ServerTemplates.cs", "Health/ContainerStatsCollector.cs", "Health/ResourceAlerts.cs", "Images/UpdateWatcher.cs",
            "Keeper/ServerHealth.cs", "Logs/LogCollector.cs", "Program.cs", "Services/AppService.cs",
            "Workbench/AppFiles.cs", "Workbench/TerminalSessions.cs",
        ], Using(@"\bIEngines?\b"));
        // Gitberth's own apps on servers, through ServerApps alone (each by its row, its containers there by the labels
        // Gitberth gave them, never a server's other containers): their deploys, the keep-running check's look and start,
        // their deletion, where they're reached (the domains and the edge, the down page, the address book, uptime), the
        // catalogue's own pick of each one's container among its server's, their Settings' look at that container's
        // volumes (what a change there would leave behind), and what they run on a schedule (M6a1: their scheduled commands
        // in their running container, their vercel.json jobs at their own address, their scheduled restarts there), and (M6a2)
        // their health, read from their agents, the restarts of the unhealthy ones there, and their templates in the clean-up;
        // (M6b) their databases there (Settings › Databases), containers of their own by the app's labels and a database's:
        // where each is, whether it runs, and its removal with the database or the app; (M6c) their previews on the Previews
        // tab: whether each runs there and its address, from its server's kept list, by its own labels; (M6d1) their data in
        // a backup: a save reads it through their containers' agents there, and a restore hands it to their deploy there;
        // (M6e1) an app moved from this host: its deploy there, its data handed to it, what a cut-short move left removed first,
        // and what it made removed when the move fails; (M6e2) an app moved from its server: its data read there through its
        // agents, stopped there and started again when the move fails, removed from there once it works elsewhere, and what
        // a move a restart cut short left there removed at Gitberth's start.
        Assert.Equal(
        [
            "Apps/AppCatalog.cs", "Apps/AppSettingsService.cs", "Backup/BackupService.cs", "Backup/RestoreService.cs", "Databases/DatabaseService.cs", "Deploy/CommandJobs.cs", "Deploy/CronScheduler.cs", "Deploy/DeployPipeline.cs", "Deploy/ServerApps.cs", "Deploy/ServerMove.From.cs", "Deploy/ServerMove.cs",
            "Disk/ServerTemplates.cs", "Domains/DomainService.cs", "Domains/DownWatcher.cs", "Keeper/AppKeeper.cs", "Keeper/ServerHealth.cs",
            "Keeper/UnhealthyRestarts.cs", "Network/AddressBook.cs", "Previews/PreviewService.Environments.cs", "Previews/PreviewService.cs", "Program.cs", "Services/AppActions.cs",
            "Services/RestartScheduler.cs", "Uptime/UptimeMonitor.cs",
        ], Using(@"\bServerApps\b").Where(f => !f.StartsWith("Data/Migrations/", StringComparison.Ordinal)));
        // The owner's own Start, Stop and Restart: only AppCommands, from the Apps list's rows and the app's page.
        Assert.Equal(["Apps/EngineContainerActions.cs", "Components/Apps/AppCommands.cs", "Components/Pages/AppPage.razor", "Components/Pages/Apps.razor", "Program.cs"],
            Using(@"\bEngineContainerActions\b"));
        // The catalogue's lists with other engines' containers: the screens that show them (the dashboard too, M6a2), and nothing else.
        Assert.Equal(["Components/Layout/NavMenu.razor", "Components/Layout/TopSearch.razor", "Components/Pages/AppPage.razor", "Components/Pages/Apps.razor",
                "Components/Pages/Home.razor"],
            Using(@"otherEngines:\s*true"));
        // Other engines' readings: what shows them, the stats that make them, and the alerts, which take only those of Gitberth's
        // own apps there, by their containers' IDs (M6a2). The host's figures and the agents' tools look at this host's containers
        // alone (HealthSnapshot.Containers).
        Assert.Equal(["Components/Pages/Health.razor", "Components/Shared/EnginesSection.razor", "Health/ContainerStatsCollector.cs", "Health/ResourceAlerts.cs"],
            Using(@"\b(?:snapshot|Current|Snapshot)\.Engines\b"));
    }

    /// <summary>A logger that keeps what it's told.</summary>
    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public IReadOnlyList<(LogLevel Level, string Text)> Lines
        {
            get
            {
                lock (_lines) return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
        }
    }
}
