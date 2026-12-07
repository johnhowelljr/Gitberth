using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Network;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.SharedVariables;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gitberth.Tests;

/// <summary>
/// What the shared-variable tests left: applying to a Git app that isn't running, and a build-time value that builds it
/// again; applying, and marking the apps a save changes, when Gitberth's database fails; a preview's are its parent's; an
/// app whose environment can't be read left out of the list; applying while the change engine changes the container (a
/// change that runs past the wait, one that ends, one that breaks off) or something else holds it; a value taken away from
/// a container, whose recreate doesn't finish; and an applied record that isn't JSON.
/// </summary>
public sealed class SharedVariablesLeftoversTests
{
    private static async Task SqlAsync(PageRig page, string sql)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    // The service as Program.cs builds it, with this log, how long applying waits for a change of the container under way,
    // and what happens between Apply's two reads of the shared variables.
    private static SharedVariableService Built(PageRig page, ILogger<SharedVariableService> log, TimeSpan? changeWait = null, Func<Task>? between = null)
    {
        var sp = page.Services;
        return new SharedVariableService(page.Rig.Db, page.Rig.Protector, sp.GetRequiredService<SharedStore>(), log,
            new Lazy<AppActions>(sp.GetRequiredService<AppActions>), new Lazy<AppSettingsService>(sp.GetRequiredService<AppSettingsService>),
            sp.GetRequiredService<AppCatalog>(), new Lazy<PortChanger>(sp.GetRequiredService<PortChanger>), sp.GetRequiredService<ContainerLocks>(),
            sp.GetRequiredService<AuditLog>())
        {
            ChangeWait = changeWait ?? TimeSpan.FromMinutes(5),
            BeforeSecondRead = between,
        };
    }

    // web-c has TZ=UTC, put there from the shared TZ, whose value is Europe/Paris now: a changed value waits.
    private static async Task<(SharedVariable Tz, int Id)> ChangedAsync(PageRig page, SharedVariableService shared, bool secret)
    {
        page.Rig.Engine.AddLike("sample-index", "web-c");
        var config = (JsonObject)page.Rig.Engine.Inspect("web-c")["Config"]!;
        if (config["Env"] is not JsonArray env) config["Env"] = env = [];
        env.Add("TZ=UTC");
        var id = await page.Rig.AddAsync(new AppDefinition
        {
            Name = "web-c", Slug = "web-c", Container = "web-c", Source = AppSource.Existing,
            SharedApplied = SharedEnv.Write(new Dictionary<string, string> { ["TZ"] = "UTC" }, page.Rig.Protector),
        });
        return (await shared.SaveAsync(new SharedEdit(null, "TZ", "Europe/Paris", secret, false, EnvScope.All, true)), id);
    }

    [Fact]
    public async Task A_value_changed_back_while_applying_leaves_nothing_to_change_and_one_made_secret_only_saves_that()
    {
        // Someone sets TZ back to UTC between Apply's two reads: the container has it already.
        await using (var page = new PageRig())
        {
            var log = new LogLines<SharedVariableService>();
            SharedVariable? tz = null;
            SharedVariableService? shared = null;
            shared = Built(page, log, between: () => shared!.SaveAsync(new SharedEdit(tz!.Id, "TZ", "UTC", false, false, EnvScope.All, true)));
            (tz, var id) = await ChangedAsync(page, shared, secret: false);

            var applied = await shared.ApplyAsync("web-c");

            Assert.Equal((true, "web-c has them already.", (PortChangeJob?)null), (applied.Ok, applied.Message, applied.Job));
            Assert.Equal("UTC", page.Services.GetRequiredService<SharedStore>().Applied((await page.Rig.RowAsync(a => a.Id == id))!)["TZ"]);
        }

        // The same with a secret TZ: only its being secret is new, which is saved without a recreate.
        await using (var page = new PageRig())
        {
            var log = new LogLines<SharedVariableService>();
            SharedVariable? tz = null;
            SharedVariableService? shared = null;
            shared = Built(page, log, between: () => shared!.SaveAsync(new SharedEdit(tz!.Id, "TZ", "UTC", true, false, EnvScope.All, true)));
            (tz, _) = await ChangedAsync(page, shared, secret: true);

            var applied = await shared.ApplyAsync("web-c");

            Assert.Equal((true, "Saved.", (PortChangeJob?)null), (applied.Ok, applied.Message, applied.Job));
        }
    }

