using System.Collections.Concurrent;
using System.Net.Http;
using System.Reflection;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Health;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The apps' records when something under them fails or is rare: Activity's words for every deploy and change, a store of
/// events that can't be read, saved data that isn't JSON, Docker failing while a container is adopted or read, the
/// databases that can't be let go of, the settings flow's own host, and the row sync's background work going wrong.
/// </summary>
public sealed class AppsLeftoversTests
{
    private static async Task SqlAsync(AppsRig rig, string sql)
    {
        await using var db = rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private static Task LoseAsync(AppsRig rig, string table) => SqlAsync(rig, $"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");

    [Fact]
    public async Task Activity_says_every_deploy_and_change_in_words_and_does_without_events_it_cant_read()
    {
        using var rig = new AppsRig();
        var at = DateTime.UtcNow.AddMinutes(-5);
        await rig.AddAsync(new Deployment { AppId = rig.OrbId, Status = DeployStatus.RolledBack, QueuedAt = at, CommitSha = "1d2948cc693a" });
        await rig.AddAsync(new Deployment { AppId = rig.OrbId, Status = DeployStatus.Cancelled, QueuedAt = at.AddSeconds(1) });
        foreach (var (outcome, kind) in new[]
                 {
                     (ChangeOutcome.RolledBack, ChangeKind.Ports), (ChangeOutcome.NothingChanged, ChangeKind.Settings),
                     (ChangeOutcome.NeedsDecision, ChangeKind.Update), (ChangeOutcome.Done, ChangeKind.Create),
                 })
            await rig.AddAsync(new ContainerChangeEntry
            {
                ContainerName = "gb-orb", Summary = "published 80/tcp", OldName = "gb-orb_old", TempName = "gb-orb_new", Outcome = outcome, Kind = kind, StartedAt = at,
            });

        var recent = await rig.Activity.RecentDeploysAsync(at.AddMinutes(-1), 20);
        Assert.Contains(recent, r => r.Item.Text.EndsWith("failed, and the running version stayed", StringComparison.Ordinal));
        Assert.Contains(recent, r => r.Item.Text.EndsWith("cancelled", StringComparison.Ordinal));
        Assert.Contains(recent, r => r.Item.Text == "port change: published 80/tcp (undone: the original is back)");

        // The store of Docker's events can't be read (a folder where its file should be): the tab shows the rest.
        var options = new GitberthOptions { DataDir = Path.Combine(rig.Options.DataDir, "broken") };
        Directory.CreateDirectory(Path.Combine(options.DataDir, "stats.db"));
        var activity = new ActivityLog(rig.Db, new StatsStore(options));
        var items = (await activity.ForAsync("gb-orb", rig.OrbId)).Select(i => i.Text).ToList();
        Assert.Contains(items, t => t.EndsWith(") cancelled", StringComparison.Ordinal));
        Assert.Contains("Settings change: published 80/tcp (nothing changed)", items);
        Assert.Contains("Published 80/tcp (waits for you: keep the new one or put the original back)", items);
        Assert.Contains("Created: published 80/tcp (done)", items);
    }

    [Fact]
    public void Saved_extras_and_secret_names_that_arent_json_read_as_none()
    {
        Assert.Null(GitExtras.Parse("{not json"));
        Assert.Empty(GitAppSettings.SecretKeysOf(new AppDefinition { SecretKeys = "[not json" }));
    }

    [Fact]
    public async Task A_container_adopted_while_docker_cant_read_its_image_or_settings_is_kept_without_them()
    {
        using var rig = new AppsRig();
        // Its image can't be read: the snapshot is made from the container alone.
        rig.Engine.BeforeRequest = path => path.Contains("/images/", StringComparison.Ordinal)
            ? throw new HttpRequestException("Docker isn't answering.") : Task.CompletedTask;
        var index = await rig.Catalog.AdoptAsync("sample-index");
        Assert.NotNull(await rig.Catalog.SnapshotAsync(index.Id));
        rig.Engine.BeforeRequest = null;

        // Its settings can't be read at all: it's adopted without a snapshot.
        typeof(AppCatalog).GetField("<ReadSettings>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(rig.Catalog, (Func<JsonObject, JsonObject?, ContainerSettings>)((_, _) => throw new InvalidOperationException("A setting Gitberth can't read.")));
        var hono = await rig.Catalog.AdoptAsync("sample-bun-hono");
        Assert.Null(await rig.Catalog.SnapshotAsync(hono.Id));

        // A snapshot that isn't JSON any more reads as none.
        await using (var db = rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == index.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.SpecProtected, rig.Protector.Protect("{not json")));
        Assert.Null(await rig.Catalog.SnapshotAsync(index.Id));

        // Its own data: which variables are secret, kept on its row.
        var options = await rig.Catalog.OptionsAsync("sample-index");
        var saved = await rig.Catalog.SaveOptionsAsync("sample-index", options with { SecretKeys = ["NGINX_VERSION"] });
        Assert.Equal(["NGINX_VERSION"], saved.SecretKeys);
        Assert.Empty((await rig.Catalog.SaveOptionsAsync("sample-index", saved with { SecretKeys = [] })).SecretKeys);

        // Read while Docker stops answering for it between the list and the page's own look: the page has what the list says.
        var id = ContainerPorts.Str(rig.Engine.Inspect("sample-index"), "Id");
        var looks = 0;
        rig.Engine.BeforeRequest = path => path.Contains(id, StringComparison.Ordinal) && Interlocked.Increment(ref looks) > 1
            ? throw new HttpRequestException("Docker isn't answering.") : Task.CompletedTask;
        var view = await rig.Catalog.GetAsync("sample-index", "");
        Assert.NotNull(view);
        Assert.Null(view.Inspect);
    }

    // Another container's adoption saves the same slug first: this one's insert is refused, and it takes the next free slug.
    private sealed class SlugTakenFirst(AppsRig rig) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private int _done;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AppDefinition>().Any(e => e.State == EntityState.Added && e.Entity.Slug == "sample-index")
                && Interlocked.Exchange(ref _done, 1) == 0)
                await rig.AddAsync(new AppDefinition { Name = "other", Slug = "sample-index", Source = AppSource.Existing, Container = "sample-index-other" });
            return result;
        }
    }

    private sealed class Intercepted(AppsRig rig) : IDbContextFactory<GitberthDb>
    {
        private readonly DbContextOptions<GitberthDb> _options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={rig.Options.DbPath}")
            .AddInterceptors(new SlugTakenFirst(rig)).Options;

        public GitberthDb CreateDbContext() => new(_options);
    }

    [Fact]
    public async Task Two_containers_adopted_at_once_never_share_a_slug()
    {
        using var rig = new AppsRig();
        var catalog = new AppCatalog(new Intercepted(rig), rig.Network, rig.Book, rig.Apps, rig.Stats, rig.Titles, rig.Health, rig.Restarts, rig.Journal, rig.Cli,
            rig.Domains, rig.Protector, rig.Options, rig.Activity, new Lazy<Images.UpdateService>(() => throw new InvalidOperationException("No update checks here.")),
            NullLogger<AppCatalog>.Instance) { ReadSettings = AppsRig.ReadSettings };

        var row = await catalog.AdoptAsync("sample-index");

        Assert.Equal("sample-index-2", row.Slug);
    }

    [Fact]
    public async Task An_app_forgotten_while_its_databases_cant_be_read_is_forgotten_all_the_same()
    {
        using var rig = new AppsRig();
        var index = await rig.Catalog.AdoptAsync("sample-index");
        await LoseAsync(rig, "ManagedDatabases");

        await rig.Catalog.ForgetAsync(index.Id);

        Assert.Null(await rig.RowAsync(a => a.Id == index.Id));
    }

    [Fact]
    public async Task The_settings_flows_host_keeps_snapshots_marks_changes_pending_and_brings_domains_in_line()
    {
        using var rig = new AppsRig();
        var host = new AppSettingsHost(rig.Catalog, rig.Apps, new Lazy<AppActions>(() => rig.Actions), rig.AppLocks, rig.Domains, rig.Health, rig.Restarts,
            rig.Protector, rig.Db, rig.Options, rig.Activity);
        var index = await rig.Catalog.AdoptAsync("sample-index");
        var snapshot = new AppSnapshot(new ContainerSettings { Image = "nginx:1.27" }, []);

        await host.SaveSnapshotAsync(index.Id, snapshot, CancellationToken.None);
        Assert.Equal("nginx:1.27", (await host.SnapshotAsync(index.Id, CancellationToken.None))!.Settings.Image);

        await host.MarkPendingAsync(rig.OrbId, CancellationToken.None);
        Assert.True((await rig.RowAsync(a => a.Id == rig.OrbId))!.ConfigChangePending);

        // Its domains are brought in line when domains are on (here without a Cloudflare token: nothing reaches Cloudflare).
        await rig.AddAsync(new CustomDomain { AppId = rig.OrbId, Hostname = "orb.example.com" });
        await rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        Assert.NotNull(await host.SyncDomainsAsync(rig.OrbId, CancellationToken.None));
    }

    [Fact]
    public async Task The_row_syncs_background_work_ends_quietly_on_a_stop_and_says_why_when_it_fails()
    {
        using var rig = new AppsRig();
        var log = new LogLines<AppSync>();
        var sync = new AppSync(rig.Events, rig.Catalog, rig.Db, rig.Journal, rig.Network, rig.Activity, log);
        var stopping = typeof(AppSync).GetField("_stopping", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var looking = (ConcurrentDictionary<string, byte>)typeof(AppSync).GetField("_looking", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sync)!;
        void Started(string container) => typeof(AppSync).GetMethod("OnStarted", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sync, [container]);
        void Ended(string container) => typeof(AppSync).GetMethod("OnEnded", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sync,
            [new ContainerChange { ContainerName = container, Summary = "", OldId = "", OldName = "", TempName = "", OldRestartPolicy = "", Outcome = ChangeOutcome.Done }]);

        // Gitberth stopping while a start or a change's end is followed: nothing is said.
        stopping.SetValue(sync, new CancellationToken(canceled: true));
        Started("sample-index");
        Ended("sample-index");
        await Eventually.UntilAsync(() => looking.IsEmpty, "the start's look to end");

        // The apps can't be read: each says why.
        stopping.SetValue(sync, CancellationToken.None);
        await LoseAsync(rig, "Apps");
        Started("sample-index");
        Ended("sample-index");
        await Eventually.UntilAsync(() => log.Has("Reading sample-index again after its start failed") && log.Has("Bringing sample-index's row in line after its change failed"),
            "both failures to be logged");
    }
}
