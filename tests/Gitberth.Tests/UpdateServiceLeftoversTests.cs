using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Images;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Image updates when they don't go as planned: an update or roll back the engine put back, or that ends without a result,
/// in the audit log; a deploy hook's update that changed nothing, didn't work, met another change, couldn't start or
/// couldn't be written down; badges that can't be worked out; a tag that names an older image, or an image of no known
/// age; automatic updates that wait; a tidy-up that fails; the watcher's look that fails; and the live steps' own calls.
/// </summary>
public sealed class UpdateServiceLeftoversTests : IDisposable
{
    private const string Old = "sha256:3a4264520e121176619f54ff867d12774bc81e95e7b84db58d63bccdb6144b81";
    private const string Remote = "sha256:e3d24f6906d0760bf4da0dae872415391ededefad23fd471c47dc53b0ddf3c42";
    private static readonly string New = ImageKit.Id('9');

    private readonly ImageKit.Db _db = new();
    private readonly ImageKit.Engine _engine = new();
    private readonly ImageKit.UpdateSteps _steps;
    private readonly ImageKit.Clock _clock = new(new DateTimeOffset(2026, 11, 7, 12, 0, 0, TimeSpan.Zero));
    private readonly AuditLog _audit = new();
    private readonly LogLines<UpdateService> _log = new();
    private readonly UpdateService _updates;

    public UpdateServiceLeftoversTests()
    {
        _steps = new ImageKit.UpdateSteps(_db);
        _updates = new UpdateService(_steps, ImageKit.Images(_engine, _db), _db, _log, _audit) { Time = _clock };
        _engine.Add(DockerFixtures.Json("image-postgres.json").AsObject());
        _steps.Containers["postgres"] = DockerFixtures.Inspect("postgres");
        _engine.Uses("postgres", Old, "postgres:18");
    }

    public void Dispose()
    {
        _audit.Dispose();
        _db.Dispose();
    }

    // The pull of postgres:18 brings a newer image and moves the tag onto it; a check found it on Docker Hub.
    private void NewerOnDockerHub()
    {
        using (var db = _db.CreateDbContext())
        {
            if (!db.ImageChecks.Any())
            {
                db.ImageChecks.Add(new ImageCheck { Reference = "docker.io/library/postgres:18", RemoteDigest = Remote, CheckedAt = _clock.Now.UtcDateTime });
                db.SaveChanges();
            }
        }
        _engine.Pulls["docker.io/library/postgres:18"] = (ImageKit.Fixture("Images", "pull-postgres-18.jsonl").Split('\n'), () =>
        {
            _engine.Add(ImageKit.Image(New, [], ["postgres@" + Remote], exposed: ["5432/tcp"], volumes: ["/var/lib/postgresql"]));
            _engine.Tag("postgres:18", New);
        });
    }

    private async Task<string> HookAsync(string hook = "CI")
    {
        var before = _steps.Activity.Count;
        await (await _updates.UpdateFromHookAsync("postgres", hook))!;
        return Assert.Single(_steps.Activity.Skip(before)).Text;
    }

    [Fact]
    public async Task Updates_and_roll_backs_the_engine_put_back_are_audited_as_failed_and_one_without_a_result_is_logged()
    {
        NewerOnDockerHub();
        _steps.Result = new PortChangeResult(PortChangeOutcome.RolledBack, "postgres exited with code 1 within 15 s, so Gitberth put the original back.");

        await _updates.Start((await _updates.PrepareAsync("postgres")).Plan!).Completion;
        var failed = await _audit.RecordedAsync(e => e.Action == "app.update.failed");
        Assert.Contains("didn't work, and the engine put the old version back: postgres exited with code 1 within 15 s, so Gitberth put the original back.", failed.Summary);

        var previous = ImageKit.Id('p');
        _engine.Add(ImageKit.Image(previous, []));
        await using (var db = _db.CreateDbContext())
            await db.Apps.ExecuteUpdateAsync(s => s.SetProperty(a => a.PreviousImage, previous));
        await _updates.Start((await _updates.PrepareRollbackAsync("postgres")).Plan!).Completion;
        var rollback = await _audit.RecordedAsync(e => e.Action == "app.update.rolledback");
        Assert.StartsWith("Couldn't roll postgres back: postgres exited with code 1", rollback.Summary);

        // The engine's job ends without a result.
        _steps.Pending = Task.FromException<PortChangeResult>(new InvalidOperationException("The engine stopped."));
        var job = _updates.Start((await _updates.PrepareRollbackAsync("postgres")).Plan!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => job.Completion);
        await _updates.FollowUpOf("postgres");
        Assert.True(_log.Has("The update of postgres ended without a result"));
        await Eventually.UntilAsync(() => _log.Has("Couldn't record the update of postgres"), "the audit's failure to be logged");
    }

