using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared.Network;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.AspNetCore.Components.Web;

namespace Gitberth.Tests;

/// <summary>
/// An app's Ports as someone edits them: every part of a row (web marker, container port, protocol, access, host port)
/// changed and the row taken away, a host port typed in kept when the container port changes, a random port kept or moved
/// to the container's own, the rows as they read when Gitberth won't change them; and the card around them: the forwarders
/// and notices, a container on the host's network with its noted ports, a change running and how it ended, a Compose
/// container's change for its file, and the bar that applies, saves or discards.
/// </summary>
public sealed class PortsComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // ---- The table ----

    [Fact]
    public async Task Every_part_of_a_row_changes_and_a_host_port_typed_in_stays_when_the_port_changes()
    {
        await using var page = new PageRig();
        var draft = ContainerPortsDraft.ForNew([new PortRule(8080, "tcp", PortAccess.Lan, 8080), new PortRule(5432, "tcp", PortAccess.Internal)], webPort: 8080);
        var changed = 0;
        var cut = page.Show<PortsTable>(p => p.Add(x => x.Draft, draft).Add(x => x.Name, "shop").Add(x => x.LanHost, "10.1.1.80").Add(x => x.Network, "gitberth")
            .Add(x => x.Problems, [new PortProblem(1, PortField.ContainerPort, "Check this one.")]).Add(x => x.OnChanged, () => changed++));
        var web = draft.Rows[0];
        var db = draft.Rows[1];
        Assert.Equal("Check this one.", cut.Find(".gb-pproblem").TextContent);

        // The web marker moves to 5432, then off every port.
        await cut.Find("button[aria-label='Web port: 5432/tcp']").ClickAsync(new MouseEventArgs());
        Assert.Equal(5432, draft.WebPort);
        await cut.Find("button[aria-label='Web port: 5432/tcp']").ClickAsync(new MouseEventArgs());
        Assert.Null(draft.WebPort);

        // A new container port: its host port follows it.
        await cut.Find("input[aria-label='Container port, row 1']").ChangeToAsync("9090");
        Assert.Equal(9090, web.ContainerPort);
        Assert.Equal(9090, web.HostPort);
        // UDP: no longer a port the web marker can go on, and its host port is picked again for UDP.
        await cut.Find("button[aria-label='Web port: 9090/tcp']").ClickAsync(new MouseEventArgs());
        Assert.True(web.IsWeb);
        await cut.Find("select[aria-label='Protocol for 9090/tcp']").ChangeToAsync("udp");
        Assert.Equal("udp", web.Protocol);
        Assert.False(web.IsWeb);
        Assert.Equal(9090, web.HostPort);

        // The database's port published on the LAN: it gets a host port; back to Internal, it keeps it unused.
        await PickAsync(cut, "Access for 5432/tcp", "LAN");
        Assert.Equal(PortAccess.Lan, db.Access);
        Assert.Equal(5432, db.HostPort);
        await PickAsync(cut, "Access for 5432/tcp", "Internal");
        Assert.Equal(PortAccess.Internal, db.Access);

        // A host port typed in stays when the container port changes after it.
        cut.Find("input[aria-label='Host port for 9090/udp']").Input("9191");
        cut.WaitForAssertion(() => Assert.Equal(9191, web.HostPort), Wait);
        await cut.Find("input[aria-label='Container port, row 1']").ChangeToAsync("9095");
        Assert.Equal(9191, web.HostPort);
        // No port at all: nothing to pick a host port for.
        await cut.Find("input[aria-label='Container port, row 1']").ChangeToAsync("");
        Assert.Null(web.ContainerPort);
        Assert.Equal(9191, web.HostPort);

        await cut.Find("button[aria-label='Remove 5432/tcp']").ClickAsync(new MouseEventArgs());
        Assert.Single(draft.Rows);
        Assert.Single(cut.FindAll(".gb-prow:not(.gb-prow--head)"));
        Assert.True(changed >= 10);
    }

    [Fact]
    public async Task A_host_port_that_cant_be_picked_while_docker_is_away_is_left_for_its_field_to_say()
    {
        await using var page = new PageRig();
        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Connection refused (/var/run/docker.sock)");
        var draft = ContainerPortsDraft.ForNew([new PortRule(5432, "tcp", PortAccess.Internal)], webPort: null);
        var cut = page.Show<PortsTable>(p => p.Add(x => x.Draft, draft).Add(x => x.Name, "db").Add(x => x.LanHost, "10.1.1.80"));

        await PickAsync(cut, "Access for 5432/tcp", "Host only");
        Assert.Equal(PortAccess.HostOnly, draft.Rows[0].Access);
        Assert.Null(draft.Rows[0].HostPort);
    }

    [Fact]
    public async Task A_random_port_is_kept_or_moved_to_the_containers_own_and_one_address_of_the_host_stays_a_choice()
    {
        await using var page = new PageRig();
        var draft = ContainerPortsDraft.ForNew([], webPort: null);
        var keep = new ContainerPortRow { ContainerPort = 8080, Access = PortAccess.Lan, HostPort = 32768, Random = true, Picked = 32768, Origin = PortOrigin.Bound };
        var own = new ContainerPortRow { ContainerPort = 9000, Access = PortAccess.Lan, HostPort = 32769, Random = true, Picked = 32769, Origin = PortOrigin.Bound };
        var custom = new ContainerPortRow { ContainerPort = 8443, Access = PortAccess.Custom, HostIp = "10.1.1.80", HostPort = 8443, Origin = PortOrigin.Bound };
        draft.Rows.AddRange([keep, own, custom]);
        var cut = page.Show<PortsTable>(p => p.Add(x => x.Draft, draft).Add(x => x.Name, "shop").Add(x => x.LanHost, "10.1.1.80"));

        Assert.Equal(2, cut.FindAll("[data-tip='network.note.random']").Count);
        await PageRig.Button(cut, "Keep 32768").ClickAsync(new MouseEventArgs());
        Assert.Equal((32768, false), (keep.HostPort!.Value, keep.Random));
        await PageRig.Button(cut, "Use 9000").ClickAsync(new MouseEventArgs());
        Assert.Equal((9000, false), (own.HostPort!.Value, own.Random));
        Assert.Empty(cut.FindAll("[data-tip='network.note.random']"));

        var options = cut.Find("[aria-label='Access for 8443/tcp']").QuerySelectorAll(".gb-seg-btn").Select(b => b.TextContent.Trim()).ToList();
        Assert.Equal(["Internal", "LAN", "Host only", "10.1.1.80 only"], options);
        Assert.Equal("https://10.1.1.80:8443", cut.FindAll(".p-addr")[2].QuerySelector("a")!.GetAttribute("href"));
    }

    [Fact]
    public async Task Ports_gitberth_wont_change_read_as_docker_has_them()
    {
        await using var page = new PageRig();
        var draft = ContainerPortsDraft.ForNew(
        [
            new PortRule(5432, "tcp", PortAccess.Lan, 5432), new PortRule(6379, "tcp", PortAccess.Internal),
            new PortRule(9000, "tcp", PortAccess.HostOnly, 9000), new PortRule(8443, "tcp", PortAccess.Custom, 8443, "10.1.1.80"),
        ], webPort: null);
        var cut = page.Show<PortsTable>(p => p.Add(x => x.Draft, draft).Add(x => x.Name, "db").Add(x => x.LanHost, "10.1.1.80").Add(x => x.ReadOnly, true));

        var rows = cut.FindAll(".gb-prow:not(.gb-prow--head)");
        Assert.Equal("PostgreSQL", rows[0].QuerySelector(".gb-pport-svc")!.TextContent);
        Assert.Equal("Redis", rows[1].QuerySelector(".gb-pport-svc")!.TextContent);
        Assert.Equal(["LAN", "Internal", "Host only", "LAN (10.1.1.80 only)"], rows.Select(r => PageRig.Text(r.QuerySelector(".p-access .gb-acc")!)).ToList());
        Assert.Equal(["gb-ac-lan", "gb-ac-internal", "gb-ac-host", "gb-ac-lan"], rows.Select(r => r.QuerySelector(".p-access .gb-acc")!.ClassList[1]).ToList());
        // Internal, on no named network: no address to give.
        Assert.Equal("network.port.no-address", rows[1].QuerySelector(".p-addr .gb-pdash")!.GetAttribute("data-tip"));
        Assert.Empty(cut.FindAll("input, select, .gb-seg"));
        Assert.Empty(cut.FindAll("button[aria-label^='Remove']"));
    }

    // ---- The card ----

    [Fact]
    public async Task A_git_app_without_ports_adds_one_and_an_old_forwarder_or_a_notice_says_what_to_do()
    {
        await using var page = new PageRig();
        var draft = ContainerPortsDraft.FromSaved([]);
        var removed = new List<string>();
        var changed = 0;
        var cut = page.Show<PortsCard>(p => p.Add(x => x.Draft, draft).Add(x => x.Name, "shop").Add(x => x.Title, "Shop").Add(x => x.LanHost, "10.1.1.80")
            .Add(x => x.Mode, PortsMode.Git).Add(x => x.IsGit, true)
            .Add(x => x.Forwarders, [new ForwarderNotice("gb-publish-shop-8080", "0.0.0.0:8080 → 8080/tcp")])
            .Add(x => x.Notice, new PortsCard.PortsNotice("Deploys change it", "Its ports come from the repository.", "apps/shop/settings", "Its settings"))
            .Add(x => x.OnRemoveForwarder, (string name) => removed.Add(name)).Add(x => x.OnChanged, () => changed++));

        Assert.Equal("No ports Without one Shop has no address, domain, health check or jobs. Add a port", PageRig.Text(cut.Find(".gb-empty")));
        var forwarder = cut.FindAll(".gb-banner")[0];
        Assert.Equal("An old Gitberth port forwarder also publishes this gb-publish-shop-8080 publishes 0.0.0.0:8080 → 8080/tcp. Remove it gb-publish-shop-8080",
            PageRig.Text(forwarder));
        await PageRig.Button(forwarder, "Remove itgb-publish-shop-8080").ClickAsync(new MouseEventArgs());
        Assert.Equal(["gb-publish-shop-8080"], removed);
        Assert.Equal("apps/shop/settings", cut.FindAll(".gb-banner")[1].QuerySelector("a")!.GetAttribute("href"));

        await PageRig.Button(cut, "Add a port").ClickAsync(new MouseEventArgs());
        Assert.Single(draft.Rows);
        Assert.Equal(PortOrigin.Saved, draft.Rows[0].Origin);
        Assert.Equal(1, changed);
        Assert.Single(cut.FindAll(".gb-prow:not(.gb-prow--head)"));

        // A change in the table is the card's change.
        await cut.Find("input[aria-label='Container port, row 1']").ChangeToAsync("3000");
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task A_container_on_the_hosts_network_lists_its_noted_ports_and_notes_or_drops_one()
    {
        await using var page = new PageRig();
        var saved = new List<IReadOnlyList<(int Port, string Protocol)>>();
        var notes = new List<Gitberth.Data.ContainerPortNote>
        {
            new() { ContainerName = "pihole", Port = 80, Protocol = "tcp" }, new() { ContainerName = "pihole", Port = 53, Protocol = "udp" },
        };
        var cut = page.Show<PortsCard>(p => p.Add(x => x.Draft, ContainerPortsDraft.ForNew([], null)).Add(x => x.Name, "pihole").Add(x => x.Title, "pihole")
            .Add(x => x.LanHost, "10.1.1.80").Add(x => x.Mode, PortsMode.HostNetwork).Add(x => x.Notes, notes)
            .Add(x => x.OnSaveNotes, (IReadOnlyList<(int Port, string Protocol)> n) => saved.Add(n)));

        Assert.Contains("it listens on 10.1.1.80 directly", PageRig.Text(cut.Find(".gb-hostnet")));
        Assert.Equal(["10.1.1.80:80 80/tcp", "10.1.1.80:53 53/udp"], cut.FindAll(".gb-notechip").Select(c => PageRig.Text(c)).ToList());
        Assert.Empty(cut.FindAll(".gb-plegend"));

        await cut.Find("button[aria-label='Remove 53/udp']").ClickAsync(new MouseEventArgs());
        Assert.Equal([(80, "tcp")], saved[^1]);

        var note = () => PageRig.Button(cut, "Note a port");
        Assert.True(note().HasAttribute("disabled"));
        cut.Find("input[aria-label='A port it listens on']").Change("70000");
        Assert.True(note().HasAttribute("disabled"));
        cut.Find("input[aria-label='A port it listens on']").Change("5353");
        cut.Find("select[aria-label='Protocol']").Change("udp");
        await note().PressAsync();
        Assert.Equal([(80, "tcp"), (53, "udp"), (5353, "udp")], saved[^1]);
        Assert.Null(cut.Find("input[aria-label='A port it listens on']").GetAttribute("value"));
    }

    [Fact]
    public async Task A_change_shows_its_steps_as_it_runs_and_how_it_ended_with_the_failed_containers_output()
    {
        await using var page = new PageRig();
        var draft = ContainerPortsDraft.ForNew([new PortRule(5432, "tcp", PortAccess.Lan, 5432)], null);
        var job = new PortChangeJob(new PortChangePlan { Container = "postgres", Verdict = RecreateVerdict.Yes, Steps = ["Create", "Stop", "Start"] });
        var done = new TaskCompletionSource<PortChangeResult>();
        job.Completion = done.Task;
        job.Report(new PortChangeStep(2, 3, "Stopping the old container", StepState.Running));
        var putBack = 0;
        var waiting = new ContainerChange
        {
            ContainerName = "postgres", Summary = "published 5432/tcp on the LAN", OldId = "abc", OldName = "postgres_old_abc", TempName = "postgres_new_abc",
            OldRestartPolicy = "{}", Step = ChangeStep.WaitingForStart, Outcome = ChangeOutcome.Running, Error = "It waits for its first start.",
        };
        var cut = page.Show<PortsCard>(p => p.Add(x => x.Draft, draft).Add(x => x.Name, "postgres").Add(x => x.Title, "postgres").Add(x => x.LanHost, "10.1.1.80")
            .Add(x => x.Mode, PortsMode.Editable).Add(x => x.Job, job).Add(x => x.LastChange, waiting).Add(x => x.OnPutBack, () => putBack++));

        Assert.Equal("Recreating postgres: step 2 of 3…", PageRig.Text(cut.Find(".gb-pchange-now")));
        Assert.NotEmpty(cut.FindAll(".gb-pchange .gb-csteps, .gb-pchange .gb-cstep"));
        // While it runs, the original isn't offered back.
        Assert.DoesNotContain("Recreated while stopped", cut.Markup);

        done.SetResult(new PortChangeResult(PortChangeOutcome.RolledBack, "The new postgres didn't start: postgres runs as before.") { LastOutput = "FATAL: bad config" });
        cut.Render();
        Assert.Equal("The new postgres didn't start: postgres runs as before.", PageRig.Text(cut.Find(".gb-pchange-now")));
        await PageRig.Button(cut, "Its last output").ClickAsync(new MouseEventArgs());
        Assert.Equal("FATAL: bad config", cut.Find("pre.gb-output").TextContent);
        await PageRig.Button(cut, "Hide its last output").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("pre.gb-output"));

        Assert.Contains("Recreated while stopped It waits for its first start.", PageRig.Text(cut.Find(".gb-pchange")));
        await PageRig.Button(cut, "Put the original back").ClickAsync(new MouseEventArgs());
        Assert.Equal(1, putBack);
        Assert.StartsWith("Last change: ", cut.Find(".gb-pchange-last").TextContent);
    }

    [Fact]
    public async Task A_compose_containers_change_is_the_edit_for_its_file_until_its_changed_underneath()
    {
        await using var page = new PageRig();
        var draft = ContainerPortsDraft.ForNew([new PortRule(80, "tcp", PortAccess.Lan, 8080)], null);
        draft.Rows[0].Access = PortAccess.HostOnly;
        var discarded = 0;
        var compose = new ComposeService("shop", "web", ["/srv/shop/compose.yml"], "/srv/shop");
        void Parameters(ComponentParameterCollectionBuilder<PortsCard> p, bool stale) => p.Add(x => x.Draft, draft).Add(x => x.Name, "shop-web-1").Add(x => x.Title, "shop-web-1")
            .Add(x => x.LanHost, "10.1.1.80").Add(x => x.Mode, PortsMode.Compose).Add(x => x.Compose, compose).Add(x => x.ComposeSnippet, "ports:\n  - \"127.0.0.1:8080:80\"")
            .Add(x => x.Stale, stale).Add(x => x.OnDiscard, () => discarded++);
        var cut = page.Show<PortsCard>(p => Parameters(p, stale: false));

        Assert.Contains("127.0.0.1:8080:80", cut.Find(".gb-pchange").TextContent);
        Assert.Empty(cut.FindAll(".gb-applybar"));
        await PageRig.Button(cut.Find(".gb-pchange"), "Discard").ClickAsync(new MouseEventArgs());
        Assert.Equal(1, discarded);

        cut.Render(p => Parameters(p, stale: true));
        Assert.Contains("shop-web-1 changed since you started editing.", cut.Find(".gb-pchange").TextContent);
        Assert.DoesNotContain("127.0.0.1:8080:80", cut.Find(".gb-pchange").TextContent);
    }

    [Fact]
    public async Task The_bar_reviews_a_recreate_saves_what_restarts_nothing_and_discards()
    {
        await using var page = new PageRig();
        var (applied, saved, discarded) = (0, 0, 0);
        var draft = ContainerPortsDraft.ForNew([new PortRule(80, "tcp", PortAccess.Lan, 8080), new PortRule(443, "tcp", PortAccess.Lan, 8443)], webPort: 80);
        IRenderedComponent<PortsCard> Card(string? whyNot = null, bool stale = false, bool running = true) => page.Show<PortsCard>(p => p.Add(x => x.Draft, draft)
            .Add(x => x.Name, "web").Add(x => x.Title, "web").Add(x => x.LanHost, "10.1.1.80").Add(x => x.Mode, PortsMode.Editable).Add(x => x.Running, running)
            .Add(x => x.WhyNot, whyNot).Add(x => x.Stale, stale)
            .Add(x => x.OnApply, () => applied++).Add(x => x.OnSave, () => saved++).Add(x => x.OnDiscard, () => discarded++));

        // The web marker only: nothing restarts, and it's saved.
        draft.SetWeb(draft.Rows[1]);
        var cut = Card();
        Assert.Equal("1 unsaved change Nothing restarts: the web port is Gitberth's own.", PageRig.Text(cut.Find(".gb-applybar [role=status]")));
        await PageRig.Button(cut.Find(".gb-applybar"), "Save").ClickAsync(new MouseEventArgs());
        Assert.Equal((0, 1), (applied, saved));

        // A port moved too: reviewed and applied by a recreate.
        draft.Rows[0].HostPort = 8081;
        cut = Card();
        Assert.Equal("2 unsaved changes Applying recreates web once: about 3 s offline.", PageRig.Text(cut.Find(".gb-applybar [role=status]")));
        await PageRig.Button(cut.Find(".gb-applybar"), "Review and apply").ClickAsync(new MouseEventArgs());
        await PageRig.Button(cut.Find(".gb-applybar"), "Discard").ClickAsync(new MouseEventArgs());
        Assert.Equal((1, 1), (applied, discarded));

        Assert.Equal("2 unsaved changes A change to web is running.", PageRig.Text(Card(whyNot: "A change to web is running.").Find(".gb-applybar [role=status]")));
        Assert.Equal("2 unsaved changes web changed since you started editing.", PageRig.Text(Card(stale: true).Find(".gb-applybar [role=status]")));
    }

    [Fact]
    public async Task A_git_apps_bar_applies_by_a_deploy_or_saves_for_the_next_one()
    {
        await using var page = new PageRig();
        var later = 0;
        var draft = ContainerPortsDraft.FromSaved([new Gitberth.Data.PortMapping { Id = 1, ContainerPort = 3000, HostPort = 3000, IsWeb = true }]);
        draft.Rows[0].HostPort = 3005;
        var cut = page.Show<PortsCard>(p => p.Add(x => x.Draft, draft).Add(x => x.Name, "shop").Add(x => x.Title, "Shop").Add(x => x.LanHost, "10.1.1.80")
            .Add(x => x.Mode, PortsMode.Git).Add(x => x.IsGit, true).Add(x => x.Running, true).Add(x => x.Deployed, true)
            .Add(x => x.OnApply, () => { }).Add(x => x.OnSaveLater, () => later++));

        Assert.Equal("Apply", PageRig.Button(cut.Find(".gb-applybar"), "Apply").TextContent.Trim());
        await PageRig.Button(cut.Find(".gb-applybar"), "Save for next deploy").ClickAsync(new MouseEventArgs());
        Assert.Equal(1, later);
        Assert.Empty(cut.FindAll(".gb-pchange-last"));
    }

    // ---- helpers ----

    // A choice of a segmented control, by the control's label and the choice's text, and what choosing it does.
    private static Task PickAsync<T>(IRenderedComponent<T> cut, string label, string choice) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.Find($"[aria-label='{label}']").QuerySelectorAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == choice).PressAsync();
}
