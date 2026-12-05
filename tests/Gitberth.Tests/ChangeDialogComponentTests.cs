using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Shared;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// The change dialog as someone meets it: the review (what changes, item by item, how each applies, what's kept, who
/// notices), a plan that can't be applied and why, Compose's edit for its file; a change followed to its end in each way it
/// can end, the failed container's last output, the original started again after a failed rollback; and Apply through the
/// app's settings: saved, refused, a plan gone stale, and a failure that changes nothing.
/// </summary>
public sealed class ChangeDialogComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task The_review_shows_each_change_how_it_applies_what_is_kept_and_who_notices_and_cancel_changes_nothing()
    {
        await using var page = new PageRig();
        var loaded = new ContainerSettings { Image = "nginx:stable-alpine", Labels = new Dictionary<string, string> { ["tier"] = "web" } };
        var wanted = loaded with { Labels = new Dictionary<string, string> { ["tier"] = "edge" } };
        var plan = Plan(loaded, wanted, change: new PortChangePlan
        {
            Container = "sample-index", Verdict = RecreateVerdict.Yes, Running = true,
            Changes = [new PortChangeLine("80/tcp", "Internal", "LAN at 10.1.1.80:8080")],
            Keeps = "Its name, image nginx:stable-alpine (0e52bd054126, not pulled again), command and volumes.",
            Impact = ["sample-index restarts: about 3 s offline.", "Nothing else uses it."], Footer = "If the new container fails, the original comes back as it was.",
        }, lines:
        [
            new(SettingField.Ports, "Ports", "80", "80 → 8080", ApplyKind.Recreate),
            new(SettingField.Labels, "Labels", "tier=web", "tier=edge", ApplyKind.Recreate),
            new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate),
            new(SettingField.Env, "DEBUG", "1", "", ApplyKind.Recreate),
            new(SettingField.Memory, "Memory", "256 MB", "512 MB", ApplyKind.Live),
            new(null, "Name", "sample-index", "Index", ApplyKind.Gitberth),
            new(null, "Branch", "main", "next", ApplyKind.Deploy),
            new(null, "Build command", "npm run build", "pnpm build", ApplyKind.Rebuild),
        ]);
        var dialog = await OpenAsync(page, plan, title: "Index");

        var rows = page.Layer.FindAll(".gb-diff-row").Select(PageRig.Text).ToList();
        Assert.Equal("Port 80/tcp Internal LAN at 10.1.1.80:8080", rows[0]);
        Assert.DoesNotContain(rows, r => r.StartsWith("Ports", StringComparison.Ordinal));
        Assert.Equal("Labels tier=web + tier=edge", rows[1]);
        Assert.Equal("TZ + UTC", rows[2]);
        Assert.Equal("DEBUG 1 removed", rows[3]);
        Assert.Equal(["no restart", "Gitberth", "deploy", "build"], page.Layer.FindAll(".gb-diff-k .gb-tag").Select(t => t.TextContent).ToList());
        Assert.Equal(["app.change.how.no-restart", "app.change.how.gitberth", "app.change.how.deploy", "app.change.how.build"],
            page.Layer.FindAll(".gb-diff-k .gb-tag").Select(t => t.GetAttribute("data-tip")).ToList());
        Assert.Contains("New on its own: its container ID", PageRig.Text(page.Layer.Find(".gb-cdlg-body")));
        Assert.Equal(["sample-index restarts: about 3 s offline.", "Nothing else uses it.", "If the new container fails, the original comes back as it was."],
            page.Layer.FindAll(".gb-impact-row").Select(PageRig.Text).ToList());

        await PageRig.Button(page.Layer, "Cancel").PressAsync();
        Assert.True((await dialog.Result.WaitAsync(Wait))!.Canceled);
    }

    [Fact]
    public async Task A_plan_that_cant_be_applied_says_why_and_offers_no_apply()
    {
        await using var page = new PageRig();
        var settings = new ContainerSettings { Image = "nginx:stable-alpine" };
        var change = new PortChangePlan { Container = "sample-index", Verdict = RecreateVerdict.Yes, Blocked = "Port 8080 is taken by orb." };
        await OpenAsync(page, Plan(settings, settings, change: change, lines: [new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate)]));
        Assert.Contains("This can't be applied now Port 8080 is taken by orb.", PageRig.Text(page.Layer.Find(".gb-cdlg-body")));
        Assert.True(Apply(page).HasAttribute("disabled"));
        await PageRig.Button(page.Layer, "Cancel").PressAsync();

        await OpenAsync(page, Plan(settings, settings, lines: [new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate)]) with
        {
            Problems = [new SettingProblem(SettingField.Env, "TZ isn't a time zone."), new SettingProblem(SettingField.Memory, "Give it 6 MB at least.")],
        });
        Assert.Contains("2 settings need changing TZ isn't a time zone. Give it 6 MB at least.", PageRig.Text(page.Layer.Find(".gb-cdlg-body")));
        Assert.True(Apply(page).HasAttribute("disabled"));
    }

    [Fact]
    public async Task A_compose_containers_change_is_the_edit_for_its_file_and_the_command_to_run()
    {
        await using var page = new PageRig();
        var settings = new ContainerSettings { Image = "nginx:stable-alpine" };
        var dialog = await OpenAsync(page, Plan(settings, settings, lines: [new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate)]) with
        {
            ComposeSnippet = "environment:\n  TZ: UTC", ComposeCommand = "docker compose -f /srv/shop/compose.yml up -d web",
        });
        var body = PageRig.Text(page.Layer.Find(".gb-cdlg-body"));
        Assert.Contains("TZ: UTC", body);
        Assert.Contains("Then on the host: docker compose -f /srv/shop/compose.yml up -d web", body);
        Assert.Equal("Gitberth can't apply this: Compose would undo it.", page.Layer.Find(".gb-cdlg-foot .gb-help").TextContent);
        await PageRig.Button(page.Layer, "Close").PressAsync();
        Assert.True((await dialog.Result.WaitAsync(Wait))!.Canceled);
    }

    [Theory]
    [InlineData(ChangeKind.Settings, false, PortChangeOutcome.Done, "Changes to sample-index", "sample-index is back")]
    [InlineData(ChangeKind.Settings, true, PortChangeOutcome.Done, "Changes to sample-index", "sample-index has its new settings")]
    [InlineData(ChangeKind.Update, false, PortChangeOutcome.Done, "Update of sample-index", "sample-index is updated")]
    [InlineData(ChangeKind.Rollback, false, PortChangeOutcome.Done, "Rollback of sample-index", "sample-index is back on its previous image")]
    [InlineData(ChangeKind.Settings, false, PortChangeOutcome.WaitsForStart, "Changes to sample-index", "Recreated: sample-index stays stopped")]
    [InlineData(ChangeKind.Settings, false, PortChangeOutcome.NothingChanged, "Changes to sample-index", "Nothing changed")]
    public async Task A_change_followed_to_its_end_says_how_it_ended(ChangeKind kind, bool live, PortChangeOutcome outcome, string heading, string title)
    {
        await using var page = new PageRig();
        var settings = new ContainerSettings { Image = "nginx:stable-alpine" };
        var change = new PortChangePlan { Container = "sample-index", Verdict = RecreateVerdict.Yes, Kind = kind, LiveOnly = live, Steps = ["Create", "Swap", "Start"] };
        // Opened on a change that's over already (the page's own, followed from elsewhere): how it ended, from the start.
        var job = new PortChangeJob(change) { Completion = Task.FromResult(new PortChangeResult(outcome, "Over in 2.1 s.")) };
        job.Report(new PortChangeStep(3, 3, "Started the new container", StepState.Done));
        var dialog = await OpenAsync(page, Plan(settings, settings, change: change, lines: [new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate)]), job: job);
        page.Layer.WaitForAssertion(() => Assert.Equal(title, page.Layer.Find(".gb-result-title").TextContent), Wait);
        Assert.Equal(heading, page.Layer.Find(".gb-cdlg-t").TextContent);
        if (outcome == PortChangeOutcome.Done)
        {
            Assert.Equal("TZ UTC", PageRig.Text(page.Layer.Find(".gb-cdlg-facts")));
            if (!live)
            {
                // The new container's log, from here.
                await PageRig.Button(page.Layer, "Logs").PressAsync();
                Assert.Equal("http://localhost/apps/sample-index/logs", page.Nav.Uri);
                Assert.False((await dialog.Result.WaitAsync(Wait))!.Canceled);
                return;
            }
        }
        await PageRig.Button(page.Layer, outcome == PortChangeOutcome.NothingChanged ? "Close" : "Done").PressAsync();
        Assert.Same(job, (((await dialog.Result.WaitAsync(Wait))!.Data as SettingsOutcome)!).Job);
    }

    [Fact]
    public async Task A_change_followed_while_it_runs_says_its_steps_and_how_it_ended_in_its_heading_too()
    {
        await using var page = new PageRig();
        var settings = new ContainerSettings { Image = "nginx:stable-alpine" };
        var change = new PortChangePlan { Container = "sample-index", Verdict = RecreateVerdict.Yes, Steps = ["Create", "Swap", "Start"] };
        var ended = new TaskCompletionSource<PortChangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new PortChangeJob(change) { Completion = ended.Task };
        await OpenAsync(page, Plan(settings, settings, change: change, lines: [new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate)]), job: job);
        Assert.Equal("Recreating sample-index", page.Layer.Find(".gb-cdlg-t").TextContent);

        // A step under way: the line under the heading follows it.
        job.Report(new PortChangeStep(2, 3, "Swapping the containers", StepState.Running));
        page.Layer.WaitForAssertion(() => Assert.StartsWith("Step 2 of 3 · ", page.Layer.Find(".gb-cdlg-s").TextContent), Wait);

        // Over: the heading says whose change it was, not what it was doing, and the step line goes.
        ended.SetResult(new PortChangeResult(PortChangeOutcome.Done, "Over in 2.1 s."));
        page.Layer.WaitForAssertion(() => Assert.Equal("sample-index is back", page.Layer.Find(".gb-result-title").TextContent), Wait);
        page.Layer.WaitForAssertion(() => Assert.Equal("Changes to sample-index", page.Layer.Find(".gb-cdlg-t").TextContent), Wait);
        Assert.Empty(page.Layer.FindAll(".gb-cdlg-s"));
    }

    [Fact]
    public async Task A_change_rolled_back_shows_the_new_containers_last_output_on_asking()
    {
        await using var page = new PageRig();
        var settings = new ContainerSettings { Image = "nginx:stable-alpine" };
        var change = new PortChangePlan { Container = "sample-index", Verdict = RecreateVerdict.Yes };
        var job = new PortChangeJob(change) { Completion = Task.FromResult(new PortChangeResult(PortChangeOutcome.RolledBack, "It exited at once.") { LastOutput = "nginx: [emerg] bad config" }) };
        var dialog = await OpenAsync(page, Plan(settings, settings, change: change, lines: [new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate)]), job: job);

        page.Layer.WaitForAssertion(() => Assert.Equal("Not applied: sample-index runs as before", page.Layer.Find(".gb-result-title").TextContent), Wait);
        Assert.Contains("The original container is back as it was.", PageRig.Text(page.Layer.Find(".gb-result")));
        await PageRig.Button(page.Layer, "Its last output").PressAsync();
        Assert.Equal("nginx: [emerg] bad config", page.Layer.Find("pre.gb-output").TextContent);
        await PageRig.Button(page.Layer, "Hide its last output").PressAsync();
        Assert.Empty(page.Layer.FindAll("pre.gb-output"));
        await PageRig.Button(page.Layer, "Close").PressAsync();
        Assert.False((await dialog.Result.WaitAsync(Wait))!.Canceled);
    }

    [Fact]
    public async Task After_a_rollback_that_kept_both_containers_the_original_is_started_again_or_why_not_said()
    {
        await using var page = new PageRig();
        var settings = new ContainerSettings { Image = "nginx:stable-alpine" };
        var change = new PortChangePlan { Container = "sample-index", Verdict = RecreateVerdict.Yes };
        PortChangeJob Kept() => new(change) { Completion = Task.FromResult(new PortChangeResult(PortChangeOutcome.NeedsDecision, "Both are kept: the rollback failed.")) };

        await OpenAsync(page, Plan(settings, settings, change: change, lines: [new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate)]), job: Kept());
        page.Layer.WaitForAssertion(() => Assert.Equal("Both containers are kept", page.Layer.Find(".gb-result-title").TextContent), Wait);
        await PageRig.Button(page.Layer, "Start the original").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Equal(2, page.Layer.FindAll(".gb-result-sub").Count), Wait);
        await PageRig.Button(page.Layer, "Close").PressAsync();

        // The change journal can't be read: why is said under the result.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"ContainerChanges\" RENAME TO \"ContainerChangesGone\";");
        await OpenAsync(page, Plan(settings, settings, change: change, lines: [new(SettingField.Env, "TZ", "", "UTC", ApplyKind.Recreate)]), job: Kept());
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-result")), Wait);
        await PageRig.Button(page.Layer, "Start the original").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("no such table", page.Layer.FindAll(".gb-result-sub")[^1].TextContent), Wait);
    }

    [Fact]
    public async Task Apply_saves_what_restarts_nothing_and_says_what_wasnt_applied()
    {
        await using var page = new PageRig();
        var settings = new ContainerSettings { Image = "nginx:stable-alpine" };
        var named = new SettingsPlan
        {
            Key = "sample-index", Edit = new SettingsEdit(null, settings, settings, new AppOptions(), new AppOptions { Name = "Index" }),
            Lines = [new(null, "Name", "sample-index", "Index", ApplyKind.Gitberth)],
        };
        var dialog = await OpenAsync(page, named);
        var asked = page.Layer.Find(".gb-cdlg-t").TextContent;
        await Apply(page).PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Equal("Done Saved.", PageRig.Text(page.Layer.Find(".gb-result"))), Wait);
        // The heading follows: what was asked, then whose changes they were.
        Assert.NotEqual("Changes to sample-index", asked);
        page.Layer.WaitForAssertion(() => Assert.Equal("Changes to sample-index", page.Layer.Find(".gb-cdlg-t").TextContent), Wait);
        await PageRig.Button(page.Layer, "Done").PressAsync();
        Assert.True(((await dialog.Result.WaitAsync(Wait))!.Data as SettingsOutcome)!.Ok);

        // An app that's gone meanwhile: not applied.
        await OpenAsync(page, named with { Key = "gone" });
        await Apply(page).PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Equal("Not applied There's no app called gone.", PageRig.Text(page.Layer.Find(".gb-result"))), Wait);
        await PageRig.Button(page.Layer, "Close").PressAsync();

        // The database won't take it: nothing changed, and why.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync(string.Join('\n', new[] { "INSERT", "UPDATE" }.Select(on =>
                $"CREATE TRIGGER \"refuse_{on}_Settings\" BEFORE {on} ON \"Settings\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;")));
        await OpenAsync(page, named with { Edit = named.Edit with { WantedOptions = new AppOptions { Name = "Index 2" } } });
        await Apply(page).PressAsync();
        page.Layer.WaitForAssertion(() => Assert.StartsWith("Nothing changed ", PageRig.Text(page.Layer.Find(".gb-banner"))), Wait);
        Assert.True(Apply(page).HasAttribute("disabled"));
    }

    [Fact]
    public async Task A_git_apps_plan_gone_stale_says_what_needs_changing_before_anything_changes()
    {
        await using var page = new PageRig();
        var service = page.Services.GetRequiredService<AppSettingsService>();
        var view = (await service.LoadAsync("gb-orb"))!;
        var planned = await service.PlanAsync("gb-orb", new SettingsEdit(view.ContainerId, view.Container, view.Container, view.Options,
            view.Options with { HealthCheckPath = "health" }, view.Git, view.Git));
        // A plan read without its problems (they came up since): the save finds them, and nothing changes.
        await OpenAsync(page, planned with { Problems = [] }, title: "orb");
        await Apply(page).PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-banner, .gb-result")), TimeSpan.FromSeconds(5));
        var said = PageRig.Text(page.Layer.Find(".gb-cdlg-body"));
        Assert.Equal("Nothing changed The health URL must start with /, like /health.", PageRig.Text(page.Layer.Find(".gb-banner")));
        Assert.Contains("What changes Health", said);
        Assert.True(Apply(page).HasAttribute("disabled"));
    }

    // ---- helpers ----

    private static SettingsPlan Plan(ContainerSettings loaded, ContainerSettings wanted, PortChangePlan? change = null, IReadOnlyList<SettingLine>? lines = null) => new()
    {
        Key = "sample-index", Edit = new SettingsEdit("c0ffee", loaded, wanted, new AppOptions(), new AppOptions()), Change = change, Lines = lines ?? [],
    };

    private static IElement Apply(PageRig page) => page.Layer.FindAll(".gb-cdlg-foot button").Last();

    // The dialog as a page opens it, beside MudBlazor's providers.
    private static async Task<IDialogReference> OpenAsync(PageRig page, SettingsPlan plan, PortChangeJob? job = null, string? title = null)
    {
        _ = page.Snackbar;
        var layer = page.Layer;
        var before = layer.FindAll(".gb-cdlg").Count;
        var parameters = new DialogParameters<ChangeDialog> { { x => x.Plan, plan }, { x => x.Title, title }, { x => x.Job, job } };
        IDialogReference? reference = null;
        await layer.InvokeAsync(async () => reference = await page.Services.GetRequiredService<IDialogService>()
            .ShowAsync<ChangeDialog>(null, parameters, new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true }));
        layer.WaitForAssertion(() => Assert.Equal(before + 1, layer.FindAll(".gb-cdlg").Count), Wait);
        return reference!;
    }
}
