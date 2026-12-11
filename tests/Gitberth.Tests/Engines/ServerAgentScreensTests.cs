using Bunit;
using Gitberth.Data;
using Gitberth.Deploy;
using AppPageView = Gitberth.Components.Pages.AppPage;
using AppsPage = Gitberth.Components.Pages.Apps;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Gitberth's own app on a server, on its screens: its row in the Apps list is the app's, once, with its Logs; its page has
/// the tabs its agent gives it (Logs live from its agent, Terminal, Files of its own volume) and its Activity, where the
/// server's own containers have their Overview alone and the note that says why.
/// </summary>
public sealed class ServerAgentScreensTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // The page's rig with the stand-in server, Gitberth's app shop on it (its container 9001, its volume at /data) and the
    // owner's own container web.
    private static async Task<(PageRig Page, AgentStandIn Agent)> WithServerAppAsync()
    {
        var page = new PageRig();
        var agent = new AgentStandIn();
        page.Rig.AgentClient = agent.ClientFor;
        await page.Rig.AddServerAsync();
        var install = await InstallIds.GetAsync(page.Rig.Db);
        var shop = new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222",
            ProtectedAgentKey = page.Rig.Protector.Protect(AgentStandIn.Key),
        };
        shop.Ports.Add(new PortMapping { ContainerPort = 8080, IsWeb = true });
        var id = await page.Rig.AddAsync(shop);
        page.Rig.Proxmox.App(9001, "gb-shop", notes: ServerAgents.Notes(id, "shop", install)).Config["mp0"] = "local-lvm:vm-9001-disk-1,mp=/data,size=8G";
        page.Rig.Proxmox.App(101, "web", notes: EngineAppsTests.ShopNotes);
        await File.WriteAllTextAsync(Path.Combine(agent.Mount("/data"), "note.txt"), "hello\n");
        return (page, agent);
    }

    private static IRenderedComponent<AppPageView> AppPage(PageRig page, string key, string? tab = null)
    {
        var cut = page.Show<AppPageView>(p =>
        {
            p.Add(x => x.Key, key);
            if (tab is not null) p.Add(x => x.Tab, tab);
        });
        cut.WaitForAssertion(() => Assert.True(cut.FindAll("h1").Count > 0), Wait);
        return cut;
    }

    private static List<string> Tabs(IRenderedComponent<AppPageView> cut) =>
        [.. cut.FindAll("nav.gb-tabbar a.gb-tabbar-item").Select(a => PageRig.Text(a.QuerySelector(".gb-tab-text, .gb-lbl-long")!))];

    [Fact]
    public async Task A_server_apps_page_has_the_tabs_its_agent_gives_it_and_the_servers_own_container_its_overview_alone()
    {
        var (page, agent) = await WithServerAppAsync();
        await using var _ = page;
        using var __ = agent;
        agent.Wrote("ready to serve", DateTime.UtcNow.AddSeconds(-3));

        // Gitberth's own app there has an app's page (M4b2): every tab of one, but Previews, which a server doesn't run yet.
        var cut = AppPage(page, "gb-shop");
        Assert.Equal("Shop", cut.Find("h1").TextContent);
        cut.WaitForAssertion(() => Assert.Contains("Runs on Rack", PageRig.Text(cut.Find(".gb-hero-meta"))), Wait);
        cut.WaitForAssertion(() => Assert.Equal(["Overview", "Environment", "Network", "Settings", "Logs", "Terminal", "Files", "Activity"],
            Tabs(cut).Select(t => t.Split(' ')[0])), Wait);
        Assert.Empty(cut.FindAll(".gb-engine-note"));
        Assert.Empty(cut.FindAll("dl.gb-engine-facts"));

        // Its live log, from its agent through its server.
        var logs = AppPage(page, "gb-shop", "logs");
        logs.WaitForAssertion(() => Assert.Contains("ready to serve", logs.Markup), Wait);
        // Its files: its own volume, as its agent lists it.
        var files = AppPage(page, "gb-shop", "files");
        files.WaitForAssertion(() => Assert.Contains("note.txt", files.Markup), Wait);
        Assert.Contains("/data", files.Markup);
        // Its terminal, ready to connect.
        var terminal = AppPage(page, "gb-shop", "terminal");
        terminal.WaitForAssertion(() => Assert.Contains("gb-shop", PageRig.Text(terminal.Find(".gb-term-wrap"))), Wait);

        // The owner's own container there: its Overview alone, and why.
        var web = AppPage(page, "pve-1~web");
        web.WaitForAssertion(() => Assert.Single(web.FindAll(".gb-engine-note")), Wait);
        Assert.Empty(web.FindAll("nav.gb-tabbar"));
        var webLogs = AppPage(page, "pve-1~web", "logs");
        webLogs.WaitForAssertion(() => Assert.Single(webLogs.FindAll(".gb-engine-note")), Wait);
        Assert.DoesNotContain("ready to serve", webLogs.Markup);
    }

    [Fact]
    public async Task A_server_apps_live_log_and_files_reach_its_own_container_when_another_on_its_server_has_its_name()
    {
        var (page, agent) = await WithServerAppAsync();
        await using var _ = page;
        using var __ = agent;
        // Another Gitberth's app of the same name on that server: the server's list numbers both (gb-shop-9001, gb-shop-9002).
        page.Rig.Proxmox.App(9002, "gb-shop", notes: ServerAgents.Notes(77, "shop", "11111111-2222-3333-4444-555555555555"));
        agent.Wrote("ready to serve", DateTime.UtcNow.AddSeconds(-3));

        var logs = AppPage(page, "gb-shop", "logs");
        logs.WaitForAssertion(() => Assert.True(logs.Markup.Contains("ready to serve", StringComparison.Ordinal) || logs.Markup.Contains("No such container", StringComparison.Ordinal)), Wait);
        Assert.Contains("ready to serve", logs.Markup);
        var files = AppPage(page, "gb-shop", "files");
        files.WaitForAssertion(() => Assert.True(files.Markup.Contains("note.txt", StringComparison.Ordinal) || files.Markup.Contains("has no container now", StringComparison.Ordinal)), Wait);
        Assert.Contains("note.txt", files.Markup);
        // Its card still says the container's name, never its ID.
        Assert.Contains("gb-shop", files.Markup);
    }

    [Fact]
    public async Task A_server_apps_restart_from_its_row_is_the_apps_own_through_its_server_never_the_servers_container_action()
    {
        var (page, agent) = await WithServerAppAsync();
        await using var _ = page;
        using var __ = agent;
        var rig = page.Rig;
        var actions = new Gitberth.Services.AppActions(rig.Db, rig.Queue, rig.Cli, rig.AppLocks, rig.Options, rig.RepoVariables, rig.Domains, rig.Restarts, rig.Apps,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Gitberth.Services.AppActions>.Instance, rig.Catalog, previewGate: rig.PreviewGate,
            servers: new ServerApps(rig.Db, rig.Engines, rig.Protector, rig.AppLocks));
        var shop = (await rig.Catalog.ListAsync("10.1.1.80", badges: false, otherEngines: true)).Apps.Single(a => a.Key == "gb-shop");
        var dialogs = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<MudBlazor.IDialogService>(page.Services);
        var before = rig.Proxmox.CallsNow.Count;

        Assert.True(await Gitberth.Components.Apps.AppCommands.RunAsync(shop, Gitberth.Services.ContainerAction.Restart, actions, rig.Containers, dialogs, page.Snackbar,
            new Gitberth.Apps.EngineContainerActions(rig.Engines)));

        Assert.Equal((MudBlazor.Severity.Success, "Restarted Shop."), page.Said[^1]);
        // Its own container there, as the app's restart does it: a clean stop, a start, and starting at boot.
        Assert.Equal(["POST nodes/pve/lxc/9001/status/shutdown", "POST nodes/pve/lxc/9001/status/start", "PUT nodes/pve/lxc/9001/config"],
            rig.Proxmox.CallsNow.Skip(before).Where(c => !c.StartsWith("GET ", StringComparison.Ordinal)));
        Assert.Empty(rig.Engine.Writes);
    }

    [Fact]
    public async Task The_apps_list_has_the_server_app_once_as_itself_with_its_logs()
    {
        var (page, agent) = await WithServerAppAsync();
        await using var _ = page;
        using var __ = agent;

        var cut = page.Show<AppsPage>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-alist .gb-skel")), Wait);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".gb-alist .gb-arow-title").Where(t => t.TextContent == "Shop")), Wait);
        var row = cut.FindAll(".gb-alist .gb-arow:not(.gb-arow-head)").Single(r => r.QuerySelector(".gb-arow-title")?.TextContent == "Shop");
        Assert.Equal("apps/gb-shop", row.QuerySelector(".gb-arow-title")!.GetAttribute("href"));
        Assert.NotNull(row.QuerySelector(".gb-engmark"));
        Assert.NotNull(row.QuerySelector("a[href='apps/gb-shop/logs']"));
        // Its container isn't also one of the server's; the owner's own is, without its logs.
        Assert.DoesNotContain(cut.FindAll(".gb-alist .gb-arow-title"), t => t.TextContent == "gb-shop");
        var web = cut.FindAll(".gb-alist .gb-arow:not(.gb-arow-head)").Single(r => r.QuerySelector(".gb-arow-title")?.TextContent == "web");
        Assert.Null(web.QuerySelector("a[href$='/logs']"));
    }
}