    [Fact]
    public async Task What_a_recreate_that_worked_applied_is_kept_or_said_when_it_cant_be()
    {
        await using var page = new PageRig();
        var log = new LogLines<SharedVariableService>();
        var shared = Built(page, log);
        var change = new PortChangePlan { Container = "gb-orb", Verdict = RecreateVerdict.Yes };
        PortChangeJob Recreated() => new(change) { Completion = Task.FromResult(new PortChangeResult(PortChangeOutcome.Done, "Recreated.")) };
        var wanted = new Dictionary<string, string> { ["TZ"] = "UTC" };

        await shared.KeepWhenDoneAsync(Recreated(), page.Rig.OrbId, wanted);
        Assert.Equal("UTC", page.Services.GetRequiredService<SharedStore>().Applied((await page.Rig.RowAsync(a => a.Id == page.Rig.OrbId))!)["TZ"]);

        await SqlAsync(page, "PRAGMA foreign_keys=OFF; ALTER TABLE \"Apps\" RENAME TO \"AppsGone\";");
        await shared.KeepWhenDoneAsync(Recreated(), page.Rig.OrbId, wanted);
        await SqlAsync(page, "PRAGMA foreign_keys=OFF; ALTER TABLE \"AppsGone\" RENAME TO \"Apps\";");

        // A write that isn't a save (ExecuteUpdate) is refused in plain words; EF Core's own log entry keeps SQLite's.
        Assert.True(log.Has($"Warning: Couldn't keep what was applied to app {page.Rig.OrbId} | The database refused the change, so it wasn't saved. Gitberth's log says why."),
            string.Join("\n", log.All));
    }

    // An app Gitberth didn't make: web-c's container, as docker run made it.
    private static async Task ExistingAsync(PageRig page)
    {
        page.Rig.Engine.AddLike("sample-index", "web-c");
        await page.Rig.AddAsync(new AppDefinition { Name = "web-c", Slug = "web-c", Container = "web-c", Source = AppSource.Existing });
    }

    [Fact]
    public async Task A_git_app_that_isnt_running_gets_them_when_it_starts_and_a_build_time_value_builds_one_again()
    {
        await using var page = new PageRig();
        var shared = page.Services.GetRequiredService<SharedVariableService>();
        page.Rig.Engine.SetExited("gb-kanban", 0, DateTime.UtcNow.AddMinutes(-1));
        await shared.SaveAsync(new SharedEdit(null, "TZ", "Europe/Paris", false, false, EnvScope.All, true));

        var kanban = await shared.ApplyAsync("gb-kanban");

        Assert.Equal((true, "Kanban isn't running: it gets them when it starts again."), (kanban.Ok, kanban.Message));
        Assert.True((await page.Rig.RowAsync(a => a.Id == page.Rig.KanbanId))!.ConfigChangePending);

        await shared.SaveAsync(new SharedEdit(null, "NODE_ENV", "production", false, true, EnvScope.All, true));
        var orb = await shared.ApplyAsync("gb-orb");

        Assert.True(orb.Ok, orb.Message);
        Assert.StartsWith("orb is built and deployed again (deploy #", orb.Message, StringComparison.Ordinal);
        Assert.NotNull(orb.DeploymentId);
    }

