using System.Net;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using AppPageView = Gitberth.Components.Pages.AppPage;
using EngineOverview = Gitberth.Components.Apps.EngineOverview;
using AppsPage = Gitberth.Components.Pages.Apps;
using HealthPage = Gitberth.Components.Pages.Health;
using Home = Gitberth.Components.Pages.Home;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The screens of a Proxmox server's containers as someone uses them: the Apps list with each container on its row and a
/// quiet mark, only what it can do there, and its Start, Stop and Restart going to its own engine after the same
/// question a container of this host's gets; its page (its Overview alone, what its server knows, "Open in Proxmox");
/// the Health page's group of the server's containers; and Settings › Engines, where a server is added in two steps,
/// edited, tested and removed, each failure said in plain words. No key (pve-1~name) is ever shown.
/// </summary>
public sealed class EngineScreensComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // The rig with the stand-in server added: shop (an app container serving 8080), postgres (a system container named as
    // this host's own is) and cache (stopped).
    private static async Task<PageRig> WithServerAsync()
    {
        var page = new PageRig();
        page.Rig.Proxmox.App(101, "shop", notes: EngineAppsTests.ShopNotes);
        page.Rig.Proxmox.System(102, "postgres");
        page.Rig.Proxmox.App(103, "cache", running: false);
        await page.Rig.AddServerAsync();
        return page;
    }

    private static List<string> Changes(PageRig page) => [.. page.Rig.Proxmox.CallsNow.Where(c => !c.StartsWith("GET ", StringComparison.Ordinal))];

    // ---- The Apps list ----

    private static IRenderedComponent<AppsPage> Apps(PageRig page)
    {
        var cut = page.Show<AppsPage>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-alist .gb-skel")), Wait);
        return cut;
    }

    private static IElement Row(IRenderedComponent<AppsPage> cut, string title, bool other) =>
        cut.FindAll(".gb-alist .gb-arow:not(.gb-arow-head)").Single(r => r.QuerySelector(".gb-arow-title")?.TextContent == title
            && (r.QuerySelector(".gb-engmark") is not null) == other);

    [Fact]
    public async Task The_list_shows_a_servers_containers_as_apps_with_a_quiet_mark_and_only_what_they_can_do()
    {
        await using var page = await WithServerAsync();
        var cut = Apps(page);

        var shop = Row(cut, "shop", other: true);
        var mark = shop.QuerySelector(".gb-engmark")!;
        Assert.Equal(("img", "On Rack", "On Rack"), (mark.GetAttribute("role"), mark.GetAttribute("aria-label"), mark.GetAttribute("data-tip-text")));
        // Its address and its port, on its own LAN address.
        Assert.Equal("10.1.1.121:8080", PageRig.Text(shop.QuerySelector(".gb-c-addr")!));
        Assert.Equal("http://10.1.1.121:8080", shop.QuerySelector(".gb-c-addr a")!.GetAttribute("href"));
        Assert.Equal(["8080"], shop.QuerySelectorAll(".gb-c-ports .gb-pc").Select(PageRig.Text));
        Assert.Equal("nginx:1.29-alpine", PageRig.Text(shop.QuerySelector(".gb-arow-sub")!));
        // What it can't do there isn't offered: no logs, no settings.
        Assert.Empty(shop.QuerySelectorAll("a[href$='/logs'], a[href$='/settings']"));
        Assert.NotNull(shop.QuerySelector("button[aria-label='Restart shop']"));
        Assert.NotNull(shop.QuerySelector("button[aria-label='Stop shop']"));

        // Two called postgres: this host's, as ever, and the server's, its address alone (no port known).
        var mine = Row(cut, "postgres", other: false);
        var theirs = Row(cut, "postgres", other: true);
        Assert.NotNull(mine.QuerySelector("a[href$='/logs']"));
        Assert.Equal("10.1.2.102", PageRig.Text(theirs.QuerySelector(".gb-c-addr")!));
        Assert.Empty(theirs.QuerySelectorAll(".gb-c-ports .gb-pc"));
        Assert.Equal("apps/pve-1~postgres", theirs.QuerySelector("a.gb-arow-title")!.GetAttribute("href"));
        Assert.NotNull(Row(cut, "cache", other: true).QuerySelector("button[aria-label='Start cache']"));

        // The strip's Apps tile counts every app, as the list's filters do (the server's 2 running and 1 stopped too); the
        // lead says where they are; no key is shown.
        var all = HostApps(page) + 3;
        var running = page.Rig.Catalog.ListAsync("10.1.1.80").GetAwaiter().GetResult().Apps.Count(a => a.Running) + 2;
        Assert.Contains($"{running} running of {all}", PageRig.Text(cut.Find(".gb-hs")));
        var shows = cut.FindAll("[aria-label='Show'] button[role=radio]").Select(PageRig.Text).ToList();
        Assert.Equal([$"All {all}", $"Running {running}", $"Stopped {all - running}"], shows.Take(3));
        Assert.Equal("Every container on this host and on Proxmox is an app here, whoever started it. Open one to see what it can do.",
            PageRig.Text(cut.Find(".gb-lead")));
        Assert.StartsWith($"{all} of {all} apps", PageRig.Text(cut.Find(".gb-list-foot")));
        Assert.Contains("from Docker and Rack, every 5 s", PageRig.Text(cut.Find(".gb-list-foot")));
        Assert.DoesNotContain("pve-1", PageRig.Text(cut.Find(".gb-alist")));
        Assert.DoesNotContain("~", PageRig.Text(cut.Find(".gb-alist")));
        Assert.Empty(cut.FindAll(".gb-banner").Where(b => PageRig.Text(b).Contains("can't be read")));
    }

    // This host's apps: every row but the server's.
    private static int HostApps(PageRig page) => page.Rig.Catalog.ListAsync("10.1.1.80").GetAwaiter().GetResult().Apps.Count;

    [Fact]
    public async Task The_strips_apps_are_every_app_in_the_list_and_its_memory_this_hosts_alone()
    {
        await using var page = new PageRig();
        static Gitberth.Apps.AppSummary App(string key, Gitberth.Apps.AppState state, ulong memory, bool other) => new(key, null, key, key,
            Gitberth.Apps.AppSource.Existing, Gitberth.Services.ContainerRole.Other, Gitberth.Apps.ImageOrigin.Local, "nginx:1.29-alpine", null, state,
            state.ToString(), null, [], memory, null, null, false, false, null)
        {
            Engine = other ? new Gitberth.Apps.AppEngine("pve-1", "Rack", EngineKind.ProxmoxLxc, ProxmoxEngine.Capabilities) : null,
        };
        Gitberth.Apps.AppSummary[] apps =
        [
            App("web", Gitberth.Apps.AppState.Running, 1UL << 30, false),
            App("pve-1~shop", Gitberth.Apps.AppState.Running, 2UL << 30, true),
            App("pve-1~cache", Gitberth.Apps.AppState.Stopped, 0, true),
        ];
        var snapshot = new Gitberth.Health.HealthSnapshot(DateTime.UtcNow, null, new Gitberth.Docker.DockerHostInfo("host", 4, 32UL << 30, "29.1.0"), []);

        var cut = page.Show<Gitberth.Components.Apps.HostStrip>(p => p.Add(x => x.Apps, apps).Add(x => x.Snapshot, snapshot));

        var tiles = cut.FindAll(".gb-hs").Select(PageRig.Text).ToList();
        Assert.Contains("2 running of 3", tiles[0]);
        Assert.Contains("2 running 1 stopped", tiles[0]);
        // The server's 2 GiB are its own memory, not this host's.
        Assert.Contains("1.0 of 32 GiB", tiles[2]);
    }

    [Fact]
    public async Task A_servers_container_is_stopped_after_the_same_question_and_started_and_restarted_through_its_own_engine()
    {
        await using var page = await WithServerAsync();
        var cut = Apps(page);

        // Stop asks first; Cancel leaves it be.
        await AnswerAsync(page, Row(cut, "shop", other: true).QuerySelector("button[aria-label='Stop shop']")!, "Stop shop?", "Cancel");
        Assert.Empty(Changes(page));
        await AnswerAsync(page, Row(cut, "shop", other: true).QuerySelector("button[aria-label='Stop shop']")!, "Stop shop?", "Stop");
        Assert.Equal(["POST nodes/pve/lxc/101/status/shutdown"], Changes(page));
        Assert.Equal((Severity.Success, "Stopped shop."), page.Said[^1]);

        // Start and restart don't ask: each the server's own tasks, and only for that container (a restart: its clean stop, then its start).
        await page.PressAsync(() => Row(cut, "cache", other: true).QuerySelector("button[aria-label='Start cache']")!);
        Assert.Equal("POST nodes/pve/lxc/103/status/start", Changes(page)[^1]);
        await page.PressAsync(() => Row(cut, "postgres", other: true).QuerySelector("button[aria-label='Restart postgres']")!);
        Assert.Equal(["POST nodes/pve/lxc/102/status/shutdown", "POST nodes/pve/lxc/102/status/start"], Changes(page)[^2..]);
        Assert.Equal((Severity.Success, "Restarted postgres."), page.Said[^1]);
        // This host's own postgres: not a word to its Docker.
        Assert.Empty(page.Rig.Engine.Writes);
        Assert.Contains(page.Audit.Entries, e => e is { Action: "app.restarted", Summary: "Restarted postgres on Rack." });
    }

    [Fact]
    public async Task A_groups_start_stopped_never_starts_a_servers_container()
    {
        await using var page = await WithServerAsync();
        page.Rig.Proxmox.App(104, "sample-lxc", running: false);
        page.Rig.Engine.AddLike("sample-index", "sample-a", state: "exited");
        page.Rig.Engine.AddLike("sample-index", "sample-b", state: "exited");
        var cut = Apps(page);
        var group = cut.FindAll(".gb-grp").Single(g => PageRig.Text(g.QuerySelector(".gb-grp-title")!).StartsWith("sample-*", StringComparison.Ordinal));
        // The server's sample-lxc is in the group by its name, but never among those started together.
        Assert.Contains("6 apps", PageRig.Text(group));
        // As many as this host's stopped sample-* apps: the server's stopped sample-lxc isn't one of them.
        var mine = (await page.Rig.Catalog.ListAsync("10.1.1.80")).Apps
            .Count(a => a.Key.StartsWith("sample-", StringComparison.Ordinal) && a.State is Gitberth.Apps.AppState.Stopped or Gitberth.Apps.AppState.Created);
        var start = group.QuerySelectorAll("button").Single(b => b.TextContent.Trim().StartsWith("Start ", StringComparison.Ordinal));
        Assert.Equal($"Start {mine} stopped", start.TextContent.Trim());

        await AnswerAsync(page, start, $"Start {mine} apps in sample-*?", $"Start {mine}");

        Assert.Empty(Changes(page));
        Assert.Contains("docker start sample-a", page.Rig.Engine.Writes);
    }

    // ---- The dashboard (M6a2): the server's containers count as apps, as the Apps list has them ----

    private static IRenderedComponent<Home> Dashboard(PageRig page)
    {
        var cut = page.Show<Home>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-pill2")), Wait);
        ((Timer?)typeof(Home).GetField("timer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(cut.Instance))
            ?.Change(Timeout.Infinite, Timeout.Infinite);
        return cut;
    }

    [Fact]
    public async Task The_dashboard_counts_a_servers_containers_as_apps_as_the_apps_list_does()
    {
        await using var page = await WithServerAsync();

        var cut = Dashboard(page);

        var all = HostApps(page) + 3;
        var running = page.Rig.Catalog.ListAsync("10.1.1.80").GetAwaiter().GetResult().Apps.Count(a => a.Running) + 2;
        Assert.Contains($"{running} running of {all}", PageRig.Text(cut.Find(".gb-hs")));
        Assert.Equal("Everything on this host and on Proxmox, at a glance. Every app is in Apps.", PageRig.Text(cut.Find(".gb-lead")));
        Assert.Contains($"All {all} apps", PageRig.Text(cut.Find("a.gb-card-link[href='apps']")));
        Assert.Empty(cut.FindAll(".gb-banner").Where(b => PageRig.Text(b).Contains("can't be read")));
    }

    [Fact]
    public async Task The_dashboard_says_a_server_that_cant_be_read_once_and_its_memory_is_this_hosts_apps_alone()
    {
        await using var page = await WithServerAsync();
        page.Rig.Proxmox.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.Unauthorized, "authentication failure")
            : null;

        var cut = Dashboard(page);

        var banner = cut.FindAll(".gb-banner").Single(b => PageRig.Text(b).Contains("can't be read"));
        Assert.StartsWith("Rack can't be read", PageRig.Text(banner));
        Assert.Contains("Its containers count here again once it answers.", PageRig.Text(banner));
        Assert.Equal("settings#engines", banner.QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal($"Everything on this host, at a glance. Every app is in Apps.", PageRig.Text(cut.Find(".gb-lead")));
    }

    [Fact]
    public async Task A_server_that_cant_be_read_is_said_once_and_the_rest_of_the_list_is_there()
    {
        await using var page = await WithServerAsync();
        page.Rig.Proxmox.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.Unauthorized, "authentication failure")
            : null;

        var cut = Apps(page);

        var banner = cut.FindAll(".gb-banner").Single(b => PageRig.Text(b).Contains("can't be read"));
        Assert.StartsWith("Rack can't be read", PageRig.Text(banner));
        Assert.Contains("authentication failure", PageRig.Text(banner));
        Assert.Contains("Its containers show here again once it answers.", PageRig.Text(banner));
        Assert.Equal("settings#engines", banner.QuerySelector("a")!.GetAttribute("href"));
        Assert.NotNull(Row(cut, "postgres", other: false));
        Assert.Empty(cut.FindAll(".gb-engmark"));
    }

    // ---- The app's page ----

    private static IRenderedComponent<AppPageView> AppPage(PageRig page, string key, string? tab = null)
    {
        var cut = page.Show<AppPageView>(p =>
        {
            p.Add(x => x.Key, key);
            if (tab is not null) p.Add(x => x.Tab, tab);
        });
        cut.WaitForAssertion(() => Assert.True(cut.FindAll("h1").Count > 0 || cut.FindAll(".gb-empty, .gb-card").Count > 0), Wait);
        return cut;
    }

    [Fact]
    public async Task A_servers_containers_page_is_its_overview_alone_with_what_its_server_knows()
    {
        await using var page = await WithServerAsync();
        var cut = AppPage(page, "pve-1~shop");
        cut.WaitForAssertion(() => Assert.Contains("VMID", PageRig.Text(cut.Find("dl.gb-engine-facts"))), Wait);

        Assert.Equal("shop", cut.Find("h1").TextContent);
        Assert.Contains("On Rack", PageRig.Text(cut.Find(".gb-hero-meta")));
        Assert.Contains("nginx:1.29-alpine", PageRig.Text(cut.Find(".gb-hero-meta")));
        // No tabs: what it can't have there yet is said once.
        Assert.Empty(cut.FindAll("nav.gb-tabbar"));
        Assert.Equal("Logs, Terminal and Files come with Gitberth's agent, in containers Gitberth deploys.", PageRig.Text(cut.Find(".gb-engine-note")));
        // Its own address, to open; Proxmox's own page for it.
        Assert.Equal("http://10.1.1.121:8080", cut.Find(".gb-hero-actions a[href^='http://']").GetAttribute("href"));
        var console = cut.FindAll("a").Where(a => a.GetAttribute("href") == "https://pve.test:8006/#v1:0:=lxc%2F101").ToList();
        Assert.Equal("_blank", Assert.Single(console).GetAttribute("target"));
        Assert.Contains("Open in Proxmox", PageRig.Text(console[0]));
        // What its server knows of it.
        var facts = PageRig.Text(cut.Find("dl.gb-engine-facts"));
        Assert.Equal("Server Rack (pve.test:8006) Node pve VMID 101 Tags gitberth CPUs 1 Memory 512 MiB Disk 1 GiB on local-lvm Starts at boot No", facts);
        var stats = PageRig.Text(cut.Find(".gb-hero-stats"));
        Assert.Contains("Cores 1 its share", stats);
        Assert.Contains("Starts at boot No", stats);
        // Its addresses card, and nothing of this host's (no settings, no logs, no update).
        Assert.Contains("http://10.1.1.121:8080", PageRig.Text(cut.FindAll(".gb-card").First(c => PageRig.Text(c).StartsWith("Addresses", StringComparison.Ordinal))));
        Assert.Empty(cut.FindAll("a[href$='/settings'], a[href$='/logs']"));
        Assert.DoesNotContain("Check for updates", cut.Markup);
        Assert.DoesNotContain("pve-1~", PageRig.Text(cut.Find("section.gb-hero")));
        Assert.DoesNotContain("pve-1~", PageRig.Text(cut.Find(".gb-split")));

        // A tab's address: the same page, without tabs.
        var logs = AppPage(page, "pve-1~shop", "logs");
        logs.WaitForAssertion(() => Assert.Single(logs.FindAll(".gb-engine-note")), Wait);
        Assert.Empty(logs.FindAll("nav.gb-tabbar"));
    }

    [Fact]
    public async Task Its_page_starts_stops_and_restarts_it_through_its_own_engine()
    {
        await using var page = await WithServerAsync();
        var cut = AppPage(page, "pve-1~postgres");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("button[aria-label='Stop postgres']")), Wait);
        // No web port: Proxmox's own page is the main action, and its address is there to copy.
        Assert.Contains("gb-btn--primary", cut.FindAll(".gb-hero-actions a").Single(a => PageRig.Text(a).Contains("Open in Proxmox")).ClassName);
        Assert.Contains("10.1.2.102", PageRig.Text(cut.Find(".gb-hero-addrs")));
        Assert.Contains("Starts at boot Yes", PageRig.Text(cut.Find(".gb-hero-stats")));

        await page.PressAsync(() => cut.Find("button[aria-label='Restart postgres']"));
        Assert.Equal(["POST nodes/pve/lxc/102/status/shutdown", "POST nodes/pve/lxc/102/status/start"], Changes(page));
        await AnswerAsync(page, cut.Find("button[aria-label='Stop postgres']"), "Stop postgres?", "Stop");
        Assert.Equal("POST nodes/pve/lxc/102/status/shutdown", Changes(page)[^1]);
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("button[aria-label='Start postgres']")), Wait);
        await page.PressAsync(() => cut.Find("button[aria-label='Start postgres']"));
        Assert.Equal("POST nodes/pve/lxc/102/status/start", Changes(page)[^1]);
        Assert.Empty(page.Rig.Engine.Writes);
    }

    [Fact]
    public async Task A_page_whose_container_or_server_isnt_there_says_so_by_name()
    {
        await using var page = await WithServerAsync();

        var gone = AppPage(page, "pve-1~gone");
        gone.WaitForAssertion(() => Assert.Contains("gone isn't on Rack", PageRig.Text(gone.Find(".gb-card"))), Wait);
        Assert.Contains("Rack doesn't list a container called gone now.", PageRig.Text(gone.Find(".gb-card")));
        var noServer = AppPage(page, "pve-9~web");
        noServer.WaitForAssertion(() => Assert.Contains("There's no web here any more", PageRig.Text(noServer.Find(".gb-card"))), Wait);
        Assert.Contains("The server it was on isn't in Settings › Engines any more.", PageRig.Text(noServer.Find(".gb-card")));

        // Read lately, then down: its page shows what it listed then, and says why that's not current.
        page.Rig.Proxmox.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.Unauthorized, "authentication failure")
            : null;
        var stale = AppPage(page, "pve-1~shop");
        stale.WaitForAssertion(() => Assert.Contains("Rack can't be read", PageRig.Text(stale.Find(".gb-banner"))), Wait);
        Assert.Contains("What's shown is what it said last.", PageRig.Text(stale.Find(".gb-banner")));
        Assert.Equal("shop", stale.Find("h1").TextContent);
        // What its server knows isn't read now: said in its card.
        Assert.Contains("Rack can't be read", PageRig.Text(stale.FindAll(".gb-card").Single(c => PageRig.Text(c).StartsWith("On Rack", StringComparison.Ordinal))));

        // Down with nothing read lately: said in place of the page.
        await using var fresh = new PageRig();
        fresh.Rig.Proxmox.App(101, "shop");
        await fresh.Rig.AddServerAsync();
        fresh.Rig.Proxmox.Answer = page.Rig.Proxmox.Answer;
        var down = AppPage(fresh, "pve-1~shop");
        down.WaitForAssertion(() => Assert.Contains("Rack can't be read", PageRig.Text(down.Find(".gb-card"))), Wait);
        Assert.Contains("shop shows here once it answers.", PageRig.Text(down.Find(".gb-card")));
        Assert.DoesNotContain("pve-", PageRig.Text(down.Find(".gb-card")));
    }

    [Fact]
    public async Task A_stopped_container_without_an_address_yet_says_when_it_gets_one_and_its_charts_follow_its_readings()
    {
        await using var page = await WithServerAsync();
        // cache: stopped, its address from DHCP, so none while it's stopped.
        var cache = AppPage(page, "pve-1~cache");
        cache.WaitForAssertion(() => Assert.NotNull(cache.Find("button[aria-label='Start cache']")), Wait);
        Assert.Contains("It gets its address when it starts", PageRig.Text(cache.Find(".gb-hero-addrs")));
        Assert.Contains("No address yet", PageRig.Text(cache.Find(".gb-split")));
        Assert.Contains("cache gets its address when it starts.", PageRig.Text(cache.Find(".gb-split")));
        Assert.Contains("Not running", PageRig.Text(cache.Find(".gb-split")));

        // shop with readings through its server: its charts, and the longer ranges from the saved ones.
        await page.Rig.Store.AddPointsAsync([("pve-1~shop", new Gitberth.Health.StatsPoint(DateTime.UtcNow.AddSeconds(-5), 12.5, 10, 20, 41_943_040))]);
        await page.Rig.Stats.RestoreAsync(default);
        await page.Rig.Stats.SampleEnginesAsync(default);
        var shop = AppPage(page, "pve-1~shop");
        shop.WaitForAssertion(() => Assert.Equal(3, shop.FindAll(".gb-engine-charts > *").Count), Wait);
        Assert.Contains("CPU 13%", PageRig.Text(shop.Find(".gb-hero-stats")));
        await page.PressAsync(() => shop.FindAll("[aria-label='Time range'] button[role=radio]").Single(b => PageRig.Text(b) == "24 h"));
        shop.WaitForAssertion(() => Assert.Equal("true", shop.FindAll("[aria-label='Time range'] button[role=radio]").Single(b => PageRig.Text(b) == "24 h").GetAttribute("aria-checked")), Wait);
        await page.PressAsync(() => shop.FindAll("[aria-label='Time range'] button[role=radio]").Single(b => PageRig.Text(b) == "6 h"));
        await page.PressAsync(() => shop.FindAll("[aria-label='Time range'] button[role=radio]").Single(b => PageRig.Text(b) == "1 h"));
        Assert.Equal("health#hc-title-pve-1~shop", shop.FindAll("a.gb-card-link").Single(a => PageRig.Text(a).StartsWith("Open in Health", StringComparison.Ordinal)).GetAttribute("href"));

        // Stopped (on the server, by its owner), it has no CPU or memory now: its last readings stay in its charts.
        page.Rig.Proxmox.Guests[101].Status = "stopped";
        await page.Rig.Stats.SampleEnginesAsync(default);
        var stopped = AppPage(page, "pve-1~shop");
        stopped.WaitForAssertion(() => Assert.NotNull(stopped.Find("button[aria-label='Start shop']")), Wait);
        var heroStats = PageRig.Text(stopped.Find(".gb-hero-stats"));
        Assert.Contains("CPU –", heroStats);
        Assert.Contains("Memory –", heroStats);
        Assert.DoesNotContain("of 512 MiB", heroStats);

        // What its server knows, when its inspect can't be read: not read yet.
        page.Rig.Proxmox.Answer = (_, call) => call == "GET nodes/pve/lxc/102/status/current" ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "got timeout") : null;
        var postgres = AppPage(page, "pve-1~postgres");
        postgres.WaitForAssertion(() => Assert.Contains("Not read yet", PageRig.Text(postgres.Find(".gb-split"))), Wait);
        Assert.Contains("What Rack knows of postgres shows here once it's read.", PageRig.Text(postgres.Find(".gb-split")));
    }

    [Fact]
    public async Task Going_from_a_family_apps_page_to_a_servers_containers_page_leaves_the_family_behind()
    {
        await using var page = await WithServerAsync();
        var cut = AppPage(page, "sample-bun-hono");
        cut.WaitForAssertion(() => Assert.Equal("Apps sample-* sample-bun-hono", PageRig.Text(cut.Find(".gb-crumbs"))), Wait);

        // Picked in the top search, or reached with Back: the same page, now a server's container's.
        cut.Render(p => p.Add(x => x.Key, "pve-1~shop"));
        cut.WaitForAssertion(() => Assert.Equal("shop", cut.Find("h1").TextContent), Wait);
        Assert.Equal("Apps shop", PageRig.Text(cut.Find(".gb-crumbs")));
        Assert.Empty(cut.FindAll(".gb-crumbs a[href^='apps?q=']"));
    }

    // Readings of a container through its server: the last two minutes'.
    private static Gitberth.Health.ContainerHealth Readings(string key, DateTime now) => new(key, "lxc", "running", "Up 2 hours", null, null, true,
        41_943_040, 536_870_912, [new(now.AddMinutes(-2), 3, 1, 1, 1 << 20), new(now.AddMinutes(-1), 4, 1, 1, 1 << 20)], [], [], []);

    private static IElement RangeButton(IRenderedComponent<EngineOverview> cut, string label) =>
        cut.FindAll("[aria-label='Time range'] button[role=radio]").Single(b => PageRig.Text(b) == label);

    // The times the CPU chart is given to draw.
    private static List<DateTime> CpuTimes(IRenderedComponent<EngineOverview> cut) =>
        [.. cut.FindComponents<TimeChart>().Single(c => c.Instance.Title == "CPU").Instance.Times];

    [Fact]
    public async Task Its_longer_charts_are_read_again_each_minute_and_another_containers_start_from_the_hour()
    {
        await using var page = await WithServerAsync();
        var now = DateTime.UtcNow;
        // shop's readings of 40 minutes ago, rolled up into the longer charts' 5-minute averages.
        await page.Rig.Store.AddPointsAsync([("pve-1~shop", new Gitberth.Health.StatsPoint(now.AddMinutes(-40), 10, 1, 1, 1 << 20)),
            ("pve-1~shop", new Gitberth.Health.StatsPoint(now.AddMinutes(-38), 12, 1, 1, 1 << 20))]);
        await page.Rig.Store.RollUpAsync(now.AddMinutes(-20));
        var shop = await page.Rig.Catalog.GetAsync("pve-1~shop", "10.1.1.80", otherEngines: true);
        var postgres = await page.Rig.Catalog.GetAsync("pve-1~postgres", "10.1.1.80", otherEngines: true);
        var cut = page.Show<EngineOverview>(p => p.Add(x => x.View, shop!).Add(x => x.Health, Readings("pve-1~shop", now)));
        await page.PressAsync(() => RangeButton(cut, "24 h"));
        cut.WaitForAssertion(() => Assert.NotEmpty(CpuTimes(cut)), Wait);
        var day = CpuTimes(cut);
        Assert.All(day, t => Assert.True(t < now.AddMinutes(-20), $"{t:O} isn't one of the roll-ups"));

        // Another container on the same page: its own charts, from the hour, never shop's day.
        var theirs = Readings("pve-1~postgres", now);
        cut.Render(p => p.Add(x => x.View, postgres!).Add(x => x.Health, theirs));
        Assert.Equal("true", RangeButton(cut, "1 h").GetAttribute("aria-checked"));
        Assert.Equal(theirs.Recent.Select(p => p.Time), CpuTimes(cut));

        // Back on shop's day: a newer 5-minute average shows once a minute has passed (the page draws on every reading).
        cut.Render(p => p.Add(x => x.View, shop!).Add(x => x.Health, Readings("pve-1~shop", now)));
        await page.PressAsync(() => RangeButton(cut, "24 h"));
        Assert.Equal(day, CpuTimes(cut));
        await page.Rig.Store.AddPointsAsync([("pve-1~shop", new Gitberth.Health.StatsPoint(now.AddMinutes(-12), 20, 1, 1, 1 << 20))]);
        await page.Rig.Store.RollUpAsync(now);
        cut.Render();
        Assert.Equal(day, CpuTimes(cut));
        var storedAt = typeof(EngineOverview).GetField("storedAt", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(storedAt);
        await cut.InvokeAsync(() => storedAt.SetValue(cut.Instance, DateTime.UtcNow.AddMinutes(-2)));
        cut.Render();
        cut.WaitForAssertion(() => Assert.Equal(day.Count + 1, CpuTimes(cut).Count), Wait);
    }

    [Fact]
    public async Task The_list_finds_a_servers_containers_by_its_name_and_their_menus_offer_only_what_they_can_do()
    {
        await using var page = await WithServerAsync();
        page.Rig.Proxmox.App(104, "api", notes: "```gitberth\n{\"ExposedPorts\":{\"8080/tcp\":{},\"8081/tcp\":{},\"9090/tcp\":{},\"5432/tcp\":{}}}\n```");
        var cut = Apps(page);

        // Four ports: three shown, the rest counted.
        var api = Row(cut, "api", other: true);
        Assert.Equal(["5432", "8080", "8081", "+1"], api.QuerySelectorAll(".gb-c-ports .gb-pc").Select(PageRig.Text).Take(4));

        // Its menu: its page, its address, Restart and Stop; no logs, settings or network.
        await page.PressAsync(() => Row(cut, "shop", other: true).QuerySelector("button[aria-label='Actions for shop']")!);
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-popover-open .mud-menu-item")), Wait);
        Assert.Equal(["Open its page", "Open 10.1.1.121:8080", "Restart", "Stop"], page.Layer.FindAll(".mud-popover-open .mud-menu-item").Select(PageRig.Text));
        await page.PressAsync(() => Row(cut, "postgres", other: false).QuerySelector("button[aria-label='Actions for postgres']")!);
        page.Layer.WaitForAssertion(() => Assert.Contains("Network", page.Layer.FindAll(".mud-popover-open .mud-menu-item").Select(PageRig.Text)), Wait);
        Assert.Contains("Logs", page.Layer.FindAll(".mud-popover-open .mud-menu-item").Select(PageRig.Text));

        // The server's name finds its containers.
        await cut.Find("#gb-apps-search").TypeAsync("rack");
        Assert.All(cut.FindAll(".gb-alist .gb-arow:not(.gb-arow-head)"), r => Assert.NotNull(r.QuerySelector(".gb-engmark")));
        Assert.Equal(4, cut.FindAll(".gb-alist .gb-arow:not(.gb-arow-head)").Count);
    }

    [Fact]
    public async Task The_top_bars_search_finds_a_servers_container_with_its_mark()
    {
        await using var page = await WithServerAsync();
        var cut = page.Show<Gitberth.Components.Layout.TopSearch>();

        await cut.Find("#gb-search-input").FocusAsync(new FocusEventArgs());
        await cut.Find("#gb-search-input").InputAsync(new ChangeEventArgs { Value = "shop" });

        var hit = cut.FindAll(".gb-search-hit:not(.gb-search-hit--doc)").Single();
        Assert.Equal("apps/pve-1~shop", hit.GetAttribute("href"));
        Assert.Equal("On Rack", hit.QuerySelector(".gb-engmark")!.GetAttribute("aria-label"));
        Assert.Equal("shop", PageRig.Text(hit.QuerySelector(".gb-search-hit-t")!));
    }

    // ---- Health ----

    [Fact]
    public async Task The_health_page_has_the_servers_containers_in_a_group_of_their_own()
    {
        await using var page = await WithServerAsync();
        page.Rig.Engine.Info = """{"Name":"ct101","NCPU":6,"MemTotal":17179869184,"ServerVersion":"29.0.0"}""";
        await page.Rig.Stats.SampleAsync(default);
        await page.Rig.Stats.SampleEnginesAsync(default);
        page.Rig.Proxmox.Guests[101].Uptime += 5;
        await page.Rig.Stats.SampleEnginesAsync(default);

        var cut = page.Show<HealthPage>();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[aria-label='Containers on Rack']")), Wait);

        var group = cut.Find("[aria-label='Containers on Rack']");
        Assert.StartsWith("Rack", PageRig.Text(group.QuerySelector(".gb-grp-title")!));
        Assert.Equal("2 running · read through it every 5 seconds", PageRig.Text(group.QuerySelector(".gb-grp-meta")!));
        var titles = group.QuerySelectorAll("a.gb-arow-title").Select(a => (a.TextContent, a.GetAttribute("href"))).ToList();
        Assert.Contains(("shop", "apps/pve-1~shop"), titles);
        Assert.Contains(("postgres", "apps/pve-1~postgres"), titles);
        // Its group says where they run: no mark on each row.
        Assert.Empty(group.QuerySelectorAll(".gb-engmark"));
        Assert.DoesNotContain("pve-1~", PageRig.Text(group));
        // What happened to them isn't followed here (the events are this host's Docker's): their last hour says –, never "No
        // restarts"; this host's rows say what happened to theirs.
        Assert.Equal(["–", "–"], group.QuerySelectorAll(".gb-hitem .gb-c-ev").Select(PageRig.Text));
        Assert.All(cut.Find("[aria-label='Containers']").QuerySelectorAll(".gb-hitem .gb-c-ev"), e => Assert.NotEqual("–", PageRig.Text(e)));
        // This host's list doesn't count them.
        Assert.DoesNotContain(cut.Find("[aria-label='Containers']").QuerySelectorAll("a.gb-arow-title"), a => a.TextContent == "shop");

        // Its charts: nothing of Gitberth's own to switch, schedule or rename for it.
        await page.PressAsync(() => cut.Find("[aria-label='Containers on Rack'] button[aria-label=\"Show shop's charts\"]"));
        var body = cut.Find("[aria-label='Containers on Rack'] .gb-hbody");
        Assert.Empty(body.QuerySelectorAll("[id^='hc-gather-']"));
        Assert.DoesNotContain("Rename", PageRig.Text(body));
        Assert.Contains("of 512 MiB", PageRig.Text(group));

        // What's typed finds them too: by name, and by their server's name.
        await page.TypeAsync(() => cut.Find("input[aria-label='Find a container']"), "shop");
        Assert.Equal(["shop"], cut.FindAll("[aria-label='Containers on Rack'] a.gb-arow-title").Select(a => a.TextContent));
        await page.TypeAsync(() => cut.Find("input[aria-label='Find a container']"), "rack");
        Assert.Equal(2, cut.FindAll("[aria-label='Containers on Rack'] a.gb-arow-title").Count);
        await page.PressAsync(() => cut.FindAll("[aria-label='Order'] button[role=radio]").Single(b => PageRig.Text(b) == "A to Z"));
        Assert.Equal(["postgres", "shop"], cut.FindAll("[aria-label='Containers on Rack'] a.gb-arow-title").Select(a => a.TextContent));
        await page.TypeAsync(() => cut.Find("input[aria-label='Find a container']"), "");

        // A server that can't be read: said in its group, its last readings kept.
        page.Rig.Proxmox.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "pveproxy is restarting")
            : null;
        await page.Rig.Stats.SampleEnginesAsync(default);
        var again = page.Show<HealthPage>();
        again.WaitForAssertion(() => Assert.Contains("Its last readings stay until it answers.", PageRig.Text(again.Find("[aria-label='Containers on Rack'] .gb-grp-meta"))), Wait);
        Assert.Equal(2, again.FindAll("[aria-label='Containers on Rack'] .gb-hitem").Count);
    }

    // ---- Settings › Engines ----

    private static IRenderedComponent<EnginesSection> Engines(PageRig page)
    {
        var cut = page.Show<EnginesSection>();
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(".gb-skel"));
            Assert.Contains("Docker 29.9.2", PageRig.Text(cut.Find("[data-engine='home']")));
        }, Wait);
        return cut;
    }

    private static string RowText(IRenderedComponent<EnginesSection> cut, string id) => PageRig.Text(cut.Find($".gb-regrow[data-engine='{id}']"));

    [Fact]
    public async Task A_server_is_added_in_two_steps_its_certificate_checked_then_its_token()
    {
        await using var page = new PageRig();
        var cut = Engines(page);
        Assert.Equal("This host Docker 29.9.2 · where Gitberth itself runs and builds", RowText(cut, "home"));
        Assert.Single(cut.FindAll(".gb-regrow"));

        // Step one: the address, and the certificate it shows, to compare with Proxmox's own.
        await page.PressAsync(() => PageRig.Button(cut, "Add a Proxmox server"));
        Assert.True(PageRig.Button(cut, "It's my server's").HasAttribute("disabled"));
        await page.TypeAsync(() => cut.Find("#eng-address"), "pve.test");
        await page.PressAsync(() => PageRig.Button(cut, "Read its certificate"));
        var cert = PageRig.Text(cut.Find(".gb-engcert"));
        Assert.StartsWith($"Fingerprint {ProxmoxStandIn.Fingerprint} Subject CN=pve.test Issuer CN=Proxmox Virtual Environment Expires 18 Dec 2027", cert);
        Assert.Contains("System › Certificates", cert);
        Assert.Equal("pve.test:8006", cut.Find("#eng-address").GetAttribute("value"));
        await page.PressAsync(() => PageRig.Button(cut, "It's my server's"));

        // Step two: the token, checked there, then what to pick from what it found.
        Assert.Equal("pve.test:8006 · certificate 5A:E1:D6…39:CC:7C Change", PageRig.Text(cut.Find(".gb-engpinned")));
        Assert.True(PageRig.Button(cut, "Add the server").HasAttribute("disabled"));
        await page.TypeAsync(() => cut.Find("#eng-token-id"), ProxmoxStandIn.TokenId);
        await page.TypeAsync(() => cut.Find("#eng-secret"), ProxmoxStandIn.Secret);
        Assert.Equal("password", cut.Find("#eng-secret").GetAttribute("type"));
        await page.PressAsync(() => PageRig.Button(cut, "Check"));
        Assert.Equal("Signed in to Proxmox VE 9.3.1 at pve.test:8006.", PageRig.Text(cut.Find(".gb-engok")));
        Assert.Equal(["pve"], cut.FindAll("#eng-node option").Select(o => o.TextContent));
        Assert.Equal(["local"], cut.FindAll("#eng-templates option").Select(o => o.TextContent));
        Assert.Equal(["local-lvm"], cut.FindAll("#eng-disks option").Select(o => o.TextContent));
        Assert.Equal(["vmbr0"], cut.FindAll("#eng-bridge option").Select(o => o.TextContent));
        Assert.Equal(("9000", "9099"), (cut.Find("#eng-vmid-from").GetAttribute("value"), cut.Find("#eng-vmid-to").GetAttribute("value")));
        // What the numbers are for, and no more than is true: any other container there is started, stopped or restarted
        // on a click, so neither the field nor its tip says Gitberth never touches it.
        var numbers = cut.FindAll(".gb-field").Single(f => f.QuerySelector("label[for='eng-vmid-from']") is not null);
        Assert.Equal("The numbers Gitberth's own containers will take there, the only ones it makes or changes. It starts, stops or restarts any other only when you click.",
            PageRig.Text(numbers.QuerySelector(".gb-help")!));
        Assert.Equal("The numbers (VMIDs) Gitberth's own containers will take on this server, the only ones it makes or changes. It starts, stops or restarts any other container there only when you click.",
            Gitberth.Help.TipCatalog.Bundled.Find("settings.engines.vmids")!.Text);
        Assert.Equal("Proxmox pve.test", cut.Find("#eng-name").GetAttribute("placeholder"));
        await page.TypeAsync(() => cut.Find("#eng-name"), "Rack");
        await page.PressAsync(() => PageRig.Button(cut, "Add the server"));

        Assert.Equal((Severity.Success, "Added Rack."), page.Said[^1]);
        Assert.Equal("Rack pve.test:8006 · node pve added " + DateTime.Now.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture) + " Test Edit Remove",
            RowText(cut, "pve-1"));
        Assert.Empty(cut.FindAll(".gb-engform"));
        Assert.DoesNotContain(ProxmoxStandIn.Secret, cut.Markup);
        Assert.Equal(["home", "pve-1"], page.Rig.Engines.All.Select(e => e.Id));
        Assert.Contains(page.Audit.Entries, e => e.Action == "settings.engine.added");
    }

    [Fact]
    public async Task A_server_is_edited_without_its_secret_tested_and_removed_after_asking()
    {
        await using var page = new PageRig();
        await page.Rig.AddServerAsync();
        page.Rig.Proxmox.App(101, "shop");
        // How it is, as the stats read it a moment ago.
        await page.Rig.Stats.SampleEnginesAsync(default);
        var cut = Engines(page);
        Assert.StartsWith("Rack pve.test:8006 · node pve", RowText(cut, "pve-1"));
        Assert.Contains("· connected", RowText(cut, "pve-1"));

        // Edit: the same form at its second step, what's saved filled in but the secret, the choices read again at once.
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Edit"));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".gb-engok")), Wait);
        Assert.Equal(ProxmoxStandIn.TokenId, cut.Find("#eng-token-id").GetAttribute("value"));
        Assert.Equal("", cut.Find("#eng-secret").GetAttribute("value") ?? "");
        Assert.Equal("Saved", cut.Find("#eng-secret").GetAttribute("placeholder"));
        Assert.Equal("Rack", cut.Find("#eng-name").GetAttribute("value"));
        await page.TypeAsync(() => cut.Find("#eng-name"), "Rack 2");
        await page.PressAsync(() => PageRig.Button(cut, "Save"));
        Assert.Equal((Severity.Success, "Saved Rack 2."), page.Said[^1]);
        Assert.StartsWith("Rack 2 ", RowText(cut, "pve-1"));

        // Test: what it found, said and kept on its row.
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Test"));
        Assert.Equal((Severity.Success, "Rack 2 answers: Proxmox VE 9.3.1, with 1 container."), page.Said[^1]);
        Assert.Contains("Proxmox VE 9.3.1, 1 container", RowText(cut, "pve-1"));

        // Remove: asked first, and the containers stay on it.
        var asking = PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Remove").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Remove Rack 2?", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        Assert.Contains("Gitberth forgets the server and its token. Its containers stay on it as they are, and leave Gitberth's lists.", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await page.PressAsync(() => PageRig.Button(page.Layer, "Cancel"));
        await asking.WaitAsync(Wait);
        Assert.NotNull(cut.Find(".gb-regrow[data-engine='pve-1']"));
        await AnswerAsync(page, PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Remove"), "Remove Rack 2?", "Remove");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-regrow[data-engine='pve-1']")), Wait);
        Assert.Equal((Severity.Info, "Removed Rack 2. Its containers are still on it."), page.Said[^1]);
        Assert.Equal(["home"], page.Rig.Engines.All.Select(e => e.Id));
        Assert.Empty(Changes(page));
    }

    [Fact]
    public async Task Every_failure_is_said_in_plain_words_where_it_happens()
    {
        await using var page = new PageRig();
        var cut = Engines(page);
        await page.PressAsync(() => PageRig.Button(cut, "Add a Proxmox server"));

        // No address: said; a certificate that can't be read: the service's own words.
        await page.TypeAsync(() => cut.Find("#eng-address"), "not an address");
        await page.PressAsync(() => PageRig.Button(cut, "Read its certificate"));
        Assert.Equal("No certificate Give the server's address, such as proxmox.lan or proxmox.lan:8443.", PageRig.Text(cut.Find(".gb-banner")));
        page.Certificate = (address, _) => Task.FromException<ProxmoxCertificate>(new Gitberth.Network.EngineException(0, $"Couldn't read the certificate of {address}: Connection refused"));
        await page.TypeAsync(() => cut.Find("#eng-address"), "pve.test");
        Assert.Empty(cut.FindAll(".gb-banner"));
        await page.PressAsync(() => PageRig.Button(cut, "Read its certificate"));
        Assert.Equal("No certificate Couldn't read the certificate of pve.test:8006: Connection refused", PageRig.Text(cut.Find(".gb-banner")));
        Assert.True(PageRig.Button(cut, "It's my server's").HasAttribute("disabled"));

        // A token the server refuses.
        page.Certificate = (_, _) => Task.FromResult(new ProxmoxCertificate(ProxmoxStandIn.Fingerprint, "CN=pve.test", "CN=Proxmox Virtual Environment", new DateTime(2027, 12, 18, 0, 0, 0, DateTimeKind.Utc)));
        await page.PressAsync(() => PageRig.Button(cut, "Read its certificate"));
        await page.PressAsync(() => PageRig.Button(cut, "It's my server's"));
        await page.TypeAsync(() => cut.Find("#eng-token-id"), ProxmoxStandIn.TokenId);
        await page.TypeAsync(() => cut.Find("#eng-secret"), "wrong");
        page.Rig.Proxmox.Answer = (request, _) => request.Headers.TryGetValues("Authorization", out var sent) && sent.Single().EndsWith("=wrong", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.Unauthorized, "authentication failure")
            : null;
        await page.PressAsync(() => PageRig.Button(cut, "Check"));
        var refused = PageRig.Text(cut.Find(".gb-banner"));
        Assert.StartsWith("Not signed in Proxmox at pve.test:8006 refused the API token", refused);
        Assert.Contains("authentication failure", refused);
        Assert.True(PageRig.Button(cut, "Add the server").HasAttribute("disabled"));

        // A range of numbers that isn't one: not saved, and why.
        await page.TypeAsync(() => cut.Find("#eng-secret"), ProxmoxStandIn.Secret);
        await page.PressAsync(() => PageRig.Button(cut, "Check"));
        await page.TypeAsync(() => cut.Find("#eng-vmid-from"), "9100");
        await page.TypeAsync(() => cut.Find("#eng-vmid-to"), "9000");
        await page.PressAsync(() => PageRig.Button(cut, "Add the server"));
        Assert.StartsWith("Not saved Give the container numbers", PageRig.Text(cut.Find(".gb-banner")));
        Assert.Contains("(not 9100-9000)", PageRig.Text(cut.Find(".gb-banner")));
        await page.TypeAsync(() => cut.Find("#eng-vmid-from"), "x");
        await page.PressAsync(() => PageRig.Button(cut, "Add the server"));
        Assert.Contains("(not -1-9000)", PageRig.Text(cut.Find(".gb-banner")));

        // Change goes back to the address (and so to its certificate); Cancel closes the form.
        await page.PressAsync(() => cut.Find(".gb-engpinned button"));
        Assert.NotNull(cut.Find("#eng-address"));
        Assert.Empty(cut.FindAll(".gb-engcert"));
        await page.PressAsync(() => PageRig.Button(cut, "Cancel"));
        Assert.Empty(cut.FindAll(".gb-engform"));
        Assert.Empty(page.Rig.Engines.All.Skip(1));
    }

    [Fact]
    public async Task A_server_whose_secret_cant_be_read_any_more_says_so_and_asks_for_it()
    {
        await using var page = new PageRig();
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            var row = ProxmoxStandIn.Row();
            row.ProtectedTokenSecret = "not something Gitberth's keys made";
            db.Engines.Add(row);
            await db.SaveChangesAsync();
        }
        await page.Rig.Engines.LoadAsync();
        var cut = Engines(page);

        Assert.Contains("needs its token's secret again", RowText(cut, "pve-1"));
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Edit"));
        Assert.Equal("Its secret is needed again Gitberth can't read its saved secret any more: give it again, then Check.", PageRig.Text(cut.Find(".gb-banner")));
        Assert.Equal("", cut.Find("#eng-secret").GetAttribute("value") ?? "");
        // Closed again from its row.
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Close"));
        Assert.Empty(cut.FindAll(".gb-engform"));
    }

    [Fact]
    public async Task An_offline_node_is_offered_but_not_pickable_and_a_test_that_fails_is_kept_on_its_row()
    {
        await using var page = new PageRig();
        page.Rig.Proxmox.Nodes.Add(new() { ["node"] = "away", ["status"] = "offline", ["maxcpu"] = 8, ["maxmem"] = 1L });
        var cut = Engines(page);
        await page.PressAsync(() => PageRig.Button(cut, "Add a Proxmox server"));
        await page.TypeAsync(() => cut.Find("#eng-address"), "pve.test");
        await page.PressAsync(() => PageRig.Button(cut, "Read its certificate"));
        await page.PressAsync(() => PageRig.Button(cut, "It's my server's"));
        await page.TypeAsync(() => cut.Find("#eng-token-id"), ProxmoxStandIn.TokenId);
        await page.TypeAsync(() => cut.Find("#eng-secret"), ProxmoxStandIn.Secret);
        await page.PressAsync(() => PageRig.Button(cut, "Check"));

        Assert.Equal(["away (offline)", "pve"], cut.FindAll("#eng-node option").Select(o => o.TextContent));
        Assert.True(cut.Find("#eng-node option[value='away']").HasAttribute("disabled"));
        Assert.Equal("pve", cut.Find("#eng-node").GetAttribute("value"));
        // Picking the node again keeps what's picked of its own.
        await page.ChangeToAsync(() => cut.Find("#eng-node"), "pve");
        await page.ChangeToAsync(() => cut.Find("#eng-templates"), "local");
        await page.ChangeToAsync(() => cut.Find("#eng-disks"), "local-lvm");
        await page.ChangeToAsync(() => cut.Find("#eng-bridge"), "vmbr0");
        await page.PressAsync(() => PageRig.Button(cut, "Add the server"));
        Assert.Equal((Severity.Success, "Added Proxmox pve.test."), page.Said[^1]);

        // Down: as the stats find it, then as its test does, which is said and kept on its row until the next.
        page.Rig.Proxmox.Answer = (_, call) => call == "GET version" || call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.ServiceUnavailable, "pveproxy is restarting")
            : null;
        await page.Rig.Stats.SampleEnginesAsync(default);
        var later = Engines(page);
        Assert.Contains("· can't be read now", RowText(later, "pve-1"));
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Test"));
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("pveproxy is restarting", page.Said[^1].Text);
        Assert.Contains("didn't answer as it should", RowText(cut, "pve-1"));
        Assert.NotNull(cut.Find(".gb-regrow[data-engine='pve-1'] .gb-engrow-warn"));
    }

    [Fact]
    public async Task What_the_engines_or_gitberths_own_data_cant_say_is_said_where_it_happens()
    {
        await using var page = new PageRig();
        // This host's engine doesn't say its version.
        page.Rig.Engine.Answers = request => request.RequestUri!.AbsolutePath.EndsWith("/version", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"message":"busy"}""") }
            : null;
        var cut = page.Show<EnginesSection>();
        cut.WaitForAssertion(() => Assert.Contains("(its version can't be read now)", PageRig.Text(cut.Find("[data-engine='home']"))), Wait);
        page.Rig.Engine.Answers = null;

        // A certificate read that breaks, and a check that breaks: their own words.
        await page.PressAsync(() => PageRig.Button(cut, "Add a Proxmox server"));
        await page.TypeAsync(() => cut.Find("#eng-address"), "pve.test");
        page.Certificate = (_, _) => throw new InvalidOperationException("The reader broke.");
        await page.PressAsync(() => PageRig.Button(cut, "Read its certificate"));
        Assert.Equal("No certificate The reader broke.", PageRig.Text(cut.Find(".gb-banner")));
        page.Certificate = (_, _) => Task.FromResult(new ProxmoxCertificate(ProxmoxStandIn.Fingerprint, "CN=pve.test", "CN=Proxmox Virtual Environment", new DateTime(2027, 12, 18, 0, 0, 0, DateTimeKind.Utc)));
        await page.PressAsync(() => PageRig.Button(cut, "Read its certificate"));
        await page.PressAsync(() => PageRig.Button(cut, "It's my server's"));
        await page.TypeAsync(() => cut.Find("#eng-token-id"), ProxmoxStandIn.TokenId);
        await page.TypeAsync(() => cut.Find("#eng-secret"), ProxmoxStandIn.Secret);
        page.Rig.Proxmox.Answer = (_, call) => call == "GET version" ? throw new InvalidOperationException("The handler broke.") : (HttpResponseMessage?)null;
        await page.PressAsync(() => PageRig.Button(cut, "Check"));
        Assert.Equal("Not signed in The handler broke.", PageRig.Text(cut.Find(".gb-banner")));
        page.Rig.Proxmox.Answer = null;
        await page.PressAsync(() => PageRig.Button(cut, "Check"));

        // Gitberth's own data gone as it saves: not saved, and why.
        await PageSteps.LoseAsync(page, "Engines");
        await page.PressAsync(() => PageRig.Button(cut, "Add the server"));
        Assert.StartsWith("Not saved", PageRig.Text(cut.Find(".gb-banner")));
        Assert.Contains("no such table: Engines", PageRig.Text(cut.Find(".gb-banner")));
        await PageSteps.FindAsync(page, "Engines");
        await page.PressAsync(() => PageRig.Button(cut, "Add the server"));
        Assert.Equal((Severity.Success, "Added Proxmox pve.test."), page.Said[^1]);

        // Gone again: Test, Edit and Remove each say so; a fresh look at the section too.
        await PageSteps.LoseAsync(page, "Engines");
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Test"));
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("no such table: Engines", page.Said[^1].Text);
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Edit"));
        Assert.Contains("no such table: Engines", PageRig.Text(cut.Find(".gb-banner")));
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Close"));
        await AnswerAsync(page, PageRig.Button(cut.Find(".gb-regrow[data-engine='pve-1']"), "Remove"), "Remove Proxmox pve.test?", "Remove");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("no such table: Engines", page.Said[^1].Text);
        var again = page.Show<EnginesSection>();
        again.WaitForAssertion(() => Assert.Contains(page.Said, s => s.Severity == Severity.Error && s.Text.Contains("no such table: Engines")), Wait);
        Assert.NotNull(again.Find("[data-engine='home']"));
        await PageSteps.FindAsync(page, "Engines");
    }

    [Fact]
    public async Task A_server_gitberths_apps_run_on_says_so_up_front_and_offers_no_remove_that_would_be_refused()
    {
        await using var page = new PageRig();
        await page.Rig.AddServerAsync();
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            db.Apps.Add(new Gitberth.Data.AppDefinition { Name = "Shop", Slug = "shop", EngineId = "pve-1" });
            await db.SaveChangesAsync();
        }

        var cut = Engines(page);
        cut.WaitForAssertion(() => Assert.Equal("Shop runs on Rack: delete it first, or Gitberth couldn't reach it any more.",
            PageRig.Text(cut.Find("[data-engine-keeps='pve-1']"))), Wait);
        Assert.DoesNotContain(cut.Find(".gb-regrow[data-engine='pve-1']").QuerySelectorAll("button"), b => b.TextContent.Contains("Remove", StringComparison.Ordinal));

        // Once the app is gone, Remove is offered again (asked first, as before).
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Slug == "shop").ExecuteDeleteAsync();
        var again = Engines(page);
        again.WaitForAssertion(() => Assert.NotNull(PageRig.Button(again.Find(".gb-regrow[data-engine='pve-1']"), "Remove")), Wait);
        Assert.Empty(again.FindAll("[data-engine-keeps]"));
    }

    // A click that asks first (a MudBlazor message box): the question shows, it's answered, and the click finishes.
    private static async Task AnswerAsync(PageRig page, IElement button, string question, string answer)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains(question, PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await page.PressAsync(() => PageRig.Button(page.Layer, answer));
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-dialog")), Wait);
    }
}
