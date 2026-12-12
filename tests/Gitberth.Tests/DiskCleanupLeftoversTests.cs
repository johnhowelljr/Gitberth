using System.Net;
using System.Text;
using Gitberth.Apps;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Disk;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Railpack;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What DiskCleanupTests left: a disk that can't be read in the middle of a run (a look's, and Clean up now's); what Clean
/// up now did, kept for a restart as well as the database takes it; Remove these images with one a container uses, one
/// Docker fails on and one gone meanwhile, and with the apps unreadable; the cleanup's own loop failing a look and keeping
/// a dismissal; Railpack's cache freed and failing; a Compose app's keep set; and the state, leftovers and words that
/// can't be read or weren't said.
/// </summary>
public sealed class DiskCleanupLeftoversTests : IAsyncLifetime
{
    private const long GiB = 1L << 30;
    private static readonly DateTime T = new(2026, 11, 20, 4, 0, 0, DateTimeKind.Utc);
    private static readonly DiskSpace Low = new(12 * GiB, 64 * GiB);

    private readonly DiskRig _d = new(T);

    public async Task InitializeAsync() => await _d.TellAsync();

    public Task DisposeAsync()
    {
        _d.Dispose();
        return Task.CompletedTask;
    }

    private static string Id(char c) => "sha256:" + new string(c, 64);

    // The rig's cleanup, with the disk the test reads, a logger, a clock and gitberth-buildkit of the test's.
    private DiskCleanup With(Func<DiskSpace> disk, LogLines<DiskCleanup> log, TimeProvider? time = null, RailpackBuildKit? buildKit = null) =>
        new(TestEngines.Home(api: _d.Api), null, _d.Apps.Pipeline, _d.Apps.Db, _d.Apps.Settings, _d.Choices, _d.Apps.AppLocks, _d.Notifier, _d.Board, log, _d.Audit,
            time: time ?? new ImageKit.Clock(T), actions: _d.Apps.Actions, buildKit: buildKit) { Images = _d.Images, ReadDisk = disk };