    [Fact]
    public async Task Applying_and_marking_the_apps_a_save_changes_say_so_when_gitberths_database_fails()
    {
        await using var page = new PageRig();
        var log = new LogLines<SharedVariableService>();
        var shared = Built(page, log);

        await SqlAsync(page, "PRAGMA foreign_keys=OFF; ALTER TABLE \"Apps\" RENAME TO \"AppsGone\";");
        var failed = await shared.ApplyAsync("gb-orb");
        await SqlAsync(page, "PRAGMA foreign_keys=OFF; ALTER TABLE \"AppsGone\" RENAME TO \"Apps\";");

        Assert.Equal((false, "SQLite Error 1: 'no such table: Apps'."), (failed.Ok, failed.Message));
        Assert.True(log.Has("Warning: Couldn't apply the shared variables to gb-orb | SQLite Error 1: 'no such table: Apps'"), string.Join("\n", log.All));

        // Saved, though the apps it changes can't be marked: said in the log.
        await SqlAsync(page, "PRAGMA foreign_keys=OFF; ALTER TABLE \"EnvVars\" RENAME TO \"EnvVarsGone\";");
        var tz = await shared.SaveAsync(new SharedEdit(null, "TZ", "UTC", false, false, EnvScope.All, true));
        await SqlAsync(page, "PRAGMA foreign_keys=OFF; ALTER TABLE \"EnvVarsGone\" RENAME TO \"EnvVars\";");

        Assert.Contains(await shared.ListAsync(), v => v.Id == tz.Id);
        Assert.True(log.Has("Warning: Couldn't mark the apps whose shared variables changed | SQLite Error 1: 'no such table: EnvVars'"), string.Join("\n", log.All));
    }

    [Fact]
    public async Task A_previews_are_its_parents_and_an_app_whose_environment_cant_be_read_is_left_out_of_the_list()
    {
        await using var page = new PageRig();
        var log = new LogLines<SharedVariableService>();
        var shared = Built(page, log);
        await shared.SaveAsync(new SharedEdit(null, "TZ", "UTC", false, false, EnvScope.All, true));

        var previewId = await page.Rig.AddAsync(new AppDefinition
        {
            Name = "orb · PR #4", Slug = "orb-pr-4", Owner = "acme", Repo = "orb", ParentAppId = page.Rig.OrbId, CurrentImage = "gitberth/orb-pr-4:1",
        });
        var preview = (await page.Rig.RowAsync(a => a.Id == previewId))!;
        var summary = new AppSummary(preview.ContainerName, preview.Id, preview.Name, preview.ContainerName, preview.Source, ContainerRole.App,
            ImageOrigin.Built, preview.CurrentImage!, null, AppState.Running, "", null, [], null, null, null, false, false, null);
        var forPreview = await shared.ForAppAsync(summary, preview, null, null);
        Assert.Equal(((int?)previewId, true, true), (forPreview.AppId, forPreview.Deployed, forPreview.Preview));
        Assert.Equal("TZ", Assert.Single(forPreview.Rows).Variable.Key);

        // web-c's container can't be read just now: it isn't listed, and the log says why.
        await ExistingAsync(page);
        page.Rig.Engine.BeforeRequest = path => path.Contains("web-c", StringComparison.Ordinal) ? throw new InvalidOperationException("Docker broke off.") : Task.CompletedTask;
        page.Rig.Engine.BeforeCommand = line => line.Contains("web-c", StringComparison.Ordinal) ? throw new InvalidOperationException("Docker broke off.") : Task.CompletedTask;

        var states = await shared.StatesAsync();

        Assert.DoesNotContain(states, s => s.Key == "web-c");
        Assert.True(log.Has("Debug: Couldn't read web-c's environment for its shared variables | Docker broke off."), string.Join("\n", log.All));
    }

