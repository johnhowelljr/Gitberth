using System.Diagnostics;
using System.Formats.Tar;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gitberth.Apps;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Network;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Restoring when what's around it fails or differs. A whole restore: this host's warnings (a port, an architecture, an
/// older Docker, too little disk, a Docker too old to restore on), a network with its own addresses and the LAN one, a pull
/// by digest a registry refuses, a database server here but stopped and slow to answer, a container on another's network, a
/// helper that won't go, a restore started twice at once, Gitberth's own container unknown. Picks: a backup whose apps
/// can't be read, an app back with its networks, Redis, config files and a domain another app has, a copy's saved settings,
/// a database taken out of a dump that fails at both ends, a replaced app whose server stopped, picks cut short, a database
/// server and a container with a host folder, a Compose copy whose folder is here, kept uploads. And the inventory's
/// Redis, shared folders, MySQL and untagged images; the plan and log files; folders that can't be removed.
/// </summary>
public sealed class RestoreLeftoversTests
{
    private const string Secret = "s3cr3t-api-key";
    private const string Commit = "1d2948cc693a6d766f2145dc07e52dc2c8f718ae";
    private static readonly string A64 = new('a', 64);
    private static readonly string B64 = new('b', 64);
    private static readonly JsonSerializerOptions SnapshotJson = new() { Converters = { new JsonStringEnumConverter() } };

    private static async Task<byte[]> FileAsync(BackupHost old)
    {
        var service = old.Backup();
        var items = await service.ItemsAsync();
        var ticket = await service.StartSaveAsync(new BackupChoice(items.Select(i => i.Id).ToHashSet(), false), BackupHost.Passphrase);
        var file = new MemoryStream();
        await service.WriteAsync(service.Claim(ticket.Id)!, file, default);
        return file.ToArray();
    }

    private static void Postgres(BackupTestEngine engine)
    {
        engine.AddImage("sha256:pg", "postgres:18", "postgres@sha256:" + A64);
        engine.Registry["postgres:18"] = "sha256:" + A64;
    }

    private static JsonObject Stopped() => new() { ["Running"] = false, ["Paused"] = false, ["Status"] = "exited" };

    private static RestoreService Restore(BackupHost host, ILogger<RestoreService>? log = null, DomainService? domains = null) =>
        new(TestEngines.Home(backup: host.Engine), host.Db, host.Options, host.Gate, log ?? NullLogger<RestoreService>.Instance, host.App, host.Protector, domains: domains)
        {
            ExitDelay = TimeSpan.Zero, DatabaseReady = TimeSpan.FromSeconds(5),
        };

    private static async Task<(RestoreStatus Status, string Log)> RunAsync(RestoreService restore, int failed, params RestorePick[] picks)
    {
        await restore.StartAsync(BackupHost.Passphrase, picks);
        await restore.PhaseOne;
        var log = string.Join("\n", restore.LogLines(0));
        var status = restore.Status()!;
        Assert.True(status.Finished && status.Failed == failed, log);
        Assert.DoesNotContain(Secret, log);
        return (status, log);
    }

    private static RestoreStepView Step(RestoreStatus status, string id) => status.Steps.Single(s => s.Id == id);

    // The host the apps' backup is made on: a Postgres server (db), and the Git app site with its container, a volume of
    // files, a host port, a domain, a network it joined, a database on db, its own Redis, two config files and saved
    // container settings (its volume, a host folder it reads, a tmpfs, its port).
    /// <param name="whole">Its server dumped whole, as a Gitberth before databases were saved apart did (pg_dumpall).</param>
    private static async Task<(byte[] File, string Item)> SiteAsync(bool whole = false)
    {
        using var old = new BackupHost(migrated: true);
        var engine = old.Engine;
        engine.PgListFails = whole;
        Postgres(engine);
        engine.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=" + Secret], volumes: ["db-data:/var/lib/postgresql"]);
        var container = engine.AddContainer("gb-site", "gitberth/site:1d2948c", "sha256:site", volumes: ["gb-site-data:/app/data"],
            labels: new Dictionary<string, string> { ["gitberth.app"] = "site" }, hostPort: 8081);
        engine.AddVolume("gb-site-data", "marker-5be1 the site's files");
        var protector = old.Protector;
        var settings = ContainerSettingsJson.Read(container, null);
        settings = settings with
        {
            Mounts = [.. settings.Mounts, new MountSetting(MountKind.Bind, "/srv/shared", "/shared", ReadOnly: true), new MountSetting(MountKind.Tmpfs, "", "/cache", TmpfsBytes: 1 << 20)],
        };
        var snapshot = protector.Protect(JsonSerializer.Serialize(new AppSnapshot(settings, [new NetworkJoin("media", ["site"])]), SnapshotJson));
        int id;
        await using (var db = old.Db.CreateDbContext())
        {
            var site = new AppDefinition
            {
                Name = "site", Slug = "site", Owner = "acme", Repo = "site", Branch = "main", CurrentCommit = Commit, SpecProtected = snapshot,
                Ports = [new PortMapping { ContainerPort = 80, HostPort = 8081, IsWeb = true }],
                Volumes = [new VolumeMount { Source = "data", Target = "/app/data" }],
                Domains = [new CustomDomain { Hostname = "site.example.com" }],
                Networks = [new AppNetwork { Network = "media", Alias = "site" }],
            };
            db.Apps.Add(site);
            await db.SaveChangesAsync();
            id = site.Id;
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                AppId = id, Kind = DatabaseKind.Postgres, Server = "db", Name = "site", Role = "site", ProtectedPassword = protector.Protect(Secret), Variable = "DATABASE_URL",
            });
            db.ManagedDatabases.Add(new ManagedDatabase { AppId = id, Kind = DatabaseKind.Redis, Server = "gb-site-redis", Name = "site-redis", Variable = "REDIS_URL", Created = true });
            db.ConfigFiles.AddRange(
                new ConfigFile { AppId = id, Path = "/etc/site/a.conf", ContentProtected = protector.Protect("a = 1") },
                new ConfigFile { AppId = id, Path = "/etc/site/b.conf", ContentProtected = protector.Protect("b = 2") });
            db.Deployments.Add(new Deployment { AppId = id, Trigger = DeployTrigger.Webhook, Status = DeployStatus.Succeeded, CommitSha = Commit });
            await db.SaveChangesAsync();
        }
        return (await FileAsync(old), $"app:{id}");
    }

    // The Gitberth the apps come back into: an app of its own (blog, which has site's domain), the same Postgres server.
    private static async Task<BackupHost> HereAsync(Func<GitberthDb, BackupHost, Task>? more = null)
    {
        var host = new BackupHost();
        host.Engine.AddImage("sha256:pg", "postgres:18", "postgres@sha256:" + A64);
        host.Engine.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=" + Secret], volumes: ["db-data:/var/lib/postgresql"]);
        await using var db = host.Db.CreateDbContext();
        db.Apps.Add(new AppDefinition { Name = "blog", Slug = "blog", Domains = [new CustomDomain { Hostname = "site.example.com" }] });
        await db.SaveChangesAsync();
        if (more is not null) await more(db, host);
        return host;
    }

    // site is here: running on its volume, its own database on db.
    private static async Task SiteHereAsync(GitberthDb db, BackupHost here)
    {
        here.Engine.AddContainer("gb-site", "gitberth/site:9c41d07", "sha256:site", volumes: ["gb-site-data:/app/data"],
            labels: new Dictionary<string, string> { ["gitberth.app"] = "site" }, hostPort: 8081);
        here.Engine.AddVolume("gb-site-data", "the files it has now");
        here.Engine.PgNames.AddRange(["d:site", "r:site"]);
        var site = new AppDefinition
        {
            Name = "site", Slug = "site", Owner = "acme", Repo = "site", Branch = "main", CurrentCommit = "9c41d07" + new string('0', 33),
            Ports = [new PortMapping { ContainerPort = 80, HostPort = 8081, IsWeb = true }],
        };
        db.Apps.Add(site);
        await db.SaveChangesAsync();
        db.ManagedDatabases.Add(new ManagedDatabase { AppId = site.Id, Kind = DatabaseKind.Postgres, Server = "db", Name = "site", Role = "site", Variable = "DATABASE_URL" });
        await db.SaveChangesAsync();
    }

    // ---- the whole backup ----

    [Fact]
    public async Task A_whole_restore_warns_about_this_host_and_gets_past_a_refused_pull_a_stopped_server_and_a_helper_that_wont_go()
    {
        using var old = new BackupHost();
        old.Files("old-machine");
        var e = old.Engine;
        Postgres(e);
        e.AddImage("sha256:web", "nginx:1.29", "nginx@sha256:" + B64);
        e.Registry["nginx:1.29"] = "sha256:" + B64;
        // A network with addresses of its own, and the LAN one (the old machine's LAN).
        e.Networks.Add(new JsonObject
        {
            ["Name"] = "appnet", ["Driver"] = "bridge",
            ["IPAM"] = new JsonObject
            {
                ["Driver"] = "default", ["Config"] = new JsonArray(new JsonObject { ["Subnet"] = "172.30.0.0/16" }), ["Options"] = new JsonObject { ["mode"] = "static" },
            },
        });
        e.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=" + Secret], volumes: ["db-data:/var/lib/postgresql"], networks: ["appnet"]);
        var web = e.AddContainer("web", "nginx:1.29", "sha256:web", volumes: ["web-data:/usr/share/nginx/html"], networks: ["appnet", LanAddresses.Network], hostPort: 8081);
        e.AddVolume("web-data", "marker-5be1 web page");
        e.Sizes["web-data"] = 1L << 52;
        // A container on web's network, named by web's ID.
        var side = e.AddContainer("side", "nginx:1.29", "sha256:web");
        side["HostConfig"]!["NetworkMode"] = "container:" + ((string)web["Id"]!)[..12];
        var file = await FileAsync(old);

        using var host = new BackupHost();
        Postgres(host.Engine);
        host.Engine.Architecture = "aarch64";
        host.Engine.DockerVersion = "28.5.1";
        host.Engine.AddContainer("other", "caddy:2", "sha256:caddy", hostPort: 8081);
        host.Engine.AddContainer("db", "postgres:18", "sha256:pg", running: false, env: ["POSTGRES_PASSWORD=" + Secret], volumes: ["db-data:/var/lib/postgresql"]);
        host.Engine.Failing["pull docker.io/library/nginx sha256:"] = "manifest unknown";
        host.Engine.Failing["rm gitberth-helper-restore-"] = "removal of container is already in progress";
        var probes = 0;
        host.Engine.Exec = (_, command, _, _) => command[0] == "pg_isready" && Interlocked.Increment(ref probes) == 1
            ? throw new DockerApiException(409, "Container db is restarting, wait until the container is running")
            : Task.FromResult<ExecResult?>(null);
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var check = await restore.CheckAsync(BackupHost.Passphrase);
        var warnings = check.Summary!.Warnings;
        Assert.Contains(warnings, w => w.Kind == RestoreWarningKind.PortTaken && w.Message == "Port 8081 is taken here by other: web can't use it until it's free.");
        Assert.Contains(warnings, w => w.Kind == RestoreWarningKind.ArchitectureDiffers && w.Message.Contains("this host is aarch64", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Kind == RestoreWarningKind.DockerTooOld && !w.Blocks && w.Message.StartsWith("This host's Docker (28.5.1)", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Kind == RestoreWarningKind.NeedsSpace);

        await restore.StartAsync(BackupHost.Passphrase);
        await restore.PhaseOne;
        var status = restore.Status()!;
        var log = string.Join("\n", restore.LogLines(0));
        Assert.True(status.Failed == 0, log);
        Assert.Equal(RestoreStepState.Skipped, Step(status, "network:" + LanAddresses.Network).State);
        Assert.Equal("172.30.0.0/16", (string?)host.Engine.Networks.Single(n => (string?)n["Name"] == "appnet")["IPAM"]!["Config"]![0]!["Subnet"]);
        Assert.Equal("static", (string?)host.Engine.Networks.Single(n => (string?)n["Name"] == "appnet")["IPAM"]!["Options"]!["mode"]);
        Assert.Contains("trying its tag", log);
        Assert.Contains("pull docker.io/library/nginx 1.29", host.Engine.Calls);
        Assert.Contains("start db", host.Engine.Calls);
        Assert.Equal(2, probes);
        Assert.Equal("container:web", (string?)host.Engine.Containers["side"]["HostConfig"]!["NetworkMode"]);
    }

    [Fact]
    public async Task Docker_older_than_25_blocks_the_restore_and_a_disk_that_cant_be_measured_says_nothing_about_space()
    {
        using var old = new BackupHost();
        old.Engine.AddContainer("tool", "busybox:1", "sha256:bb", running: false);
        var file = await FileAsync(old);
        using var host = new BackupHost();
        host.Engine.Api = new Version(1, 43);
        host.Engine.DockerVersion = "24.0.7";
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var check = await restore.CheckAsync(BackupHost.Passphrase);
        var blocking = Assert.Single(check.Summary!.Warnings, w => w.Blocks);
        Assert.Equal("Restoring needs Docker 25 or later; this host has Docker 24.0.7.", blocking.Message);
        var why = await Assert.ThrowsAsync<InvalidOperationException>(() => restore.StartAsync(BackupHost.Passphrase));
        Assert.Equal(blocking.Message, why.Message);

        // A data folder whose disk can't be measured (it isn't there): nothing said about space.
        var gone = new RestoreService(TestEngines.Home(backup: new BackupTestEngine()), host.Db, new GitberthOptions { DataDir = Path.Combine(host.Options.DataDir, "gone", "data") }, new RestoreGate(),
            NullLogger<RestoreService>.Instance);
        var warnings = await gone.WarningsAsync(new BackupManifest { Volumes = [new SavedVolume { Name = "v", Part = "volume/v", Bytes = 1 }] }, default);
        Assert.DoesNotContain(warnings, w => w.Kind == RestoreWarningKind.NeedsSpace);
    }

    [Fact]
    public async Task A_whole_restore_started_twice_at_once_runs_once()
    {
        using var old = new BackupHost();
        old.Engine.AddImage("sha256:web", "nginx:1.29", "nginx@sha256:" + B64);
        old.Engine.Registry["nginx:1.29"] = "sha256:" + B64;
        old.Engine.AddContainer("web", "nginx:1.29", "sha256:web", volumes: ["web-data:/usr/share/nginx/html"]);
        old.Engine.AddVolume("web-data", "marker-5be1 web page");
        var file = await FileAsync(old);
        using var host = new BackupHost();
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(file), default);
        // The first start is held while it looks at this host; the second goes through meanwhile.
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var looks = 0;
        host.Engine.InspectFails = _ =>
        {
            if (Interlocked.Increment(ref looks) == 1)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
            return null;
        };

        var first = Task.Run(() => restore.StartAsync(BackupHost.Passphrase));
        Assert.True(held.Wait(TimeSpan.FromSeconds(30)));
        await restore.StartAsync(BackupHost.Passphrase);
        release.Set();

        var why = await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal("A restore is running.", why.Message);
        await restore.PhaseOne;
        Assert.Equal(0, restore.Status()!.Failed);
        Assert.Single(host.Engine.Calls, c => c == "create web");
    }

    [Fact]
    public async Task A_restore_on_a_Gitberth_not_running_in_a_container_stops_after_its_check_and_says_why()
    {
        using var old = new BackupHost();
        old.Engine.AddContainer("web", "nginx:1.29", "sha256:web", volumes: ["web-data:/usr/share/nginx/html"]);
        old.Engine.AddVolume("web-data", "marker-5be1 web page");
        var file = await FileAsync(old);
        using var host = new BackupHost();
        var log = new LogLines<RestoreService>();
        var restore = new RestoreService(TestEngines.Home(backup: host.Engine), host.Db, new GitberthOptions { DataDir = host.Options.DataDir }, host.Gate, log, host.App)
        {
            ExitDelay = TimeSpan.Zero, DatabaseReady = TimeSpan.FromSeconds(5),
        };
        await restore.ReceiveAsync(new MemoryStream(file), default);

        await restore.StartAsync(BackupHost.Passphrase);
        await restore.PhaseOne;

        var status = restore.Status()!;
        Assert.True(status.Finished);
        Assert.Equal(RestoreStepState.Done, Step(status, "check").State);
        Assert.Contains(restore.LogLines(0), l => l.Contains("The restore stopped: Volumes are filled by a helper of Gitberth's own image", StringComparison.Ordinal));
        Assert.True(log.Has("The restore stopped"));
        Assert.False(host.Gate.Holding);
        Assert.Equal(0, host.App.Stops);
    }

    // A file made by hand: its manifest's bytes as its one part.
    private static async Task<byte[]> MadeAsync(byte[] manifest)
    {
        using var key = BackupKey.ForNewFile(BackupHost.Passphrase, 1000, 4096);
        var output = new MemoryStream();
        using (var writer = new BackupWriter(output, key))
        {
            await writer.WritePartAsync(BackupPartKind.Manifest, "manifest.json", manifest.Length, new MemoryStream(manifest), default);
            await writer.FinishAsync(default);
        }
        return output.ToArray();
    }

    [Fact]
    public async Task A_manifest_that_isnt_JSON_is_a_damaged_file_and_a_database_whose_dump_isnt_in_the_file_fails_its_step()
    {
        using var host = new BackupHost();
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(await MadeAsync("{ not json"u8.ToArray())), default);
        Assert.Equal(UploadProblem.Damaged, (await restore.CheckAsync(BackupHost.Passphrase)).Problem);

        var saved = new BackupTestEngine();
        var image = saved.AddImage("sha256:pg", "postgres:18", "postgres@sha256:" + A64);
        var inspect = saved.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=" + Secret], volumes: ["db-data:/var/lib/postgresql"]);
        var manifest = new BackupManifest
        {
            Host = "homelab", SavedAt = DateTime.UtcNow, GitberthVersion = "1.12.0", Architecture = "x86_64", DockerVersion = "29.0.1",
            Containers = [new SavedContainer { Name = "db", How = ComesBack.Database, Inspect = inspect, Image = image, Running = true, Item = "container:db" }],
            Databases = [new SavedDatabase("db", "postgres", "postgres", "pg_dumpall -U postgres", "dump/db", ["db-data"])],
        };
        await restore.ReceiveAsync(new MemoryStream(await MadeAsync(manifest.ToBytes())), default);
        await restore.StartAsync(BackupHost.Passphrase);
        await restore.PhaseOne;

        var database = Step(restore.Status()!, "database:db");
        Assert.Equal((RestoreStepState.Failed, "Its dump isn't in the file."), (database.State, database.Note));
        Assert.Contains("start db", host.Engine.Calls);
    }

    // ---- picks ----

    [Fact]
    public async Task A_backup_whose_apps_cant_be_read_offers_them_as_unreadable_and_a_wrong_passphrase_starts_nothing()
    {
        string item;
        using var old = new BackupHost(); // its database made without migrations: a copy of it can't be migrated to read its apps
        await using (var db = old.Db.CreateDbContext())
        {
            var site = new AppDefinition { Name = "site", Slug = "site", Owner = "acme", Repo = "site" };
            db.Apps.Add(site);
            await db.SaveChangesAsync();
            item = $"app:{site.Id}";
        }
        var file = await FileAsync(old);
        using var host = await HereAsync();
        var log = new LogLines<RestoreService>();
        var restore = Restore(host, log);
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var check = await restore.CheckAsync(BackupHost.Passphrase);
        Assert.Equal(UploadProblem.None, check.Problem);
        Assert.Equal("Its settings couldn't be read from this backup, so it can't be restored.", check.Targets!.Single(t => t.ItemId == item).Note);
        Assert.True(log.Has("The backup's apps couldn't be read from its own data"));

        var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() => restore.StartAsync("not the passphrase at all", [new RestorePick(item, RestoreAction.Restore)]));
        Assert.NotNull(wrong.InnerException);
        Assert.Null(restore.Status());
    }

    [Fact]
    public async Task A_picked_app_comes_back_with_its_network_redis_and_config_files_and_leaves_off_a_domain_another_app_has()
    {
        var (file, item) = await SiteAsync();
        using var host = await HereAsync();
        host.Engine.Failing["rm gitberth-helper-restore-"] = "removal of container is already in progress";
        using var rig = new AppsRig();
        await rig.Settings.SetAsync(Services.SettingKeys.DomainsEnabled, "true");
        var closed = new RestoreGate();
        closed.Close();
        var domains = new DomainService(rig.Db, rig.Settings, new CloudflareApi(new FakeHttp()), new TunnelLocator(rig.Home), rig.Home, NullLogger<DomainService>.Instance,
            restoreGate: closed);
        var restore = Restore(host, domains: domains);
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var (status, log) = await RunAsync(restore, 0, new RestorePick(item, RestoreAction.Restore));

        Assert.Equal("Synced.", Step(status, item + ":domains").Note);
        Assert.Contains("site.example.com is another app's here, so it's left off", Step(status, item + ":app").Note);
        await using var db = host.Db.CreateDbContext();
        var site = await db.Apps.Include(a => a.Networks).Include(a => a.Domains).SingleAsync(a => a.Slug == "site");
        Assert.Equal(("media", "site"), (Assert.Single(site.Networks).Network, site.Networks[0].Alias));
        Assert.Empty(site.Domains);
        var redis = await db.ManagedDatabases.SingleAsync(d => d.AppId == site.Id && d.Kind == DatabaseKind.Redis);
        Assert.Equal(("gb-site-redis", "site-redis", "REDIS_URL"), (redis.Server, redis.Name, redis.Variable));
        var configs = await db.ConfigFiles.Where(f => f.AppId == site.Id).OrderBy(f => f.Id).ToListAsync();
        Assert.Equal(["/etc/site/a.conf", "/etc/site/b.conf"], configs.Select(f => f.Path));
        // Its saved settings were written again for this Gitberth (its config files' mounts are its own here).
        var snapshot = JsonSerializer.Deserialize<AppSnapshot>(host.Protector.TryUnprotect(site.SpecProtected!), SnapshotJson)!;
        Assert.Contains(snapshot.Settings.Mounts, m => m.Target == "/app/data");
        Assert.DoesNotContain(Secret, log);
    }

    [Fact]
    public async Task A_copy_takes_the_saved_settings_with_its_own_volume_names_the_same_folders_and_a_free_host_port()
    {
        var (file, item) = await SiteAsync();
        using var host = await HereAsync();
        host.Engine.AddContainer("other", "caddy:2", "sha256:caddy", hostPort: 8081);
        var restore = Restore(host);
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var (status, _) = await RunAsync(restore, 0, new RestorePick(item, RestoreAction.Copy, "site copy"));

        Assert.Contains("port 8081 was taken, so it's 8082", Step(status, item + ":app").Note);
        await using var db = host.Db.CreateDbContext();
        var copy = await db.Apps.SingleAsync(a => a.Slug == "site-copy");
        var snapshot = JsonSerializer.Deserialize<AppSnapshot>(host.Protector.TryUnprotect(copy.SpecProtected!), SnapshotJson)!;
        Assert.Contains(snapshot.Settings.Mounts, m => m is { Kind: MountKind.Volume, Source: "gb-site-copy-data" });
        Assert.Contains(snapshot.Settings.Mounts, m => m is { Kind: MountKind.Bind, Source: "/srv/shared" });
        Assert.Contains(snapshot.Settings.Mounts, m => m.Kind == MountKind.Tmpfs);
        Assert.Equal(8082, Assert.Single(snapshot.Settings.Ports).HostPort);
        Assert.All(snapshot.Networks, n => Assert.Empty(n.Aliases));
    }

    [Fact]
    public async Task A_database_taken_out_of_a_dump_that_fails_at_both_ends_goes_again_and_says_what_it_couldnt_remove()
    {
        var (file, item) = await SiteAsync(whole: true);
        using var host = await HereAsync();
        // pg_restore gives up at once; pg_dump then can't write into the pipe it read from. The database made for it can't be
        // dropped, nor the throwaway server's volume removed.
        host.Engine.Exec = async (_, command, stdin, _) =>
        {
            switch (command[0])
            {
                case "pg_restore":
                    return new ExecResult(1, "pg_restore: error: could not execute query: ERROR:  permission denied for schema public");
                case "pg_dump":
                    await Task.Delay(300);
                    throw new InvalidOperationException("Writing is not allowed after the reader was completed.");
                case "psql" when stdin is MemoryStream script && Encoding.UTF8.GetString(script.ToArray()).Contains("DROP DATABASE IF EXISTS", StringComparison.Ordinal):
                    return new ExecResult(1, "ERROR:  database is being accessed by other users");
                default:
                    return null;
            }
        };
        host.Engine.Failing["volume-rm gitberth-helper-restore-db-"] = "volume is in use";
        var restore = Restore(host);
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var (status, log) = await RunAsync(restore, 1, new RestorePick(item, RestoreAction.Restore));

        var database = Step(status, item + ":database");
        Assert.Equal(RestoreStepState.Failed, database.State);
        Assert.StartsWith("Restoring site_restoring_", database.Note);
        Assert.EndsWith("failed: permission denied for schema public.", database.Note);
        Assert.Contains("a restore made couldn't be removed: remove it on db.", log);
        Assert.Equal(RestoreStepState.Skipped, Step(status, item + ":app").State);
    }

    [Fact]
    public async Task A_replaced_app_whose_server_stopped_meanwhile_fails_and_what_it_stopped_is_started_again_when_it_can_be()
    {
        var (file, item) = await SiteAsync();
        using var host = await HereAsync(SiteHereAsync);
        host.Engine.OnCall = call =>
        {
            if (call == "stop gb-site") host.Engine.Containers["db"]["State"] = Stopped();
        };
        host.Engine.Failing["start gb-site"] = "driver failed programming external connectivity";
        var log = new LogLines<RestoreService>();
        var restore = Restore(host, log);
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var (status, _) = await RunAsync(restore, 1, new RestorePick(item, RestoreAction.Replace));

        Assert.Equal("Its database server db isn't running here: restore or start it first.", Step(status, item + ":database").Note);
        Assert.Contains("start gb-site", host.Engine.Calls);
        Assert.True(log.Has("Couldn't start gb-site again"));
    }

    [Fact]
    public async Task Picks_cut_short_by_Gitberth_stopping_end_the_restore_and_say_so()
    {
        var (file, item) = await SiteAsync();
        using var host = await HereAsync();
        host.Engine.OnCall = call =>
        {
            if (call.StartsWith("volume gb-site-data", StringComparison.Ordinal)) host.App.Stopping.Cancel();
        };
        var restore = Restore(host);
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var (_, log) = await RunAsync(restore, 0, new RestorePick(item, RestoreAction.Restore));

        Assert.Contains("The restore stopped:", log);
    }

    [Fact]
    public async Task A_database_server_and_a_container_with_a_host_folder_come_back_with_the_dump_loaded_the_folder_filled_and_a_free_port()
    {
        using var old = new BackupHost();
        Postgres(old.Engine);
        old.Engine.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=" + Secret], volumes: ["db-data:/var/lib/postgresql"]);
        old.Engine.AddImage("sha256:ph", "photoprism:1");
        var photos = old.Engine.AddContainer("photos", "photoprism:1", "sha256:ph", hostPort: 8081, folders: ["/srv/photos:/photos"]);
        photos["HostConfig"]!["Tmpfs"] = new JsonObject { ["/cache"] = "size=1m" };
        old.Engine.Files["/srv/photos"] = BackupTestEngine.FolderTar("photo-1");
        old.Engine.AddContainer("edge", "photoprism:1", "sha256:ph", hostPort: 65535);
        var file = await FileAsync(old);

        // Here: no Postgres image, and port 8081 taken.
        using var host = new BackupHost();
        host.Engine.AddContainer("other", "caddy:2", "sha256:caddy", hostPort: 8081);
        var restore = Restore(host);
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var (status, log) = await RunAsync(restore, 0, new RestorePick("container:db", RestoreAction.Restore), new RestorePick("container:photos", RestoreAction.Restore));

        Assert.Equal("Pulled postgres@sha256:" + A64 + ".", Step(status, "container:db:images").Note);
        Assert.Equal("db-data: made, empty.", Step(status, "container:db:volumes").Note);
        Assert.Equal("db: its databases restored a database at a time. postgres: restored. shop: restored with shop's rights. site: restored with site's rights.",
            Step(status, "container:db:dump").Note);
        Assert.Equal(old.Engine.Globals, Assert.Single(host.Engine.Loaded));
        Assert.Contains("/srv/photos: filled", Step(status, "container:photos:volumes").Note);
        Assert.Equal(old.Engine.Files["/srv/photos"], host.Engine.Files["/srv/photos"]);
        Assert.Contains("photos: port 8081 is taken here, so it's 8082.", log);
        Assert.Equal("8082", (string?)host.Engine.Containers["photos"]["HostConfig"]!["PortBindings"]!["80/tcp"]![0]!["HostPort"]);

        // A server that stops right after it starts: its dump isn't loaded.
        using var again = new BackupHost();
        Postgres(again.Engine);
        again.Engine.Exec = (_, command, _, _) =>
        {
            if (command[0] == "pg_isready")
            {
                again.Engine.Containers["db"]["State"] = Stopped();
                return Task.FromResult<ExecResult?>(new ExecResult(2, "no response"));
            }
            return Task.FromResult<ExecResult?>(null);
        };
        // And a container on the last host port, which is taken here: there's no free one above it.
        again.Engine.AddContainer("top", "caddy:2", "sha256:caddy", hostPort: 65535);
        var stopped = Restore(again);
        await stopped.ReceiveAsync(new MemoryStream(file), default);
        var (failed, _) = await RunAsync(stopped, 2, new RestorePick("container:db", RestoreAction.Restore), new RestorePick("container:edge", RestoreAction.Restore));
        Assert.Equal("It stopped right after it started: see its logs.", Step(failed, "container:db:dump").Note);
        Assert.Equal("No host port is free.", Step(failed, "container:edge:container").Note);
    }

    [Fact]
    public async Task A_Compose_apps_copy_is_refused_while_its_files_folder_is_here_then_gets_its_own_files_and_volume()
    {
        string item;
        using var old = new BackupHost(migrated: true);
        var project = new Dictionary<string, string> { [NetworkService.ComposeProjectLabel] = "gb-shop" };
        old.Engine.AddContainer("gb-shop_web", "nginx:1.29", "sha256:web", volumes: ["gb-shop_data:/data"], labels: project);
        old.Engine.AddContainer("gb-shop_worker", "busybox:1", "sha256:bb", labels: project);
        old.Engine.AddVolume("gb-shop_data", "the shop's files");
        old.Engine.Volumes["gb-shop_data"]["Labels"] = new JsonObject { [NetworkService.ComposeProjectLabel] = "gb-shop" };
        var files = Path.Combine(old.Options.DataDir, "compose", "shop");
        Directory.CreateDirectory(files);
        File.WriteAllText(Path.Combine(files, "docker-compose.yml"), "services:\n  web:\n    image: nginx:1.29\n");
        await using (var db = old.Db.CreateDbContext())
        {
            var shop = new AppDefinition { Name = "shop", Slug = "shop", Source = AppSource.Compose, WebService = "web", Container = "gb-shop_web" };
            db.Apps.Add(shop);
            await db.SaveChangesAsync();
            item = $"app:{shop.Id}";
        }
        var file = await FileAsync(old);
        using var host = await HereAsync();
        var taken = Path.Combine(host.Options.DataDir, "compose", "shop2");
        Directory.CreateDirectory(taken);
        var restore = Restore(host);
        await restore.ReceiveAsync(new MemoryStream(file), default);

        var why = await Assert.ThrowsAsync<InvalidOperationException>(() => restore.StartAsync(BackupHost.Passphrase, [new RestorePick(item, RestoreAction.Copy, "shop2")]));
        Assert.Equal("Compose files of shop2 are here already: give the copy of shop another name.", why.Message);
        Assert.Empty(host.Engine.Calls);

        // Once that folder's gone: the copy's own files, and its own volume in its own project.
        Directory.Delete(taken);
        var (status, _) = await RunAsync(restore, 0, new RestorePick(item, RestoreAction.Copy, "shop2"));
        Assert.Contains("Its Compose files are in", Step(status, item + ":volumes").Note);
        Assert.True(File.Exists(Path.Combine(taken, "docker-compose.yml")));
        Assert.Equal("gb-shop2", (string?)host.Engine.Volumes["gb-shop2_data"]["Labels"]![NetworkService.ComposeProjectLabel]);
    }

    [Fact]
    public async Task A_picked_Git_apps_deploy_that_fails_is_its_failed_step_and_an_uploaded_app_stopped_gets_its_uploads_back()
    {
        string site, up;
        using var old = new BackupHost(migrated: true);
        await using (var db = old.Db.CreateDbContext())
        {
            var git = new AppDefinition { Name = "site", Slug = "site", Owner = "acme", Repo = "site", Branch = "main", CurrentCommit = Commit };
            var upload = new AppDefinition { Name = "up", Slug = "up", Source = AppSource.Upload, UploadName = "up.zip", DesiredState = DesiredState.Stopped };
            db.Apps.AddRange(git, upload);
            await db.SaveChangesAsync();
            (site, up) = ($"app:{git.Id}", $"app:{upload.Id}");
            var kept = Path.Combine(Deploy.AppDataFolders.UploadsRoot(old.Options), upload.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(kept);
            File.WriteAllText(Path.Combine(kept, "up-1.zip"), "PK");
        }
        var file = await FileAsync(old);

        // Into a Gitberth whose apps deploy: its deploys are only queued here, and the test fails the one queued.
        using var rig = new AppsRig();
        var restore = new RestoreService(TestEngines.Home(backup: new BackupTestEngine()), rig.Db, rig.Options, new RestoreGate(), NullLogger<RestoreService>.Instance,
            protector: rig.Protector, actions: rig.Actions)
        {
            ExitDelay = TimeSpan.Zero, DatabaseReady = TimeSpan.FromSeconds(5), DeployPoll = TimeSpan.FromMilliseconds(20),
        };
        await restore.ReceiveAsync(new MemoryStream(file), default);
        using var stop = new CancellationTokenSource();
        var builds = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await using (var db = await rig.Db.CreateDbContextAsync())
                    if (await db.Deployments.FirstOrDefaultAsync(d => d.Status == DeployStatus.Queued) is { } queued)
                    {
                        queued.Status = DeployStatus.Failed;
                        queued.Error = "The build failed.";
                        await db.SaveChangesAsync();
                    }
                await Task.Delay(10);
            }
        });

        var (status, _) = await RunAsync(restore, 1, new RestorePick(site, RestoreAction.Restore), new RestorePick(up, RestoreAction.Restore));
        await stop.CancelAsync();
        await builds;

        Assert.Matches(@"^Its deploy #\d+ ended failed: The build failed\.$", Step(status, site + ":deploy").Note);
        Assert.Equal("Its 1 kept upload came back. It was stopped: it's deployed when you start it.", Step(status, up + ":deploy").Note);
    }

    [Fact]
    public async Task An_uploaded_apps_kept_uploads_come_back_under_its_ID_here()
    {
        using var host = new BackupHost();
        var restore = Restore(host);
        var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, "uploads/4/"));
            foreach (var name in new[] { "uploads/4/site-1.zip", "uploads/4/site-2.zip", "uploads/5/other.zip" })
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream("PK"u8.ToArray()) });
        }

        tar.Position = 0;
        Assert.Equal("Its 2 kept uploads came back.", await restore.UploadFilesAsync(new AppDefinition { Id = 4 }, 9, tar, default));
        tar.Position = 0;
        Assert.Equal("It had no uploads saved: upload it again on its page.", await restore.UploadFilesAsync(new AppDefinition { Id = 7 }, 10, tar, default));
        Assert.True(File.Exists(Path.Combine(Deploy.AppDataFolders.UploadsRoot(host.Options), "9", "site-2.zip")));
    }

    // ---- the inventory, the plan and its log, helpers ----

    [Fact]
    public async Task The_inventory_lists_an_apps_Redis_under_it_a_folder_two_containers_share_once_a_MySQL_server_and_an_untagged_image_by_its_ID()
    {
        using var old = new BackupHost();
        var e = old.Engine;
        e.AddContainer("gb-site", "gitberth/site:1d2948c", "sha256:site", labels: new Dictionary<string, string> { ["gitberth.app"] = "site" });
        e.AddContainer("gb-site-redis", "redis:8-alpine", "sha256:redis", labels: new Dictionary<string, string> { ["gitberth.app"] = "site", [DatabaseNames.MemberLabel] = "redis" });
        e.AddContainer("photos", "photoprism:1", "sha256:ph", folders: ["/srv/photos:/photos"]);
        e.AddContainer("photos-sync", "rclone:1", "sha256:rc", folders: ["/srv/photos:/data"]);
        e.AddImage("sha256:mysql", "mysql:8.4", "mysql@sha256:" + new string('c', 64));
        e.AddContainer("mysql", "mysql:8.4", "sha256:mysql", env: ["MYSQL_ROOT_PASSWORD=" + Secret], volumes: ["mysql-data:/var/lib/mysql"]);
        var untagged = "sha256:" + new string('e', 64);
        e.AddImage(untagged, null);
        e.AddContainer("builder", untagged, untagged, running: false);
        await using (var db = old.Db.CreateDbContext())
        {
            db.Apps.AddRange(
                new AppDefinition { Name = "site", Slug = "site", Owner = "acme", Repo = "site", Branch = "main", CurrentCommit = Commit },
                new AppDefinition { Name = "tools", Slug = "tools", Source = AppSource.Local, ImageRef = "tools:dev", Container = "tools" },
                new AppDefinition { Name = "hand", Slug = "hand", Source = AppSource.Manual, ImageRef = "nginx:1.29", Container = "hand" },
                new AppDefinition { Name = "adopted", Slug = "adopted", Source = AppSource.Existing, Container = "adopted" });
            await db.SaveChangesAsync();
        }

        var items = await old.Backup().ItemsAsync();

        Assert.Contains(items, i => i.Id == "container:gb-site-redis" && i.Parent is { } p && p.StartsWith("app:", StringComparison.Ordinal));
        Assert.Equal(["Container app · adopted", "App · nginx:1.29", "Local image app · tools:dev"],
            items.Where(i => i.Kind == BackupItemKind.App && i.Title is "tools" or "hand" or "adopted").Select(i => i.Detail));
        Assert.Single(items, i => i.Kind == BackupItemKind.HostFolder);
        Assert.Contains(items, i => i.Id == "database:mysql" && i.Detail!.StartsWith("MySQL", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Kind == BackupItemKind.Image && i.Title == untagged[..19]);
        Assert.Equal(["pg_dumpall", "-U", "postgres", "--exclude-database=pr_7"],
            BackupInventory.DumpCommand(new DatabasePlan("db", "postgres", "postgres", null, ["pr_7"], [], true, true)));
    }

    [Fact]
    public void A_plan_that_cant_be_read_is_none_and_a_log_that_cant_be_written_or_read_keeps_its_lines_in_memory()
    {
        using var host = new BackupHost();
        var paths = host.Paths;
        Directory.CreateDirectory(paths.RestoreDir);
        File.WriteAllText(paths.Plan, "{ not json");
        Assert.Null(RestorePlanState.Load(paths));
        File.Delete(paths.Plan);

        // The restore's folder is a file: its lines stay in memory, and clearing them says nothing.
        Directory.Delete(paths.RestoreDir);
        File.WriteAllText(paths.RestoreDir, "not a folder");
        var log = new RestoreLog(paths);
        log.Line("Restoring…");
        Assert.Single(log.From(0));
        log.Clear();
        Assert.Empty(log.From(0));
        File.Delete(paths.RestoreDir);

        // A log that's there but can't be opened (a socket where the file was): read as empty.
        if (!OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(paths.RestoreDir);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(paths.Log));
        Assert.Empty(new RestoreLog(paths).From(0));
    }

    [Fact]
    public async Task A_folder_measure_that_runs_out_of_time_keeps_what_came_and_a_helper_that_wont_go_is_left()
    {
        var engine = new BackupTestEngine
        {
            Exec = (_, command, _, _) => command[0] == "sh" ? throw new OperationCanceledException() : Task.FromResult<ExecResult?>(null),
        };
        engine.Failing["rm gitberth-helper-measure-"] = "removal of container is already in progress";

        var found = await HostFolders.MeasureAsync(engine, "gitberth:local", ["/srv/photos"], TimeSpan.FromSeconds(5), default);

        Assert.Empty(found);
        Assert.Contains(engine.Calls, c => c.StartsWith("rm gitberth-helper-measure-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Folders_that_cant_be_removed_are_left_where_they_are_and_said_so()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var host = new BackupHost();
        var log = new LogLines<RestoreService>();
        var restore = Restore(host, log);
        Directory.CreateDirectory(host.Paths.Staged);
        Undeletable.Plant(host.Paths.Staged);
        var upload = Path.Combine(host.Options.DataDir, "unpacked");
        Directory.CreateDirectory(upload);
        Undeletable.Plant(upload);
        try
        {
            await restore.DiscardUploadAsync();
            Assert.True(log.Has("Couldn't remove the restore's staged data"));
            Assert.True(Directory.Exists(host.Paths.Staged));

            UploadArchives.TryDelete(upload);
            Assert.True(Directory.Exists(upload));
        }
        finally
        {
            Undeletable.Clear(host.Paths.Staged);
            Undeletable.Clear(upload);
        }
    }

    [Fact]
    public async Task A_backups_apps_are_read_though_the_folder_they_were_read_in_cant_be_removed()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (file, item) = await SiteAsync();
        using var host = await HereAsync();
        var restore = Restore(host);
        await restore.ReceiveAsync(new MemoryStream(file), default);
        var read = Path.Combine(host.Paths.RestoreDir, "read");
        using var stop = new CancellationTokenSource();
        var planted = new HashSet<string>(StringComparer.Ordinal);
        var planter = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (Directory.Exists(read))
                        foreach (var dir in Directory.EnumerateDirectories(read))
                            if (planted.Add(dir)) Undeletable.Plant(dir);
                }
                catch (IOException)
                {
                }
                await Task.Delay(2);
            }
        });
        try
        {
            var check = await restore.CheckAsync(BackupHost.Passphrase);
            await stop.CancelAsync();
            await planter;

            Assert.Equal(UploadProblem.None, check.Problem);
            Assert.NotEqual("Its settings couldn't be read from this backup, so it can't be restored.", check.Targets!.Single(t => t.ItemId == item).Note);
            Assert.NotEmpty(Directory.EnumerateDirectories(read));
        }
        finally
        {
            await stop.CancelAsync();
            Undeletable.Clear(read);
        }
    }
}

/// <summary>
/// A file whose name isn't UTF-8, made by the shell (Linux): .NET reads its name back as another one, so it can't delete
/// the file, nor the folder that holds it, as root or not.
/// </summary>
internal static class Undeletable
{
    public static void Plant(string folder) => Sh("printf x > \"$1/$(printf 'f\\377f')\"", folder);

    /// <summary>The folder and everything in it gone (the shell removes by the bytes it reads).</summary>
    public static void Clear(string folder) => Sh("rm -rf \"$1\"", folder);

    private static void Sh(string script, string folder)
    {
        using var sh = Process.Start(new ProcessStartInfo("sh") { ArgumentList = { "-c", script, "sh", folder }, UseShellExecute = false })!;
        sh.WaitForExit();
    }
}
