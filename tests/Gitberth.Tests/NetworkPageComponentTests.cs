using System.Reflection;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Pages;
using Gitberth.Data;
using Gitberth.Health;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// The Network page (/network, the sidebar's Network) as someone sees and uses it, on CT 101's containers, networks and
/// /proc from the fixtures: the strip of the host's figures, every host port and who holds it (folded runs opened and shown
/// in full), the port check as it's typed, the filter's groups, Docker's networks opened to who's on them, and what the
/// page says while Docker is read, when it can't be, and when a refresh fails.
/// </summary>
public sealed class NetworkPageComponentTests
{
    // Generous: a full run on a busy host can hold a page's reads for seconds; a passing test never waits it out.
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task While_Docker_is_read_the_page_says_so_then_shows_every_port_and_network()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.PublicHost, "10.1.1.80");
        page.Rig.Engine.Info = """{"Name":"ct101","NCPU":4,"MemTotal":8589934592,"ServerVersion":"29.9.2"}""";
        await page.Rig.Stats.SampleAsync(CancellationToken.None);
        var docker = new TaskCompletionSource();
        page.Rig.Engine.BeforeRequest = _ => docker.Task;
        try
        {
            var cut = page.Show<NetworkPage>();

            // Docker hasn't answered: the figures and both cards say they're being read, and nothing claims to be live.
            Assert.Equal(2, cut.FindAll(".gb-hs-sub").Count(s => s.TextContent == "Reading…"));
            Assert.Equal(5, cut.FindAll(".gb-skel").Count);
            Assert.Empty(cut.FindAll(".gb-pill2"));
            Assert.Empty(cut.FindAll(".gb-seg"));

            docker.SetResult();
            Loaded(cut);

            Assert.StartsWith("Live · ", cut.Find(".gb-pill2").TextContent.Trim());
            var strip = cut.FindAll(".gb-hs").Select(Text).ToList();
            Assert.Equal("LAN address 10.1.1.80 Every LAN address here starts with it", strip[0]);
            Assert.Matches(@"^Host ports \d+ in use \d+ on the LAN · \d+ host only$", strip[1]);
            Assert.Equal("Networks 6 networks 4 on gitberth, the shared one", strip[2]);
            Assert.Equal("Docker 29.9.2 The engine on ct101", strip[3]);
            Assert.Equal("settings#network", cut.Find("a.gb-hs").GetAttribute("href"));

            var rows = Rows(cut);
            Assert.Contains("22 /tcp SSH On the host LAN –", rows);
            Assert.Contains("3000 /tcp orb gb-orb LAN 80", rows);
            Assert.Contains("8080 /tcp gitberth Gitberth itself LAN 8080", rows);
            Assert.Contains("9100 /tcp sample-index LAN 80 Stopped", rows);
            Assert.Contains("25 /tcp A program on the host Outside Docker Host only –", rows);
            // Each container links to its page, the host's own to nothing.
            Assert.Equal("apps/gb-kanban", cut.FindAll("a.gb-np-who").Single(a => a.TextContent.Contains("Kanban")).GetAttribute("href"));
            Assert.StartsWith("Read at ", cut.Find(".gb-np-foot").TextContent.Trim());
            Assert.Contains("like cloudflare-tunnel, show up as a program on the host", cut.Find(".gb-np-foot").TextContent);

            Assert.Equal(["gitberth", "gitberth_default", "bridge", "docker_gwbridge", "host", "none"], cut.FindAll(".gb-np-netitem .gb-np-name").Select(n => n.TextContent).ToList());
            Assert.Equal("6 networks", cut.Find(".gb-card-hint").TextContent);
            // host and none have nothing to list, so they don't open; the others do.
            Assert.Equal(3, cut.FindAll("button.gb-np-net").Count);
            Assert.Equal(3, cut.FindAll(".gb-np-net--still").Count);
        }
        finally
        {
            docker.TrySetResult();
        }
    }

    [Fact]
    public async Task Docker_that_cant_be_read_is_said_and_the_page_reads_it_again_on_its_own()
    {
        await using var page = new PageRig();
        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Connection refused (/var/run/docker.sock)");
        var cut = page.Show<NetworkPage>();

        Loaded(cut);
        Assert.Equal("Docker can't be read Connection refused (/var/run/docker.sock). The page tries again every 15 seconds.", Text(cut.Find(".gb-np-banner")));
        Assert.Contains("Docker's networks couldn't be read", cut.Find("[aria-labelledby=np-nets-t]").TextContent);
        Assert.Empty(cut.FindAll(".gb-np-list"));
        Assert.Empty(cut.FindAll(".gb-pill2"));

        // Docker answers again: the next refresh (every 15 seconds) fills the page in.
        page.Rig.Engine.BeforeRequest = null;
        await RefreshUntilAsync(cut, () => Assert.NotEmpty(cut.FindAll(".gb-np-list")));
        Assert.Empty(cut.FindAll(".gb-np-banner"));
        Assert.StartsWith("Live", cut.Find(".gb-pill2").TextContent.Trim());
        Assert.NotEmpty(cut.FindAll("button.gb-np-net"));
    }

    [Fact]
    public async Task A_refresh_that_fails_keeps_the_last_ports_and_says_the_page_isnt_updating()
    {
        await using var page = new PageRig();
        var cut = page.Show<NetworkPage>();
        Loaded(cut);
        var before = Rows(cut);

        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Docker isn't answering");
        Stopped(page, "gb-orb");
        await RefreshUntilAsync(cut, () => Assert.StartsWith("Not updating · ", cut.Find(".gb-pill2").TextContent.Trim()));
        Assert.Contains("gb-tone-warn", cut.Find(".gb-pill2").ClassName);
        Assert.Equal("Docker can't be read Docker isn't answering. The page tries again every 15 seconds.", Text(cut.Find(".gb-np-banner")));
        // The ports as last read stay listed.
        Assert.Equal(before, Rows(cut));
    }

    [Fact]
    public async Task A_database_that_cant_be_read_is_said_on_both_cards()
    {
        await using var page = new PageRig();
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; ALTER TABLE Apps RENAME TO AppsGone;");
        var cut = page.Show<NetworkPage>();

        cut.WaitForAssertion(() => Assert.Contains("no such table: Apps", cut.Find(".gb-np-banner").TextContent), Wait);
        Assert.Contains("Docker's networks couldn't be read", cut.Find("[aria-labelledby=np-nets-t]").TextContent);
        Assert.Contains("no such table: Apps", cut.Find("[aria-labelledby=np-nets-t]").TextContent);
    }

    [Fact]
    public async Task The_filter_shows_the_containers_or_the_hosts_own_ports_and_says_when_there_are_none()
    {
        await using var page = new PageRig();
        var cut = page.Show<NetworkPage>();
        Loaded(cut);
        var all = Rows(cut).Count;
        var options = cut.FindAll(".gb-seg-btn").Select(b => Text(b)).ToList();
        Assert.Equal(3, options.Count);
        Assert.StartsWith("All ", options[0]);

        await ChooseAsync(page, cut, "Containers");
        var containers = Rows(cut);
        Assert.Contains(containers, r => r.Contains("Kanban"));
        Assert.DoesNotContain(containers, r => r.Contains("SSH") || r.Contains("A program on the host"));

        await ChooseAsync(page, cut, "The host");
        var host = Rows(cut);
        Assert.Contains(host, r => r.Contains("SSH"));
        Assert.DoesNotContain(host, r => r.Contains("Kanban"));
        Assert.Equal(all, containers.Count + host.Count);

        await ChooseAsync(page, cut, "All");
        Assert.Equal(all, Rows(cut).Count);
    }

    [Fact]
    public async Task A_host_with_nothing_on_its_ports_says_so()
    {
        await using var page = new PageRig();
        foreach (var name in new[] { "postgres", "gitberth", "cloudflare-tunnel", "gb-orb", "gb-kanban", "sample-bun-elysia", "sample-bun-hono", "sample-index" })
            page.Rig.Engine.Remove(name);
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            db.Apps.RemoveRange(db.Apps);
            await db.SaveChangesAsync();
        }
        // The host's sockets, with nothing listening.
        foreach (var table in new[] { "/proc/net/tcp", "/proc/net/tcp6", "/proc/net/udp", "/proc/net/udp6" })
            page.Proc[table] = page.Proc[table].Split('\n')[0] + "\n";
        var cut = page.Show<NetworkPage>();

        Loaded(cut);
        Assert.Contains("Nothing holds a host port", cut.Find("[aria-labelledby=np-ports-t]").TextContent);
        Assert.Contains("No container publishes a port and nothing on the host listens on one.", cut.Find("[aria-labelledby=np-ports-t]").TextContent);

        await ChooseAsync(page, cut, "Containers");
        Assert.Contains("Nothing in this group", cut.Find("[aria-labelledby=np-ports-t]").TextContent);
        Assert.Contains("Show all host ports to see the rest.", cut.Find("[aria-labelledby=np-ports-t]").TextContent);
    }

    [Fact]
    public async Task Checking_a_port_as_its_typed_says_who_holds_it_and_links_to_them()
    {
        await using var page = new PageRig();
        var cut = page.Show<NetworkPage>();
        Loaded(cut);
        var box = cut.Find("input[aria-label='Check a port']");

        await box.InputAsync("3001");
        cut.WaitForAssertion(() => Assert.Equal("3001/tcp is used by Kanban, port 3000. Open Kanban", Answer(cut)), Wait);
        Assert.Equal("apps/gb-kanban", cut.Find(".gb-np-answer-link").GetAttribute("href"));
        Assert.Contains("gb-tone-warn", cut.Find(".gb-np-answer").ClassName);
        Assert.Equal("3001", cut.Find("input[aria-label='Check a port']").GetAttribute("value"));

        await box.InputAsync("65000");
        cut.WaitForAssertion(() => Assert.Contains("gb-tone-good", cut.Find(".gb-np-answer").ClassName), Wait);
        Assert.StartsWith("65000/tcp is free", Answer(cut));
        Assert.Empty(cut.FindAll(".gb-np-answer-link"));

        await box.InputAsync("web");
        cut.WaitForAssertion(() => Assert.Equal("Type a port between 1 and 65535, like 5433 or 53/udp.", Answer(cut)), Wait);
        Assert.Equal("gb-np-answer", cut.Find(".gb-np-answer").ClassName.Trim());

        // Typed quickly, only the last is answered.
        var first = box.InputAsync("2");
        await box.InputAsync("22");
        await first;
        cut.WaitForAssertion(() => Assert.Equal("22/tcp is SSH on the host.", Answer(cut)), Wait);

        await box.InputAsync(" ");
        cut.WaitForAssertion(() => Assert.Equal("", Answer(cut)), Wait);

        // The ✕ clears what was typed and its answer.
        await box.InputAsync("53/udp");
        cut.WaitForAssertion(() => Assert.NotEqual("", Answer(cut)), Wait);
        await cut.Find("button[aria-label=Clear]").PressAsync();
        Assert.Equal("", Answer(cut));
        Assert.Null(cut.Find("input[aria-label='Check a port']").GetAttribute("value"));
        Assert.Empty(cut.FindAll("button[aria-label=Clear]"));
    }

    [Fact]
    public async Task A_typed_port_is_answered_again_on_each_refresh_and_a_check_that_fails_says_why()
    {
        await using var page = new PageRig();
        var cut = page.Show<NetworkPage>();
        Loaded(cut);
        var box = cut.Find("input[aria-label='Check a port']");
        await box.InputAsync("9100");
        cut.WaitForAssertion(() => Assert.StartsWith("9100/tcp is used by sample-index (stopped)", Answer(cut)), Wait);

        // sample-index is gone: the next refresh answers the same question again.
        page.Rig.Engine.Remove("sample-index");
        Stopped(page, "sample-index");
        await RefreshUntilAsync(cut, () => Assert.StartsWith("9100/tcp is free", Answer(cut)));

        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Docker isn't answering");
        Stopped(page, "gb-orb");
        await box.InputAsync("3000");
        cut.WaitForAssertion(() => Assert.Equal("Couldn't check it: Docker isn't answering", Answer(cut)), Wait);
        Assert.Equal("gb-np-answer", cut.Find(".gb-np-answer").ClassName.Trim());
    }

    [Fact]
    public async Task A_run_of_similar_containers_folds_into_one_line_that_opens_to_each_and_to_all_of_them()
    {
        await using var page = new PageRig();
        // sample-index, -bun-elysia and -bun-hono hold 9100-9102 (stopped); eleven more hold 9103-9113, one on the host
        // only, one restarting.
        for (var port = 9103; port <= 9113; port++)
            Sample(page, $"sample-{port}", port, ip: port == 9105 ? "127.0.0.1" : "0.0.0.0", state: port == 9104 ? "restarting" : "exited");
        var cut = page.Show<NetworkPage>();
        Loaded(cut);

        // Fourteen containers (one restarting, the rest stopped), reached on the LAN and on the host only, going to 80 or 3000.
        var fold = cut.Find(".gb-np-row--fold");
        Assert.Equal("9100–9113 /tcp 14 containers Named sample-* Mixed Several ports 14 stopped", Text(fold));
        var open = cut.Find("button.gb-np-foldbtn");
        Assert.Equal("false", open.GetAttribute("aria-expanded"));
        Assert.Equal("Show the 14 containers whose names start with sample-", open.GetAttribute("aria-label"));
        Assert.Empty(cut.FindAll(".gb-np-sublist"));

        await open.PressAsync();
        // The first dozen, then all of them.
        Assert.Equal(12, cut.FindAll(".gb-np-sublist .gb-np-row--sub").Count);
        Assert.Equal("true", cut.Find("button.gb-np-foldbtn").GetAttribute("aria-expanded"));
        var subRows = cut.FindAll(".gb-np-sublist .gb-np-row--sub").Select(Text).ToList();
        Assert.Contains("9104 /tcp sample-9104 LAN 80 Restarting", subRows);
        Assert.Contains("9105 /tcp sample-9105 Host only 80 Stopped", subRows);
        await PageRig.Button(cut, "Show all 14").PressAsync();
        Assert.Equal(14, cut.FindAll(".gb-np-sublist .gb-np-row--sub").Count);

        // The chevron closes it; opened again, it's back to the first dozen.
        await cut.Find(".gb-np-chev").PressAsync();
        Assert.Empty(cut.FindAll(".gb-np-sublist"));
        await cut.Find(".gb-np-chev").PressAsync();
        Assert.Equal(12, cut.FindAll(".gb-np-sublist .gb-np-row--sub").Count);
    }

    [Fact]
    public async Task Each_holder_shows_its_tags_who_reaches_it_and_the_name_it_goes_by()
    {
        await using var page = new PageRig();
        // orb has two domains; a saved port no container has yet; a deploy of kanban beside it; a container on one address.
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "orb.example.com" });
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "www.orb.example.com" });
        await page.Rig.AddAsync(new PortMapping { AppId = page.Rig.KanbanId, ContainerPort = 9229, HostPort = 9229 });
        page.Rig.Engine.AddLike("gb-kanban", "gb-kanban-new");
        Sample(page, "lan-web", 9300, ip: "10.1.1.80", state: "exited");
        // A container kept as an app that goes by another name in Gitberth.
        Sample(page, "postgres-copy", 9400, state: "exited");
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            db.Apps.Add(new AppDefinition { Name = "Main DB", Slug = "pg-copy", Source = Gitberth.Apps.AppSource.Existing, Container = "postgres-copy" });
            await db.SaveChangesAsync();
        }
        var cut = page.Show<NetworkPage>();
        Loaded(cut);

        var rows = Rows(cut);
        Has(rows, "3000 /tcp orb gb-orb LAN 80 2 domains");
        Has(rows, "9229 /tcp Kanban gb-kanban LAN 9229 Saved, not live");
        Has(rows, "3001 /tcp Kanban A deploy's container: gb-kanban-new LAN 3000 Deploying");
        Has(rows, "9300 /tcp lan-web 10.1.1.80 80 Stopped");
        Has(rows, "9400 /tcp Main DB postgres-copy LAN 80 Stopped");
        Assert.Equal(["gb-tag--good"], Tags(cut, "2 domains"));
        Assert.Equal(["gb-tag--accent"], Tags(cut, "Saved, not live"));
        Assert.Equal(["gb-tag--outline"], Tags(cut, "Deploying"));
    }

    [Fact]
    public async Task Opening_a_network_lists_who_is_on_it_by_the_names_others_reach_them_by()
    {
        await using var page = new PageRig();
        page.Rig.Engine.AddLike("gb-kanban", "gb-kanban-new");
        var cut = page.Show<NetworkPage>();
        Loaded(cut);

        var gitberth = Network(cut, "gitberth");
        Assert.Equal("false", gitberth.GetAttribute("aria-expanded"));
        Assert.Equal("gitberth: 5 containers. Show who's on it", gitberth.GetAttribute("aria-label"));
        await gitberth.PressAsync();

        var members = Members(cut);
        Has(members, "Kanban kanban gb-kanban 172.21.0.2");
        Has(members, "orb orb gb-orb 172.21.0.3");
        Has(members, "gitberth Gitberth gitberth 172.21.0.5");
        Has(members, "postgres Stopped postgres When it starts");
        Assert.Contains(members, m => m.StartsWith("gb-kanban-new Deploy of Kanban", StringComparison.Ordinal));
        Assert.Equal("apps/gb-orb", cut.FindAll(".gb-np-members a.gb-np-who").First(a => a.TextContent.Contains("orb")).GetAttribute("href"));
        Assert.Equal("true", Network(cut, "gitberth").GetAttribute("aria-expanded"));

        // Docker's default bridge gives no names: it says so, and has no Names column.
        await Network(cut, "bridge").PressAsync();
        var bridge = cut.FindAll(".gb-np-members").Single(m => m.GetAttribute("aria-label") == "Who's on bridge");
        Assert.Contains("Docker's default bridge gives no names", bridge.TextContent);
        Assert.Equal(["Container", "IP address"], bridge.QuerySelectorAll("[role=columnheader]").Select(h => h.TextContent.Trim()).ToList());

        // Each closes again.
        await Network(cut, "gitberth").PressAsync();
        await Network(cut, "bridge").PressAsync();
        Assert.Empty(cut.FindAll(".gb-np-members"));
    }

    [Fact]
    public async Task A_network_with_many_on_it_shows_the_first_dozen_then_all_and_keeps_them_open_across_refreshes()
    {
        await using var page = new PageRig();
        for (var i = 1; i <= 9; i++) page.Rig.Engine.AddLike("postgres", $"db-{i}", state: "exited");
        var cut = page.Show<NetworkPage>();
        Loaded(cut);

        await Network(cut, "gitberth").PressAsync();
        Assert.Equal(12, Members(cut).Count);
        await PageRig.Button(cut, "Show all 13").PressAsync();
        Assert.Equal(13, Members(cut).Count);

        // A refresh reads the open network's members again.
        page.Rig.Engine.Remove("db-9");
        Stopped(page, "db-9");
        await RefreshUntilAsync(cut, () => Assert.Equal(12, Members(cut).Count));
        Assert.Empty(cut.FindAll(".gb-np-members .gb-np-mmore"));
    }

    [Fact]
    public async Task Members_whose_names_cant_be_read_are_listed_without_them()
    {
        await using var page = new PageRig();
        var cut = page.Show<NetworkPage>();
        Loaded(cut);

        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/networks", StringComparison.Ordinal)
            ? throw new InvalidOperationException("The network list broke") : Task.CompletedTask;
        await Network(cut, "gitberth").PressAsync();

        var members = Members(cut);
        Assert.Equal(4, members.Count);
        Assert.All(cut.FindAll(".gb-np-members .gb-np-m-names"), names => Assert.Equal("–", names.TextContent.Trim()));
    }

    [Fact]
    public async Task Own_LAN_addresses_network_shows_its_addresses_as_the_containers_own()
    {
        await using var page = new PageRig();
        page.Rig.Engine.Networks.Add(new JsonObject
        {
            ["Name"] = "gitberth-lan", ["Id"] = new string('a', 64), ["Driver"] = "macvlan", ["Scope"] = "local", ["Internal"] = false,
            ["IPAM"] = new JsonObject { ["Config"] = new JsonArray(new JsonObject { ["Subnet"] = "10.1.1.0/24", ["Gateway"] = "10.1.1.1" }) },
            ["Labels"] = new JsonObject { ["gitberth.managed"] = "true" }, ["Options"] = new JsonObject(),
        });
        var listed = page.Rig.Engine.Listed("gb-orb");
        listed["NetworkSettings"]!["Networks"]!["gitberth-lan"] = new JsonObject { ["IPAddress"] = "10.1.1.230", ["NetworkID"] = new string('a', 64) };
        page.Rig.Engine.Inspect("gb-orb")["NetworkSettings"]!["Networks"]!["gitberth-lan"] = new JsonObject
        {
            ["IPAddress"] = "10.1.1.230", ["Aliases"] = new JsonArray("orb"), ["DNSNames"] = new JsonArray("gb-orb", "orb"),
        };
        // The shared network isn't made yet.
        page.Rig.Engine.Networks.RemoveAll(n => (string?)n["Name"] == "gitberth");
        var cut = page.Show<NetworkPage>();
        Loaded(cut);

        Assert.Equal("Networks 6 networks gitberth isn't made yet", Text(cut.FindAll(".gb-hs")[2]));
        Assert.Contains("Own LAN addresses", Text(Network(cut, "gitberth-lan")));
        await Network(cut, "gitberth-lan").PressAsync();
        var lan = cut.Find(".gb-np-members");
        Assert.Equal("network.members.column.own-lan-ip", lan.QuerySelector(".gb-np-m-ip")!.GetAttribute("data-tip"));
        Assert.Contains("10.1.1.230", lan.TextContent);
    }

    [Fact]
    public async Task A_host_without_networks_says_so()
    {
        await using var page = new PageRig();
        page.Rig.Engine.Networks.Clear();
        var cut = page.Show<NetworkPage>();

        cut.WaitForAssertion(() => Assert.Contains("No networks", cut.Find("[aria-labelledby=np-nets-t]").TextContent), Wait);
        Assert.Contains("Docker lists none, not even its own.", cut.Find("[aria-labelledby=np-nets-t]").TextContent);
        Assert.Equal("Networks 0 networks gitberth isn't made yet", Text(cut.FindAll(".gb-hs")[2]));
        Assert.Empty(cut.FindAll(".gb-card-hint"));
    }

    [Fact]
    public async Task Closing_the_page_stops_its_refreshes()
    {
        await using var page = new PageRig();
        var cut = page.Show<NetworkPage>();
        Loaded(cut);
        var timer = Timer(cut);

        await page.DisposeComponentsAsync();

        // A disposed timer can't be set again: the page let go of it.
        Assert.False(timer.Change(0, Timeout.Infinite));
    }

    // ---- helpers ----

    private static string Text(IElement e) => PageRig.Text(e);

    private static List<string> Rows(IRenderedComponent<NetworkPage> cut) =>
        cut.FindAll(".gb-np-list > .gb-np-row:not(.gb-np-row--head)").Select(Text).ToList();

    // Each line's port and protocol.
    private static List<string> Ports(IRenderedComponent<NetworkPage> cut) => Rows(cut).Select(r => string.Join(' ', r.Split(' ').Take(2))).ToList();

    private static void Has(List<string> lines, string line) => Assert.True(lines.Contains(line), $"\"{line}\" isn't among:\n{string.Join("\n", lines)}");

    private static List<string> Members(IRenderedComponent<NetworkPage> cut) =>
        cut.FindAll(".gb-np-members .gb-np-mrow:not(.gb-np-mrow--head)").Select(Text).ToList();

    private static string Answer(IRenderedComponent<NetworkPage> cut) => Text(cut.Find(".gb-np-answer"));

    private static IElement Network(IRenderedComponent<NetworkPage> cut, string name) =>
        cut.FindAll(".gb-np-netitem").Single(i => i.QuerySelector(".gb-np-name")!.TextContent == name).QuerySelector(".gb-np-net")!;

    // The tag classes of the tags that say this (gb-tag left out).
    private static List<string> Tags(IRenderedComponent<NetworkPage> cut, string text) =>
        cut.FindAll(".gb-np-c-note .gb-tag").Where(t => t.TextContent == text).SelectMany(t => t.ClassList).Where(c => c != "gb-tag").Distinct().ToList();

    // A group of the filter picked, found as it's clicked and awaited (PageRig.PressAsync): bUnit's own Click() only
    // queues the click while the renderer is busy, and the next look would come before it.
    private static Task ChooseAsync(PageRig page, IRenderedComponent<NetworkPage> cut, string group) =>
        page.PressAsync(() => cut.FindAll(".gb-seg-btn").Single(b => b.TextContent.Trim().StartsWith(group, StringComparison.Ordinal)));

    private static Timer Timer(IRenderedComponent<NetworkPage> cut) =>
        (Timer)typeof(NetworkPage).GetField("timer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance)!;

    // The page's 15-second refresh, now.
    private static void Tick(IRenderedComponent<NetworkPage> cut) => Timer(cut).Change(0, Timeout.Infinite);

    // The page's refresh, again until the page shows what's expected: a tick while a refresh still runs is skipped (the
    // page reads one at a time), so on a slow machine one tick may not be enough.
    private static async Task RefreshUntilAsync(IRenderedComponent<NetworkPage> cut, Action shown)
    {
        var until = DateTime.UtcNow + Wait;
        while (true)
        {
            Tick(cut);
            await Task.Delay(50);
            try
            {
                shown();
                return;
            }
            catch (Exception) when (DateTime.UtcNow < until)
            {
                // Not yet (an assertion, or an element not there yet): tick again.
            }
        }
    }

    // The page once it has read Docker (its ports: live, or the banner saying why not; its networks: listed or not), with
    // its own 15-second refresh stopped: a test fires it (Tick) when it wants one, so a slow run's refresh never re-renders
    // the page between finding a control and clicking it. The wait ends as soon as the render shows it, while the renderer
    // still ends that render: settled, a test's next click goes through before the call returns.
    private static void Loaded(IRenderedComponent<NetworkPage> cut)
    {
        cut.WaitForAssertion(() =>
        {
            Assert.NotEmpty(cut.FindAll(".gb-pill2, .gb-np-banner"));
            Assert.Empty(cut.FindAll("[aria-labelledby=np-nets-t] .gb-skel"));
        }, Wait);
        Timer(cut).Change(Timeout.Infinite, Timeout.Infinite);
        PageRig.Settle(cut);
    }

    // A container started or stopped: the host-port map reads Docker again rather than keep its last reading.
    private static void Stopped(PageRig page, string container) =>
        page.Rig.Events.Remember(new ContainerEvent(DateTime.UtcNow, container, container, "die", ExitCode: 0), DateTime.UtcNow);

    // A container like sample-index (nginx, port 80) holding the host port given.
    private static void Sample(PageRig page, string name, int port, string ip = "0.0.0.0", string state = "exited")
    {
        page.Rig.Engine.AddLike("sample-index", name, state: state);
        page.Rig.Engine.Inspect(name)["HostConfig"]!["PortBindings"] = new JsonObject
        {
            ["80/tcp"] = new JsonArray(new JsonObject { ["HostIp"] = ip, ["HostPort"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture) }),
        };
    }
}
