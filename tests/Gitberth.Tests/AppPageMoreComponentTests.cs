using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Keeper;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using static Gitberth.Tests.PageSteps;
using AppLogsView = Gitberth.Components.Shared.AppLogs;
using AppPageView = Gitberth.Components.Pages.AppPage;

namespace Gitberth.Tests;

/// <summary>
/// More of an app's page as someone uses it (AppPageComponentTests has the rest): old tab names followed from the page
/// itself, a Compose app's services in its Logs tab, what the hero says of a subfolder, an uploaded Compose app and a
/// scheduled restart; an image app's update checked and rolled back from its card and its More menu; a change waiting for
/// a decision kept or put back, and the last change's note dismissed; a container renamed outside Gitberth; Start from the
/// keep-running banner; Connect; and what the page says when Docker or the database fails as it reads or acts.
/// </summary>
public sealed class AppPageMoreComponentTests
{
    // ---- Tabs and the hero ----

    [Fact]
    public async Task Old_tab_names_followed_from_the_page_itself_open_the_new_tabs()
    {
        await using var page = new PageRig();
        var cut = Shown(page, "gb-orb");

        // An old link on the page (/apps/gb-orb/env): the address becomes the new one, and the tab shows meanwhile.
        cut.Render(p => p.Add(x => x.Tab, "env"));
        Assert.EndsWith("/apps/gb-orb/environment", page.Nav.Uri);
        Assert.True(page.Nav.History.First().Options.ReplaceHistoryEntry);
        Assert.Equal("apps/gb-orb/environment", ActiveTab(cut));

        cut.Render(p => p.Add(x => x.Tab, "deployments"));
        Assert.EndsWith("/apps/gb-orb/activity", page.Nav.Uri);
        Assert.Equal("apps/gb-orb/activity", ActiveTab(cut));
    }

