using System.Collections;
using System.Reflection;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Keeper;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// The app page's smaller parts as someone uses them: the paste, remove and remove-database dialogs; the Settings tab's
/// resource, label and advanced fields undone; Keep apps running's banners; an Apps row's menu and ports; and the
/// Databases card with a problem, or with a list it can't read.
/// </summary>
public class AppBitsComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static async Task<AppView> ViewAsync(PageRig page, string key) =>
        await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");

    [Fact]
    public async Task The_paste_dialog_counts_the_variables_it_found_and_adds_them_or_nothing()
    {
        await using var page = new PageRig();
        var dialog = await PageSteps.ShowDialogAsync(page, new DialogParameters<PasteEnvDialog>());
        Assert.True(PageRig.Button(page.Layer, "Add 0").HasAttribute("disabled"));
        await page.Layer.Find("textarea").TypeAsync("# the database\nDB_HOST=db\nDB_PORT=5432\n\nnot a variable\n=nameless\n");
        Assert.Contains("2 variables found.", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await page.Layer.Find("textarea").TypeAsync("DB_HOST=db");
        Assert.Contains("1 variable found.", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await PageRig.Button(page.Layer, "Add 1").PressAsync();
        Assert.Equal("DB_HOST=db", (string)(await dialog.Result.WaitAsync(Wait))!.Data!);

        var cancelled = await PageSteps.ShowDialogAsync(page, new DialogParameters<PasteEnvDialog>());
        await PageRig.Button(page.Layer, "Cancel").PressAsync();
        Assert.True((await cancelled.Result.WaitAsync(Wait))!.Canceled);
    }

    [Fact]
    public async Task The_remove_dialogs_choices_are_ticked_and_untied_and_cancelled()
    {
        await using var page = new PageRig();
        var remove = await PageSteps.ShowDialogAsync(page, new DialogParameters<RemoveAppDialog>
        {
            { d => d.Title, "shop" }, { d => d.Container, "gb-shop" },
            { d => d.Volumes, (IReadOnlyList<string>)["gb-shop-data", "gb-shop-cache"] },
            { d => d.Databases, (IReadOnlyList<string>)["shop on postgres", "Redis for REDIS_URL"] },
        });
        var text = PageRig.Text(page.Layer.Find(".mud-dialog"));
        Assert.Contains("gb-shop-data, gb-shop-cache: their data is gone for good.", text);
        Assert.Contains("shop on postgres, Redis for REDIS_URL. Unticked, their data stays where it is and only Gitberth forgets them.", text);
        foreach (var tip in new[] { "app.remove.volumes", "app.remove.image", "app.remove.databases" })
        {
            var before = page.Layer.Find($"[data-tip='{tip}']").GetAttribute("aria-checked");
            await page.Layer.Find($"[data-tip='{tip}']").ClickAsync(new MouseEventArgs());
            Assert.NotEqual(before, page.Layer.Find($"[data-tip='{tip}']").GetAttribute("aria-checked"));
        }
        await PageRig.Button(page.Layer, "Cancel").PressAsync();
        Assert.True((await remove.Result.WaitAsync(Wait))!.Canceled);

        var database = new DatabaseView(1, DatabaseKind.Postgres, "postgres", "shop", "shop", "DATABASE_URL", true, DateTime.UtcNow, "postgres", 1 << 20, null);
        var dialog = await PageSteps.ShowDialogAsync(page, new DialogParameters<RemoveDatabaseDialog> { { d => d.Database, database }, { d => d.AppTitle, "shop" } });
        await page.Layer.Find("[data-tip='app.settings.databases.delete']").ClickAsync(new MouseEventArgs());
        Assert.Equal("true", page.Layer.Find("[data-tip='app.settings.databases.delete']").GetAttribute("aria-checked"));
        await page.Layer.Find("[data-tip='app.settings.databases.keep']").ClickAsync(new MouseEventArgs());
        Assert.Equal("true", page.Layer.Find("[data-tip='app.settings.databases.keep']").GetAttribute("aria-checked"));
        await PageRig.Button(page.Layer, "Cancel").PressAsync();
        Assert.True((await dialog.Result.WaitAsync(Wait))!.Canceled);
    }

    [Fact]
    public async Task The_settings_tabs_limits_labels_and_network_mode_are_undone_to_what_runs()
    {
        await using var page = new PageRig();
        var settings = new ContainerSettings
        {
            Image = "nginx:1.27", NetworkMode = "container:db",
            Labels = new Dictionary<string, string> { ["tier"] = "web" },
            Resources = new ResourceSetting(MemoryBytes: 512L << 20, Cpus: 1.5),
        };
        var draft = ContainerSettingsDraft.From(settings);
        var changed = 0;

        var limits = page.Show<ResourceFields>(p => p.Add(x => x.Draft, draft).Add(x => x.Changed, () => changed++));
        await limits.Find("[aria-label='Memory limit']").TypeAsync("1024");
        await limits.Find("[aria-label='CPU limit']").TypeAsync("2");
        await limits.Find("[aria-label='Undo Memory limit']").PressAsync();
        await limits.Find("[aria-label='Undo CPU limit']").PressAsync();
        Assert.Equal((512L << 20, 1.5), (draft.MemoryBytes, draft.Cpus));
        Assert.Empty(limits.FindAll("[aria-label^='Undo']"));

        var labels = page.Show<SettingsLabels>(p => p.Add(x => x.Draft, draft).Add(x => x.Changed, () => changed++));
        await labels.Find("[aria-label='Value of tier']").TypeAsync("api");
        await labels.Find("button[aria-label='Undo']").PressAsync();
        Assert.Equal("web", labels.Find("[aria-label='Value of tier']").GetAttribute("value"));

        var advanced = page.Show<SettingsAdvanced>(p => p.Add(x => x.Draft, draft).Add(x => x.Changed, () => changed++));
        Assert.Contains(advanced.FindAll("option"), o => o.TextContent == "container:db" && o.GetAttribute("value") == "container:db");
        Assert.True(changed >= 6);
    }

    private static void Keeps(PageRig page, int appId, KeepStatus status)
    {
        var keeper = page.Services.GetRequiredService<AppKeeper>();
        typeof(AppKeeper).GetField("_on", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(keeper, status.State != KeepState.Off);
        var field = typeof(AppKeeper).GetField("_status", BindingFlags.NonPublic | BindingFlags.Instance)!;
        field.SetValue(keeper, ((System.Collections.Immutable.ImmutableDictionary<int, KeepStatus>)field.GetValue(keeper)!).SetItem(appId, status));
    }

    [Fact]
    public async Task Keep_apps_running_says_when_it_brings_an_app_back_or_why_it_stopped_trying()
    {
        await using var page = new PageRig();
        var row = (await page.Rig.RowAsync(a => a.Slug == "orb"))!;
        row.DesiredState = DesiredState.Running;
        var stopped = (await ViewAsync(page, "gb-orb")).Summary with { State = AppState.Stopped };
        var crash = new KeepReason(KeepCause.Crashed, ExitCode: 3);

        Keeps(page, row.Id, new KeepStatus(KeepState.Soon, crash, NextTry: 2, At: DateTime.UtcNow.AddSeconds(20)));
        var starts = 0;
        var soon = page.Show<KeeperBanner>(p => p.Add(x => x.App, stopped).Add(x => x.Row, row).Add(x => x.OnStart, () => starts++));
        Assert.Contains("Gitberth brings it back in a moment", PageRig.Text(soon.Find(".gb-banner, [class*=gb-banner]")));
        await PageRig.Button(soon, "Start now").PressAsync();
        Assert.Equal(1, starts);

        Keeps(page, row.Id, new KeepStatus(KeepState.GaveUp, crash, Tries: 5, At: DateTime.UtcNow.AddMinutes(-3), Over: TimeSpan.FromMinutes(10)));
        var gaveUp = page.Show<KeeperBanner>(p => p.Add(x => x.App, stopped).Add(x => x.Row, row).Add(x => x.BaseHref, "apps/gb-orb"));
        Assert.Contains("Gitberth stopped bringing it back", PageRig.Text(gaveUp.Find(".gb-banner, [class*=gb-banner]")));
        Assert.Contains(gaveUp.FindAll("a"), a => a.GetAttribute("href") == "apps/gb-orb/logs");

        // Gone altogether: the line the "Its container is gone" banner adds.
        var missing = stopped with { State = AppState.Missing };
        string Inline(KeepStatus status)
        {
            Keeps(page, row.Id, status);
            return PageRig.Text(page.Show<KeeperBanner>(p => p.Add(x => x.App, missing).Add(x => x.Row, row).Add(x => x.Inline, true)).Find("span"));
        }
        Assert.Equal("Gitberth doesn't make it again by itself: Keep apps running is off in Settings.", Inline(new KeepStatus(KeepState.Off)));
        Assert.Equal("Gitberth stopped making it again: building it again didn't work.", Inline(new KeepStatus(KeepState.GaveUp, new KeepReason(KeepCause.BuildFailed), Tries: 3)));
        Assert.Equal("Gitberth stopped making it again after 1 try.", Inline(new KeepStatus(KeepState.GaveUp, crash, Tries: 1)));
        Assert.Equal("Gitberth doesn't make it again by itself: the deploy that was to do it was cancelled.", Inline(new KeepStatus(KeepState.Left, new KeepReason(KeepCause.Cancelled))));
    }

    [Fact]
    public async Task An_apps_row_offers_what_its_state_allows_from_its_menu_and_counts_the_ports_it_doesnt_show()
    {
        await using var page = new PageRig();
        // postgres, running (the fixtures' crashed one, started again).
        var summary = (await ViewAsync(page, "postgres")).Summary with { State = AppState.Running };
        var chips = Enumerable.Repeat(summary.Chips, 5).SelectMany(c => c).ToList();
        Assert.NotEmpty(summary.Chips);
        var asked = new List<ContainerAction>();
        var running = page.Show<AppRow>(p => p.Add(x => x.App, summary with { Chips = chips }).Add(x => x.OnAction, (ContainerAction a) => asked.Add(a)));
        Assert.Equal($"+{chips.Count - 3}", running.Find(".gb-pc--more").TextContent);

        var title = summary.Title;
        await running.Find($"[aria-label='Stop {title}']").PressAsync();
        var items = await PageSteps.PickAsync(page, running.Find($"button[aria-label='Actions for {title}']"), "Restart");
        Assert.Contains("Stop", items);
        await PageSteps.PickAsync(page, running.Find($"button[aria-label='Actions for {title}']"), "Stop");
        Assert.Equal([ContainerAction.Stop, ContainerAction.Restart, ContainerAction.Stop], asked);

        var stopped = page.Show<AppRow>(p => p.Add(x => x.App, summary with { State = AppState.Stopped }).Add(x => x.OnAction, (ContainerAction a) => asked.Add(a)));
        await PageSteps.PickAsync(page, stopped.Find($"button[aria-label='Actions for {title}']"), "Start");
        Assert.Equal(ContainerAction.Start, asked[^1]);
    }

    [Fact]
    public async Task The_databases_card_lists_each_with_its_problem_and_a_list_it_cant_read_shows_nothing()
    {
        await using var page = new PageRig();
        var orb = page.Rig.OrbId;
        await page.Rig.AddAsync(new ManagedDatabase { AppId = orb, Kind = DatabaseKind.Redis, Server = "gb-orb-redis", Name = "orb", Variable = "REDIS_URL", Created = true });
        await page.Rig.AddAsync(new ManagedDatabase { AppId = orb, Kind = DatabaseKind.Postgres, Server = "nowhere", Name = "orb", Variable = "DATABASE_URL", Created = true });
        var card = page.Show<DatabasesCard>(p => p.Add(x => x.AppId, orb).Add(x => x.Href, "apps/gb-orb"));
        card.WaitForAssertion(() => Assert.Contains("REDIS_URL", PageRig.Text(card.Find("section, div"))), Wait);
        Assert.NotEmpty(card.FindAll("[data-tip='app.settings.databases.redis']"));
        Assert.NotEmpty(card.FindAll(".gb-db-problem"));

        await PageSteps.LoseAsync(page, "ManagedDatabases");
        var lost = page.Show<DatabasesCard>(p => p.Add(x => x.AppId, orb).Add(x => x.Href, "apps/gb-orb"));
        lost.WaitForAssertion(() => Assert.Empty(lost.FindAll("[data-tip='app.settings.databases.redis']")), Wait);
        await PageSteps.FindAsync(page, "ManagedDatabases");
    }
}
