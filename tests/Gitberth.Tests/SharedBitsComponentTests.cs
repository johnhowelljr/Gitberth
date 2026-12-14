using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Shared;
using Gitberth.Components.Shared.Network;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// The small shared pieces as someone meets them: badges and pills in their words, a change's failed step, a Compose
/// change without a command, the activity timeline's kinds, copy buttons that copy or say the browser blocked it, a long
/// log, the volume and variable editors, the confirm, delete and rename dialogs, a scheduled restart set and cleared, a
/// host port field's answers, and a container's live log.
/// </summary>
public sealed class SharedBitsComponentTests
{
    [Fact]
    public async Task Badges_and_pills_say_what_they_are_in_their_own_words()
    {
        await using var page = new PageRig();

        var own = page.Show<AccessTag>(p => p.Add(x => x.Kind, AddressKind.OwnLan));
        Assert.Equal("Own LAN", PageRig.Text(own.Find(".gb-acc")));
        Assert.Contains("gb-ac-lan", own.Find(".gb-acc").ClassList);
        Assert.Equal("badge.access.own-lan", own.Find(".gb-acc").GetAttribute("data-tip"));

        // A status a newer Gitberth wrote, read by this one: its own name, in the neutral tone.
        var newer = page.Show<DeployPill>(p => p.Add(x => x.Deployment, new Deployment { Status = (DeployStatus)99 }));
        Assert.Equal("99", PageRig.Text(newer.Find(".gb-pill")));
        Assert.Contains("gb-pill--info", newer.Find(".gb-pill").ClassList);

        // A hero fact without a tip: its caption plain, its note on hover.
        var stat = page.Show<HeroStat>(p => p.Add(x => x.Label, "Memory").Add(x => x.Title, "Of 2 GiB").Add(x => x.Small, "no limit"));
        Assert.Equal("Memory", PageRig.Text(stat.Find(".gb-hero-stat-k")));
        Assert.Equal("Of 2 GiB", stat.Find(".gb-hero-stat").GetAttribute("data-tip-text"));
        Assert.Equal("no limit", stat.Find("small").TextContent);

        foreach (var (source, word) in new[] { (AppSource.Local, "Local image"), (AppSource.Manual, "By hand") })
        {
            var badge = page.Show<SourceBadge>(p => p.Add(x => x.Source, source));
            Assert.Equal(word, PageRig.Text(badge.Find(".gb-src")));
            Assert.Equal(SourceBadge.IconOf(source), badge.FindComponent<SvgIcon>().Instance.Icon);
        }
    }

    [Fact]
    public async Task A_tab_bars_More_menu_holds_the_tabs_marked_More_and_reads_the_active_ones_name()
    {
        await using var page = new PageRig();
        TabItem[] tabs =
        [
            new("overview", "Overview", null, "/apps/x"),
            new("settings", "Settings", null, "/apps/x/settings", Badge: 2),
            new("terminal", "Terminal", null, "/apps/x/terminal", Short: "Shell", More: true),
            new("files", "Files", null, "/apps/x/files", Dot: true, More: true),
        ];
        static string[] Links(IEnumerable<IElement> links) => links.Select(a => a.GetAttribute("href") ?? "").ToArray();

        // The bar keeps every tab (a phone hides the More ones); the menu holds only those, with classes of their own, so
        // what reads the bar's tabs (the e2e tests' tab names) reads the tabs alone.
        var bar = page.Show<TabBar>(p => p.Add(x => x.Tabs, tabs).Add(x => x.Active, "overview"));
        Assert.Equal(["/apps/x", "/apps/x/settings", "/apps/x/terminal", "/apps/x/files"], Links(bar.FindAll(".gb-tabbar-item")));
        Assert.Equal(["/apps/x/terminal", "/apps/x/files"], Links(bar.FindAll(".gb-tabbar-item--more")));
        Assert.Equal(["/apps/x/terminal", "/apps/x/files"], Links(bar.FindAll(".gb-tabbar-menu-item")));
        var button = bar.Find(".gb-tabbar-more > summary");
        Assert.Equal("More", PageRig.Text(button));
        Assert.DoesNotContain("on", button.ClassList);
        // A tab in the menu with unsaved changes: a dot on its button too.
        Assert.Single(button.QuerySelectorAll(".gb-tab-badge--dot"));
        Assert.Equal("2", PageRig.Text(bar.Find(".gb-tabbar-item[href='/apps/x/settings'] .gb-tab-badge")));

        // The active tab is in the menu: the button reads its phone name, underlined as a tab, and its link is the page's.
        bar = page.Show<TabBar>(p => p.Add(x => x.Tabs, tabs).Add(x => x.Active, "terminal"));
        button = bar.Find(".gb-tabbar-more > summary");
        Assert.Equal("Shell", PageRig.Text(button));
        Assert.Contains("on", button.ClassList);
        Assert.Equal(["/apps/x/terminal"], Links(bar.FindAll(".gb-tabbar-menu-item[aria-current='page']")));
        Assert.Contains("on", bar.Find(".gb-tabbar-menu-item[href='/apps/x/terminal']").ClassList);
        Assert.Single(button.QuerySelectorAll(".gb-tab-badge--dot"));

        // Only the active one of them has changes (Files): no dot on the button, which reads its name (the page shows them).
        bar = page.Show<TabBar>(p => p.Add(x => x.Tabs, tabs).Add(x => x.Active, "files"));
        Assert.Empty(bar.FindAll(".gb-tabbar-more > summary .gb-tab-badge"));
        Assert.Equal("Files", PageRig.Text(bar.Find(".gb-tabbar-more > summary")));
        Assert.Single(bar.FindAll(".gb-tabbar-menu-item[href='/apps/x/files'] .gb-tab-badge--dot"));

        // No tab marked More: no menu.
        bar = page.Show<TabBar>(p => p.Add(x => x.Tabs, tabs.Take(2).ToArray()).Add(x => x.Active, "overview"));
        Assert.Empty(bar.FindAll(".gb-tabbar-more"));
    }