    [Fact]
    public async Task A_deploy_hooks_update_says_whether_it_changed_nothing_didnt_work_met_another_change_or_failed()
    {
        NewerOnDockerHub();
        _steps.Result = new PortChangeResult(PortChangeOutcome.NothingChanged, "Another change of it ran first.");
        Assert.Equal("Deploy hook \"CI\": nothing changed. Another change of it ran first.", await HookAsync());

        _steps.Result = new PortChangeResult(PortChangeOutcome.RolledBack, "postgres exited with code 1 within 15 s, so Gitberth put the original back.");
        Assert.Equal("Deploy hook \"CI\": the update didn't work. postgres exited with code 1 within 15 s, so Gitberth put the original back.", await HookAsync());

        // The engine was running another change of it after all, and gives that one back.
        _steps.Result = new PortChangeResult(PortChangeOutcome.Done, "It runs and passed its checks.");
        _steps.Other = (await _updates.PrepareAsync("postgres")).Plan;
        Assert.Equal("Deploy hook \"CI\": another change of it was under way, so nothing was updated", await HookAsync());
        _steps.Other = null;

        _steps.Fails["inspect"] = new HttpRequestException("Docker isn't answering.");
        Assert.Equal("Deploy hook \"CI\": the update failed. Docker isn't answering.", await HookAsync());
        Assert.True(_log.Has("Deploy hook CI couldn't update postgres"));
        _steps.Fails.Clear();

        // What it did can't be written down: logged.
        _steps.Fails["activity"] = new InvalidOperationException("database is locked");
        await (await _updates.UpdateFromHookAsync("postgres", "Nightly"))!;
        Assert.True(_log.Has("Couldn't write what deploy hook Nightly did to postgres"));
        _steps.Fails.Clear();

        // Docker can't say whether a change of it runs: the call fails, and the next one goes ahead.
        _steps.Fails["busy"] = new HttpRequestException("Docker isn't answering.");
        await Assert.ThrowsAsync<HttpRequestException>(() => _updates.UpdateFromHookAsync("postgres", "CI"));
        _steps.Fails.Clear();
        Assert.NotNull(await _updates.UpdateFromHookAsync("postgres", "CI"));
    }

    [Fact]
    public async Task A_badge_that_cant_be_worked_out_is_left_out()
    {
        _engine.OnInspect = _ => throw new HttpRequestException("Docker isn't answering.");

        var badges = await _updates.BadgesAsync([new UpdateSubject("postgres", "postgres:18", Old, false)]);

        Assert.Empty(badges);
        Assert.True(_log.Has("No update badge for postgres"));
    }

    [Fact]
    public async Task A_tag_naming_an_older_image_is_no_update_and_an_image_of_no_known_age_was_built_recently()
    {
        var running = ImageKit.Id('a');
        _engine.Add(ImageKit.Image(running, [], created: "2026-11-05T00:00:00Z"));
        _engine.Add(ImageKit.Image(ImageKit.Id('b'), ["tools:dev"], created: "2026-11-01T00:00:00Z"));
        _steps.Containers["tools"] = ImageKit.Container("tools", "c3", "tools:dev", running);

        Assert.Equal("tools:dev names an older image (built 6 days ago) than the one tools runs, so there's nothing to update.", (await _updates.PrepareAsync("tools")).Blocked);

        _engine.Add(ImageKit.Image(ImageKit.Id('c'), ["kit:dev"], created: ""));
        _steps.Containers["kit"] = ImageKit.Container("kit", "c4", "kit:dev", running);
        Assert.Equal("A newer local image (built recently)", (await _updates.StatusAsync("kit")).Text);
    }