    [Fact]
    public async Task A_compose_apps_logs_offer_each_service_the_web_one_first_and_a_pick_shows_that_services_log()
    {
        await using var page = new PageRig();
        page.ComponentFactories.AddStub<AppLogsView>(p =>
            $"<div class=\"logs-stub\" data-container=\"{p.Get(x => x.ContainerName)}\" data-service=\"{p.Get(x => x.Service)}\"></div>");
        var view = await ComposeShop.AddAsync(page);
        var cut = Shown(page, view.Summary.Key, "logs");

        var services = cut.FindAll("[role=radiogroup][aria-label='Service'] [role=radio]").Select(PageRig.Text).ToList();
        Assert.Equal(["web (web)", "cache", "jobs", "worker"], services);
        Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "Service", "web").GetAttribute("aria-checked"));
        Assert.Equal((ComposeNames.Member("shop", "web"), "web"), Logs(cut));

        // The worker's log: its own address, and its container's log.
        await page.PressAsync(() => NewAppWizardComponentTests.Seg(cut, "Service", "worker"));
        Assert.EndsWith($"/apps/{Uri.EscapeDataString(view.Summary.Key)}/logs?service=worker", page.Nav.Uri);
        cut.WaitForAssertion(() => Assert.Equal((ComposeNames.Member("shop", "worker"), "worker"), Logs(cut)), Wait);
        Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "Service", "worker").GetAttribute("aria-checked"));

        static (string?, string?) Logs(IRenderedComponent<AppPageView> cut) =>
            (cut.Find(".logs-stub").GetAttribute("data-container"), cut.Find(".logs-stub").GetAttribute("data-service"));
    }

    [Fact]
    public async Task The_hero_names_a_git_apps_subfolder_an_uploaded_apps_compose_file_and_a_restart_every_few_hours_or_days()
    {
        await using var page = new PageRig();
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == page.Rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.Subdirectory, "website"));
        await page.Rig.Restarts.SetAsync("gb-orb", new RestartInterval(6, RestartUnit.Hours));
        var orb = Shown(page, "gb-orb");
        Assert.Contains("website/", PageRig.Text(orb.Find("[data-tip='app.hero.subfolder']")));
        Assert.Equal("Scheduled restart Every 6 h counted from its start", Stat(orb, "Scheduled restart"));

        await page.Rig.AddAsync(new AppDefinition
        {
            Name = "drop", Slug = "drop", Source = AppSource.Upload, ComposeFile = "compose.yaml", UploadName = "drop.zip", CurrentCommit = "7c6b5a4d3e2f",
        });
        await page.Rig.Restarts.SetAsync("gb-drop", new RestartInterval(1, RestartUnit.Days));
        var drop = Shown(page, "gb-drop");
        Assert.Contains("Compose: compose.yaml", PageRig.Text(drop.Find("[data-tip='app.hero.compose']")));
        Assert.Equal("Scheduled restart Every day counted from its start", Stat(drop, "Scheduled restart"));

        await page.Rig.Restarts.SetAsync("sample-index", new RestartInterval(2, RestartUnit.Days));
        Assert.Equal("Scheduled restart Every 2 days counted from its start", Stat(Shown(page, "sample-index"), "Scheduled restart"));
    }

    // ---- Updates ----

    [Fact]
    public async Task When_docker_fails_as_the_page_reads_the_update_status_and_the_family_the_page_shows_without_them_and_a_check_reads_it_again()
    {
        await using var page = new PageRig();
        page.Rig.Engine.SetRunning("sample-index", DateTime.UtcNow.AddHours(-2));
        // The status reads the container by its name, then the breadcrumb lists the apps: Docker fails each once.
        var gate = new object();
        var (statusFailed, listFailed) = (false, false);
        page.Rig.Engine.BeforeRequest = path =>
        {
            lock (gate)
            {
                if (!statusFailed && path.EndsWith("/containers/sample-index/json", StringComparison.Ordinal))
                {
                    statusFailed = true;
                    throw new InvalidOperationException("Docker's socket was reset.");
                }
                if (statusFailed && !listFailed && path.EndsWith("/containers/json", StringComparison.Ordinal))
                {
                    listFailed = true;
                    throw new InvalidOperationException("Docker's socket was reset.");
                }
            }
            return Task.CompletedTask;
        };
        var cut = Shown(page, "sample-index");
        cut.WaitForAssertion(() => Assert.True(listFailed), Wait);
        PageRig.Settle(cut);
        Assert.True(statusFailed);

        // No Updates card, the breadcrumb straight to Apps (sample-index's family has three apps), and nothing said.
        Assert.False(HasUpdatesCard(cut));
        Assert.Equal("Apps sample-index", PageRig.Text(cut.Find(".gb-crumbs")));
        Assert.Empty(page.Said);

        // Check for updates reads it again: said, and the card is back.
        await PickAsync(page, () => cut.Find("button[aria-label='More actions']"), "Check for updates");
        cut.WaitForAssertion(() => Assert.True(HasUpdatesCard(cut)), Wait);
        Assert.Equal(2, page.Said.Count); // that it's looking, then what it found

        // Another app of the family, read as it should be: its breadcrumb goes through sample-*.
        cut.Render(p => p.Add(x => x.Key, "sample-bun-hono"));
        cut.WaitForAssertion(() => Assert.Equal("Apps sample-* sample-bun-hono", PageRig.Text(cut.Find(".gb-crumbs"))), Wait);
    }

    [Fact]
    public async Task An_image_apps_update_is_checked_from_its_card_and_its_menu_and_a_roll_back_docker_fails_or_whose_image_went_says_why()
    {
        await using var page = new PageRig();
        var previous = "sha256:" + new string('b', 64);
        await RunsWithAPreviousImageAsync(page, previous);
        var cut = Shown(page, "sample-index");
        Quiet(cut);
        cut.WaitForAssertion(() => Assert.NotEmpty(UpdatesCard(cut).QuerySelectorAll("button")), Wait);
        var rollBack = PageRig.Text(UpdatesCard(cut).QuerySelectorAll("button").Single(b => PageRig.Text(b).StartsWith("Roll back to ", StringComparison.Ordinal)));

        // Check now, on the card: the registry is asked (its answer kept), and the card says it, not a snackbar.
        Assert.False(await AnyCheckAsync(page));
        await page.PressAsync(() => PageRig.Button(UpdatesCard(cut), "Check now"));
        Assert.True(await AnyCheckAsync(page));
        Assert.Empty(page.Said);

        // The More menu: Check for updates says what it found; Roll back is there too.
        var items = await PickAsync(page, () => cut.Find("button[aria-label='More actions']"), "Check for updates");
        Assert.Contains(rollBack, items);
        cut.WaitForAssertion(() => Assert.Equal(2, page.Said.Count), Wait);
        Assert.Equal((Severity.Normal, "Checking sample-index for updates…"), page.Said[0]);
        // Its tag names no image here now: nothing to call up to date.
        Assert.Equal((Severity.Normal, "nginx:stable-alpine isn't on this host any more."), page.Said[1]);

        // Docker fails the check, then the roll back's look at the container: each is said, and nothing changes.
        FailOnce(page, "/containers/sample-index/json");
        await PickAsync(page, () => cut.Find("button[aria-label='More actions']"), "Check for updates");
        cut.WaitForAssertion(() => Assert.Equal((Severity.Error, "Docker's socket was reset."), page.Said[^1]), Wait);
        FailOnce(page, "/containers/sample-index/json");
        await page.PressAsync(() => PageRig.Button(UpdatesCard(cut), rollBack));
        cut.WaitForAssertion(() => Assert.Equal(5, page.Said.Count), Wait);
        Assert.Equal((Severity.Error, "Docker's socket was reset."), page.Said[^1]);
        Assert.Empty(page.Layer.FindAll(".mud-dialog"));

        // The image it ran before was removed meanwhile: said, and Roll back goes from the card and the menu.
        page.Rig.Engine.Images.Remove(previous);
        await page.PressAsync(() => PageRig.Button(UpdatesCard(cut), rollBack));
        cut.WaitForAssertion(() => Assert.Equal(6, page.Said.Count), Wait);
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        Assert.StartsWith("The image it ran before (", page.Said[^1].Text);
        Assert.EndsWith("isn't on this host any more.", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.DoesNotContain(UpdatesCard(cut).QuerySelectorAll("button"), b => PageRig.Text(b).StartsWith("Roll back", StringComparison.Ordinal)), Wait);
        items = await PickAsync(page, () => cut.Find("button[aria-label='More actions']"), "Check for updates");
        Assert.DoesNotContain(items, i => i.StartsWith("Roll back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_roll_back_closed_while_it_runs_is_followed_to_its_end_even_when_its_change_fails_as_it_ends()
    {
        await using var page = new PageRig();
        var previous = "sha256:" + new string('b', 64);
        await RunsWithAPreviousImageAsync(page, previous);
        // The image it runs and the one it ran before, as the change engine reads them (the latter by its digest too).
        var runs = (string)page.Rig.Engine.Inspect("sample-index")["Image"]!;
        page.Rig.Engine.Images[runs] = Image(runs, "nginx:stable-alpine");
        var digest = "nginx@sha256:" + new string('c', 64);
        page.Rig.Engine.Images[digest] = page.Rig.Engine.Images[previous];
        var cut = Shown(page, "sample-index");
        Quiet(cut);
        cut.WaitForAssertion(() => Assert.NotEmpty(UpdatesCard(cut).QuerySelectorAll("button")), Wait);
        var rollBack = PageRig.Text(UpdatesCard(cut).QuerySelectorAll("button").Single(b => PageRig.Text(b).StartsWith("Roll back to ", StringComparison.Ordinal)));

        // The review, then the roll back started: its first look at Docker is held.
        var asked = page.PressAsync(() => PageRig.Button(UpdatesCard(cut), rollBack));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-cdlg-foot button")), Wait);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 0;
        page.Rig.Engine.BeforeRequest = _ =>
        {
            if (Interlocked.Exchange(ref first, 1) != 0) return Task.CompletedTask;
            holding.SetResult();
            return held.Task;
        };
        await page.PressAsync(() => page.Layer.FindAll(".gb-cdlg-foot button").Last());
        await holding.Task.WaitAsync(Wait);

        // Something else following the change breaks as it ends, so the change's own end can't be read.
        var job = page.Services.GetRequiredService<PortChanger>().JobFor("sample-index")!;
        job.Changed += () => throw new InvalidOperationException("A follower of the change broke.");

        // Closed while it runs: the page reads the app again at once, and follows the change.
        page.Layer.WaitForAssertion(() => Assert.Contains("You can close this; it carries on.", PageRig.Text(page.Layer.Find(".gb-cdlg-foot"))), Wait);
        await page.PressAsync(() => PageRig.Button(page.Layer.Find(".gb-cdlg-foot"), "Close"));
        await asked.WaitAsync(Wait);
        Assert.Contains(UpdatesCard(cut).QuerySelectorAll("button"), b => PageRig.Text(b) == rollBack);

        // The image it ran before goes meanwhile; once the change is over (its end unreadable), the status is read again.
        page.Rig.Engine.Images.Remove(previous);
        page.Rig.Engine.Images.Remove(digest);
        held.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => job.Completion.WaitAsync(Wait));
        cut.WaitForAssertion(() => Assert.DoesNotContain(UpdatesCard(cut).QuerySelectorAll("button"), b => PageRig.Text(b).StartsWith("Roll back", StringComparison.Ordinal)), Wait);
        Assert.DoesNotContain(page.Said, s => s.Severity == Severity.Error);
    }

    // ---- A change that isn't settled ----

    [Fact]
    public async Task A_change_waiting_for_a_decision_is_kept_or_put_back_only_after_asking_and_each_way_it_ends_is_said()
    {
        await using var page = new PageRig();
        var newId = (string)page.Rig.Engine.Inspect("sample-index")["Id"]!;
        var oldName = "sample-index_old_0123456789ab";
        var oldId = page.Rig.Engine.AddLike("sample-index", oldName, state: "exited");
        await page.Rig.AddAsync(Waiting("sample-index", oldId, newId, oldName));
        var cut = Shown(page, "sample-index");
        Quiet(cut);
        var banner = PageRig.Text(cut.Find(".gb-banner"));
        Assert.StartsWith("A change is waiting for you", banner);
        Assert.Contains("The new sample-index didn't pass its checks: both containers are kept.", banner);

        // Asked first: cancelled, nothing happens.
        await AnswerAsync(page, () => PageRig.Button(cut.Find(".gb-banner"), "Keep the new one"), "Keep the new sample-index?", "Cancel");
        Assert.Empty(page.Said);

        // Docker won't stop the original: said, and it still waits.
        await AnswerAsync(page, () => PageRig.Button(cut.Find(".gb-banner"), "Keep the new one"), $"The original, {oldName}, is stopped and removed", "Keep the new one");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("Couldn't keep the new sample-index: ", page.Said[^1].Text);
        Assert.StartsWith("A change is waiting for you", PageRig.Text(cut.Find(".gb-banner")));

        // The original went meanwhile: putting it back has nothing to do.
        page.Rig.Engine.Remove(oldName);
        await AnswerAsync(page, () => PageRig.Button(cut.Find(".gb-banner"), "Put the original back"), "Put the original sample-index back?", "Put the original back");
        Assert.Equal((Severity.Info, "The original sample-index is gone, so the new container is the one to keep."), page.Said[^1]);

        // Docker takes the new one's restart policy: kept, and the banner goes.
        page.Rig.Engine.Answers = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/update", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"Warnings":[]}""") }
            : null;
        await AnswerAsync(page, () => PageRig.Button(cut.Find(".gb-banner"), "Keep the new one"), "Keep the new sample-index?", "Keep the new one");
        Assert.Equal((Severity.Success, "sample-index keeps the new container."), page.Said[^1]);
        cut.WaitForAssertion(() => Assert.DoesNotContain(cut.FindAll(".gb-banner"), b => PageRig.Text(b).StartsWith("A change is waiting", StringComparison.Ordinal)), Wait);
    }

    [Fact]
    public async Task A_decision_the_change_journal_cant_take_is_said_and_the_last_changes_note_is_dismissed()
    {
        await using var page = new PageRig();
        var honoId = (string)page.Rig.Engine.Inspect("sample-bun-hono")["Id"]!;
        var oldName = "sample-bun-hono_old_0123456789ab";
        var oldId = page.Rig.Engine.AddLike("sample-bun-hono", oldName, state: "exited");
        await page.Rig.AddAsync(Waiting("sample-bun-hono", oldId, honoId, oldName));
        var cut = Shown(page, "sample-bun-hono");
        Quiet(cut);

        // The journal can't be read as the decision is made: said, and nothing changes.
        await LoseAsync(page, "ContainerChanges");
        await AnswerAsync(page, () => PageRig.Button(cut.Find(".gb-banner"), "Keep the new one"), "Keep the new sample-bun-hono?", "Keep the new one");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("no such table", page.Said[^1].Text);
        await FindAsync(page, "ContainerChanges");
        Assert.True(page.Rig.Engine.Has(oldName));

        // A change that ended with a note: About the last change, dismissed.
        var postgresId = (string)page.Rig.Engine.Inspect("postgres")["Id"]!;
        await page.Rig.AddAsync(new ContainerChangeEntry
        {
            ContainerName = "postgres", Summary = "published 5432/tcp on the LAN", OldId = postgresId, NewId = "f".PadRight(64, 'f'), OldName = "postgres_old_0ebf31bbcd07",
            TempName = PortChanger.TempNameFor("postgres", postgresId), OldRestartPolicy = "{}", Step = ChangeStep.Finished, Outcome = ChangeOutcome.RolledBack,
            StartedAt = DateTime.UtcNow.AddMinutes(-3), FinishedAt = DateTime.UtcNow.AddMinutes(-2),
            Notice = "Gitberth restarted during the port change on postgres: the original is back as it was.",
        });
        var postgres = Shown(page, "postgres");
        Quiet(postgres);
        Assert.StartsWith("About the last change Gitberth restarted during the port change on postgres", PageRig.Text(postgres.Find(".gb-banner")));
        await page.PressAsync(() => PageRig.Button(postgres.Find(".gb-banner"), "Dismiss"));
        postgres.WaitForAssertion(() => Assert.DoesNotContain(postgres.FindAll(".gb-banner"), b => PageRig.Text(b).StartsWith("About the last change", StringComparison.Ordinal)), Wait);
    }

    // ---- Banners ----

    [Fact]
    public async Task A_container_renamed_outside_gitberth_says_where_it_runs_and_is_forgotten_even_when_its_databases_cant_be_read()
    {
        await using var page = new PageRig();
        var running = (string)page.Rig.Engine.Inspect("sample-index")["Id"]!;
        await page.Rig.AddAsync(new AppDefinition
        {
            Name = "web", Slug = "web", Source = AppSource.Existing, Container = "web-old", ContainerId = running, ImageRef = "nginx:stable-alpine",
        });
        var cut = Shown(page, "web-old");
        Quiet(cut);
        var banner = cut.Find(".gb-banner");
        Assert.StartsWith("Renamed outside Gitberth Its container runs as sample-index now, so Gitberth won't create web-old again next to it.", PageRig.Text(banner));
        Assert.Contains(banner.QuerySelectorAll("a"), a => a.GetAttribute("href") == "apps/sample-index" && PageRig.Text(a) == "Open sample-index");

        // Its databases can't be read: it's asked all the same, without them.
        await LoseAsync(page, "ManagedDatabases");
        await AnswerAsync(page, () => PageRig.Button(cut.Find(".gb-banner"), "Forget…"), "No container, volume or image is touched, and sample-index carries on as an app of its own.", "Cancel");
        await FindAsync(page, "ManagedDatabases");

        await AnswerAsync(page, () => PageRig.Button(cut.Find(".gb-banner"), "Forget…"), "Forget web?", "Forget it");
        Assert.Equal((Severity.Success, "Forgot web."), page.Said[^1]);
        Assert.EndsWith("/apps/sample-index", page.Nav.Uri);
    }

    [Fact]
    public async Task An_app_gitberth_gave_up_bringing_back_is_started_from_its_banner()
    {
        await using var page = new PageRig();
        page.Rig.Engine.SetExited("gb-orb", 1, DateTime.UtcNow.AddMinutes(-8));
        Keeps(page, page.Rig.OrbId, new KeepStatus(KeepState.GaveUp, new KeepReason(KeepCause.Crashed, ExitCode: 1), Tries: 5, At: DateTime.UtcNow.AddMinutes(-3),
            Over: TimeSpan.FromMinutes(10)));
        var cut = Shown(page, "gb-orb");
        Quiet(cut);
        Assert.StartsWith("Gitberth stopped bringing it back", PageRig.Text(cut.Find(".gb-banner")));

        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-banner"), "Start"));
        Assert.Equal((Severity.Success, "Started orb."), page.Said[^1]);
        Assert.Contains("start gb-orb", page.Rig.Engine.Commands);
    }

    [Fact]
    public async Task A_running_database_is_connected_to_from_the_hero_and_its_overview_and_publish_on_the_lan_opens_its_network_tab()
    {
        await using var page = new PageRig();
        page.Rig.Engine.SetRunning("postgres", DateTime.UtcNow.AddHours(-1));
        var cut = Shown(page, "postgres");
        Quiet(cut);
        var connect = cut.FindAll("button").Where(b => PageRig.Text(b) == "Connect").ToList();
        Assert.Equal(2, connect.Count);

        // From the hero: its details, closed: the page stays where it is.
        var hero = page.PressAsync(() => cut.FindAll("button").First(b => PageRig.Text(b) == "Connect"));
        page.Layer.WaitForAssertion(() => Assert.Contains("Connect to postgres", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        Assert.Contains("postgres isn't published on the LAN.", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await page.PressAsync(() => DialogButton(page, "Close"));
        await hero.WaitAsync(Wait);
        Assert.Empty(page.Nav.History);

        // From its overview: Publish on LAN takes it to its Network tab.
        var overview = page.PressAsync(() => cut.FindAll("button").Last(b => PageRig.Text(b) == "Connect"));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        await page.PressAsync(() => DialogButton(page, "Publish on LAN"));
        await overview.WaitAsync(Wait);
        Assert.EndsWith("/apps/postgres/network", page.Nav.Uri);
    }

    // ---- Applying settings ----

    [Fact]
    public async Task A_compose_containers_settings_change_is_the_edit_for_its_file_and_the_command_that_applies_it()
    {
        await using var page = new PageRig();
        StubSections(page);
        page.Rig.Engine.AddLike("sample-index", "web-c", new Dictionary<string, string>
        {
            ["com.docker.compose.project"] = "web", ["com.docker.compose.service"] = "web",
            ["com.docker.compose.project.config_files"] = "/opt/web/compose.yml", ["com.docker.compose.project.working_dir"] = "/opt/web",
        });
        var cut = Shown(page, "web-c", "settings");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#set-image")), Wait);

        await page.TypeAsync(() => cut.Find("#set-image"), "nginx:1.27");
        cut.WaitForAssertion(() => Assert.Contains(SectionTitles(cut), t => t.StartsWith("Change it in Compose", StringComparison.Ordinal)), Wait);
        var card = cut.FindAll(".gb-card").Single(c => c.QuerySelector(".gb-card-title") is { } title && PageRig.Text(title).StartsWith("Change it in Compose", StringComparison.Ordinal));
        // Its file's lines, then the command to run on the host.
        var code = card.QuerySelectorAll(".gb-code").Select(c => (PageRig.Text(c.QuerySelector(".gb-code-title")!), c.QuerySelector("pre")!.TextContent)).ToList();
        Assert.Equal(["docker-compose.yml", "Then run"], code.Select(c => c.Item1));
        Assert.Contains("nginx:1.27", code[0].Item2);
        Assert.Contains("docker compose", code[1].Item2);
        // Gitberth doesn't apply it: Compose would undo it.
        Assert.True(PageRig.Button(cut.Find(".gb-applybar"), "Apply").HasAttribute("disabled"));
    }

    [Fact]
    public async Task An_image_that_isnt_on_this_host_is_pulled_from_the_apply_bar_and_a_pull_that_fails_or_whose_follower_fails_is_said()
    {
        await using var page = new PageRig();
        StubSections(page);
        Plenty(page);
        // The image sample-index runs, as Docker describes it (an image's settings move to the new one).
        var runs = (string)page.Rig.Engine.Inspect("sample-index")["Image"]!;
        page.Rig.Engine.Images[runs] = Image(runs, "nginx:stable-alpine");
        var cut = Shown(page, "sample-index", "settings");
        Quiet(cut);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#set-image")), Wait);

        // A tag this host doesn't have: the bar says so, and offers to pull it.
        await page.TypeAsync(() => cut.Find("#set-image"), "nginx:9.9");
        cut.WaitForAssertion(() => Assert.Contains("nginx:9.9 isn't on this host yet.", Bar(cut)), Wait);

        // Pulling, held at Docker: the button says so; Docker refuses it: said, and Pull it is offered again.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/images/create", StringComparison.Ordinal) ? held.Task : Task.CompletedTask;
        var pulling = page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Pull it"));
        cut.WaitForAssertion(() => Assert.StartsWith("Pulling ", PageRig.Text(PullButton(cut))), Wait);
        Assert.True(PullButton(cut).HasAttribute("disabled"));
        held.SetResult();
        await pulling.WaitAsync(Wait);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        cut.WaitForAssertion(() => Assert.Equal("Pull it", PageRig.Text(PullButton(cut))), Wait);

        // Another part of Gitberth follows the same pull, and its follower fails as the pull ends: said, and nothing breaks.
        held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pulling = page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Pull it"));
        cut.WaitForAssertion(() => Assert.StartsWith("Pulling ", PageRig.Text(PullButton(cut))), Wait);
        page.Services.GetRequiredService<Gitberth.Images.ImageService>().PullFor("nginx:9.9")!.Changed += () => throw new InvalidOperationException("The other page's follower broke.");
        held.SetResult();
        await pulling.WaitAsync(Wait);
        Assert.Equal((Severity.Error, "The other page's follower broke."), page.Said[^1]);
        cut.WaitForAssertion(() => Assert.Equal("Pull it", PageRig.Text(PullButton(cut))), Wait);

        // Docker pulls it: said, and the change can be reviewed; the review cancelled changes nothing.
        page.Rig.Engine.BeforeRequest = null;
        var pulled = "sha256:" + new string('9', 64);
        foreach (var name in new[] { pulled, "nginx:9.9", "docker.io/library/nginx:9.9" }) page.Rig.Engine.Images[name] = Image(pulled, "nginx:9.9");
        page.Rig.Engine.Answers = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/images/create", StringComparison.Ordinal)
            ? Pulled()
            : null;
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Pull it"));
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        Assert.StartsWith("Pulled nginx:9.9", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.False(PageRig.Button(cut.Find(".gb-applybar"), "Review and apply").HasAttribute("disabled")), Wait);
        Assert.Empty(cut.Find(".gb-applybar").QuerySelectorAll("button").Where(b => PageRig.Text(b) == "Pull it"));

        var review = page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Review and apply"));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-cdlg")), Wait);
        await page.PressAsync(() => PageRig.Button(page.Layer.Find(".gb-cdlg-foot"), "Cancel"));
        await review.WaitAsync(Wait);
        Assert.Empty(page.Rig.Created);
        Assert.Equal("nginx:9.9", cut.Find("#set-image").GetAttribute("value"));
    }

    [Fact]
    public async Task A_fresh_plan_docker_fails_to_work_out_isnt_applied_and_a_save_the_database_refuses_is_said()
    {
        await using var page = new PageRig();
        StubSections(page);
        var cut = Shown(page, "sample-index", "settings");
        Quiet(cut);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#set-name")), Wait);

        // Its name only: Gitberth's own data, applied at once.
        await page.TypeAsync(() => cut.Find("#set-name"), "Index");
        cut.WaitForAssertion(() => Assert.Contains("Saved at once: nothing restarts.", Bar(cut)), Wait);
        Assert.False(PageRig.Button(cut.Find(".gb-applybar"), "Apply").HasAttribute("disabled"));

        // Apply works it out again, and Docker fails meanwhile: said, nothing is saved, and the bar says why.
        FailOnce(page, "/containers/json");
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Apply"));
        Assert.Equal((Severity.Warning, "Docker's socket was reset."), page.Said[^1]);
        Assert.Contains("Docker's socket was reset.", Bar(cut));
        Assert.True(PageRig.Button(cut.Find(".gb-applybar"), "Apply").HasAttribute("disabled"));
        Assert.Equal("sample-index", (await page.Rig.Catalog.OptionsAsync("sample-index")).Name);

        // Typed again: worked out afresh. The database refuses the save: said in plain words (never EF Core's), and the edit stays.
        await page.TypeAsync(() => cut.Find("#set-name"), "Index 2");
        cut.WaitForAssertion(() => Assert.Contains("Saved at once: nothing restarts.", Bar(cut)), Wait);
        await RefuseWritesAsync(page, "Settings");
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Apply"));
        Assert.Equal((Severity.Error, "The database refused the change, so it wasn't saved. Gitberth's log says why."), page.Said[^1]);
        Assert.Equal("Index 2", cut.Find("#set-name").GetAttribute("value"));
        await AllowWritesAsync(page, "Settings");
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Apply"));
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        Assert.Equal("Index 2", (await page.Rig.Catalog.OptionsAsync("sample-index")).Name);
    }

    [Fact]
    public async Task A_variable_that_only_goes_to_the_build_now_is_a_change_to_apply()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new EnvVar { AppId = page.Rig.OrbId, Key = "CMS_REGION", ProtectedValue = page.Rig.Protector.Protect("eu-1") });
        var cut = Shown(page, "gb-orb", "environment");
        Quiet(cut);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[aria-label='Build time for CMS_REGION']")), Wait);

        await page.PressAsync(() => cut.Find("button[aria-label='Build time for CMS_REGION']"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-applybar")), Wait);
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-applybar"), "Apply"));

        Assert.Equal((Severity.Success, "Saved. The next deploy builds it with the change."), page.Said[^1]);
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.True((await db.EnvVars.SingleAsync(v => v.Key == "CMS_REGION")).BuildTime);
        Assert.True((await db.Apps.SingleAsync(a => a.Id == page.Rig.OrbId)).RebuildPending);
    }

    // ---- Actions that fail ----

    [Fact]
    public async Task A_deploy_and_applying_saved_settings_the_database_refuses_are_said()
    {
        await using var page = new PageRig();
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == page.Rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ConfigChangePending, true));
        var cut = Shown(page, "gb-orb");
        Quiet(cut);
        Assert.StartsWith("Saved, not live yet", PageRig.Text(cut.Find(".gb-banner")));
        await RefuseWritesAsync(page, "Deployments");

        // Each is said in plain words (never EF Core's "An error occurred while saving the entity changes"), and the page stays.
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-banner"), "Apply now"));
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await page.PressAsync(() => PageRig.Button(cut, "Deploy"));
        await PickAsync(page, () => cut.Find("button[aria-label='More actions']"), "Deploy without the build cache");
        cut.WaitForAssertion(() => Assert.Equal(3, page.Said.Count), Wait);
        Assert.All(page.Said, s => Assert.Equal((Severity.Error, "The database refused the change, so it wasn't saved. Gitberth's log says why."), s));
        Assert.Empty(page.Nav.History);
        Assert.Empty(await DeploymentsAsync(page));
    }

    [Fact]
    public async Task Removing_an_app_while_it_deploys_is_refused_and_removals_the_database_refuses_are_said()
    {
        await using var page = new PageRig();
        // Kanban deploys: Remove waits for that.
        await page.Rig.AddAsync(new Deployment { AppId = page.Rig.KanbanId, Trigger = DeployTrigger.Manual, Status = DeployStatus.Queued });
        var kanban = Shown(page, "gb-kanban");
        Quiet(kanban);
        await PickAsync(page, () => kanban.Find("button[aria-label='More actions']"), "Remove…");
        kanban.WaitForAssertion(() => Assert.Equal((Severity.Warning, "Kanban is being changed. Try again when that's done."), page.Said[^1]), Wait);
        Assert.Empty(page.Layer.FindAll(".mud-dialog"));

        // orb: its databases can't be read (the dialog lists none), and the database refuses the delete: said, and it stays.
        var orb = Shown(page, "gb-orb");
        Quiet(orb);
        await LoseAsync(page, "ManagedDatabases");
        var delete = PickAsync(page, () => orb.Find("button[aria-label='More actions']"), "Remove…");
        page.Layer.WaitForAssertion(() => Assert.Contains("Delete orb?", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        Assert.DoesNotContain("Its databases", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await FindAsync(page, "ManagedDatabases");
        await RefuseWritesAsync(page, "Apps");
        await page.PressAsync(() => DialogButton(page, "Delete app"));
        await delete.WaitAsync(Wait);
        // A write that isn't a save (ExecuteUpdate) is said as a save is, never as SQLite's "SQLite Error 19: ...".
        Assert.Equal((Severity.Error, "The database refused the change, so it wasn't saved. Gitberth's log says why."), page.Said[^1]);
        Assert.NotNull(await page.Rig.RowAsync(a => a.Id == page.Rig.OrbId));
        await AllowWritesAsync(page, "Apps");

        // sample-index: the apps can't be read as its removal is confirmed: said, and its container stays.
        var index = Shown(page, "sample-index");
        Quiet(index);
        var remove = PickAsync(page, () => index.Find("button[aria-label='More actions']"), "Remove…");
        page.Layer.WaitForAssertion(() => Assert.Contains("Remove sample-index?", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await LoseAsync(page, "Apps");
        await page.PressAsync(() => DialogButton(page, "Remove sample-index"));
        await remove.WaitAsync(Wait);
        Assert.Contains("no such table: Apps", page.Said[^1].Text);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await FindAsync(page, "Apps");
        Assert.True(page.Rig.Engine.Has("sample-index"));
    }

    [Fact]
    public async Task A_previews_removal_after_it_went_elsewhere_is_said()
    {
        await using var page = new PageRig();
        var orb = page.Rig.OrbId;
        var preview = await page.Rig.AddAsync(new AppDefinition
        {
            Name = "orb-pr-7", Slug = "orb-pr-7", ParentAppId = orb, Owner = "acme", Repo = "orb", Branch = "feature", CurrentCommit = "9f8e7d6c5b4a",
            CurrentImage = "gitberth/orb-pr-7:9f8e7d6",
        });
        await page.Rig.AddAsync(new PreviewInfo
        {
            AppId = preview, ParentAppId = orb, Kind = PreviewKind.PullRequest, PullRequest = 7, Branch = "feature", Ref = "refs/pull/7/head", Title = "Faster search",
            HeadSha = "9f8e7d6c5b4a",
        });
        var cut = Shown(page, "gb-orb-pr-7");
        Quiet(cut);
        Assert.StartsWith("Preview of orb for", PageRig.Text(cut.FindAll(".gb-banner")[0]));

        // The pull request closed meanwhile, and its preview went with it: Remove says so.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Previews.Where(p => p.AppId == preview).ExecuteDeleteAsync();
        var remove = PickAsync(page, () => cut.Find("button[aria-label='More actions']"), "Remove…");
        page.Layer.WaitForAssertion(() => Assert.StartsWith("Remove the preview of", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await page.PressAsync(() => DialogButton(page, "Remove"));
        await remove.WaitAsync(Wait);
        Assert.Equal((Severity.Error, "That preview doesn't exist any more."), page.Said[^1]);
        Assert.Empty(page.Nav.History);
    }

    // ---- helpers ----

    private static IRenderedComponent<AppPageView> Shown(PageRig page, string key, string? tab = null)
    {
        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, key).Add(x => x.Tab, tab));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[aria-label='More actions']")), Wait);
        return cut;
    }

    // The page's own refresh (every 5 s) stopped, so a step a test fails once isn't taken by it instead.
    private static void Quiet(IRenderedComponent<AppPageView> cut) =>
        ((Timer?)typeof(AppPageView).GetField("timer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance))?.Dispose();

    // The next Engine API call to this path fails once, as a reset socket would (not a Docker answer: the page's own catch).
    private static void FailOnce(PageRig page, string path)
    {
        var failed = 0;
        page.Rig.Engine.BeforeRequest = p => p.EndsWith(path, StringComparison.Ordinal) && Interlocked.Exchange(ref failed, 1) == 0
            ? throw new InvalidOperationException("Docker's socket was reset.")
            : Task.CompletedTask;
    }

    // The tab the tab bar marks as the one shown, by its address.
    private static string? ActiveTab(IRenderedComponent<AppPageView> cut) => cut.Find(".gb-tabbar-item.on").GetAttribute("href");

    private static string Stat(IRenderedComponent<AppPageView> cut, string label) =>
        PageRig.Text(cut.FindAll(".gb-hero-stat").Single(s => PageRig.Text(s.QuerySelector(".gb-hero-stat-k")!) == label));

    // The cards' titles (Addresses, Updates…), each as its head says it.
    private static IReadOnlyList<string> SectionTitles(IRenderedComponent<AppPageView> cut) =>
        cut.FindAll(".gb-card-title").Select(PageRig.Text).ToList();

    private static bool HasUpdatesCard(IRenderedComponent<AppPageView> cut) => SectionTitles(cut).Any(t => t.StartsWith("Updates", StringComparison.Ordinal));

    private static IElement UpdatesCard(IRenderedComponent<AppPageView> cut) =>
        cut.FindAll(".gb-card").Single(c => c.QuerySelector(".gb-card-title") is { } head && PageRig.Text(head).StartsWith("Updates", StringComparison.Ordinal));

    private static async Task<bool> AnyCheckAsync(PageRig page)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return await db.ImageChecks.AnyAsync();
    }

    private static async Task<List<Deployment>> DeploymentsAsync(PageRig page)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return await db.Deployments.AsNoTracking().ToListAsync();
    }

    // sample-index runs, adopted, and Gitberth updated it once: the image it ran before is still on this host.
    private static async Task RunsWithAPreviousImageAsync(PageRig page, string previous)
    {
        page.Rig.Engine.SetRunning("sample-index", DateTime.UtcNow.AddHours(-2));
        page.Rig.Engine.Images[previous] = new JsonObject
        {
            ["Id"] = previous, ["RepoTags"] = new JsonArray(), ["RepoDigests"] = new JsonArray("nginx@sha256:" + new string('c', 64)), ["Created"] = "2026-11-01T10:00:00Z",
        };
        await page.Rig.AddAsync(new AppDefinition
        {
            Name = "sample-index", Slug = "sample-index", Source = AppSource.Existing, Container = "sample-index", ImageRef = "nginx:stable-alpine", PreviousImage = previous,
            ContainerId = (string)page.Rig.Engine.Inspect("sample-index")["Id"]!,
        });
    }

    // The settings tab's sections that save on their own (each tested on its own): stand-ins (AppSettingsTabComponentTests').
    private static void StubSections(PageRig page)
    {
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.DeployHooksSection>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.ReleaseCommandSection>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.ConfigFilesSection>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.DatabasesSection>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.PreviewSettingsSection>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.ComposeSourceSection>();
        page.ComponentFactories.AddStub<Gitberth.Components.Shared.AppHealthSettings>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.ResourceFields>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.SettingsLabels>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.SettingsLogging>();
        page.ComponentFactories.AddStub<Gitberth.Components.Apps.SettingsAdvanced>();
    }

    // Docker's disk has room: a pull is never refused for this machine's own free space.
    private static void Plenty(PageRig page) => page.Services.AddSingleton(sp => new Gitberth.Images.ImageService(sp.GetRequiredService<Gitberth.Docker.DockerApi>(),
        sp.GetRequiredService<Gitberth.Images.RegistryService>(), page.Rig.Options, page.Http, Microsoft.Extensions.Logging.Abstractions.NullLogger<Gitberth.Images.ImageService>.Instance,
        page.Rig.Db, page.Audit) { ReadDisk = () => new Gitberth.Images.DiskSpace(100L << 30, 200L << 30) });

    // An image as GET /images/{id}/json describes it.
    private static JsonObject Image(string id, string tag) => new()
    {
        ["Id"] = id, ["RepoTags"] = new JsonArray(tag), ["RepoDigests"] = new JsonArray(), ["Created"] = "2026-11-20T10:00:00Z",
        ["Config"] = new JsonObject { ["Env"] = new JsonArray(), ["ExposedPorts"] = new JsonObject { ["80/tcp"] = new JsonObject() } },
    };

    // Docker's answer to a pull of nginx:9.9 that worked.
    private static HttpResponseMessage Pulled() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Join('\n',
            """{"status":"Pulling from library/nginx","id":"9.9"}""",
            """{"status":"Digest: sha256:""" + new string('d', 64) + "\"}",
            """{"status":"Status: Downloaded newer image for nginx:9.9"}""") + "\n"),
    };

    // What the apply bar says.
    private static string Bar(IRenderedComponent<AppPageView> cut) => PageRig.Text(cut.Find(".gb-applybar"));

    private static IElement PullButton(IRenderedComponent<AppPageView> cut) =>
        cut.Find(".gb-applybar").QuerySelectorAll("button").First(b => PageRig.Text(b) is var t && (t == "Pull it" || t.StartsWith("Pulling ", StringComparison.Ordinal)));

    // A change whose new container holds the name and whose original is kept aside, both kept until the owner chooses.
    private static ContainerChangeEntry Waiting(string container, string oldId, string newId, string oldName) => new()
    {
        ContainerName = container, Summary = "settings", Kind = ChangeKind.Settings, OldId = oldId, NewId = newId, OldName = oldName,
        TempName = PortChanger.TempNameFor(container, oldId), OldRestartPolicy = """{"Name":"unless-stopped","MaximumRetryCount":0}""", Step = ChangeStep.Finished,
        Outcome = ChangeOutcome.NeedsDecision, StartedAt = DateTime.UtcNow.AddMinutes(-5),
        Notice = $"The new {container} didn't pass its checks: both containers are kept.",
    };

    // What the keep-running check says of the app, as its passes leave it (AppBitsComponentTests' way).
    private static void Keeps(PageRig page, int appId, KeepStatus status)
    {
        var keeper = page.Services.GetRequiredService<AppKeeper>();
        typeof(AppKeeper).GetField("_on", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(keeper, status.State != KeepState.Off);
        var field = typeof(AppKeeper).GetField("_status", BindingFlags.NonPublic | BindingFlags.Instance)!;
        field.SetValue(keeper, ((System.Collections.Immutable.ImmutableDictionary<int, KeepStatus>)field.GetValue(keeper)!).SetItem(appId, status));
    }
}