    [Fact]
    public async Task A_changes_failed_step_is_crossed_and_the_ones_after_it_keep_their_planned_words()
    {
        await using var page = new PageRig();
        var cut = page.Show<ChangeSteps>(p => p
            .Add(x => x.Steps, [new PortChangeStep(1, 3, "Stopped the old container", StepState.Done, TimeSpan.FromSeconds(1.4)),
                new PortChangeStep(2, 3, "Started the new one", StepState.Failed)])
            .Add(x => x.Planned, ["Stop the old container", "Start the new one", "Check it answers"]));

        var steps = cut.FindAll("li.gb-cstep");
        Assert.Equal(["gb-cstep--done", "gb-cstep--failed", "gb-cstep--todo"], steps.Select(s => s.ClassList.First(c => c.StartsWith("gb-cstep--", StringComparison.Ordinal))));
        Assert.Equal("Started the new one", PageRig.Text(steps[1].QuerySelector(".gb-cstep-t")!));
        Assert.Equal("Check it answers", PageRig.Text(steps[2].QuerySelector(".gb-cstep-t")!));
        Assert.Equal("1.4 s", steps[0].QuerySelector(".gb-cstep-time")!.TextContent);
    }

    [Fact]
    public async Task A_compose_change_without_a_command_shows_only_the_file_and_Portainers_says_where_to_change_it()
    {
        await using var page = new PageRig();
        const string snippet = "ports:\n  - \"5433:5432\"";

        // The labels name no service: no command to run, only the file's edit.
        var plain = page.Show<ComposeChange>(p => p.Add(x => x.Compose, new ComposeService("db", null, ["/opt/db/docker-compose.yml"], "/opt/db")).Add(x => x.Snippet, snippet));
        Assert.Equal("In /opt/db/docker-compose.yml:", PageRig.Text(plain.Find(".gb-code-title")));
        Assert.Equal(snippet, plain.Find("pre").TextContent);
        Assert.Empty(plain.FindAll(".gb-compose-command"));

        var portainer = page.Show<ComposeChange>(p => p.Add(x => x.Compose, new ComposeService("db", "postgres", ["/data/compose/12/docker-compose.yml"], null)).Add(x => x.Snippet, snippet));
        Assert.Equal("In its stack in Portainer:", PageRig.Text(portainer.Find(".gb-code-title")));
        Assert.Equal("Change it in Portainer's stack editor, then update the stack there.", PageRig.Text(portainer.Find(".gb-compose-command")));
    }