    private async Task SqlAsync(string sql)
    {
        await using var db = _d.Apps.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    [Fact]
    public void What_cant_be_read_starts_empty_and_every_answer_has_its_words()
    {
        Assert.Empty(DiskLeftovers.Read("[{\"repo\": \"gitberth/shop\""));
        Assert.Null(DiskState.Parse("{\"last\": [not json").LastResult);
        Assert.Equal(DiskLevel.Low, DiskRules.Told(DiskLevel.Low, DiskNotice.None));
        Assert.Equal("There were no images of deleted apps left.", DiskText.RemovedDeleted(0, 0));
        Assert.Equal("Nothing was removed: a container uses those images. Gitberth removes them once nothing does.", DiskText.RemovedDeleted(0, 2));
    }

    [Fact]
    public async Task A_disk_that_cant_be_read_in_the_middle_of_a_run_fails_it_and_it_waits_its_turn()
    {
        var log = new LogLines<DiskCleanup>();
        var reads = 0;
        var cleanup = With(() => ++reads == 1 ? Low : throw new IOException("The disk's statistics couldn't be read."), log);

        var look = await cleanup.LookAsync(T.AddMinutes(3));

        Assert.Equal(DiskTier.Low, look.Tier);
        Assert.Null(look.Ran);
        Assert.Contains(log.All, l => l.StartsWith("Warning: The disk cleanup (Low) failed", StringComparison.Ordinal));
        // Clean up now says so too.
        var answer = await With(() => throw new IOException("The disk's statistics couldn't be read."), log).CleanNowAsync();
        Assert.False(answer.Ok);
        Assert.StartsWith("Couldn't clean up: ", answer.Message, StringComparison.Ordinal);
        Assert.Contains(log.All, l => l.StartsWith("Warning: Clean up now failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_clean_up_now_did_stands_when_it_cant_be_kept_for_a_restart()
    {
        await SqlAsync("""CREATE TRIGGER no_state BEFORE INSERT ON "Settings" WHEN NEW."Key" = 'disk.state' BEGIN SELECT RAISE(ABORT, 'database is locked'); END;""");
        var log = new LogLines<DiskCleanup>();
        _d.Cache.Bytes = 3 * GiB;

        var answer = await With(() => _d.Disk, log).CleanNowAsync();

        Assert.True(answer.Ok);
        Assert.Contains(log.All, l => l.StartsWith("Warning: The disk cleanup couldn't keep what it did for a restart", StringComparison.Ordinal));
        Assert.Null(await _d.Apps.Settings.GetAsync(SettingKeys.DiskState));
    }

    [Fact]
    public async Task On_podman_whose_names_are_in_full_a_deleted_apps_images_are_known_and_a_live_apps_stay()
    {
        // Podman lists docker.io/gitberth/… for Docker's gitberth/…: a deleted app's images are listed as Docker writes them,
        // and removed by those names; a live app's own stay its own.
        _d.Images.Add(Id('a'), ["docker.io/gitberth/gone:1a2b3c4"], app: "gone");
        _d.Images.Add(Id('b'), ["docker.io/gitberth/blog:2b3c4d5"], app: "blog");
        await _d.Apps.AddAsync(new AppDefinition { Name = "blog", Slug = "blog", Owner = "you", Repo = "blog", CurrentImage = "gitberth/blog:2b3c4d5", CreatedAt = T.AddDays(-1) });

        var listed = Assert.Single(await _d.Cleanup.DeletedAppsAsync());

        Assert.Equal("gone", listed.Slug);
        Assert.Equal(["gitberth/gone:1a2b3c4"], listed.Tags);
    }

    [Fact]
    public void An_image_a_live_app_names_is_kept_by_its_id_however_the_engine_writes_its_tags()
    {
        // The app follows redis:8 and runs gitberth/shop:1a2b3c4; Podman's list has them as docker.io/library/redis:8 and
        // docker.io/gitberth/shop:1a2b3c4. Docker's own form keeps them the same way.
        var list = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["Id"] = Id('r'), ["RepoTags"] = new System.Text.Json.Nodes.JsonArray("docker.io/library/redis:8") },
            new System.Text.Json.Nodes.JsonObject { ["Id"] = Id('s'), ["RepoTags"] = new System.Text.Json.Nodes.JsonArray("docker.io/gitberth/shop:1a2b3c4") },
            new System.Text.Json.Nodes.JsonObject { ["Id"] = Id('d'), ["RepoTags"] = new System.Text.Json.Nodes.JsonArray("postgres:18") },
            new System.Text.Json.Nodes.JsonObject { ["Id"] = Id('o'), ["RepoTags"] = new System.Text.Json.Nodes.JsonArray("docker.io/library/nginx:1.29") });
        AppDefinition[] apps =
        [
            new() { Name = "cache", Slug = "cache", ImageRef = "redis:8" },
            new() { Name = "shop", Slug = "shop", CurrentImage = "gitberth/shop:1a2b3c4" },
            new() { Name = "db", Slug = "db", ImageRef = "docker.io/library/postgres:18" },
        ];

        var kept = DiskCleanup.KeptIds(list, apps, []);

        Assert.Contains(Id('r'), kept);
        Assert.Contains(Id('s'), kept);
        Assert.Contains(Id('d'), kept);
        Assert.DoesNotContain(Id('o'), kept);
    }

    [Fact]
    public async Task Remove_these_images_leaves_one_a_container_uses_one_docker_fails_on_and_one_gone_meanwhile()
    {
        var notes = _d.Images.Add(Id('a'), ["gitberth/notes:1a2b3c4"], app: "notes");
        _d.Images.InUse.Add(notes);
        _d.Images.Add(Id('b'), ["gitberth/shop/web:2b3c4d5"], app: "shop");
        _d.Images.Failing.Add("gitberth/shop/web:2b3c4d5");
        _d.Images.Add(Id('c'), ["gitberth/blog:3c4d5e6"], app: "blog");
        var listed = (await _d.Cleanup.DeletedAppsAsync()).SelectMany(g => g.Tags).ToList();
        // blog's image goes by hand before the cleanup gets to it.
        _d.Images.BeforeRemove = tag =>
        {
            if (tag == "gitberth/blog:3c4d5e6") _d.Images.All.RemoveAll(i => i.Tags.Contains(tag));
            return Task.CompletedTask;
        };

        var answer = await _d.Cleanup.RemoveDeletedAppsImagesAsync(listed);

        Assert.False(answer.Ok);
        Assert.StartsWith("Docker didn't remove the rest: ", answer.Message, StringComparison.Ordinal);
        Assert.EndsWith(" Gitberth tries again at its next cleanup.", answer.Message, StringComparison.Ordinal);
        // What stays and what Docker failed on is the cleanup's to take later: by repo, a Compose app's by its prefix.
        Assert.Equal([("gitberth/notes", false), ("gitberth/shop/", true)], (await _d.LeftoversAsync()).Select(l => (l.Repo, l.Prefix)).OrderBy(l => l.Repo));

        // Only the one a container uses, asked again: nothing removed, and it says why.
        var again = await _d.Cleanup.RemoveDeletedAppsImagesAsync(["gitberth/notes:1a2b3c4"]);
        Assert.Equal((false, "Nothing was removed: a container uses that image. Gitberth removes it once nothing does."), (again.Ok, again.Message));
    }

    [Fact]
    public async Task Remove_these_images_with_the_apps_unreadable_says_nothing_was_removed()
    {
        _d.Images.Add(Id('a'), ["gitberth/notes:1a2b3c4"], app: "notes");
        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Apps\" RENAME TO \"AppsGone\";");

        var answer = await _d.Cleanup.RemoveDeletedAppsImagesAsync(["gitberth/notes:1a2b3c4"]);

        Assert.False(answer.Ok);
        Assert.StartsWith("Docker didn't remove them: ", answer.Message, StringComparison.Ordinal);
        Assert.Single(_d.Images.All);
        await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"AppsGone\" RENAME TO \"Apps\";");
    }

