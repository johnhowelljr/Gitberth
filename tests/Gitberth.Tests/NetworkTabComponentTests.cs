using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Docker;
using Gitberth.Network;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// An app's Network tab doing what its parts ask: the diagram's Publish on LAN, Join and Turn on, Connect's publish, the
/// Ports card's Review and apply (through the change dialog, the change then followed to its end), Save, Discard, a Git
/// app's Save for next deploy, a host-network container's noted ports, and what it says when its notes, Docker or the
/// database fail it. CT 101's containers: postgres stopped with 5432 unpublished, sample-index on Docker's default bridge.
/// </summary>
public sealed class NetworkTabComponentTests
{
    [Fact]
    public async Task A_database_published_on_the_lan_from_connect_is_reviewed_and_the_change_is_followed_to_its_end()
    {
        await using var page = new PageRig();
        // Docker takes its time over the change: held until the test lets it go, then refused (the tests never change a container).
        var docker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/create", StringComparison.Ordinal) || path.EndsWith("/rename", StringComparison.Ordinal)
            || path.EndsWith("/stop", StringComparison.Ordinal) ? docker.Task : Task.CompletedTask;
        var (cut, changed) = await ShownAsync(page, "postgres");
        cut.WaitForAssertion(() => Assert.StartsWith("Not published: containers on its networks reach it by name.", Note(cut)), Wait);

        // Connect, then its Publish on LAN: 5432 goes on the LAN, and the change is reviewed; cancelled, nothing changes.
        var connect = PageRig.Button(cut, "Connect").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog .mud-tab")), Wait);
        await page.Layer.FindAll(".mud-dialog .mud-tab").Single(t => PageRig.Text(t) == "LAN").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog button").Where(b => PageRig.Text(b) == "Publish on LAN")), Wait);
        await page.Layer.FindAll(".mud-dialog button").Single(b => PageRig.Text(b) == "Publish on LAN").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-cdlg")), Wait);
        await DialogButton(page, "Cancel").PressAsync();
        await connect.WaitAsync(Wait);
        Assert.Equal(0, changed());
        Assert.Contains("1 unsaved change", PageRig.Text(cut.Find(".gb-applybar")));

        // The diagram's Publish on LAN finds nothing left to publish in the draft.
        await PageRig.Button(cut, "Publish on LAN").PressAsync();
        Assert.Equal((Severity.Info, "Every port is on the LAN already."), page.Said[^1]);

        // Reviewed again and applied: the change runs, the dialog is closed while it does, and the tab follows it.
        var apply = PageRig.Button(cut.Find(".gb-applybar"), "Review and apply").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-cdlg")), Wait);
        await page.Layer.FindAll(".gb-cdlg-foot button").Last().PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-cdlg-foot button").Where(b => PageRig.Text(b) == "Close")), Wait);
        await DialogButton(page, "Close").PressAsync();
        await apply.WaitAsync(Wait);
        Assert.Equal(1, changed());
        Assert.Empty(cut.FindAll(".gb-applybar"));

        // Docker answers: the change ends, and the page reads the app again.
        docker.SetResult();
        cut.WaitForAssertion(() => Assert.Equal(2, changed()), Wait);
    }