    [Fact]
    public async Task The_timeline_names_each_kind_under_its_entry_with_its_mark()
    {
        await using var page = new PageRig();
        var at = DateTime.UtcNow.AddDays(-3);
        ActivityItem Item(ActivityKind kind, ActivityTone tone = ActivityTone.Neutral) => new(at, kind, $"{kind} happened", tone);
        var cut = page.Show<ActivityTimeline>(p => p.Add(x => x.ShowKind, true).Add(x => x.Items,
            [Item(ActivityKind.Deploy, ActivityTone.Good), Item(ActivityKind.Recreated), Item(ActivityKind.RecreatedOutside, ActivityTone.Warning),
             Item(ActivityKind.Updated), Item(ActivityKind.UpdateFound), Item(ActivityKind.RolledBack, ActivityTone.Danger), Item(ActivityKind.Created),
             Item(ActivityKind.Adopted), Item(ActivityKind.Live), Item(ActivityKind.Change), Item(ActivityKind.BroughtBack), Item(ActivityKind.Event)]));

        var entries = cut.FindAll("ol.gb-tl > li");
        Assert.Equal(12, entries.Count);
        // A deploy says nothing more; every other entry names its kind.
        Assert.Empty(entries[0].QuerySelectorAll(".gb-tl-sub"));
        Assert.Equal(["Recreated", "Recreated outside Gitberth", "Update", "Update found", "Rolled back", "Created", "Adopted", "Changed live, no restart", "Change", "Brought back", "Docker"],
            entries.Skip(1).Select(e => e.QuerySelector(".gb-tl-sub")!.TextContent));
        Assert.Equal(at.ToLocalTime().ToString("d MMM", CultureInfo.InvariantCulture), entries[0].QuerySelector(".gb-tl-time")!.TextContent);
        Assert.Equal((Icons.Material.Outlined.Sync, "neutral"), ActivityTimeline.Look(Item(ActivityKind.Recreated)));
        Assert.Equal((Icons.Material.Outlined.CloudDownload, "warn"), ActivityTimeline.Look(Item(ActivityKind.UpdateFound, ActivityTone.Warning)));
        Assert.Equal((Icons.Material.Outlined.Undo, "critical"), ActivityTimeline.Look(Item(ActivityKind.RolledBack, ActivityTone.Danger)));

        // Every kind has its words, a deploy's too (another list may name it).
        Assert.Equal("Deploy", ActivityTimeline.KindWords(ActivityKind.Deploy));
        Assert.All(Enum.GetValues<ActivityKind>(), kind => Assert.False(string.IsNullOrWhiteSpace(ActivityTimeline.KindWords(kind))));
    }

    [Fact]
    public async Task Copy_buttons_copy_or_say_the_browser_blocked_it()
    {
        await using var page = new PageRig();
        // Until the browser lets it, a copy answers false (loose mode's default).
        var copied = false;
        page.JSInterop.Setup<bool>("gitberth.copy", _ => copied).SetResult(true);

        // A code block: blocked first, then copied.
        var block = page.Show<CodeBlock>(p => p.Add(x => x.Title, "Query").Add(x => x.Code, "SELECT 1;"));
        await block.Find("button[aria-label='Copy']").ClickAsync(new MouseEventArgs());
        Assert.Contains("Your browser blocked copying", page.Snacks);
        copied = true;
        await block.Find("button[aria-label='Copy']").ClickAsync(new MouseEventArgs());
        Assert.Equal((Severity.Success, "Copied to the clipboard"), page.Said[^1]);

        // A copy button whose copy throws: blocked, said, and it doesn't tick.
        page.JSInterop.Setup<bool>("gitberth.copy", i => i.Arguments[0] is "s3cr3t").SetException(new JSException("Clipboard denied"));
        var button = page.Show<CopyButton>(p => p.Add(x => x.Value, "s3cr3t").Add(x => x.Label, "the password"));
        Assert.Equal("Copy the password", button.Find("button").GetAttribute("aria-label"));
        await button.Find("button").ClickAsync(new MouseEventArgs());
        Assert.Equal((Severity.Warning, "Your browser blocked copying"), page.Said[^1]);
        Assert.DoesNotContain("gb-copybtn--done", button.Find("button").ClassList);
    }

    [Fact]
    public async Task Port_chips_copy_a_host_only_address_and_a_chip_without_one_does_nothing()
    {
        await using var page = new PageRig();
        page.JSInterop.Setup<bool>("gitberth.copy", i => i.Arguments[0] is "127.0.0.1:5432").SetResult(true);
        page.JSInterop.Setup<bool>("gitberth.copy", i => i.Arguments[0] is "10.1.1.80:6379").SetException(new JSException("Clipboard denied"));

        var hostOnly = page.Show<PortChip>(p => p.Add(x => x.Chip, new AddressChip("127.0.0.1:5432", "127.0.0.1:5432 -> 5432/tcp (this host only)", AddressChipKind.HostOnly, "127.0.0.1:5432", 5432, 5432, "tcp")));
        Assert.Contains("gb-pc--lock", hostOnly.Find("button").ClassList);
        Assert.Equal("127.0.0.1:5432", PageRig.Text(hostOnly.Find("button")).Replace(" ", "", StringComparison.Ordinal));
        await hostOnly.Find("button").ClickAsync(new MouseEventArgs());
        Assert.Equal((Severity.Success, "Copied 127.0.0.1:5432"), page.Said[^1]);

        var blocked = page.Show<PortChip>(p => p.Add(x => x.Chip, new AddressChip("6379", "10.1.1.80:6379 -> 6379/tcp", AddressChipKind.Copy, "10.1.1.80:6379", 6379, 6379, "tcp")));
        Assert.Equal("6379", blocked.Find("button").TextContent.Trim());
        await blocked.Find("button").ClickAsync(new MouseEventArgs());
        Assert.Equal((Severity.Warning, "Your browser blocked copying"), page.Said[^1]);

        // Nothing to copy: the click says nothing.
        var said = page.Said.Count;
        var nothing = page.Show<PortChip>(p => p.Add(x => x.Chip, new AddressChip("5432/tcp", "postgres:5432", AddressChipKind.Copy, null, null, 5432, "tcp")));
        await nothing.Find("button").ClickAsync(new MouseEventArgs());
        Assert.Equal(said, page.Said.Count);
    }

