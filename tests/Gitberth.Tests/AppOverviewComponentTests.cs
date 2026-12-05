using System.Net;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Health;
using Gitberth.Images;
using Gitberth.Network;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// An app's Overview as someone reads it: a container on the host's own network with its health check, limits and failed
/// update check; the longer chart ranges; addresses that answer only from the host or not at all; what it says when its
/// activity or Gitberth's settings can't be read. Its Uptime card's every control; a Compose app's services, each one's
/// state and its restart; and the scheduled commands a Compose app runs in its services.
/// </summary>
public class AppOverviewComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static async Task<AppView> ViewAsync(PageRig page, string key) =>
        await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");

    private static string Text<T>(IRenderedComponent<T> cut) where T : IComponent => NewAppRig.Text(cut);

    // A reading every two minutes over the last hour, and every ten over the last six.
    private static ContainerHealth Readings(DateTime now) => new("gb-orb", "gitberth/orb:1d2948c", "running", "Up 2 hours", "orb", "bridge", true, 96UL << 20, 512UL << 20,
        Enumerable.Range(0, 30).Select(i => new StatsPoint(now.AddMinutes(-60 + i * 2), 2 + i % 5, null, null, (64.0 + i) * 1024 * 1024)).ToList(),
        Enumerable.Range(0, 36).Select(i => new StatsPoint(now.AddMinutes(-360 + i * 10), 1 + i % 4, null, null, (60.0 + i) * 1024 * 1024)).ToList(), [], []);

    [Fact]
    public async Task A_container_on_the_hosts_network_says_so_with_its_health_check_and_limit_and_the_longer_ranges_are_read_from_the_store()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        var settings = (await page.Services.GetRequiredService<AppSettingsService>().LoadAsync("gb-orb"))!;
        // Run from a registry's image on the host's network, healthy by a check of its own, with a memory limit only.
        var onHost = view with
        {
            Summary = view.Summary with { Source = AppSource.Registry },
            Details = view.Details! with { Health = "healthy", NetworkMode = "host", MemoryLimit = 512L << 20, Cpus = 0 },
            AppAddresses = new AppAddresses(page.Rig.OrbId, [], null, true),
            Addresses = view.Addresses! with { HostNetwork = true },
        };
        var checks = settings with { Container = settings.Container with { Health = new HealthSetting(HealthMode.Custom, ["CMD-SHELL", "curl -fs http://localhost/ || exit 1"]) } };
        var update = new UpdateStatus(ImageOrigin.Registry, "acme/orb:1", false, null, null, DateTime.UtcNow.AddMinutes(-5), "Couldn't check for an update.",
            "Docker Hub refused: 429 Too Many Requests.", false);
        var cut = page.Show<AppOverviewTab>(p => p.Add(x => x.View, onHost).Add(x => x.Settings, checks).Add(x => x.Health, Readings(DateTime.UtcNow))
            .Add(x => x.Update, update).Add(x => x.HostMemory, 8UL << 30));
        cut.WaitForAssertion(() => Assert.Contains("Recent activity", Text(cut)), Wait);

        var text = Text(cut);
        Assert.Contains("On the host's own network", text);
        Assert.Contains("listens straight on", text);
        Assert.Contains("Health check Healthy curl -fs http://localhost/ || exit 1", text);
        Assert.Contains("Limits 512 MiB of memory", text);
        Assert.Contains("Networks host", text);
        Assert.Contains("Docker Hub refused: 429 Too Many Requests.", text);

        // Six hours, then a day: the day's points come from the store, and come again once a minute has passed.
        await NewAppWizardComponentTests.Seg(cut, "Time range", "6 h").PressAsync();
        Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "Time range", "6 h").GetAttribute("aria-checked"));
        await NewAppWizardComponentTests.Seg(cut, "Time range", "24 h").PressAsync();
        Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "Time range", "24 h").GetAttribute("aria-checked"));
        var storedAt = typeof(AppOverviewTab).GetField("storedAt", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var before = DateTime.UtcNow.AddMinutes(-2);
        await cut.InvokeAsync(() => storedAt.SetValue(cut.Instance, before));
        cut.Render();
        cut.WaitForAssertion(() => Assert.True((DateTime)storedAt.GetValue(cut.Instance)! > before), Wait);
    }

    [Fact]
    public async Task Addresses_that_answer_only_on_this_host_or_not_at_all_say_why_and_what_cant_be_read_is_left_out()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        var domain = new Address(AddressKind.Domain, "orb.example.com", "https://orb.example.com/", "https://orb.example.com/", 80, "tcp", false, "Main");
        var local = new Address(AddressKind.HostOnly, "127.0.0.1:3000", null, "127.0.0.1:3000", 80, "tcp", true, null, 3000);
        var reached = view with
        {
            Summary = view.Summary with { Source = AppSource.Registry },
            Details = view.Details! with { MemoryLimit = 0, Cpus = 1.5 },
            AppAddresses = new AppAddresses(page.Rig.OrbId, [domain, local], 80, true),
        };
        // Its activity and Gitberth's settings can't be read: no activity, and the domain's note doesn't blame the settings.
        await PageSteps.LoseAsync(page, "ActivityEntries");
        await PageSteps.LoseAsync(page, "Settings");
        var cut = page.Show<AppOverviewTab>(p => p.Add(x => x.View, reached));
        cut.WaitForAssertion(() => Assert.Contains("Nothing yet", Text(cut)), Wait);

        var rows = cut.FindAll(".gb-addrrow").Select(PageRig.Text).ToList();
        Assert.Equal(2, rows.Count);
        Assert.EndsWith("the tunnel can't reach its web port", rows[0]);
        Assert.EndsWith("from this host only", rows[1]);
        Assert.Contains("Limits 1.5 CPUs", Text(cut));
        // Its uptime card still says how it stands, without the history.
        Assert.Contains("Uptime", Text(cut));
        await PageSteps.FindAsync(page, "Settings");
        await PageSteps.FindAsync(page, "ActivityEntries");
    }

    [Fact]
    public async Task The_uptime_card_checks_now_saves_its_path_turns_its_check_off_and_on_and_says_what_it_cant_do()
    {
        await using var page = new PageRig();
        var orb = page.Rig.OrbId;
        // orb answers its checks, at its web port on this host's LAN address.
        await page.Rig.Settings.SetAsync(Gitberth.Services.SettingKeys.PublicHost, "10.1.1.80");
        page.Http.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK);
        var cut = page.Show<UptimeCard>(p => p.Add(x => x.AppId, orb).Add(x => x.Name, "orb"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#uptime-path")), Wait);

        await PageRig.Button(cut, "Check now").PressAsync();
        Assert.StartsWith("orb answers: HTTP 200", page.Said[^1].Text);

        // A path without its slash is refused; with it, saved and checked at once.
        await cut.Find("#uptime-path").TypeAsync("health");
        await PageRig.Button(cut, "Save path").PressAsync();
        Assert.Equal((Severity.Error, "Start the path with /, like /health."), page.Said[^1]);
        await cut.Find("#uptime-path").TypeAsync("/health");
        await PageRig.Button(cut, "Save path").PressAsync();
        Assert.Equal((Severity.Success, "Saved. The check asks for /health."), page.Said[^1]);
        Assert.Equal("/health", (await page.Rig.RowAsync(a => a.Id == orb))!.UptimePath);
        Assert.True(PageRig.Button(cut, "Save path").HasAttribute("disabled"));

        // Off: said, the path goes, and Check now can't be pressed. On again.
        await cut.Find("button[role=switch][aria-label='Uptime check']").PressAsync();
        Assert.StartsWith("orb's uptime check is off", page.Said[^1].Text);
        Assert.Empty(cut.FindAll("#uptime-path"));
        Assert.True(PageRig.Button(cut, "Check now").HasAttribute("disabled"));
        Assert.False((await page.Rig.RowAsync(a => a.Id == orb))!.UptimeCheck);
        await cut.Find("button[role=switch][aria-label='Uptime check']").PressAsync();
        Assert.Equal((Severity.Success, "orb's uptime check is on."), page.Said[^1]);

        // Stopped: Check now says it isn't checked.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == orb).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
        await PageRig.Button(cut, "Check now").PressAsync();
        Assert.Equal((Severity.Info, "orb is stopped, so it isn't checked."), page.Said[^1]);

        // The apps can't be read: the check can't run, and it's said.
        await PageSteps.LoseAsync(page, "Apps");
        await PageRig.Button(cut, "Check now").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await PageSteps.FindAsync(page, "Apps");

        // The app went meanwhile: its switch can't be saved, said, and it shows as it was.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == orb).ExecuteDeleteAsync();
        await cut.Find("button[role=switch][aria-label='Uptime check']").PressAsync();
        Assert.Equal((Severity.Error, "This app doesn't exist any more."), page.Said[^1]);
        Assert.Equal("true", cut.Find("button[role=switch][aria-label='Uptime check']").GetAttribute("aria-checked"));

        // Gitberth's settings can't be read: the card says how it stands, without its history.
        await PageSteps.LoseAsync(page, "Settings");
        var kanban = page.Show<UptimeCard>(p => p.Add(x => x.AppId, page.Rig.KanbanId).Add(x => x.Name, "Kanban"));
        kanban.WaitForAssertion(() => Assert.Contains("Not checked yet", Text(kanban)), Wait);
        await PageSteps.FindAsync(page, "Settings");
    }

    [Fact]
    public async Task A_compose_apps_services_show_each_ones_state_one_restarts_alone_and_a_list_that_cant_be_read_is_empty()
    {
        await using var page = new PageRig();
        var view = await ComposeShop.AddAsync(page);
        var cut = page.Show<ComposeServicesCard>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll(".gb-svcrow").Count), Wait);

        string Row(string service) => PageRig.Text(cut.FindAll(".gb-svcrow").Single(r => r.QuerySelector(".gb-svcrow-name")!.TextContent == service));
        Assert.StartsWith("web Web Healthy", Row("web"));
        Assert.StartsWith("cache No container", Row("cache"));
        Assert.StartsWith("jobs paused", Row("jobs"));
        Assert.StartsWith("worker Restarting", Row("worker"));

        // The worker restarts on its own.
        var worker = cut.FindAll(".gb-svcrow").Single(r => r.QuerySelector(".gb-svcrow-name")!.TextContent == "worker");
        await PageRig.Button(worker, "Restart").PressAsync();
        Assert.Equal((Severity.Success, "Restarted worker."), page.Said[^1]);
        Assert.Contains(page.Rig.Engine.Commands, c => c.Contains("restart -t 20 worker", StringComparison.Ordinal));

        // Its last release can't be read: no services shown.
        await PageSteps.LoseAsync(page, "Deployments");
        var lost = page.Show<ComposeServicesCard>(p => p.Add(x => x.View, view));
        lost.WaitForAssertion(() => Assert.Contains("No services yet", Text(lost)), Wait);
        await PageSteps.FindAsync(page, "Deployments");
    }

    [Fact]
    public async Task A_compose_apps_command_is_offered_its_services_even_when_docker_cant_list_them_and_one_never_run_opens_empty()
    {
        await using var page = new PageRig();
        var view = await ComposeShop.AddAsync(page);
        var jobs = page.Services.GetRequiredService<CommandJobs>();
        await jobs.AddAsync(view.Summary.Key, new JobInput("Nightly report", "30 2 * * *", "php artisan report", CommandPlace.Exec, "worker", 30));
        var cut = page.Show<CommandJobsCard>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-jobrow")), Wait);

        // Never run: its runs open on nothing.
        await cut.Find("[aria-label='Last runs of Nightly report']").PressAsync();
        Assert.Empty(cut.FindAll(".gb-jobruns pre.gb-output"));

        async Task<IReadOnlyList<string>> OfferedAsync()
        {
            var add = PageRig.Button(cut, "Add").PressAsync();
            page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-job-dialog")), Wait);
            var offered = page.Layer.FindAll("#job-service option").Select(o => o.TextContent).ToList();
            await PageSteps.DialogButton(page, "Cancel").PressAsync();
            await add.WaitAsync(Wait);
            return offered;
        }

        Assert.Equal(["web (the web service)", "cache", "jobs", "worker"], await OfferedAsync());
        // Docker's view of it can't be read: the web service is offered still.
        await PageSteps.LoseAsync(page, "Deployments");
        Assert.Equal(["web (the web service)"], await OfferedAsync());
        await PageSteps.FindAsync(page, "Deployments");
    }

    [Fact]
    public async Task A_running_apps_menu_opens_its_web_address()
    {
        await using var page = new PageRig();
        var summary = (await ViewAsync(page, "gb-orb")).Summary;
        Assert.True(summary.Running);
        var row = page.Show<AppRow>(p => p.Add(x => x.App, summary));
        var items = await PageSteps.PickAsync(page, row.Find("button[aria-label='Actions for orb']"), "Logs");
        Assert.Contains(items, i => i.StartsWith("Open ", StringComparison.Ordinal) && i != "Open its page");
    }
}

