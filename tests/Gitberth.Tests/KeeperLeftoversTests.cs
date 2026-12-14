using Gitberth.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Health;
using Gitberth.Keeper;
using Gitberth.Notifications;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What the keep-running check's tests left: the words for a container put back, made again or built, an out-of-memory or
/// dead one, and a policy Docker restarts by; a build Gitberth's restart cut short; a Compose app's service that waits and
/// its web service stopped by hand; a quiet try that runs but isn't steady yet, with a start Docker can't say the time of;
/// an on-failure policy with its count; saved state that isn't JSON; one app's trouble, a pass's own steps and its notices
/// failing without stopping the check; start-up's recovery failing and a pass that fails as a whole. And the unhealthy
/// restarts: an app's container restarted with its app's name, waiting for a deploy, given up on and restarted by someone,
/// made again, gone, turned off, and each of its reads and writes failing on its own.
/// </summary>
public sealed class KeeperLeftoversTests : IAsyncLifetime
{
    private static readonly DateTime T = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

    private readonly KeeperRig _k = new();

    private AppsRig Rig => _k.Rig;

    public async Task InitializeAsync() => await _k.TellAsync();

    public Task DisposeAsync()
    {
        _k.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public void Every_way_back_and_every_reason_has_its_words()
    {
        var crashed = new KeepReason(KeepCause.Crashed, 3);
        Assert.Equal("it ran out of memory", new KeepReason(KeepCause.OutOfMemory).Words);
        Assert.Equal("Docker can't start it: it's dead", new KeepReason(KeepCause.Dead).Words);
        // A policy Docker restarts it by says nothing of why it didn't.
        Assert.Equal("it crashed (exit code 3)", (crashed with { Policy = "always" }).Told);

        Assert.Equal("Gitberth put its container back and started it: a deploy that was cut short had moved it aside. Try 2 of 4.", KeepText.Tried(KeepHow.PutBack, crashed, 2));
        Assert.Equal("Gitberth tried again, as it does every 6 hours since it stopped bringing it back, and made its container again (deploy #12).",
            KeepText.QuietTry(KeepHow.MadeFromImage, null, 12));
        Assert.Equal("Gitberth tried again, as it does every 6 hours since it stopped bringing it back, and built it again (deploy #13).", KeepText.QuietTry(KeepHow.Built, null, 13));
        Assert.Equal("put its container back", KeepText.HowWords(KeepHow.PutBack));
        Assert.Equal(("shop's containers are back", "One was gone, so Gitberth brought its current release up again (deploy #4)."),
            KeepText.BackNotice("shop", KeepHow.MadeFromImage, crashed, image: null, deployment: 4));
        Assert.Equal(("web's container is back", "It was gone, so Gitberth made it again from its saved settings."), KeepText.BackNotice("web", KeepHow.MadeFromSettings, crashed));
        Assert.Equal(("orb's container is back", "It and its image were gone, so Gitberth built it again from 1d2948c (deploy #9)."),
            KeepText.BackNotice("orb", KeepHow.Built, crashed, deployment: 9, commit: "1d2948cc693a"));
        Assert.Equal(("orb's container is back", "It and its image were gone, so Gitberth built it again."), KeepText.BackNotice("orb", KeepHow.Built, crashed));
    }

    // ---- The keep-running check ----

    private async Task EndDeployAsync(int id, DeployStatus status, DateTime started, DateTime finished, string? error = null)
    {
        await using var db = Rig.Db.CreateDbContext();
        await db.Deployments.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, status).SetProperty(d => d.StartedAt, started)
            .SetProperty(d => d.FinishedAt, finished).SetProperty(d => d.Error, error));
    }

    private async Task SqlAsync(string sql)
    {
        await using var db = Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private static string RefuseWrites(string table) => string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on =>
        $"CREATE TRIGGER \"refuse_{on}_{table}\" BEFORE {on} ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;"));

    private static Dictionary<string, string> Service(string app, string service) => new()
    {
        ["gitberth.managed"] = "true", ["gitberth.app"] = app, [ComposeNames.ServiceLabel] = service,
    };

    [Fact]
    public async Task A_build_gitberths_restart_cut_short_is_no_try_and_the_next_one_is_made()
    {
        Rig.Engine.Remove("gb-kanban");
        Rig.Engine.Images.Remove("gitberth/kanban:425df8a");
        await _k.PassAsync(T);
        await _k.PassAsync(T.AddSeconds(31));
        var first = Assert.Single(await _k.DeploymentsAsync(Rig.KanbanId));

        // Gitberth restarted while it built: start-up marks it so. It's no try of the app's, and isn't given up on.
        await EndDeployAsync(first.Id, DeployStatus.Failed, T.AddMinutes(1), T.AddMinutes(2), "Gitberth restarted during this deploy.");
        await _k.PassAsync(T.AddMinutes(3));

        Assert.Empty(_k.Board.Items);
        Assert.NotEqual(KeepState.GaveUp, _k.Keeper.StatusOf(Rig.KanbanId).State);
        Assert.Equal(2, (await _k.DeploymentsAsync(Rig.KanbanId)).Count);
    }

    [Fact]
    public async Task A_compose_service_in_its_grace_waits_and_the_web_service_stopped_by_hand_is_left()
    {
        var shop = await Rig.AddAsync(new AppDefinition { Name = "shop", Slug = "shop", Source = AppSource.Compose, CurrentImage = "gitberth/shop/web:1a2b3c4", Container = "gb-shop-web-1" });
        await Rig.AddAsync(new Deployment
        {
            AppId = shop, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, FinishedAt = T.AddHours(-1),
            Images = new ComposeImages(new Dictionary<string, string> { ["web"] = "gitberth/shop/web:1a2b3c4", ["worker"] = "gitberth/shop/worker:1a2b3c4" },
                new Dictionary<string, string>()).ToJson(),
        });
        Rig.Engine.AddLike("sample-index", "gb-shop-web-1", Service("shop", "web"));
        Rig.Engine.AddLike("sample-index", "gb-shop-worker-1", Service("shop", "worker"));
        Rig.Engine.SetExited("gb-shop-worker-1", 1, T, policy: "no");
        Rig.Engine.SetExited("gb-shop-web-1", 0, T, policy: "no");

        await _k.PassAsync(T.AddSeconds(10));

        // The crashed worker waits out its grace; nothing is started yet.
        Assert.Equal(KeepState.Soon, _k.Keeper.StatusOf(shop).State);
        Assert.DoesNotContain(Rig.Engine.Commands, c => c.StartsWith("compose", StringComparison.Ordinal) && c.Contains(" start ", StringComparison.Ordinal));
        Assert.Empty(await _k.ActivityAsync(shop));
    }

    // orb crashes each time it's started until Gitberth gives up on it, 1331 s after T.
    private async Task GiveUpOnAsync(string container, int appId)
    {
        var times = new[] { (Exit: 0, Pass: 31), (Exit: 40, Pass: 92), (Exit: 100, Pass: 393), (Exit: 400, Pass: 1294), (Exit: 1300, Pass: 1331) };
        Rig.Engine.SetExited(container, 3, T, policy: "no");
        foreach (var (exit, pass) in times)
        {
            Rig.Engine.SetExited(container, 3, T.AddSeconds(exit));
            await _k.PassAsync(T.AddSeconds(pass));
        }
        Assert.Equal(KeepState.GaveUp, _k.Keeper.StatusOf(appId).State);
    }

    [Fact]
    public async Task A_quiet_try_that_runs_is_still_given_up_on_until_it_stays_up_and_its_start_counts_as_the_checks()
    {
        await GiveUpOnAsync("gb-orb", Rig.OrbId);
        var quiet = T.AddSeconds(1331).AddHours(6).AddSeconds(1);
        // Docker starts it, then can't be asked when it started.
        Rig.Engine.StartsAt = quiet;
        Rig.Engine.BeforeCommand = line =>
        {
            if (line == "start gb-orb") _k.Engine.InspectFails = true;
            return Task.CompletedTask;
        };
        await _k.PassAsync(quiet);
        Assert.Equal(5, _k.Starts("gb-orb"));
        _k.Engine.InspectFails = false;
        Rig.Engine.BeforeCommand = null;

        // Two minutes later it runs: its start is the check's own (within a minute of the try), and it isn't steady yet.
        var status = (await PassAndStatusAsync(quiet.AddMinutes(2)));
        Assert.Equal(KeepState.GaveUp, status.State);
        Assert.Single(_k.Board.Items);
        Assert.Empty(_k.Notices().Where(n => n.Event == NotifyEvent.BroughtBack));
    }

    private async Task<KeepStatus> PassAndStatusAsync(DateTime at)
    {
        await _k.PassAsync(at);
        return _k.Keeper.StatusOf(Rig.OrbId);
    }

    [Fact]
    public async Task An_on_failure_policy_with_retries_is_said_with_its_count()
    {
        Rig.Engine.SetExited("gb-orb", 3, T, policy: "on-failure:3");

        await _k.PassAsync(T.AddSeconds(31));

        Assert.Contains("its restart policy (on-failure:3) didn't start it again", Assert.Single(await _k.ActivityAsync(Rig.OrbId)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saved_state_that_cant_be_read_starts_afresh()
    {
        await Rig.Settings.SetAsync(SettingKeys.KeepState, "{\"tracks\": [not json");
        var log = new LogLines<AppKeeper>();
        var keeper = new AppKeeper(Rig.Db, TestEngines.Home(recreate: _k.Engine), Rig.Actions, Rig.ContainerLocks, Rig.Events, _k.Notifier, Rig.Activity, Rig.Settings, _k.Switch, _k.Board,
            Rig.Options, log, _k.Audit, expected: _k.Expected);
        Rig.Engine.SetExited("gb-orb", 3, T, policy: "no");

        await keeper.PassAsync(T.AddSeconds(31));

        Assert.Contains(log.All, l => l.StartsWith("Warning: The keep-running check's saved state couldn't be read; it starts afresh", StringComparison.Ordinal));
        Assert.Equal(1, _k.Starts("gb-orb"));
    }

    [Fact]
    public async Task One_apps_trouble_is_its_own_and_a_pass_keeps_what_it_did_when_it_cant_save_it()
    {
        var log = new LogLines<AppKeeper>();
        var keeper = new AppKeeper(Rig.Db, TestEngines.Home(recreate: _k.Engine), Rig.Actions, Rig.ContainerLocks, Rig.Events, _k.Notifier, Rig.Activity, Rig.Settings, _k.Switch, _k.Board,
            Rig.Options, log, _k.Audit, expected: _k.Expected);
        // orb's container is gone, and the database refuses the deploy that would make it again; kanban crashed.
        Rig.Engine.Remove("gb-orb");
        Rig.Engine.SetExited("gb-kanban", 3, T, policy: "no");
        await keeper.PassAsync(T);
        await SqlAsync(RefuseWrites("Deployments"));
        await SqlAsync(RefuseWrites("Settings"));

        await keeper.PassAsync(T.AddSeconds(31));

        Assert.Contains(log.All, l => l.StartsWith("Warning: The keep-running check's look at gb-orb failed", StringComparison.Ordinal));
        Assert.Contains(log.All, l => l.StartsWith("Warning: The keep-running check couldn't keep what it counted for after a restart", StringComparison.Ordinal));
        // kanban, after it, was still brought back.
        Assert.Equal(1, _k.Starts("gb-kanban"));
    }

    [Fact]
    public async Task Notices_that_cant_be_made_are_logged_and_what_the_check_did_still_counts()
    {
        // Gitberth's address can't be read for the notices' links (their own settings store is gone).
        using var lost = new ImageKit.Db();
        await using (var db = lost.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\";");
        var notifier = new Notifier(_k.Choices, new NotificationSender(new ImageKit.NoHttp(), new SmtpMailer()), new SettingsService(lost, ImageKit.Protector()),
            NullLogger<Notifier>.Instance);
        var log = new LogLines<AppKeeper>();
        var keeper = new AppKeeper(Rig.Db, TestEngines.Home(recreate: _k.Engine), Rig.Actions, Rig.ContainerLocks, Rig.Events, notifier, Rig.Activity, Rig.Settings, _k.Switch, _k.Board,
            Rig.Options, log, _k.Audit, expected: _k.Expected);

        // kanban crashes once, is started, and runs: its notice can't be made.
        Rig.Engine.SetExited("gb-kanban", 3, T, policy: "no");
        await keeper.PassAsync(T.AddSeconds(31));
        await keeper.PassAsync(T.AddSeconds(61));
        Assert.Contains(log.All, l => l.StartsWith("Warning: The keep-running check couldn't tell which apps it brought back", StringComparison.Ordinal));

        // orb crashes until Gitberth gives up: the give-up's notice can't be made either, and the give-up stands.
        var times = new[] { (Exit: 0, Pass: 31), (Exit: 40, Pass: 92), (Exit: 100, Pass: 393), (Exit: 400, Pass: 1294), (Exit: 1300, Pass: 1331) };
        Rig.Engine.SetExited("gb-orb", 3, T, policy: "no");
        foreach (var (exit, pass) in times)
        {
            Rig.Engine.SetExited("gb-orb", 3, T.AddSeconds(exit));
            await keeper.PassAsync(T.AddSeconds(pass));
        }
        Assert.Equal(KeepState.GaveUp, keeper.StatusOf(Rig.OrbId).State);
        Assert.Contains(log.All, l => l.StartsWith("Warning: The keep-running check couldn't send its notice about gb-orb: Gitberth stopped bringing orb back", StringComparison.Ordinal));
        Assert.Contains(_k.Audit.Entries, e => e.Action == "app.recovery.stopped");
    }

    [Fact]
    public async Task Start_ups_recovery_failing_never_holds_the_check_up_and_a_pass_that_fails_is_logged_and_tried_again()
    {
        // Gitberth's deployments can't be read: start-up's own recovery fails, and so does every pass.
        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Deployments\" RENAME TO \"DeploymentsGone\";");
        var startup = new StartupTasks(Rig.Db, Rig.Home, Rig.AppLocks, Rig.Actions, Rig.Pipeline, Rig.Options, NullLogger<StartupTasks>.Instance);
        var log = new LogLines<AppKeeper>();
        var keeper = new AppKeeper(Rig.Db, TestEngines.Home(recreate: _k.Engine), Rig.Actions, Rig.ContainerLocks, Rig.Events, _k.Notifier, Rig.Activity, Rig.Settings, _k.Switch, _k.Board,
            Rig.Options, log, _k.Audit, startup: startup, expected: _k.Expected)
        {
            FirstPassAfter = TimeSpan.Zero,
        };
        using var stop = new CancellationTokenSource();
        await startup.StartAsync(stop.Token);
        await keeper.StartAsync(stop.Token);
        try
        {
            await Eventually.UntilAsync(() => log.Has("The keep-running check's look at the apps failed"), "the failed pass logged");
            Assert.True(startup.ExecuteTask!.IsFaulted);
        }
        finally
        {
            stop.Cancel();
            await keeper.StopAsync(CancellationToken.None);
            await startup.StopAsync(CancellationToken.None);
            await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"DeploymentsGone\" RENAME TO \"Deployments\";");
        }
    }

    // ---- Unhealthy restarts ----

    // As `docker ps` lists a container whose health check keeps failing.
    private static void Unhealthy(PageRig page, string name)
    {
        var listed = page.Rig.Engine.Listed(name);
        listed["State"] = "running";
        listed["Status"] = "Up 3 minutes (unhealthy)";
    }

    private static async Task<List<ActivityEntry>> ActivityOfAsync(PageRig page, int appId)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return await db.Activity.AsNoTracking().Where(a => a.AppId == appId).OrderBy(a => a.Id).ToListAsync();
    }

    [Fact]
    public async Task An_unhealthy_apps_container_is_restarted_by_its_apps_name_waits_for_a_deploy_and_is_given_up_on_until_someone_restarts_it()
    {
        await using var page = new PageRig();
        var restarts = page.Services.GetRequiredService<UnhealthyRestarts>();
        var orb = page.Rig.OrbId;

        // A deploy of it is queued: it waits.
        var queued = new Deployment { AppId = orb, Trigger = DeployTrigger.Manual, Status = DeployStatus.Queued };
        await page.Rig.AddAsync(queued);
        Unhealthy(page, "gb-orb");
        await restarts.PassAsync(CancellationToken.None);
        Assert.Empty(await ActivityOfAsync(page, orb));
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Deployments.Where(d => d.Id == queued.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeployStatus.Cancelled));

        // Restarted three times in the hour, by its app's name; the fourth time it's given up on.
        for (var i = 0; i < 4; i++)
        {
            Unhealthy(page, "gb-orb");
            await restarts.PassAsync(CancellationToken.None);
        }
        var said = await ActivityOfAsync(page, orb);
        Assert.Equal(3, said.Count(a => a.Kind == ActivityKind.Restarted));
        Assert.Equal(UnhealthyRestarts.GaveUpText, Assert.Single(said, a => a.Kind == ActivityKind.GaveUp).Text);
        Assert.Equal(["gb-orb"], restarts.GaveUp);

        // Someone restarts it: Gitberth tries again.
        page.Rig.Engine.SetRunning("gb-orb", DateTime.UtcNow.AddSeconds(5));
        Unhealthy(page, "gb-orb");
        await restarts.PassAsync(CancellationToken.None);
        Assert.Empty(restarts.GaveUp);
        Assert.Equal(4, (await ActivityOfAsync(page, orb)).Count(a => a.Kind == ActivityKind.Restarted));
    }

    [Fact]
    public async Task A_container_made_again_or_gone_starts_afresh_and_turning_restarts_off_forgets_them_all()
    {
        await using var page = new PageRig();
        var restarts = page.Services.GetRequiredService<UnhealthyRestarts>();
        var rules = page.Services.GetRequiredService<HealthRules>();

        // Given up on (three restarts, then a fourth time unhealthy).
        for (var i = 0; i < 4; i++)
        {
            Unhealthy(page, "gb-orb");
            await restarts.PassAsync(CancellationToken.None);
        }
        Assert.Equal(["gb-orb"], restarts.GaveUp);

        // A deploy makes it again: what was counted was the old container's.
        page.Rig.Engine.Recreate("gb-orb");
        Unhealthy(page, "gb-orb");
        await restarts.PassAsync(CancellationToken.None);
        Assert.Empty(restarts.GaveUp);

        // Gone: forgotten. Unhealthy again, then restarts are turned off: forgotten too.
        page.Rig.Engine.Remove("gb-orb");
        await restarts.PassAsync(CancellationToken.None);
        Unhealthy(page, "gb-kanban");
        await restarts.PassAsync(CancellationToken.None);
        await rules.SetRestartUnhealthyAsync(false);
        await restarts.PassAsync(CancellationToken.None);
        Unhealthy(page, "gb-kanban");
        await restarts.PassAsync(CancellationToken.None);
        Assert.Single(await ActivityOfAsync(page, page.Rig.KanbanId), a => a.Kind == ActivityKind.Restarted);
    }

    [Fact]
    public async Task Each_read_and_write_of_a_restart_failing_on_its_own_leaves_the_restart_done()
    {
        await using var page = new PageRig();
        var log = new LogLines<UnhealthyRestarts>();
        page.Services.AddSingleton<Microsoft.Extensions.Logging.ILogger<UnhealthyRestarts>>(log);
        var restarts = page.Services.GetRequiredService<UnhealthyRestarts>();
        var orbId = (string)page.Rig.Engine.Inspect("gb-orb")["Id"]!;

        // Docker can't say when it started, the Activity can't be written, and its app can't be read once it's restarted.
        page.Rig.Engine.BeforeRequest = path => path.EndsWith($"/containers/{orbId}/json", StringComparison.Ordinal) ? throw new HttpRequestException("Docker didn't answer") : Task.CompletedTask;
        await PageSteps.RefuseWritesAsync(page, "ActivityEntries");
        page.Rig.Engine.BeforeCommand = line => line == "restart -t 20 gb-orb" ? PageSteps.LoseAsync(page, "Apps") : Task.CompletedTask;
        Unhealthy(page, "gb-orb");

        await restarts.PassAsync(CancellationToken.None);

        Assert.Contains("restart -t 20 gb-orb", page.Rig.Engine.Commands);
        Assert.Contains(log.All, l => l.StartsWith($"Debug: Couldn't read when {orbId} started", StringComparison.Ordinal));
        Assert.Contains(log.All, l => l.StartsWith("Warning: Couldn't write to the Activity of gb-orb", StringComparison.Ordinal));
        Assert.Contains(log.All, l => l.StartsWith("Debug: Couldn't find gb-orb's app", StringComparison.Ordinal));
        page.Rig.Engine.BeforeCommand = null;
        page.Rig.Engine.BeforeRequest = null;
        await PageSteps.FindAsync(page, "Apps");
    }

    [Fact]
    public async Task A_look_that_fails_as_a_whole_is_logged_and_the_next_one_is_waited_for()
    {
        await using var page = new PageRig();
        var log = new LogLines<UnhealthyRestarts>();
        page.Services.AddSingleton<Microsoft.Extensions.Logging.ILogger<UnhealthyRestarts>>(log);
        var restarts = page.Services.GetRequiredService<UnhealthyRestarts>();
        Unhealthy(page, "gb-orb");
        await PageSteps.LoseAsync(page, "Apps");

        using var stop = new CancellationTokenSource();
        await restarts.StartAsync(stop.Token);
        try
        {
            await Eventually.UntilAsync(() => log.Has("Looking for unhealthy apps failed"), "the failed look logged");
        }
        finally
        {
            stop.Cancel();
            await restarts.StopAsync(CancellationToken.None);
            await PageSteps.FindAsync(page, "Apps");
        }
    }
}
