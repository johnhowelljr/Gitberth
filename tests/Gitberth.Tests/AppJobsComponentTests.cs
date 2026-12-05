using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// An app's scheduled commands and its Activity tab as someone uses them: commands added, changed, run, opened and
/// removed (the dialog's every schedule and its refusals), each run's outcome in words; the activity filtered, a deploy
/// rolled back to; and what each says when the database or Docker can't help.
/// </summary>
public class AppJobsComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static async Task<AppView> ViewAsync(PageRig page, string key) =>
        await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");

    private static CommandJobs Jobs(PageRig page) => page.Services.GetRequiredService<CommandJobs>();

    private static string Text<T>(IRenderedComponent<T> cut) where T : IComponent => NewAppRig.Text(cut);

    private static IElement Row<T>(IRenderedComponent<T> cut, string name) where T : IComponent => cut.Find($".gb-jobrow[data-job='{name}']");

    [Fact]
    public async Task A_commands_runs_say_how_each_went_and_its_output_opens_and_closes()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        var added = await Jobs(page).AddAsync(view.Summary.Key, new JobInput("Nightly cleanup", "30 2 * * 1", "npm run cleanup -- --password=hunter2", CommandPlace.Exec, null, 30));
        var id = added.CommandId!.Value;
        var at = DateTime.UtcNow.AddHours(-5);
        CommandRun Run(CommandRunStatus status, int minutes, int? exit = null, string? error = null, string? output = null) => new()
        {
            CommandId = id, AppId = view.Summary.AppId!.Value, Trigger = CommandTrigger.Schedule, Status = status, StartedAt = at.AddMinutes(minutes),
            FinishedAt = at.AddMinutes(minutes + 1), ExitCode = exit, Error = error, Output = output,
        };
        await page.Rig.AddAsync(Run(CommandRunStatus.Succeeded, 0, 0, output: "cleaned 12 files"));
        await page.Rig.AddAsync(Run(CommandRunStatus.TimedOut, 10, error: "It ran past its 30 minutes and was stopped."));
        await page.Rig.AddAsync(Run(CommandRunStatus.Failed, 20, error: "The container wasn't running."));
        await page.Rig.AddAsync(Run(CommandRunStatus.Skipped, 30, error: "The run before it was still going."));
        var cut = page.Show<CommandJobsCard>(p => p.Add(x => x.View, view));

        cut.WaitForAssertion(() => Assert.Contains("Nightly cleanup Skipped", PageRig.Text(Row(cut, "Nightly cleanup"))), Wait);
        Assert.True(PageRig.Text(Row(cut, "Nightly cleanup")).Contains(" · skipped ", StringComparison.Ordinal), PageRig.Text(Row(cut, "Nightly cleanup")));
        Assert.DoesNotContain("hunter2", Text(cut));

        // Its last runs: the newest (skipped) opens with why; another one shows its output.
        await cut.Find("[aria-label='Last runs of Nightly cleanup']").PressAsync();
        var runs = cut.FindAll(".gb-jobrun").Select(PageRig.Text).ToList();
        Assert.Equal(4, runs.Count);
        Assert.StartsWith("Skipped", runs[0]);
        Assert.StartsWith("Failed", runs[1]);
        Assert.StartsWith("Timed out", runs[2]);
        Assert.StartsWith("Succeeded", runs[3]);
        Assert.Contains("The run before it was still going.", Text(cut));
        await cut.FindAll(".gb-jobrun")[3].PressAsync();
        Assert.Equal("cleaned 12 files", cut.Find(".gb-jobruns pre.gb-output").TextContent);
        // The output can't be read: said in its place.
        await PageSteps.LoseAsync(page, "CommandRuns");
        await cut.FindAll(".gb-jobrun")[2].PressAsync();
        Assert.StartsWith("Its output couldn't be read:", cut.Find(".gb-jobruns pre.gb-output").TextContent);
        await PageSteps.FindAsync(page, "CommandRuns");
        // Closed again.
        await cut.Find("[aria-label='Last runs of Nightly cleanup']").PressAsync();
        Assert.Empty(cut.FindAll(".gb-jobruns"));
    }

    [Fact]
    public async Task A_command_is_changed_in_its_dialog_and_removed_and_a_database_that_fails_is_said()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        await Jobs(page).AddAsync(view.Summary.Key, new JobInput("Weekly report", "30 2 * * 1", "npm run report", CommandPlace.Exec, null, 30));
        var cut = page.Show<CommandJobsCard>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-jobrow")), Wait);

        // Changed: the dialog opens on it as saved (weekly, Monday at 02:30), and saves it on Friday.
        var change = cut.Find("[aria-label='Change Weekly report']").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-job-dialog")), Wait);
        Assert.Equal("Weekly report", page.Layer.Find("#job-name").GetAttribute("value"));
        Assert.Equal("02:30", page.Layer.Find("#job-time").GetAttribute("value"));
        Assert.Equal("Monday", page.Layer.Find("#job-day").GetAttribute("value"));
        await page.Layer.Find("#job-day").ChangeToAsync("Friday");
        await page.Layer.Find("#job-time").TypeAsync("04:15");
        await PageSteps.DialogButton(page, "Save").PressAsync();
        await change.WaitAsync(Wait);
        cut.WaitForAssertion(() => Assert.True(PageRig.Text(Row(cut, "Weekly report")).Contains("Friday", StringComparison.OrdinalIgnoreCase), PageRig.Text(Row(cut, "Weekly report"))), TimeSpan.FromSeconds(3));

        // Run now can't start (its table is gone): said.
        await PageSteps.LoseAsync(page, "ScheduledCommands");
        await PageRig.Button(Row(cut, "Weekly report"), "Run now").PressAsync();
        Assert.NotEmpty(page.Said.Where(s => s.Severity == Severity.Error));
        // Remove, refused by the database: said, and it stays.
        await PageSteps.AnswerAsync(page, cut.Find("[aria-label='Remove Weekly report']"), "Remove Weekly report?", "Remove");
        Assert.Equal(2, page.Said.Count(s => s.Severity == Severity.Error));
        await PageSteps.FindAsync(page, "ScheduledCommands");
        // Removed.
        await PageSteps.AnswerAsync(page, cut.Find("[aria-label='Remove Weekly report']"), "Remove Weekly report?", "Remove");
        cut.WaitForAssertion(() => Assert.Contains("No scheduled commands", Text(cut)), Wait);
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
    }

    [Fact]
    public async Task The_dialogs_every_schedule_and_its_refusals_are_said_before_anything_is_saved()
    {
        await using var page = new PageRig();
        var asked = new List<JobInput>();
        var answers = new Queue<Func<JobInput, Task<JobOutcome>>>();
        answers.Enqueue(_ => Task.FromResult(new JobOutcome(false, "There's a command called that already.")));
        answers.Enqueue(_ => throw new InvalidOperationException("The database is locked."));
        answers.Enqueue(input => Task.FromResult(new JobOutcome(true, $"Added {input.Name}.", 7)));
        var dialog = await PageSteps.ShowDialogAsync(page, new DialogParameters<CommandJobDialog>
        {
            { d => d.AppTitle, "shop" },
            { d => d.Compose, true },
            { d => d.Services, (IReadOnlyList<string>)["web", "worker"] },
            { d => d.Web, "web" },
            { d => d.Save, input => { asked.Add(input); return answers.Dequeue()(input); } },
        });
        IElement Layer(string selector) => page.Layer.Find(selector);
        string Problem() => PageRig.Text(page.Layer.Find(".gb-banner, [class*=gb-banner]"));

        Assert.Equal(["web (the web service)", "worker"], page.Layer.FindAll("#job-service option").Select(o => o.TextContent));
        await Layer("#job-service").ChangeToAsync("worker");
        await NewAppWizardComponentTests.Seg(page.Layer, "Where it runs", "In a new container").PressAsync();
        await Layer("#job-timeout").TypeAsync("45");

        // No name yet: refused before anything is asked.
        await Layer("#job-command").TypeAsync("php artisan queue:prune");
        await PageSteps.DialogButton(page, "Add").PressAsync();
        Assert.StartsWith("Not saved", Problem());
        Assert.Empty(asked);
        await Layer("#job-name").TypeAsync("Prune the queue");

        // Hourly at minute 75: no such minute.
        await NewAppWizardComponentTests.Seg(page.Layer, "How often it runs", "Hourly").PressAsync();
        await Layer("#job-minute").TypeAsync("75");
        await PageSteps.DialogButton(page, "Add").PressAsync();
        Assert.StartsWith("Not saved", Problem());
        await Layer("#job-minute").TypeAsync("15");

        // Cron, typed wrong then right.
        await NewAppWizardComponentTests.Seg(page.Layer, "How often it runs", "Cron").PressAsync();
        await Layer("#job-cron").TypeAsync("every day");
        await PageSteps.DialogButton(page, "Add").PressAsync();
        Assert.StartsWith("Not saved", Problem());
        await Layer("#job-cron").TypeAsync("15 * * * *");

        // Refused by the card's save, then the save fails, then it's added.
        await PageSteps.DialogButton(page, "Add").PressAsync();
        Assert.Equal("Not saved There's a command called that already.", Problem());
        await PageSteps.DialogButton(page, "Add").PressAsync();
        Assert.Equal("Not saved The database is locked.", Problem());
        await PageSteps.DialogButton(page, "Add").PressAsync();
        var result = await dialog.Result.WaitAsync(Wait);
        Assert.Equal("Added Prune the queue.", ((JobOutcome)result!.Data!).Message);
        Assert.Equal(new JobInput("Prune the queue", "15 * * * *", "php artisan queue:prune", CommandPlace.NewContainer, "worker", 45), asked[^1]);

        // Cancel closes it with nothing.
        var again = await PageSteps.ShowDialogAsync(page, new DialogParameters<CommandJobDialog> { { d => d.Save, _ => Task.FromResult(new JobOutcome(true, "")) } });
        await NewAppWizardComponentTests.Seg(page.Layer, "How often it runs", "Every N minutes").PressAsync();
        await Layer("#job-every").TypeAsync("10");
        await PageSteps.DialogButton(page, "Cancel").PressAsync();
        Assert.True((await again.Result.WaitAsync(Wait))!.Canceled);
    }

    [Fact]
    public async Task A_container_gitberth_kept_nothing_about_gets_its_first_command_and_a_list_that_cant_be_read_is_empty()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "sample-index");
        Assert.Null(view.Summary.AppId);
        var changed = 0;
        var cut = page.Show<CommandJobsCard>(p => p.Add(x => x.View, view).Add(x => x.Changed, () => changed++));
        cut.WaitForAssertion(() => Assert.Contains("No scheduled commands", Text(cut)), Wait);

        var add = PageRig.Button(cut, "Add").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-job-dialog")), Wait);
        await page.Layer.Find("#job-name").TypeAsync("Warm the cache");
        await page.Layer.Find("#job-command").TypeAsync("curl -fs http://localhost/warm");
        await PageSteps.DialogButton(page, "Add").PressAsync();
        await add.WaitAsync(Wait);
        Assert.Equal(1, changed);

        // A list that can't be read: none shown.
        await PageSteps.LoseAsync(page, "ScheduledCommands");
        var orb = page.Show<CommandJobsCard>(p => p.Add(x => x.View, ViewAsync(page, "gb-orb").GetAwaiter().GetResult()));
        orb.WaitForAssertion(() => Assert.Contains("No scheduled commands", Text(orb)), Wait);
        await PageSteps.FindAsync(page, "ScheduledCommands");
    }

    [Fact]
    public async Task The_activity_is_filtered_and_a_kept_deploy_rolled_back_to_and_what_cant_be_read_is_said()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        var appId = view.Summary.AppId!.Value;
        await page.Rig.Activity.AddAsync("gb-orb", appId, ActivityKind.Settings, "Changed its memory limit to 512 MiB.");
        await page.Rig.Activity.AddAsync("gb-orb", appId, ActivityKind.Restarted, "Restarted by hand.");
        var deploy = new Deployment
        {
            AppId = appId, Status = DeployStatus.Succeeded, CommitSha = "aaaaaaa1111", ImageTag = "gitberth/orb:aaaaaaa", Trigger = DeployTrigger.Webhook,
            StartedAt = DateTime.UtcNow.AddHours(-2), FinishedAt = DateTime.UtcNow.AddHours(-2).AddMinutes(3),
        };
        await page.Rig.AddAsync(deploy);
        page.Rig.Engine.Tags.AddRange(["gitberth/orb:aaaaaaa", "gitberth/orb:1d2948c"]);
        view = await ViewAsync(page, "gb-orb");
        var cut = page.Show<AppActivityTab>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button")), Wait);

        await NewAppWizardComponentTests.Seg(cut, "Show", "Deploys").PressAsync();
        Assert.Contains("aaaaaaa", Text(cut));
        Assert.DoesNotContain("Restarted by hand.", Text(cut));
        await NewAppWizardComponentTests.Seg(cut, "Show", "Changes").PressAsync();
        Assert.Contains("Changed its memory limit to 512 MiB.", Text(cut));
        await NewAppWizardComponentTests.Seg(cut, "Show", "Starts and stops").PressAsync();
        Assert.Contains("Restarted by hand.", Text(cut));
        Assert.DoesNotContain("Changed its memory limit", Text(cut));
        await NewAppWizardComponentTests.Seg(cut, "Show", "All").PressAsync();

        // Roll back to the kept deploy, refused by the database: said, nothing opens.
        await PageSteps.LoseAsync(page, "Apps");
        await PageSteps.AnswerAsync(page, PageRig.Button(cut, "Roll back to this"), $"Roll back to #{deploy.Id}?", "Roll back");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await PageSteps.FindAsync(page, "Apps");

        // Its kept images can't be listed (the app's row is gone meanwhile): nothing offered. Then nothing to show at all.
        await PageSteps.LoseAsync(page, "Apps");
        var unknown = page.Show<AppActivityTab>(p => p.Add(x => x.View, view));
        unknown.WaitForAssertion(() => Assert.Contains("Changed its memory limit", Text(unknown)), Wait);
        Assert.DoesNotContain(unknown.FindAll("button"), b => b.TextContent.Contains("Roll back", StringComparison.Ordinal));
        await PageSteps.FindAsync(page, "Apps");
        await PageSteps.LoseAsync(page, "ActivityEntries");
        var lost = page.Show<AppActivityTab>(p => p.Add(x => x.View, view));
        lost.WaitForAssertion(() => Assert.Contains("Nothing yet", Text(lost)), Wait);
        Assert.NotEmpty(page.Said.Where(s => s.Severity == Severity.Error));
        await PageSteps.FindAsync(page, "ActivityEntries");
    }
}