    [Fact]
    public async Task A_container_on_the_default_bridge_joins_the_shared_network_and_its_ports_are_saved_or_discarded()
    {
        await using var page = new PageRig();
        var (cut, changed) = await ShownAsync(page, "sample-index");
        // Once Gitberth knows it may recreate it, its ports can change.
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button").Where(b => PageRig.Text(b) is "Join gitberth" or "Add port")), Wait);
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("button").Count(b => PageRig.Text(b) is "Join gitberth" or "Add port")), Wait);

        // Its own LAN address isn't set up on this host: Settings is where that starts.
        await PageRig.Button(cut, "Set up in Settings").PressAsync();
        Assert.EndsWith("/settings#own-lan", page.Nav.Uri);

        // Join: refused by Docker, then failing in a way nothing expects, then done.
        await PageRig.Button(cut, "Join gitberth").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/connect", StringComparison.Ordinal) ? throw new InvalidOperationException("The engine's socket was closed.") : Task.CompletedTask;
        await PageRig.Button(cut, "Join gitberth").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        page.Rig.Engine.BeforeRequest = null;
        page.Rig.Engine.Joins = true;
        await PageRig.Button(cut, "Join gitberth").PressAsync();
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        Assert.Equal(1, changed());

        // A host port changed, then discarded.
        await cut.Find("input[aria-label='Host port for 80/tcp']").TypeAsync("9101");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-applybar")), Wait);
        await PageRig.Button(cut.Find(".gb-applybar"), "Discard").PressAsync();
        Assert.Empty(cut.FindAll(".gb-applybar"));

        // The web marker taken off 80, which Gitberth only worked out (it keeps nothing for sample-index): nothing to save.
        await cut.Find("button[aria-label='Web port: 80/tcp']").ClickAsync(new MouseEventArgs());
        await PageRig.Button(cut.Find(".gb-applybar"), "Save").PressAsync();
        Assert.Equal((Severity.Error, "There's nothing to apply."), page.Said[^1]);
        await PageRig.Button(cut.Find(".gb-applybar"), "Discard").PressAsync();

        // A port it listens on that Docker doesn't publish, noted: saved at once, nothing restarts.
        await PageRig.Button(cut, "Add port").PressAsync();
        await cut.Find("input[aria-label='Container port, row 2']").ChangeToAsync("9000");
        await Access(cut, "9000/tcp", "Internal");
        await PageRig.Button(cut.Find(".gb-applybar"), "Save").PressAsync();
        Assert.Equal((Severity.Success, "Saved. Nothing restarted."), page.Said[^1]);
        Assert.Equal(2, changed());
        // The page reads it again; another, which the database won't keep: said.
        cut.Render(p => p.Add(x => x.App, View(page, "sample-index")));
        await RefuseWritesAsync(page, "ContainerPortNotes");
        await PageRig.Button(cut, "Add port").PressAsync();
        await cut.Find("input[aria-label='Container port, row 2']").ChangeToAsync("9001");
        await Access(cut, "9001/tcp", "Internal");
        await PageRig.Button(cut.Find(".gb-applybar"), "Save").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal(2, changed());
    }

    [Fact]
    public async Task A_change_that_wont_do_is_said_before_anything_changes()
    {
        await using var page = new PageRig();
        var (cut, changed) = await ShownAsync(page, "postgres");
        cut.WaitForAssertion(() => Assert.StartsWith("Not published", Note(cut)), Wait);

        // A port with no number, then Publish on LAN while Docker can't say which host port is free: what's wrong is
        // said, and the table marks it until it's fixed.
        await PageRig.Button(cut, "Add port").PressAsync();
        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Connection refused");
        await PageRig.Button(cut, "Publish on LAN").PressAsync();
        page.Rig.Engine.BeforeRequest = null;
        Assert.True(page.Said[^1].Severity == Severity.Warning, page.Said[^1].Text);
        Assert.NotEmpty(cut.FindAll(".gb-pproblem"));
        await cut.Find("input[aria-label='Container port, row 2']").ChangeToAsync("6432");
        await cut.Find("input[aria-label='Host port for 5432/tcp']").TypeAsync("15432");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-pproblem")), Wait);

        // Docker can't be read for the plan: what the plan found is said. The apps can't be read: nothing changed, and why.
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/json", StringComparison.Ordinal) ? throw new HttpRequestException("Connection refused") : Task.CompletedTask;
        await PageRig.Button(cut.Find(".gb-applybar"), "Review and apply").PressAsync();
        Assert.Equal((Severity.Warning, "There's no app called postgres."), page.Said[^1]);
        page.Rig.Engine.BeforeRequest = null;
        await LoseAsync(page, "Apps");
        await PageRig.Button(cut.Find(".gb-applybar"), "Review and apply").PressAsync();
        Assert.True(page.Said[^1].Text.StartsWith("Nothing changed: ", StringComparison.Ordinal), page.Said[^1].Text);
        Assert.Equal(0, changed());
    }

    [Fact]
    public async Task A_git_apps_ports_are_saved_for_its_next_deploy_or_applied_and_its_web_marker_saved()
    {
        await using var page = new PageRig();
        // orb: deployed and running, its 80 on the LAN: moved to the host only, kept for the next deploy.
        var (orb, changed) = await ShownAsync(page, "gb-orb");
        await orb.Find("[aria-label='Access for 80/tcp']").QuerySelectorAll(".gb-seg-btn").Single(b => PageRig.Text(b) == "Host only").PressAsync();
        orb.WaitForAssertion(() => Assert.NotEmpty(orb.FindAll(".gb-applybar")), Wait);
        await PageRig.Button(orb.Find(".gb-applybar"), "Save for next deploy").PressAsync();
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        Assert.Equal(1, changed());

        // Read again: its web marker moved, saved without a build.
        orb.Render(p => p.Add(x => x.App, View(page, "gb-orb")));
        await orb.Find("button[aria-label='Web port: 80/tcp']").ClickAsync(new MouseEventArgs());
        await PageRig.Button(orb.Find(".gb-applybar"), "Save").PressAsync();
        Assert.Equal(2, changed());

        // A Git app never deployed: Apply keeps its ports for its first deploy.
        await page.Rig.AddAsync(new Gitberth.Data.AppDefinition { Name = "shop", Slug = "shop", Owner = "acme", Repo = "shop" });
        var (shop, saved) = await ShownAsync(page, "gb-shop");
        await PageRig.Button(shop, "Add a port").PressAsync();
        await shop.Find("input[aria-label='Container port, row 1']").ChangeToAsync("3000");
        shop.WaitForAssertion(() => Assert.NotEmpty(shop.FindAll(".gb-applybar")), Wait);
        await PageRig.Button(shop.Find(".gb-applybar"), "Apply").PressAsync();
        Assert.Equal(1, saved());

        // orb read again, changed again, and the database won't keep its ports: nothing changed, and why.
        orb.Render(p => p.Add(x => x.App, View(page, "gb-orb")));
        await Access(orb, "80/tcp", "Internal");
        await RefuseWritesAsync(page, "Ports");
        await RefuseWritesAsync(page, "Apps");
        await PageRig.Button(orb.Find(".gb-applybar"), "Save for next deploy").PressAsync();
        Assert.True(page.Said[^1].Severity == Severity.Error && page.Said[^1].Text.StartsWith("Nothing changed: ", StringComparison.Ordinal), page.Said[^1].Text);
        Assert.Equal(2, changed());
    }

    [Fact]
    public async Task What_the_tab_says_when_docker_fails_it_and_a_container_with_more_ports_than_the_diagram_draws()
    {
        await using var page = new PageRig();
        // The host's sockets can't be read (the helper's image can't even be found): its LAN ports are on every address.
        page.Services.AddSingleton(new HostScanner(TestEngines.Home(cli: new DockerCli(page.Rig.Options) { Runner = (_, _, _) => throw new InvalidOperationException("Cannot connect to the Docker daemon.") }),
            page.Rig.Options, NullLogger<HostScanner>.Instance) { InContainer = true });
        // Docker can't say what the image exposes, nor list the containers to work out whether it may recreate postgres:
        // its ports stay read-only, as Docker has them.
        var view = View(page, "postgres");
        page.Rig.Engine.BeforeRequest = path => path.Contains("/images/", StringComparison.Ordinal) || path.EndsWith("/containers/json", StringComparison.Ordinal)
            ? throw new HttpRequestException("Connection refused") : Task.CompletedTask;
        var (cut, _) = await ShownAsync(page, "postgres", view);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-prow")), Wait);
        Assert.Empty(cut.FindAll("button").Where(b => PageRig.Text(b) == "Add port"));
        Assert.Empty(cut.FindAll(".gb-card-sub").Where(s => PageRig.Text(s).StartsWith("Exposed by the image", StringComparison.Ordinal)));
        page.Rig.Engine.BeforeRequest = null;

        // Five ports: the diagram draws three and counts the rest.
        page.Rig.Engine.AddLike("sample-index", "multi");
        page.Rig.Engine.Inspect("multi")["Config"]!["ExposedPorts"] = new JsonObject
        {
            ["80/tcp"] = new JsonObject(), ["443/tcp"] = new JsonObject(), ["8080/tcp"] = new JsonObject(), ["9000/tcp"] = new JsonObject(), ["9001/tcp"] = new JsonObject(),
        };
        var (multi, _) = await ShownAsync(page, "multi");
        Assert.Contains("+2 more ports", PageRig.Text(multi.Find(".gb-fn-socks")));
    }

    [Fact]
    public async Task An_app_without_its_own_lan_address_is_offered_one_where_the_host_gives_them()
    {
        await using var page = new PageRig();
        // Own LAN addresses on, with the block 10.1.1.224/28 (LanAddressTests' LAN, kept in memory).
        var (engine, lan) = LanAddressTests.NewLan(new FakeClock());
        var api = new DockerApi("unix:///var/run/docker.sock", lan);
        var helpers = new HostHelpers(TestEngines.Home(recreate: engine), page.Rig.Options, NullLogger<HostHelpers>.Instance) { InContainer = true, Image = "gitberth:local" };
        var addresses = new LanAddresses(page.Rig.Settings, page.Scanner, TestEngines.Home(api: api, recreate: engine), helpers, new NetworkService(TestEngines.Home(api: api), page.Rig.Db, page.Rig.Options), page.Rig.Db,
            NullLogger<LanAddresses>.Instance, page.Audit);
        page.Services.AddSingleton(addresses);
        Assert.True((await addresses.TurnOnAsync("10.1.1.224/28")).Passed);

        var (cut, _) = await ShownAsync(page, "sample-index");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button").Where(b => PageRig.Text(b) == "Turn on")), Wait);
        await PageRig.Button(cut, "Turn on").PressAsync();
        Assert.EndsWith("#gb-lanaddr", page.Nav.Uri);
    }

    [Fact]
    public async Task A_container_on_the_hosts_network_notes_its_ports_and_one_on_anothers_network_or_none_says_so()
    {
        await using var page = new PageRig();
        Like(page, "pihole", "host");
        var (cut, _) = await ShownAsync(page, "pihole");
        Assert.Contains("Host network: no Docker ports", PageRig.Text(cut.Find(".gb-fn-sock--faint")));

        // A port noted, then taken away; then the notes can't be kept.
        await cut.Find("input[aria-label='A port it listens on']").ChangeToAsync("8080");
        await PageRig.Button(cut, "Note a port").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-notechip")), Wait);
        await cut.Find("button[aria-label='Remove 8080/tcp']").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-notechip")), Wait);
        await RefuseWritesAsync(page, "ContainerPortNotes");
        await cut.Find("input[aria-label='A port it listens on']").ChangeToAsync("53");
        await PageRig.Button(cut, "Note a port").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);

        // On orb's network: its ports are orb's. On none: nothing reaches it.
        Like(page, "sidecar", "container:gb-orb");
        var (sidecar, _) = await ShownAsync(page, "sidecar");
        Assert.Contains("It shares the network of gb-orb: its ports are that one's.", Banners(sidecar));
        Like(page, "offline", "none");
        var (offline, _) = await ShownAsync(page, "offline");
        Assert.Contains("Network mode none: nothing reaches it, and it has no ports.", Banners(offline));
    }

    [Fact]
    public async Task A_compose_containers_ports_are_its_files_and_a_change_recreated_while_stopped_is_put_back()
    {
        await using var page = new PageRig();
        page.Rig.Engine.AddLike("sample-index", "web-c", new Dictionary<string, string>
        {
            ["com.docker.compose.project"] = "web", ["com.docker.compose.service"] = "web",
            ["com.docker.compose.project.config_files"] = "/opt/web/compose.yml", ["com.docker.compose.project.working_dir"] = "/opt/web",
        });
        var (compose, _) = await ShownAsync(page, "web-c");
        compose.WaitForAssertion(() => Assert.Contains("Docker Compose manages web-c (project web)", Note(compose)), Wait);
        Assert.Contains("Docker Compose manages this container", Banners(compose));

        // Recreated while stopped: the original is put back on asking, and why not when it can't be.
        var view = View(page, "postgres") with
        {
            LatestChange = new Gitberth.Network.ContainerChange
            {
                ContainerName = "postgres", Summary = "published 5432/tcp on the LAN", OldId = "0ebf31bbcd07", OldName = "postgres_old_0ebf31bbcd07",
                TempName = "postgres_new_0ebf31bbcd07", OldRestartPolicy = """{"Name":"unless-stopped","MaximumRetryCount":0}""",
                Step = Gitberth.Network.ChangeStep.WaitingForStart, Error = "postgres stays stopped: the original is kept until the new one first starts.",
            },
        };
        var (cut, changed) = await ShownAsync(page, "postgres", view);
        await PageRig.Button(cut, "Put the original back").PressAsync();
        Assert.Equal(1, changed());
        await LoseAsync(page, "ContainerChanges");
        await PageRig.Button(cut, "Put the original back").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
    }

    [Fact]
    public async Task What_the_tab_says_when_its_notes_cant_be_read_and_an_app_without_a_container()
    {
        await using var page = new PageRig();
        // The noted ports can't be read: said, and the tab still shows.
        await LoseAsync(page, "ContainerPortNotes");
        var (cut, _) = await ShownAsync(page, "sample-index");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.NotEmpty(cut.FindAll(".gb-prow"));

        // An image app whose container is gone: the ports it gets when it's made.
        var row = new Gitberth.Data.AppDefinition
        {
            Name = "cache", Slug = "cache", Container = "cache", Source = AppSource.Registry,
            Ports = [new Gitberth.Data.PortMapping { ContainerPort = 6379, Access = Gitberth.Network.PortAccess.Internal }],
        };
        var summary = new AppSummary("cache", 77, "cache", "cache", AppSource.Registry, Gitberth.Services.ContainerRole.App, ImageOrigin.Registry, "redis:8", null,
            AppState.Missing, "No container", null, [], null, null, null, false, false, null);
        var (gone, _) = await ShownAsync(page, "cache", new AppView(summary, row, null, null, null, null, null, null));
        Assert.Contains("There's no container now: these are the ports it gets when it's created.", Note(gone));
        Assert.NotEmpty(gone.FindAll(".gb-prow"));

        // Each stack by its name.
        Assert.Equal(["Shell script with Railpack", "Railpack", "Next.js", "Node.js", "Node.js", ".NET", "Spring Boot"],
            new[] { ("Railpack", "Shell script with Railpack"), ("Railpack", null), ("NextJs", null), ("NodeJs", null), ("Node", null), ("DotNet", null), ("SpringBoot", null) }
                .Select(k => NetworkTab.StackName(k.Item1, k.Item2)));
    }

    // ---- helpers ----

    private static string Note(IRenderedComponent<NetworkTab> cut) => PageRig.Text(cut.Find(".gb-stage-note"));

    private static Task Access(IRenderedComponent<NetworkTab> cut, string port, string access) =>
        cut.Find($"[aria-label='Access for {port}']").QuerySelectorAll(".gb-seg-btn").Single(b => PageRig.Text(b) == access).PressAsync();

    private static string Banners(IRenderedComponent<NetworkTab> cut) => string.Join(" | ", cut.FindAll(".gb-banner").Select(PageRig.Text));

    private static AppView View(PageRig page, string key) =>
        page.Rig.Catalog.GetAsync(key, "10.1.1.80").GetAwaiter().GetResult() ?? throw new InvalidOperationException($"No app {key}.");

    // A running container like sample-index on another network mode: the host's, another container's, or none.
    private static void Like(PageRig page, string name, string mode)
    {
        page.Rig.Engine.AddLike("sample-index", name);
        page.Rig.Engine.SetRunning(name, DateTime.UtcNow.AddHours(-1));
        var inspect = page.Rig.Engine.Inspect(name);
        inspect["HostConfig"]!["NetworkMode"] = mode;
        inspect["HostConfig"]!["PortBindings"] = new JsonObject();
        inspect["Config"]!["ExposedPorts"] = new JsonObject();
        inspect["NetworkSettings"]!["Ports"] = new JsonObject();
        inspect["NetworkSettings"]!["Networks"] = mode is "host" or "none" ? new JsonObject { [mode] = new JsonObject() } : new JsonObject();
    }

    // The tab as the App page shows it, with how many times it said the app changed.
    private static async Task<(IRenderedComponent<NetworkTab> Cut, Func<int> Changed)> ShownAsync(PageRig page, string key, AppView? view = null)
    {
        view ??= await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");
        var changes = 0;
        var cut = page.Show<NetworkTab>(p => p.Add(x => x.App, view).Add(x => x.Changed, () => changes++));
        return (cut, () => changes);
    }
}