    [Fact]
    public async Task The_log_store_row_says_how_much_the_logs_take_or_that_the_store_cant_be_read()
    {
        await using var page = new PageRig();
        var fine = page.Show<LogStoreRow>();
        fine.WaitForAssertion(() => Assert.DoesNotContain("Reading…", fine.Find("#disk-logs").TextContent), Wait);
        Assert.Contains("they may take, trimmed oldest first", PageRig.Text(fine.Find("#disk-logs")));

        await using var broken = new PageRig();
        broken.Services.AddSingleton(new Gitberth.Logs.LogStore(new GitberthOptions { DataDir = Path.Combine(broken.Rig.Options.DataDir, "gone", "deeper") }));
        var cut = broken.Show<LogStoreRow>();
        cut.WaitForAssertion(() => Assert.Contains("The log store couldn't be read: ", PageRig.Text(cut.Find("#disk-logs"))), Wait);
        Assert.Contains("Settings › Logs sets how much.", PageRig.Text(cut.Find("#disk-logs")));
    }

    [Fact]
    public async Task Signing_in_is_asked_for_with_the_page_to_come_back_to()
    {
        await using var page = new PageRig();
        page.Nav.NavigateTo("apps/gb-orb/network?x=1");
        page.Show<RedirectToLogin>();
        Assert.Equal("http://localhost/login?ReturnUrl=%2Fapps%2Fgb-orb%2Fnetwork%3Fx%3D1", page.Nav.Uri);
        Assert.True(page.Nav.History.First().Options.ForceLoad);
    }

    [Fact]
    public async Task A_chart_without_a_tip_shows_its_title_and_one_whose_page_is_gone_stops_quietly()
    {
        await using var page = new PageRig();
        page.JSInterop.SetupVoid("gitberth.chart.set", _ => true).SetException(new JSDisconnectedException("The circuit is gone."));
        var end = DateTime.UtcNow;
        var cut = page.Show<TimeChart>(p => p
            .Add(x => x.Title, "CPU")
            .Add(x => x.Times, [end.AddMinutes(-2), end.AddMinutes(-1)])
            .Add(x => x.Series, [new ChartSeries("CPU", 1, [12.5, 20])])
            .Add(x => x.ValueFormat, v => v.ToString("0", CultureInfo.InvariantCulture) + "%")
            .Add(x => x.End, end));

        Assert.Equal("CPU", cut.Find(".gb-chart-title").TextContent.Trim());
        Assert.Empty(cut.FindAll(".gb-chart-title .gb-tip"));
        Assert.Equal("20%", cut.Find(".gb-chart-key strong").TextContent);
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.chart.set");
    }

    [Fact]
    public async Task A_long_log_says_how_many_lines_it_leaves_out_wraps_on_request_and_copies_everything()
    {
        await using var page = new PageRig();
        page.JSInterop.SetupVoid("gitberth.follow", _ => true).SetException(new JSDisconnectedException("The circuit is gone."));
        var lines = Enumerable.Range(1, 3005).Select(i => $"line {i}").ToList();
        var cut = page.Show<LogView>(p => p.Add(x => x.Lines, lines).Add(x => x.Title, "Build"));

        Assert.Equal("… 5 earlier lines aren't shown (copy the log to get everything)", cut.Find(".gb-ln--dim").TextContent.Trim());
        Assert.Equal(3001, cut.FindAll(".gb-ln").Count);
        Assert.Equal("6", cut.FindAll(".gb-ln-no")[0].TextContent);

        // Wrapping is on; a click turns it off, and on again.
        Assert.Contains("gb-terminal-body--wrap", cut.Find(".gb-terminal-body").ClassList);
        await cut.Find("button[aria-label='Toggle line wrap']").ClickAsync(new MouseEventArgs());
        Assert.DoesNotContain("gb-terminal-body--wrap", cut.Find(".gb-terminal-body").ClassList);
        await cut.Find("button[aria-label='Toggle line wrap']").ClickAsync(new MouseEventArgs());
        Assert.Contains("gb-terminal-body--wrap", cut.Find(".gb-terminal-body").ClassList);

        // Copied: every line, not only those shown; blocked: said.
        await cut.Find("button[aria-label='Copy the log']").ClickAsync(new MouseEventArgs());
        Assert.Equal((Severity.Warning, "Your browser blocked copying"), page.Said[^1]);
        page.JSInterop.Setup<bool>("gitberth.copy", _ => true).SetResult(true);
        await cut.Find("button[aria-label='Copy the log']").ClickAsync(new MouseEventArgs());
        Assert.Equal((Severity.Success, "Copied 3005 lines"), page.Said[^1]);
        Assert.Equal(string.Join('\n', lines), page.JSInterop.Invocations.Last(i => i.Identifier == "gitberth.copy").Arguments[0]);
    }