/// <summary>
/// shop, a Compose app Gitberth keeps its file for: web (healthy), worker (restarting), jobs (paused), and cache, which its
/// last release names but that has no container.
/// </summary>
internal static class ComposeShop
{
    public const string Yaml = """
        services:
          web:
            image: nginx:1.27
            ports: ["8080:80"]
          worker:
            image: acme/worker:1
          jobs:
            image: acme/jobs:1
          cache:
            image: redis:8
        """;

    public static Dictionary<string, string> Labels(string service) => new()
    {
        ["gitberth.managed"] = "true", ["gitberth.app"] = "shop", [ComposeNames.ServiceLabel] = service,
    };

    /// <param name="git">A Git app deployed with the repo's compose.yaml, rather than a file Gitberth keeps.</param>
    /// <param name="deployed">Its first release is out; false: it has no release and no container yet.</param>
    public static async Task<AppView> AddAsync(PageRig page, bool git = false, bool deployed = true)
    {
        var shop = new AppDefinition
        {
            Name = "shop", Slug = "shop", Source = git ? AppSource.Git : AppSource.Compose, WebService = "web", Container = ComposeNames.Member("shop", "web"),
            CurrentImage = deployed ? "nginx:1.27" : null,
        };
        if (git) (shop.Owner, shop.Repo, shop.ComposeFile, shop.CurrentCommit) = ("acme", "shop", "compose.yaml", deployed ? "5e6f7a8b9c0d" : null);
        else shop.ComposeYamlProtected = page.Rig.Protector.Protect(Yaml);
        var id = await page.Rig.AddAsync(shop);
        if (!deployed) return await page.Rig.Catalog.GetAsync(ComposeNames.Member("shop", "web"), "10.1.1.80") ?? throw new InvalidOperationException("No shop.");
        await page.Rig.AddAsync(new Deployment
        {
            AppId = id, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, StartedAt = DateTime.UtcNow.AddHours(-1), FinishedAt = DateTime.UtcNow.AddHours(-1),
            CommitSha = git ? "5e6f7a8b9c0d" : null,
            Images = new ComposeImages(new Dictionary<string, string> { ["web"] = "nginx:1.27", ["worker"] = "acme/worker:1", ["jobs"] = "acme/jobs:1", ["cache"] = "redis:8" },
                new Dictionary<string, string>()).ToJson(),
        });
        page.Rig.Engine.AddLike("sample-index", ComposeNames.Member("shop", "web"), Labels("web"), configImage: "nginx:1.27");
        page.Rig.Engine.Listed(ComposeNames.Member("shop", "web"))["Status"] = "Up 2 hours (healthy)";
        page.Rig.Engine.AddLike("sample-index", ComposeNames.Member("shop", "worker"), Labels("worker"), state: "restarting", configImage: "acme/worker:1");
        page.Rig.Engine.AddLike("sample-index", ComposeNames.Member("shop", "jobs"), Labels("jobs"), state: "paused", configImage: "acme/jobs:1");
        return await page.Rig.Catalog.GetAsync(ComposeNames.Member("shop", "web"), "10.1.1.80") ?? throw new InvalidOperationException("No shop.");
    }
}