    [Fact]
    public async Task Applying_waits_for_a_change_of_the_container_under_way_but_never_past_its_wait()
    {
        await using var page = new PageRig();
        await ExistingAsync(page);
        var log = new LogLines<SharedVariableService>();
        var jobs = (ConcurrentDictionary<string, PortChangeJob>)typeof(PortChanger).GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(page.Services.GetRequiredService<PortChanger>())!;
        var change = new PortChangePlan { Container = "web-c", Verdict = RecreateVerdict.Yes };

        // A recreate of web-c that doesn't end within the wait: applying goes on (nothing reaches web-c, so nothing to do).
        jobs["web-c"] = new PortChangeJob(change) { Completion = new TaskCompletionSource<PortChangeResult>().Task };
        var hung = await Built(page, log, TimeSpan.FromMilliseconds(100)).ApplyAsync("web-c");
        Assert.Equal((true, "web-c has them already."), (hung.Ok, hung.Message));

        // One that ends while applying waits, and one that breaks off: it's over, however it ended.
        var ends = new TaskCompletionSource<PortChangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs["web-c"] = new PortChangeJob(change) { Completion = ends.Task };
        var waiting = Built(page, log, TimeSpan.FromSeconds(30)).ApplyAsync("web-c");
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        ends.SetResult(new PortChangeResult(PortChangeOutcome.Done, "Recreated."));
        Assert.True((await waiting.WaitAsync(TimeSpan.FromSeconds(30))).Ok);

        var breaks = new TaskCompletionSource<PortChangeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        jobs["web-c"] = new PortChangeJob(change) { Completion = breaks.Task };
        waiting = Built(page, log, TimeSpan.FromSeconds(30)).ApplyAsync("web-c");
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        breaks.SetException(new InvalidOperationException("The recreate broke off."));
        Assert.True((await waiting.WaitAsync(TimeSpan.FromSeconds(30))).Ok);

        // Something else holds web-c (a database's change): applying waits a while, then goes on.
        jobs.TryRemove("web-c", out _);
        using (await page.Services.GetRequiredService<ContainerLocks>().AcquireAsync("web-c"))
            Assert.True((await Built(page, log, TimeSpan.FromMilliseconds(100)).ApplyAsync("web-c")).Ok);
    }

    [Fact]
    public async Task A_value_taken_away_is_taken_out_and_a_recreate_that_doesnt_finish_keeps_what_was_applied_before()
    {
        await using var page = new PageRig();
        var log = new LogLines<SharedVariableService>();
        // web-c has TZ=UTC, which Gitberth put there from a shared variable that's gone now.
        page.Rig.Engine.AddLike("sample-index", "web-c");
        var config = (JsonObject)page.Rig.Engine.Inspect("web-c")["Config"]!;
        if (config["Env"] is not JsonArray env) config["Env"] = env = [];
        env.Add("TZ=UTC");
        var id = await page.Rig.AddAsync(new AppDefinition
        {
            Name = "web-c", Slug = "web-c", Container = "web-c", Source = AppSource.Existing,
            SharedApplied = SharedEnv.Write(new Dictionary<string, string> { ["TZ"] = "UTC" }, page.Rig.Protector),
        });

        var applied = await Built(page, log).ApplyAsync("web-c");

        // The recreate starts, recorded with what it takes out (never a value).
        Assert.Equal((true, "web-c is recreated with the new values."), (applied.Ok, applied.Message));
        var entry = Assert.Single(page.Services.GetRequiredService<AuditLog>().Entries, e => e.Action == "app.shared-variables.applied");
        Assert.Contains(entry.Changes, c => c is { Field: "TZ", From: "set", To: null });
        // Docker makes no new container here: it doesn't finish, and what was applied before stays kept.
        Assert.False((await applied.Job!.Completion.WaitAsync(TimeSpan.FromSeconds(30))).Ok);
        await Eventually.UntilAsync(() => Task.FromResult(log.Has($"Information: Applying shared variables to app {id} didn't finish: ")), "the recreate to be said unfinished");
        Assert.Equal("UTC", page.Services.GetRequiredService<SharedStore>().Applied((await page.Rig.RowAsync(a => a.Id == id))!)["TZ"]);
    }

    [Fact]
    public void An_applied_record_that_isnt_json_is_nothing_applied()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        Assert.Empty(SharedEnv.Read(protector.Protect("not json at all"), protector));
        Assert.Equal(new Dictionary<string, string> { ["TZ"] = "UTC" }, SharedEnv.Read(SharedEnv.Write(new Dictionary<string, string> { ["TZ"] = "UTC" }, protector), protector));
    }
}
