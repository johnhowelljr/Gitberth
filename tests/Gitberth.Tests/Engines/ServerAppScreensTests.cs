using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.NewApp;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Network;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AppPageView = Gitberth.Components.Pages.AppPage;
using AppsPage = Gitberth.Components.Pages.Apps;

namespace Gitberth.Tests.Engines;

/// <summary>
/// An app on a server on its screens (M4b2): its page is one of Gitberth's own apps' (every tab but Previews), its hero
/// and its Apps row open its own address there, its Network tab is that address, its ports and its domains, its Settings
/// leave out what a server can't carry (or say it once), a change its next deploy would refuse is said before it's saved,
/// a deploy its server would refuse is said on the page and on Deploy, and deleting it says its data goes with its
/// volumes there. New app's Configure offers Runs on only with a server that runs apps, and leaves out what it can't
/// carry once one is picked. Docker apps' screens stay as they were.
/// </summary>
public sealed class ServerAppScreensTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // A documentation address (RFC 5737), as the stand-in server's DHCP gives the app's container.
    private const string Ip = "192.0.2.21";

    // The page's rig with the stand-in server Rack, Gitberth's Git app shop on it (its container 9001 at Ip, running, its
    // volume at /data there and in its settings, its web port 8080), and the owner's own container web.
    private static async Task<(PageRig Page, int Id)> WithServerAppAsync(Action<AppDefinition>? change = null)
    {
        var page = new PageRig();
        await page.Rig.AddServerAsync();
        var install = await InstallIds.GetAsync(page.Rig.Db);
        var shop = new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222",
            ProtectedAgentKey = page.Rig.Protector.Protect(AgentStandIn.Key),
        };
        shop.Ports.Add(new PortMapping { ContainerPort = 8080, Access = PortAccess.Internal, IsWeb = true });
        shop.Volumes.Add(new VolumeMount { Source = "data", Target = "/data" });
        change?.Invoke(shop);
        var id = await page.Rig.AddAsync(shop);
        var guest = page.Rig.Proxmox.App(9001, "gb-shop", notes: ServerAgents.Notes(id, "shop", install));
        guest.Config["mp0"] = "local-lvm:vm-9001-disk-1,mp=/data,size=8G";
        guest.Address = Ip;
        page.Rig.Proxmox.App(101, "web", notes: EngineAppsTests.ShopNotes);
        return (page, id);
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
        [.. cut.FindAll("nav.gb-tabbar a.gb-tabbar-item").Select(a => PageRig.Text(a.QuerySelector(".gb-tab-text, .gb-lbl-long")!).Split(' ')[0])];

    [Fact]
    public async Task A_server_apps_page_is_an_apps_page_that_opens_its_own_address_and_says_where_it_runs()
    {
        var (page, _) = await WithServerAppAsync();
        await using var _ = page;

        var cut = AppPage(page, "gb-shop");
        cut.WaitForAssertion(() => Assert.Equal(["Overview", "Environment", "Network", "Environments", "Previews", "Settings", "Logs", "Analytics", "Terminal", "Files", "Activity"], Tabs(cut)), Wait);
        Assert.Contains("Runs on Rack", PageRig.Text(cut.Find(".gb-hero-meta")));
        // Open goes to its own address there; the hero says it as its LAN address, never "Not published" on this host.
        cut.WaitForAssertion(() => Assert.Equal($"http://{Ip}:8080", cut.Find(".gb-hero-actions a[data-tip='app.open']").GetAttribute("href")), Wait);
        Assert.Contains($"{Ip}:8080", PageRig.Text(cut.Find("section.gb-hero")));
        Assert.DoesNotContain("Not published", cut.Markup);
        Assert.DoesNotContain("Publish on LAN", cut.Markup);
        // Where it runs, in place of a scheduled restart (none reaches a server yet); no Docker restart count.
        var stats = PageRig.Text(cut.Find("section.gb-hero"));
        Assert.Contains("Runs on", stats);
        Assert.DoesNotContain("Scheduled restart", stats);
        Assert.DoesNotContain("by Docker", stats);
        // Its server's own page, in its menu.
        Assert.Empty(cut.FindAll(".gb-engine-note"));
    }

    [Fact]
    public async Task Its_network_tab_is_its_own_address_its_ports_and_its_domains_and_none_of_this_hosts_networks()
    {
        var (page, _) = await WithServerAppAsync();
        await using var _ = page;

        var cut = AppPage(page, "gb-shop", "network");
        cut.WaitForAssertion(() => Assert.Contains($"{Ip}:8080", PageRig.Text(cut.Find("#gb-server-reach"))), Wait);
        Assert.Contains("It has no networks of its own on Rack", PageRig.Text(cut.Find("#gb-server-reach")));
        // Its ports: the web one marked, at its own address; no access or host port to pick.
        var ports = cut.Find(".gb-ptbl--server");
        Assert.DoesNotContain("Host port", PageRig.Text(ports));
        Assert.DoesNotContain("Access", PageRig.Text(ports));
        Assert.NotNull(ports.QuerySelector("button.gb-webmark--on"));
        Assert.Contains($"{Ip}:8080", PageRig.Text(ports));
        // Its domains; never this host's networks or its own LAN address card (macvlan).
        Assert.NotNull(cut.Find("section[aria-labelledby='gb-domains-title']"));
        Assert.Empty(cut.FindAll("#gb-lanaddr"));
        Assert.Empty(cut.FindAll(".gb-reach"));
    }

    [Fact]
    public async Task Its_settings_leave_out_what_its_server_cant_carry_and_say_it_once_and_keep_every_setting_it_carries()
    {
        var (page, _) = await WithServerAppAsync();
        await using var _ = page;

        var cut = AppPage(page, "gb-shop", "settings");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("#sec-volumes")), Wait);
        string Ids() => string.Join(' ', cut.FindAll("section[id^='sec-'], div[id^='sec-']").Select(s => s.Id));
        // A release command and config files reach a server too (M6a1).
        // Its databases too (M6b): containers of their own on its server.
        // Its previews too (M6c): each a container of its own on its server.
        foreach (var kept in new[] { "sec-general", "sec-source", "sec-previews", "sec-release", "sec-configs", "sec-databases", "sec-command", "sec-volumes", "sec-restart", "sec-resources", "sec-health", "sec-labels", "sec-advanced", "sec-remove" })
            Assert.Contains(kept, Ids());
        foreach (var gone in new[] { "sec-logging" })
            Assert.DoesNotContain(gone, Ids());
        // What's left out, said once at the top of the tab.
        Assert.Contains("A change here is saved, then made live by a deploy, which replaces its container on Rack.", PageRig.Text(cut.Find(".gb-ro-note")));
        // Save and restore reach it too (M6d1): nothing says they don't.
        Assert.DoesNotContain("Save and restore", PageRig.Text(cut.Find(".gb-ro-note")));
        Assert.Contains("Each one is a container of its own on Rack", PageRig.Text(cut.Find("#sec-databases")));
        Assert.DoesNotContain("No Postgres server", PageRig.Text(cut.Find("#sec-databases")));
        // Each in its own words on a server: the release runs in the new container, the files go into its image.
        Assert.Contains("in its new container on Rack, after the running one has stopped and its volumes have moved there, before its app starts", PageRig.Text(cut.Find("#sec-release")));
        Assert.Contains("puts into the image its deploys ship to Rack", PageRig.Text(cut.Find("#sec-configs")));
        // Restart: no policy to pick; a scheduled restart restarts its container there.
        var restart = cut.Find("#sec-restart");
        Assert.Null(restart.QuerySelector("[aria-label='Restart policy']"));
        Assert.Contains("It starts when Rack does", PageRig.Text(restart));
        Assert.Contains("Gitberth restarts its container on Rack as Restart does (a clean shutdown, then a start), so it's down for a few seconds.", PageRig.Text(restart));
        // Resources: memory and CPUs only, applied by its next deploy (said where they're changed).
        var resources = PageRig.Text(cut.Find("#sec-resources"));
        Assert.Contains("Memory limit", resources);
        Assert.Contains("CPU limit", resources);
        Assert.DoesNotContain("Shared memory", resources);
        Assert.DoesNotContain("Process limit", resources);
        Assert.DoesNotContain("CPU priority", resources);
        Assert.Contains("takes them at its next deploy", resources);
        // Volumes of its own only; Advanced, its stop signal and timeout.
        Assert.DoesNotContain("Host folder", PageRig.Text(cut.Find("#sec-volumes")));
        Assert.DoesNotContain("tmpfs", PageRig.Text(cut.Find("#sec-volumes")));
        var advanced = PageRig.Text(cut.Find("#sec-advanced"));
        Assert.Contains("Stop signal", advanced);
        Assert.DoesNotContain("Privileged", advanced);
        Assert.Contains("don't apply on Rack yet", advanced);
    }

    [Fact]
    public async Task Limits_its_server_cant_run_are_said_in_its_resources_and_cleared_there_for_its_next_deploy()
    {
        var (page, id) = await WithServerAppAsync(shop => shop.RuntimeExtras = GitExtras.Write(new GitExtras { CpuShares = 512, PidsLimit = 200, ShmSize = 256L << 20 }));
        await using var _ = page;
        Assert.Equal("Shop has CPU shares or pinned CPUs, a process limit and a shared memory size, which Rack can't run yet: clear them in its Settings.",
            await page.Rig.Pipeline.WhyNotOnServerAsync(id));

        // Its Settings say them where they'd be, and clear them.
        var cut = AppPage(page, "gb-shop", "settings");
        cut.WaitForAssertion(() => Assert.Contains("Rack can't run a CPU priority, a process limit and a shared memory size yet: clear them, or its next deploy is refused.",
            PageRig.Text(cut.Find("#sec-resources"))), Wait);
        await page.PressAsync(() => PageRig.Button(cut.Find("#sec-resources"), "Clear them"));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#sec-resources .gb-server-warn")), Wait);
        cut.WaitForAssertion(() => Assert.False(PageRig.Button(cut.Find(".gb-applybar"), "Save for next deploy").HasAttribute("disabled")), Wait);
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Save for next deploy"));

        var extras = GitExtras.Parse((await page.Rig.RowAsync(a => a.Id == id))!.RuntimeExtras);
        Assert.Equal(((long?)null, (long?)null, (long?)null), (extras?.CpuShares, extras?.PidsLimit, extras?.ShmSize));
        Assert.Null(await page.Rig.Pipeline.WhyNotOnServerAsync(id));
    }

    [Fact]
    public async Task Its_settings_offer_health_alerts_and_unhealthy_restarts_and_say_how_they_work_on_its_server()
    {
        var (page, _) = await WithServerAppAsync();
        await using var _ = page;

        var cut = AppPage(page, "gb-shop", "settings");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("#sec-alerts")), Wait);
        var alerts = PageRig.Text(cut.Find("#sec-alerts"));
        // M6a2: the same choices as this host's apps, kept by its key, and how they work there.
        Assert.Contains("On Rack its CPU and memory are read from the server, against its own CPUs and memory or the server's; its health check runs in Gitberth's agent there, and a restart is a clean shutdown and a start of its container.", alerts);
        Assert.Contains("Restart it when it turns unhealthy", alerts);
        Assert.NotEmpty(cut.FindAll("#sec-alerts button[role=switch]"));
        Assert.Contains("Save alerts and restarts", alerts);
        Assert.DoesNotContain("don't reach", alerts);
    }

    [Fact]
    public async Task The_agents_update_and_roll_back_an_image_app_on_a_server_with_deploys_there()
    {
        var (page, id) = await WithServerAppAsync(a => (a.Source, a.ImageRef, a.CurrentImage, a.Owner, a.Repo, a.UpdatePolicy) =
            (AppSource.Registry, "nginx:1.29", "nginx:1.29", "", "", UpdatePolicy.Auto));
        await using var _ = page;
        string a = "sha256:" + new string('a', 64), b = "sha256:" + new string('b', 64);
        var earlier = new Deployment { AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, ImageTag = "nginx:1.29", ImageId = "sha256:" + new string('1', 64), ImageDigest = a };
        await page.Rig.AddAsync(earlier);
        await page.Rig.AddAsync(new Deployment { AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, ImageTag = "nginx:1.29", ImageId = "sha256:" + new string('2', 64), ImageDigest = b });
        // The earlier image is still on this host, by its digest.
        page.Rig.Engine.Images["nginx@" + a] = new System.Text.Json.Nodes.JsonObject { ["Id"] = "sha256:" + new string('1', 64), ["RepoDigests"] = new System.Text.Json.Nodes.JsonArray("nginx@" + a) };

        // Its update: a deploy there, as its page's Update.
        var updated = await page.OkAsync("apply_update", new { app = "gb-shop" });
        var deployed = (int)updated["deployment_id"]!;
        await using (var db = page.Rig.Db.CreateDbContext())
            Assert.Equal((DeployTrigger.Manual, DeployStatus.Queued), await db.Deployments.Where(d => d.Id == deployed).Select(d => ValueTuple.Create(d.Trigger, d.Status)).SingleAsync());
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Deployments.Where(d => d.Id == deployed).ExecuteDeleteAsync();

        // Its roll back: the deploy before's image again, by its digest; only that one; its automatic updates paused.
        Assert.Equal((409, $"Shop goes back to deploy #{earlier.Id}, the last earlier one that shipped another image (nginx:1.29 (aaaa…)): leave deployment_id out, or pass {earlier.Id}."),
            await page.RefusedAsync("rollback_app", new { app = "gb-shop", confirm = "Shop", deployment_id = 999 }));
        var rolled = (int)(await page.OkAsync("rollback_app", new { app = "gb-shop", confirm = "Shop" }))["deployment_id"]!;
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            Assert.Equal((DeployTrigger.Rollback, "nginx@" + a), await db.Deployments.Where(d => d.Id == rolled).Select(d => ValueTuple.Create(d.Trigger, d.ImageTag)).SingleAsync());
            Assert.Equal(UpdatePolicy.Notify, (await db.Apps.SingleAsync(x => x.Id == id)).UpdatePolicy);
        }
    }

    [Fact]
    public async Task An_image_app_on_a_server_follows_its_tag_its_update_is_a_deploy_and_its_settings_say_so()
    {
        // M6a2: what its last deploy shipped there, and a newer image of its tag in its registry.
        var (page, id) = await WithServerAppAsync(a => (a.Source, a.ImageRef, a.CurrentImage, a.Owner, a.Repo) = (AppSource.Registry, "nginx:1.29", "nginx:1.29", "", ""));
        await using var _ = page;
        await page.Rig.AddAsync(new Deployment { AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, ImageTag = "nginx:1.29",
            ImageId = "sha256:" + new string('1', 64), ImageDigest = "sha256:" + new string('a', 64) });
        await page.Rig.AddAsync(new ImageCheck { Reference = "docker.io/library/nginx:1.29", RemoteDigest = "sha256:" + new string('b', 64), CheckedAt = DateTime.UtcNow });

        var cut = AppPage(page, "gb-shop");
        // Update in its hero, which deploys it; the Updates card with what runs there.
        cut.WaitForAssertion(() => Assert.NotNull(PageRig.Button(cut.Find(".gb-hero-actions"), "Update")), Wait);
        Assert.Throws<InvalidOperationException>(() => PageRig.Button(cut.Find(".gb-hero-actions"), "Deploy"));
        var card = PageRig.Text(cut.FindAll(".gb-card").Single(c => PageRig.Text(c).StartsWith("Updates", StringComparison.Ordinal)));
        Assert.Contains("Update available", card);
        Assert.Contains("Running is what its last deploy shipped to Rack. Update deploys it again there, with its tag pulled again on this host.", card);

        // Its settings: the same choices as here, said for a server.
        var settings = AppPage(page, "gb-shop", "settings");
        settings.WaitForAssertion(() => Assert.NotEmpty(settings.FindAll("#sec-source .gb-choices[aria-label='Updates'] [role=radio]")), Wait);
        var source = PageRig.Text(settings.Find("#sec-source"));
        Assert.Contains("Deploys it again when the tag moves, in the hours set in Settings.", source);
        Assert.Contains("On Rack an update is a deploy: Gitberth pulls its tag again here and ships it", source);
        Assert.DoesNotContain("doesn't check its image", source);
    }

    [Fact]
    public async Task Runs_on_shows_a_server_before_proxmox_ve_9_1_off_and_says_why()
    {
        await using var page = new PageRig();
        page.Rig.Proxmox.Version = "8.4.1";
        await page.Rig.AddServerAsync();

        var cut = page.Show<RunsOnField>();
        cut.WaitForAssertion(() => Assert.True(cut.Find(".gb-runson-choice[data-server='pve-1']").HasAttribute("disabled")), Wait);
        Assert.Contains("Rack runs Proxmox VE 8.4.1, and Gitberth's apps need Proxmox VE 9.1 or later.", PageRig.Text(cut.Find(".gb-runson")));
        Assert.Equal("true", cut.Find(".gb-runson-choice[data-server='here']").GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task A_gitberth_without_the_agent_says_so_up_front_in_runs_on_and_settings_and_offers_no_server()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<IAgentFiles>(new NoAgentFiles());
        await page.Rig.AddServerAsync();

        var cut = page.Show<RunsOnField>();
        cut.WaitForAssertion(() => Assert.True(cut.Find(".gb-runson-choice[data-server='pve-1']").HasAttribute("disabled")), Wait);
        Assert.Contains(ServerImages.NoAgentUpFront, PageRig.Text(cut.Find(".gb-runson")));
        Assert.False(cut.Find(".gb-runson-choice[data-server='here']").HasAttribute("disabled"));

        var engines = page.Show<Gitberth.Components.Shared.EnginesSection>();
        engines.WaitForAssertion(() => Assert.Equal(ServerImages.NoAgentUpFront, PageRig.Text(engines.Find("[data-engines-no-agent]"))), Wait);
    }

    private sealed class NoAgentFiles : IAgentFiles
    {
        public string? PathFor(string platform) => null;
    }

    [Fact]
    public async Task A_volume_change_its_next_deploy_would_refuse_is_said_where_its_made_before_its_saved()
    {
        var (page, _) = await WithServerAppAsync();
        await using var _ = page;

        var cut = AppPage(page, "gb-shop", "settings");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#sec-volumes [aria-label='Remove this volume']")), Wait);
        Assert.Empty(cut.FindAll(".gb-server-warn"));
        await page.PressAsync(() => cut.Find("#sec-volumes [aria-label='Remove this volume']"));

        cut.WaitForAssertion(() => Assert.Contains("keep a volume at /data, or its next deploy is refused", PageRig.Text(cut.Find("#sec-volumes .gb-server-warn"))), Wait);
        // The apply bar says why, and Apply waits.
        cut.WaitForAssertion(() => Assert.Contains("keep a volume at /data", PageRig.Text(cut.Find(".gb-applybar"))), Wait);
        Assert.True(cut.Find(".gb-applybar button.gb-btn--primary").HasAttribute("disabled"));
        Assert.True(PageRig.Button(cut.Find(".gb-applybar"), "Save for next deploy").HasAttribute("disabled"));
    }

    [Fact]
    public async Task A_deploy_its_server_would_refuse_is_said_on_its_page_and_on_deploy_and_a_docker_apps_page_has_neither()
    {
        var (page, _) = await WithServerAppAsync(shop => shop.Networks.Add(new AppNetwork { Network = "media" }));
        await using var _ = page;

        var cut = AppPage(page, "gb-shop");
        cut.WaitForAssertion(() => Assert.Contains("Its next deploy to Rack would be refused", cut.Markup), Wait);
        var said = "Shop has networks of its own, which Rack can't run yet: take it off them in its Network settings.";
        Assert.Contains(said, PageRig.Text(cut.FindAll(".gb-banner").Single(b => PageRig.Text(b).Contains("would be refused", StringComparison.Ordinal))));
        var deploy = cut.Find(".gb-hero-actions button[data-tip='app.deploy-refused']");
        Assert.Equal(said, deploy.GetAttribute("data-tip-detail"));
        // Its Previews tab is there: its previews run on Rack too (M6c).
        Assert.Contains("Previews", Tabs(cut));

        var orb = AppPage(page, "gb-orb");
        orb.WaitForAssertion(() => Assert.NotEmpty(orb.FindAll(".gb-hero-actions button[data-tip='app.deploy']")), Wait);
        Assert.DoesNotContain("would be refused", orb.Markup);
    }

    [Fact]
    public async Task Its_row_in_the_apps_list_opens_its_own_address_and_shows_its_port_there()
    {
        var (page, _) = await WithServerAppAsync();
        await using var _ = page;

        var cut = page.Show<AppsPage>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".gb-alist .gb-arow-title").Where(t => t.TextContent == "Shop")), Wait);
        var row = cut.FindAll(".gb-alist .gb-arow:not(.gb-arow-head)").Single(r => r.QuerySelector(".gb-arow-title")?.TextContent == "Shop");
        Assert.NotNull(row.QuerySelector(".gb-engmark"));
        Assert.Equal($"http://{Ip}:8080", row.QuerySelector(".gb-arow-addr a.gb-addrv")!.GetAttribute("href"));
        Assert.Equal($"{Ip}:8080", PageRig.Text(row.QuerySelector(".gb-arow-addr a.gb-addrv")!));
        Assert.Contains("8080", PageRig.Text(row.QuerySelector(".gb-arow-ports")!));
        Assert.NotNull(row.QuerySelector($"a[aria-label='Open Shop'][href='http://{Ip}:8080']"));
    }

    [Fact]
    public async Task Deleting_it_from_its_page_says_its_data_goes_with_its_volumes_there_as_its_deletion_refuses_without_them()
    {
        var (page, id) = await WithServerAppAsync();
        await using var _ = page;

        var cut = AppPage(page, "gb-shop", "settings");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("#sec-remove")), Wait);
        Assert.Contains("Destroys its containers on Rack", PageRig.Text(cut.Find("#sec-remove")));
        Assert.Contains("Its data on Rack is in its volumes there, which go with its containers.", PageRig.Text(cut.Find("#sec-remove")));
        // The click finishes once the dialog is answered: kept, and answered with Cancel.
        var open = page.PressAsync(() => cut.Find("#sec-remove button.gb-btn--danger"));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        var dialog = PageRig.Text(page.Layer.Find(".mud-dialog"));
        var sentence = "Shop runs on Rack: deleting it destroys its containers there, and the data in its volumes goes with them for good.";
        Assert.Contains("This destroys its containers on Rack, with their templates there", dialog);
        Assert.Contains(sentence, dialog);
        Assert.Contains("Also delete its volumes on its server (their data is lost)", dialog);
        Assert.Contains("Also delete its images on this host", dialog);
        Assert.True(PageRig.Button(page.Layer.Find(".mud-dialog"), "Delete app").HasAttribute("disabled"));
        await page.PressAsync(() => PageRig.Button(page.Layer.Find(".mud-dialog"), "Cancel"));
        await open.WaitAsync(Wait);

        // Its deletion without its volumes, by any other way (the API, the agents' tool): refused, in the same words.
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => page.Rig.Actions.DeleteAsync(id, removeImages: false, removeVolumes: false));
        Assert.StartsWith(sentence, refused.Message);
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.True(await db.Apps.AnyAsync(a => a.Id == id));
    }

    [Fact]
    public async Task New_apps_configure_step_offers_runs_on_only_with_a_server_that_runs_apps_and_leaves_out_what_it_cant_carry()
    {
        await using var page = new PageRig();
        var form = NewAppForm.From(new NewAppDraft
        {
            Source = AppSource.Registry, Name = "Notes", Slug = "notes",
            Settings = new ContainerSettings
            {
                Image = "nginx:1.29-alpine", Ports = [new PortRule(80, "tcp", PortAccess.Lan, 8081)], Mounts = [new MountSetting(MountKind.Volume, "gb-notes-data", "/data")],
            },
            Options = new AppOptions { Name = "Notes", WebPort = 80 },
        }, null);
        IRenderedComponent<ConfigureForm> Render() => page.Show<ConfigureForm>(p => p.Add(x => x.Form, form).Add(x => x.Slug, "notes").Add(x => x.LanHost, "192.0.2.80"));

        // No server that runs apps: nothing to pick, and the form is this host's.
        var here = Render();
        Assert.Empty(here.FindAll(".gb-runson"));
        Assert.NotEmpty(here.FindAll("#cfg-networks"));
        Assert.NotEmpty(here.FindAll("#cfg-logging"));
        Assert.Empty(here.FindAll(".gb-ptbl--server"));

        await page.Rig.AddServerAsync();
        var cut = Render();
        var choices = cut.FindAll(".gb-runson-choice");
        Assert.Equal(["This host", "Rack"], choices.Select(c => PageRig.Text(c.QuerySelector(".gb-choice-title")!)));
        Assert.Equal("true", choices[0].GetAttribute("aria-checked"));
        await page.PressAsync(() => cut.Find(".gb-runson-choice[data-server='pve-1']"));

        cut.WaitForAssertion(() => Assert.Equal("pve-1", form.EngineId), Wait);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-ptbl--server")), Wait);
        Assert.Empty(cut.FindAll("#cfg-networks"));
        Assert.Empty(cut.FindAll("#cfg-logging"));
        Assert.DoesNotContain("Host folder", PageRig.Text(cut.Find("#cfg-storage")));
        Assert.Contains("a disk of its own on Rack", PageRig.Text(cut.Find("#cfg-storage")));
        Assert.Null(cut.Find("#cfg-run").QuerySelector("[aria-label='Restart policy']"));
        Assert.Contains("It starts when Rack does", PageRig.Text(cut.Find("#cfg-run")));
        Assert.Contains("gb-notes", PageRig.Text(cut.Find("#cfg-basics")));
        Assert.Contains("Pulled here, shipped to Rack", PageRig.Text(cut.Find("#cfg-basics")));
        // Its draft is the server's: every port reached at its own address, nothing published.
        var draft = form.ToDraft();
        Assert.Equal("pve-1", draft.EngineId);
        Assert.All(draft.Settings.Ports, p => Assert.Equal((PortAccess.Internal, (int?)null), (p.Access, p.HostPort)));
    }

    [Fact]
    public async Task Runs_on_says_why_a_source_stays_on_this_host_and_isnt_there_without_a_server()
    {
        await using var page = new PageRig();
        IRenderedComponent<RunsOnField> Render(string why) => page.Show<RunsOnField>(p => p.Add(x => x.Unavailable, why));
        var manyServices = Gitberth.Templates.TemplateOnServer.OnThisHostOnly(Gitberth.Templates.TemplateCatalog.Bundled.Find("ghost")!)!;
        Assert.Empty(Render(manyServices).FindAll(".gb-runson"));

        await page.Rig.AddServerAsync();
        foreach (var why in new[] { manyServices, Gitberth.Services.AppService.ComposeOnServer })
        {
            var cut = Render(why);
            Assert.True(cut.Find(".gb-runson-choice[data-server='pve-1']").HasAttribute("disabled"));
            Assert.Equal("true", cut.Find(".gb-runson-choice[data-server='here']").GetAttribute("aria-checked"));
            Assert.Contains(why, PageRig.Text(cut.Find(".gb-runson")));
        }
    }

    [Fact]
    public async Task New_apps_review_for_a_server_says_how_its_image_gets_there_and_this_hosts_disk()
    {
        await using var app = new NewAppRig();
        await app.Page.Rig.AddServerAsync();
        app.Image('6', ["nginx:1.27"], exposed: ["80/tcp"]);
        var cut = app.Open("apps/new?use=nginx:1.27&source=local");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-runson-choice[data-server='pve-1']")), Wait);
        await app.Page.PressAsync(() => cut.Find(".gb-runson-choice[data-server='pve-1']"));
        // A local image is shipped as this host has it: nothing is pulled.
        cut.WaitForAssertion(() => Assert.Contains("On this host, shipped to Rack", PageRig.Text(cut.Find("#cfg-basics"))), Wait);
        Assert.Contains("after its first deploy · shipped from this host", NewAppRig.Text(cut));

        await PageRig.Button(cut, "Review and create").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Create and deploy", NewAppRig.Text(cut)), Wait);
        var review = PageRig.Text(cut.FindAll("section.gb-card").Single(s => PageRig.Text(s).StartsWith("Review", StringComparison.Ordinal)));
        Assert.Contains("the image on this host gets Gitberth's agent and is shipped.", review);
        Assert.Contains("Image nginx:1.27 On this host, shipped there", review);
        Assert.Matches(@"Disk [\d.]+ [KMGT]?B free of [\d.]+ [KMGT]?B on this host", review);
        Assert.DoesNotContain("@if", review);
    }

    [Fact]
    public async Task A_docker_apps_page_and_settings_are_as_they_were()
    {
        var (page, _) = await WithServerAppAsync();
        await using var _ = page;

        var cut = AppPage(page, "gb-orb");
        cut.WaitForAssertion(() => Assert.Contains("Previews", Tabs(cut)), Wait);
        Assert.DoesNotContain("Runs on", PageRig.Text(cut.Find(".gb-hero-meta")));
        var settings = AppPage(page, "gb-orb", "settings");
        settings.WaitForAssertion(() => Assert.NotNull(settings.Find("#sec-logging")), Wait);
        Assert.NotNull(settings.Find("#sec-restart [aria-label='Restart policy']"));
        Assert.Contains("Shared memory", PageRig.Text(settings.Find("#sec-resources")));
        Assert.Contains("Host folder", PageRig.Text(settings.Find("#sec-volumes")));
        Assert.Contains("Restart it when it turns unhealthy", PageRig.Text(settings.Find("#sec-alerts")));
        Assert.Empty(settings.FindAll(".gb-server-note"));
        var network = AppPage(page, "gb-orb", "network");
        network.WaitForAssertion(() => Assert.NotEmpty(network.FindAll("#gb-lanaddr")), Wait);
        Assert.Empty(network.FindAll(".gb-ptbl--server"));
    }

    [Fact]
    public async Task Its_ports_are_edited_on_its_network_tab_said_wrong_before_theyre_saved_and_saved_for_its_next_deploy()
    {
        var (page, id) = await WithServerAppAsync();
        await using var _ = page;
        var cut = AppPage(page, "gb-shop", "network");
        cut.WaitForAssertion(() => Assert.Contains($"{Ip}:8080", PageRig.Text(cut.Find("#gb-server-reach"))), Wait);
        IElement Field(string label) => cut.Find($"[aria-label='{label}']");

        // A port added, made UDP, then the web one, then removed; then discarded.
        await page.PressAsync(() => PageRig.Button(cut, "Add port"));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".gb-ptbl--server [aria-label^='Container port, row']").Count), Wait);
        await page.ChangeToAsync(() => Field("Container port, row 2"), "9090");
        await page.ChangeToAsync(() => cut.FindAll(".gb-ptbl--server select")[1], "udp");
        await page.ChangeToAsync(() => cut.FindAll(".gb-ptbl--server select")[1], "tcp");
        await page.PressAsync(() => cut.FindAll(".gb-ptbl--server button.gb-webmark")[1]);
        cut.WaitForAssertion(() => Assert.Contains("unsaved", PageRig.Text(cut.Find(".gb-applybar"))), Wait);
        await page.PressAsync(() => cut.FindAll(".gb-ptbl--server button.gb-iconbtn")[1]);
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Discard"));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-applybar")), Wait);

        // The same port twice is said before anything is saved.
        await page.PressAsync(() => PageRig.Button(cut, "Add port"));
        await page.ChangeToAsync(() => Field("Container port, row 2"), "8080");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-ptbl--server .gb-pproblem")), Wait);

        // Another port, saved for its next deploy: nothing restarts now.
        await page.ChangeToAsync(() => Field("Container port, row 2"), "9090");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-ptbl--server .gb-pproblem")), Wait);
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Save for next deploy"));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-applybar")), Wait);
        await using var db = page.Rig.Db.CreateDbContext();
        var ports = await db.Apps.AsNoTracking().Include(a => a.Ports).Where(a => a.Id == id).SelectMany(a => a.Ports).ToListAsync();
        Assert.Equal([8080, 9090], ports.Select(p => p.ContainerPort).Order());
        Assert.All(ports, p => Assert.Equal(PortAccess.Internal, p.Access));
    }
}