    [Fact]
    public async Task Its_own_loop_keeps_a_dismissal_and_logs_a_look_that_fails()
    {
        var clock = new HeldClock();
        var log = new LogLines<DiskCleanup>();
        _d.Disk = Low;
        var cleanup = With(() => _d.Disk, log, clock);
        using var stop = new CancellationTokenSource();
        await cleanup.StartAsync(stop.Token);
        try
        {
            Assert.Equal(DiskRules.FirstLook, (await clock.NextWaitAsync()).Due);
            clock.Advance(DiskRules.FirstLook);
            Assert.Equal(DiskRules.LookEvery, (await clock.NextWaitAsync()).Due);

            // Someone dismisses the low disk's banner: kept with what the cleanup keeps.
            Assert.True(_d.Board.Dismiss(DiskCleanup.ItemKey));
            Assert.Empty(_d.Board.Shown);

            // Gitberth's settings can't be read: the next look fails, is logged, and the one after is waited for.
            await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\";");
            clock.Advance(DiskRules.LookEvery);
            await Eventually.UntilAsync(() => log.Has("The disk cleanup's look at Docker's disk failed"), "the failed look logged");
            Assert.Equal(DiskRules.LookEvery, (await clock.NextWaitAsync()).Due);
        }
        finally
        {
            stop.Cancel();
            await cleanup.StopAsync(CancellationToken.None);
            await SqlAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"SettingsGone\" RENAME TO \"Settings\";");
        }
    }

    // gitberth-buildkit running, its volume's size as the test gives it, and the docker CLI as the test answers it.
    private RailpackBuildKit BuildKit(Queue<long> sizes, Func<IReadOnlyList<string>, ProcessResult>? answer = null)
    {
        var docker = new DockerCli(_d.Apps.Options)
        {
            Runner = (a, _, _) => Task.FromResult(answer?.Invoke(a) ?? (a is ["container", "inspect", ..]
                ? new ProcessResult(0, $"true {RailpackRelease.BuildKitImage} 0a1b2c3d4e5f\n", "")
                : new ProcessResult(0, "", ""))),
        };
        return new RailpackBuildKit(TestEngines.Home(api: new DockerApi("unix:///var/run/docker.sock", new VolumeSizes(sizes)), cli: docker), _d.Apps.Options, NullLogger<RailpackBuildKit>.Instance);
    }

    private sealed class VolumeSizes(Queue<long> sizes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath == "/version" ? DockerFixtures.Text("version.json")
                : """{"VolumeUsage":0,"Volumes":[{"Name":"gitberth-buildkit","UsageData":{"RefCount":1,"Size":""" + (sizes.Count > 1 ? sizes.Dequeue() : sizes.Peek()) + "}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Railpacks_cache_freed_is_in_the_audit_log_and_one_that_cant_be_cleared_is_said()
    {
        var log = new LogLines<DiskCleanup>();
        using var freeing = BuildKit(new Queue<long>([2 * GiB, 1 * GiB]));

        var answer = await With(() => _d.Disk, log, buildKit: freeing).CleanNowAsync();

        Assert.True(answer.Ok);
        var entry = Assert.Single(_d.Audit.Entries, e => e.Action == "settings.disk.cleaned");
        Assert.Contains(entry.Changes, c => c.Field == "Railpack's build cache");

        // Docker can't be asked about it: the run says so, and isn't one that freed nothing.
        using var failing = BuildKit(new Queue<long>([GiB]), a => a is ["container", "inspect", ..] ? throw new InvalidOperationException("The docker CLI was interrupted.") : null!);
        var failed = await With(() => _d.Disk, log, buildKit: failing).CleanNowAsync();
        Assert.False(failed.Ok);
        Assert.Contains(log.All, l => l.StartsWith("Warning: The disk cleanup couldn't clear Railpack's build cache: The docker CLI was interrupted.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_compose_apps_releases_beyond_its_keep_set_are_tidied_by_the_daily_run()
    {
        var shop = await _d.Apps.AddAsync(new AppDefinition { Name = "shop", Slug = "shop", Source = AppSource.Compose, CurrentImage = "gitberth/shop/web:bbbbbbb" });
        var old = new Deployment { AppId = shop, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, ImageTag = "gitberth/shop/web:aaaaaaa" };
        await _d.Apps.AddAsync(old);
        var ran = new Deployment { AppId = shop, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, ImageTag = "gitberth/shop/web:bbbbbbb" };
        await _d.Apps.AddAsync(ran);
        var releases = ComposeReleases.For(_d.Apps.Options, "shop");
        foreach (var (id, deployment) in new[] { ("aaaaaaa", old.Id), ("bbbbbbb", ran.Id) })
        {
            Directory.CreateDirectory(releases.Dir(id));
            File.WriteAllText(Path.Combine(releases.Dir(id), ComposeReleases.ResolvedName(deployment)), "{}");
        }

        var answer = await _d.Cleanup.CleanNowAsync();

        Assert.True(answer.Ok);
        Assert.True(Directory.Exists(releases.Dir("bbbbbbb")));
    }
}