    // An app set to update by itself, on nginx:1.27, with a newer image on Docker Hub.
    private async Task AutoAppAsync()
    {
        var runs = ImageKit.Id('n');
        _engine.Add(ImageKit.Image(runs, ["nginx:1.27"], ["nginx@" + ImageKit.Digest('1')]));
        _steps.Containers["gb-web"] = ImageKit.Container("gb-web", "c0ffee", "nginx:1.27", runs);
        _engine.Uses("gb-web", runs, "nginx:1.27");
        await using (var db = _db.CreateDbContext())
        {
            db.ImageChecks.Add(new ImageCheck { Reference = "docker.io/library/nginx:1.27", RemoteDigest = ImageKit.Digest('2'), CheckedAt = _clock.Now.UtcDateTime });
            await db.SaveChangesAsync();
        }
        _engine.Pulls["docker.io/library/nginx:1.27"] = (["{\"status\":\"Digest: " + ImageKit.Digest('2') + "\"}"], () =>
        {
            _engine.Add(ImageKit.Image(ImageKit.Id('m'), [], ["nginx@" + ImageKit.Digest('2')]));
            _engine.Tag("nginx:1.27", ImageKit.Id('m'));
        });
        await _db.AddAsync(new AppDefinition { Name = "web", Slug = "web", Source = AppSource.Registry, ImageRef = "nginx:1.27", UpdatePolicy = UpdatePolicy.Auto });
    }

    [Fact]
    public async Task Automatic_updates_wait_for_a_plan_that_cant_apply_and_for_one_that_changed_nothing()
    {
        await AutoAppAsync();
        _steps.Blocked = "A change on gb-web waits for you: keep the new one or put the original back.";
        Assert.Empty(await _updates.AutoUpdateAsync(null, default));
        Assert.True(_log.Has("The automatic update of gb-web waits: A change on gb-web waits for you"));

        _steps.Blocked = null;
        _steps.Result = new PortChangeResult(PortChangeOutcome.NothingChanged, "The tag moved again.");
        Assert.Empty(await _updates.AutoUpdateAsync(null, default));
        Assert.True(_log.Has("The automatic update of gb-web waits: The tag moved again."));
        await using var db = _db.CreateDbContext();
        Assert.Equal(UpdatePolicy.Auto, (await db.Apps.SingleAsync(a => a.Slug == "web")).UpdatePolicy);
    }

    [Fact]
    public async Task A_tidy_up_after_an_update_that_fails_is_logged()
    {
        NewerOnDockerHub();
        _steps.Fails["sync"] = new InvalidOperationException("database is locked");

        await _updates.Start((await _updates.PrepareAsync("postgres")).Plan!).Completion;
        await _updates.FollowUpOf("postgres");

        Assert.True(_log.Has("Tidying up after the update of postgres failed"));
    }

    [Fact]
    public async Task The_watchers_look_that_fails_is_logged_and_the_next_one_comes_all_the_same()
    {
        using var broken = new ImageKit.Db();
        await using (var db = broken.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Settings RENAME TO SettingsGone");
        var log = new LogLines<UpdateWatcher>();
        var watcher = new UpdateWatcher(_updates, new SettingsService(broken, ImageKit.Protector()), new GitberthOptions { DataDir = Path.GetTempPath(), OwnContainer = "0123456789ab" },
            log, new FakeClock());

        await watcher.StartAsync(default);
        await Eventually.UntilAsync(() => log.All.Count(l => l.Contains("Checking for image updates failed", StringComparison.Ordinal)) >= 2, "two looks to fail");
        await watcher.StopAsync(default);
    }

    [Fact]
    public async Task The_live_steps_ask_the_change_engine_and_write_Activity()
    {
        await using var page = new PageRig();
        var updates = page.Services.GetRequiredService<UpdateService>();

        await (await updates.UpdateFromHookAsync("gb-orb", "CI"))!;

        await using var db = await page.Rig.Db.CreateDbContextAsync();
        Assert.Contains(await db.Activity.AsNoTracking().ToListAsync(),a => a.Text.StartsWith("Deploy hook \"CI\": nothing was updated.", StringComparison.Ordinal));
    }
}