    [Fact]
    public async Task Volumes_are_added_named_described_and_removed()
    {
        await using var page = new PageRig();
        var rows = new List<VolumeRow>();
        var cut = page.Show<VolumesEditor>(p => p.Add(x => x.Rows, rows).Add(x => x.Slug, "orb"));
        Assert.Equal("No volumes. Files the app writes inside its container are lost on every deploy.", cut.Find(".gb-placeholder").TextContent);

        await PageRig.Button(cut, "Add volume").PressAsync();
        await PageRig.Button(cut, "Add volume").PressAsync();
        Assert.Equal(2, rows.Count);
        var sources = cut.FindAll(".gb-edrow--vol:not(.gb-edrow-head) input.mud-input-slot").Where((_, i) => i % 2 == 0).ToList();
        await sources[0].ChangeAsync(new ChangeEventArgs { Value = "data" });
        await cut.FindAll(".gb-edrow--vol:not(.gb-edrow-head) input.mud-input-slot")[2].ChangeAsync(new ChangeEventArgs { Value = "/srv/orb" });
        Assert.Equal(["data", "/srv/orb"], rows.Select(r => r.Source));
        var helps = cut.FindAll(".gb-edrow--vol .mud-input-helper-text").Select(h => h.TextContent.Trim()).Where(t => t.Length > 0).ToList();
        Assert.Equal(["Docker volume gb-orb-data", "Folder on the host"], helps);

        await cut.FindAll(".gb-edrow--vol input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.True(rows[1].ReadOnly);
        await cut.FindAll("button[aria-label='Remove']")[0].ClickAsync(new MouseEventArgs());
        Assert.Equal(["/srv/orb"], rows.Select(r => r.Source));

        // An app without a slug yet names its volumes as an app's.
        var unnamed = page.Show<VolumesEditor>(p => p.Add(x => x.Rows, [new VolumeRow { Source = "cache" }]).Add(x => x.Slug, ""));
        Assert.Contains("Docker volume gb-app-cache", unnamed.Find(".mud-input-helper-text").TextContent);
    }

    [Fact]
    public async Task Variables_are_added_typed_revealed_pasted_and_removed_without_dropping_a_word()
    {
        await using var page = new PageRig();
        var rows = new List<EnvRow> { new() { Key = "API_TOKEN", Value = "t0k3n", IsSecret = true } };
        var cut = page.Show<EnvEditor>(p => p.Add(x => x.Rows, rows));

        // The secret's value is hidden until the eye is clicked, and hidden again by another click.
        Assert.Equal("password", ValueField(cut, 0).GetAttribute("type"));
        await cut.Find(".gb-edrow--env:not(.gb-edrow-head) .mud-input-adornment button").ClickAsync(new MouseEventArgs());
        Assert.Equal("text", ValueField(cut, 0).GetAttribute("type"));
        await cut.Find(".gb-edrow--env:not(.gb-edrow-head) .mud-input-adornment button").ClickAsync(new MouseEventArgs());
        Assert.Equal("password", ValueField(cut, 0).GetAttribute("type"));

        // A new row: its name typed; a Railpack setting is never secret and always build-time.
        await PageRig.Button(cut, "Add variable").PressAsync();
        await KeyField(cut, 1).ChangeAsync(new ChangeEventArgs { Value = "RAILPACK_NODE_VERSION" });
        Assert.Equal("RAILPACK_NODE_VERSION", rows[1].Key);
        Assert.False(rows[1].IsSecret);
        var checks = cut.FindAll(".gb-edrow--env:not(.gb-edrow-head)")[1].QuerySelectorAll("input[type=checkbox]");
        Assert.All(checks, c => Assert.True(c.HasAttribute("disabled")));
        await ValueField(cut, 1).ChangeAsync(new ChangeEventArgs { Value = "22" });
        Assert.Equal("22", rows[1].Value);
        // A name typed then cleared keeps the row, with an empty name.
        await KeyField(cut, 1).ChangeAsync(new ChangeEventArgs { Value = null });
        Assert.Equal("", rows[1].Key);
        await cut.FindAll("button[aria-label='Remove']")[1].ClickAsync(new MouseEventArgs());
        Assert.Single(rows);

        // A pasted .env: new names are added (secrets and build-time ones marked), an existing name gets the new value.
        await PageRig.Button(cut, "Paste .env").PressAsync();
        await cut.Find("textarea").ChangeAsync(new ChangeEventArgs { Value = "API_TOKEN=n3w\nNEXT_PUBLIC_URL=https://orb.example.com\nDB_PASSWORD=pw\nRAILPACK_BUILD_CMD=make" });
        await PageRig.Button(cut, "Add to the list").PressAsync();
        Assert.Equal(["API_TOKEN=n3w", "NEXT_PUBLIC_URL=https://orb.example.com", "DB_PASSWORD=pw", "RAILPACK_BUILD_CMD=make"], rows.Select(r => $"{r.Key}={r.Value}"));
        Assert.Equal([true, false, true, false], rows.Select(r => r.IsSecret));
        Assert.Equal([false, true, false, true], rows.Select(r => r.BuildTime));

        // Paste, then Cancel: nothing changes.
        await PageRig.Button(cut, "Paste .env").PressAsync();
        await cut.Find("textarea").ChangeAsync(new ChangeEventArgs { Value = "OTHER=1" });
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.Equal(4, rows.Count);
        Assert.NotEmpty(cut.FindAll(".gb-edrow--env"));

        // Every row gone: said so.
        foreach (var _ in rows.ToList()) await cut.FindAll("button[aria-label='Remove']")[0].ClickAsync(new MouseEventArgs());
        Assert.Equal("No environment variables yet.", cut.Find(".gb-placeholder").TextContent);
    }

    [Fact]
    public async Task The_delete_dialog_of_an_app_on_a_server_deletes_it_only_with_its_volumes()
    {
        await using var page = new PageRig();
        const string Sentence = "shop runs on Rack: deleting it destroys its containers there, and the data in its volumes goes with them for good.";
        var delete = await ShowDialogAsync(page, new DialogParameters<DeleteAppDialog> { { x => x.AppName, "shop" }, { x => x.OnServer, Sentence } });

        Assert.Contains(Sentence, PageRig.Text(page.Layer.Find(".mud-dialog")));
        Assert.True(DialogButton(page, "Delete app").HasAttribute("disabled"));
        // Its volumes ticked: it may go, with them.
        await page.Layer.FindAll(".mud-dialog input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        page.Layer.WaitForAssertion(() => Assert.False(DialogButton(page, "Delete app").HasAttribute("disabled")), Wait);
        await DialogButton(page, "Delete app").PressAsync();
        var choice = Assert.IsType<DeleteAppDialog.Choice>((await delete.Result.WaitAsync(Wait))!.Data);
        Assert.True(choice.RemoveVolumes);
    }

    [Fact]
    public async Task The_delete_dialog_cancels_and_the_confirm_dialog_takes_Enter_once_the_name_is_typed()
    {
        await using var page = new PageRig();
        var delete = await ShowDialogAsync(page, new DialogParameters<DeleteAppDialog> { { x => x.AppName, "orb" } });
        await DialogButton(page, "Cancel").PressAsync();
        Assert.True((await delete.Result.WaitAsync(Wait))!.Canceled);

        var confirm = await ShowDialogAsync(page, new DialogParameters<ConfirmNameDialog>
        {
            { x => x.Title, "Remove orb?" }, { x => x.Name, "orb" }, { x => x.Lines, ["Its volume goes too."] },
        });
        var field = page.Layer.Find(".mud-dialog input");
        Assert.True(DialogButton(page, "Remove").HasAttribute("disabled"));
        // Enter before the name is typed does nothing; once typed, it confirms.
        await field.KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.False(confirm.Result.IsCompleted);
        await page.Layer.Find(".mud-dialog input").TypeAsync("orb");
        await page.Layer.Find(".mud-dialog input").KeyDownAsync(new KeyboardEventArgs { Key = "a" });
        Assert.False(confirm.Result.IsCompleted);
        await page.Layer.Find(".mud-dialog input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal(true, (await confirm.Result.WaitAsync(Wait))!.Data);

        var cancelled = await ShowDialogAsync(page, new DialogParameters<ConfirmNameDialog> { { x => x.Title, "Remove orb?" }, { x => x.Name, "orb" } });
        await DialogButton(page, "Cancel").PressAsync();
        Assert.True((await cancelled.Result.WaitAsync(Wait))!.Canceled);
    }

    [Fact]
    public async Task A_container_is_renamed_with_Enter_and_a_name_that_wont_do_is_said_in_the_field()
    {
        await using var page = new PageRig();
        var rename = await ShowDialogAsync(page, new DialogParameters<RenameContainerDialog>
        {
            { x => x.Container, "postgres" }, { x => x.Current, "postgres" }, { x => x.IsApp, false },
        });
        // Not an app: the field starts empty, with the container's name as its placeholder.
        Assert.Equal("postgres", page.Layer.Find(".mud-dialog input").GetAttribute("placeholder"));
        await page.Layer.Find(".mud-dialog input").TypeAsync(new string('x', ContainerTitles.MaxLength + 1));
        await page.Layer.Find(".mud-dialog input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.False(rename.Result.IsCompleted);
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog .mud-input-error")), Wait);
        await page.Layer.Find(".mud-dialog input").TypeAsync("  Main database ");
        await page.Layer.Find(".mud-dialog input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.False(rename.Result.IsCompleted);
        await page.Layer.Find(".mud-dialog input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        Assert.Equal("Main database", (await rename.Result.WaitAsync(Wait))!.Data);
    }

    [Fact]
    public async Task A_scheduled_restart_is_set_changed_and_cleared_from_its_button_and_a_save_that_fails_is_said()
    {
        await using var page = new PageRig();
        var cut = page.Show<RestartScheduleButton>(p => p.Add(x => x.Container, "postgres").Add(x => x.Title, "postgres"));
        Assert.Equal("No scheduled restart", PageRig.Text(cut.Find("button")));

        // Set: every 6 hours. Too short a schedule is said in the dialog first.
        var edit = cut.Find("button").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Restart postgres on a schedule", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        Assert.Contains("Gitberth restarts it with docker restart", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await SelectAsync(page, page.Layer.Find(".mud-dialog"), "Restart", "Every N minutes");
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog input[inputmode=numeric]")), Wait);
        await page.Layer.Find(".mud-dialog input[inputmode=numeric]").ChangeAsync(new ChangeEventArgs { Value = "1" });
        await DialogButton(page, "Save").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("The shortest schedule is every", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await SelectAsync(page, page.Layer.Find(".mud-dialog"), "Restart", "Every N hours");
        await page.Layer.Find(".mud-dialog input[inputmode=numeric]").ChangeAsync(new ChangeEventArgs { Value = "6" });
        await DialogButton(page, "Save").PressAsync();
        await edit.WaitAsync(Wait);
        Assert.Equal((Severity.Success, "postgres restarts every 6 hours, counted from when it last started."), page.Said[^1]);
        Assert.Equal("Restarts every 6 hours", PageRig.Text(cut.Find("button")));
        var recorded = Assert.Single(page.Audit.Entries, e => e.Action == "app.schedule.changed");
        Assert.Equal(new Gitberth.Audit.AuditChange("Scheduled restart", "never", "every 6 hours"), recorded.Changes![0]);

        // Opened again: cancelled, nothing changes; saved as it is, nothing recorded.
        edit = cut.Find("button").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        await DialogButton(page, "Cancel").PressAsync();
        await edit.WaitAsync(Wait);
        edit = cut.Find("button").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        await DialogButton(page, "Save").PressAsync();
        await edit.WaitAsync(Wait);
        Assert.Single(page.Audit.Entries, e => e.Action == "app.schedule.changed");

        // Cleared, but the database refuses it: said, and the schedule stays.
        await RefuseWritesAsync(page, "Settings");
        edit = cut.Find("button").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        await SelectAsync(page, page.Layer.Find(".mud-dialog"), "Restart", "Never");
        await DialogButton(page, "Save").PressAsync();
        await edit.WaitAsync(Wait);
        Assert.Equal((Severity.Error, "The database refused the change, so it wasn't saved. Gitberth's log says why."), page.Said[^1]);
        Assert.Equal("Restarts every 6 hours", PageRig.Text(cut.Find("button")));

        // Cleared.
        await AllowWritesAsync(page, "Settings");
        edit = cut.Find("button").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        await SelectAsync(page, page.Layer.Find(".mud-dialog"), "Restart", "Never");
        await DialogButton(page, "Save").PressAsync();
        await edit.WaitAsync(Wait);
        Assert.Equal((Severity.Success, "postgres isn't restarted on a schedule any more."), page.Said[^1]);
        Assert.Equal("No scheduled restart", PageRig.Text(cut.Find("button")));
    }

    [Fact]
    public void A_git_apps_scheduled_restart_is_a_recreate()
    {
        Assert.StartsWith("Gitberth recreates the app from its current image", RestartScheduleDialog.WhatHappens(true));
    }

    [Fact]
    public async Task A_host_port_field_offers_a_free_port_when_its_empty_or_wrong_and_takes_only_the_last_of_quick_typing()
    {
        await using var page = new PageRig();
        int? value = null;
        var cut = page.Show<HostPortField>(p => p.Add(x => x.Value, null).Add(x => x.ContainerPort, 3000).Add(x => x.Label, "Host port for 3000/tcp")
            .Add(x => x.ValueChanged, v => value = v));

        // Empty: a free port is offered (3000 is gb-orb's, so the next free one), and taken with a click.
        cut.WaitForAssertion(() => Assert.Contains("Pick a host port.", cut.Find("[role=status]").TextContent), Wait);
        var use = cut.Find("[role=status] button");
        Assert.StartsWith("Use ", use.TextContent);
        await use.PressAsync();
        Assert.Equal(int.Parse(use.TextContent["Use ".Length..], CultureInfo.InvariantCulture), value);

        // A problem the table found: said, with a free port to use instead.
        cut.Render(p => p.Add(x => x.Value, 3001).Add(x => x.Problem, "Host port 3001 is listed twice."));
        cut.WaitForAssertion(() => Assert.Contains("Host port 3001 is listed twice.", cut.Find("[role=status]").TextContent), Wait);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=status] button")), Wait);

        // Typed quickly: only the last number is taken.
        var typed = new List<int?>();
        var quick = page.Show<HostPortField>(p => p.Add(x => x.Value, 8080).Add(x => x.ContainerPort, 8080).Add(x => x.Label, "Host port").Add(x => x.ValueChanged, v => typed.Add(v)));
        var first = quick.Find("input").InputAsync(new ChangeEventArgs { Value = "90" });
        await quick.Find("input").InputAsync(new ChangeEventArgs { Value = "9090" });
        await first;
        Assert.Equal([9090], typed);
    }

    [Fact]
    public async Task A_containers_live_log_shows_its_lines_says_when_it_ends_and_reconnects_with_another_tail()
    {
        await using var page = new PageRig();
        var asked = new List<string>();
        var fails = false;
        page.Services.AddSingleton(new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) =>
            {
                lock (asked) asked.Add(string.Join(' ', args));
                options?.OnLine?.Invoke("2026-11-02T10:00:00.123456789Z Listening on :3000");
                options?.OnLine?.Invoke("no timestamp here");
                return Task.FromResult(fails ? new ProcessResult(1, "", "Error response from daemon: No such container: gb-orb") : new ProcessResult(0, "", ""));
            },
        });
        var cut = page.Show<ContainerLogs>(p => p.Add(x => x.ContainerName, "gb-orb"));

        cut.WaitForAssertion(() => Assert.Equal("The container stopped", cut.Find(".gb-terminal-status").TextContent), Wait);
        var stamp = new DateTime(2026, 11, 2, 10, 0, 0, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        Assert.Equal([$"{stamp} Listening on :3000", "no timestamp here"], cut.FindAll(".gb-ln").Select(l => string.Join(' ', l.QuerySelectorAll(".gb-ln-ts, .gb-ln-text").Select(s => s.TextContent.Trim()))));
        Assert.Equal("logs -f --timestamps --tail 500 gb-orb", asked[^1]);

        // Reconnected: the container's gone now, and Docker's words say so.
        fails = true;
        await cut.Find("button[aria-label='Reconnect']").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal("Error response from daemon: No such container: gb-orb", cut.Find(".gb-terminal-status").TextContent), Wait);

        // Another tail, from the menu.
        var items = await PickAsync(page, cut.Find(".gb-terminal-bar .mud-menu button"), "Last 100 lines");
        Assert.Equal(["Last 100 lines", "Last 500 lines", "Last 2000 lines"], items);
        cut.WaitForAssertion(() => Assert.Equal("logs -f --timestamps --tail 100 gb-orb", asked[^1]), Wait);
        cut.WaitForAssertion(() => Assert.Contains("Last 100 lines", PageRig.Text(cut.Find(".gb-terminal-bar .mud-menu"))), Wait);
    }

    // ---- helpers ----

    private static IElement KeyField(IRenderedComponent<EnvEditor> cut, int row) =>
        cut.FindAll(".gb-edrow--env:not(.gb-edrow-head)")[row].QuerySelectorAll("input.mud-input-slot")[0];

    private static IElement ValueField(IRenderedComponent<EnvEditor> cut, int row) =>
        cut.FindAll(".gb-edrow--env:not(.gb-edrow-head)")[row].QuerySelectorAll("input.mud-input-slot")[1];
}
