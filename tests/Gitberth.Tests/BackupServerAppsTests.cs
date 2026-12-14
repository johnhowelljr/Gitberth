using System.Text.Json;
using Gitberth.Backup;
using Gitberth.Components.Shared;
using Gitberth.Data;
using Microsoft.AspNetCore.DataProtection;

namespace Gitberth.Tests;

/// <summary>
/// An app on a server in a backup (M6d1): the manifest says what of its data is in the file (and a backup of this host's apps
/// alone is written as before), the restore's steps put it back on its server, a missing server is said in one sentence,
/// and each pick says where it goes.
/// </summary>
public sealed class BackupServerAppsTests
{
    private static SavedAppRows Rows(DesiredState state = DesiredState.Running) => new()
    {
        App = new AppDefinition { Id = 7, Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", DesiredState = state },
    };

    private static PickPlan Plan(RestoreAction action, SavedServerApp onServer, DesiredState state = DesiredState.Running) => new()
    {
        Pick = new RestorePick("app:7", action, action == RestoreAction.Copy ? "Shop2" : null),
        Item = new BackupItem("app:7", BackupItemKind.App, "Shop", null, null, false, true, null),
        Saved = Rows(state), Containers = [], Volumes = [], Name = action == RestoreAction.Copy ? "Shop2" : "Shop", Slug = action == RestoreAction.Copy ? "shop2" : "shop",
        OnServer = onServer,
    };

    private static SavedServerApp Saved(string? problem = null) => new()
    {
        AppId = 7, Engine = "pve-1", Server = "pve-test", Problem = problem,
        Volumes = problem is null ? [new SavedServerFiles("/data", "server/7/files0")] : [],
        Postgres = problem is null ? new SavedServerFiles("", "server/7/postgres", "pg_dumpall -U shop") : null,
    };

    [Fact]
    public void A_backup_of_this_hosts_apps_alone_has_no_server_apps_in_its_manifest_and_one_of_a_server_app_says_its_parts()
    {
        var plain = JsonSerializer.Serialize(JsonDocument.Parse(new BackupManifest().ToBytes()).RootElement);
        Assert.DoesNotContain("appsOnServers", plain, StringComparison.Ordinal);

        var manifest = BackupManifest.Parse(new BackupManifest { AppsOnServers = [Saved()] }.ToBytes());
        var saved = Assert.Single(manifest.AppsOnServers!);
        Assert.Equal(("pve-1", "pve-test", "/data", "server/7/files0", "server/7/postgres"),
            (saved.Engine, saved.Server, saved.Volumes[0].Path, saved.Volumes[0].Part, saved.Postgres!.Part));
        // A backup saved before: none, so its app comes back with its settings alone, and says so.
        var before = RestoreService.ServerOf(new BackupManifest(), 7, "pve-1");
        Assert.Contains("before an app's data on a server was saved", before.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Its_steps_put_it_back_on_its_server_its_data_with_it()
    {
        var restore = RestoreService.PickSteps([Plan(RestoreAction.Restore, Saved())], new BackupManifest());
        Assert.Equal(["app:7:app", "app:7:deploy"], restore.Select(s => s.Id).ToList());
        Assert.Equal("Shop: deploy on pve-test, its data put back", restore[1].Title);

        var replace = RestoreService.PickSteps([Plan(RestoreAction.Replace, Saved())], new BackupManifest());
        Assert.Equal(["app:7:stop", "app:7:app", "app:7:deploy", "app:7:aside"], replace.Select(s => s.Id).ToList());
        Assert.Equal("Shop: set what it has on pve-test aside, stopped, with its data there", replace[0].Title);
        Assert.Equal("Shop: what it had on pve-test: gone once it works, back as it was if it fails", replace[3].Title);

        // Without its data in the file, it's deployed there empty; stopped, it isn't deployed.
        Assert.Equal("Shop2: deploy on pve-test", RestoreService.PickSteps([Plan(RestoreAction.Copy, Saved("pve-test didn't answer"))], new BackupManifest())[1].Title);
        Assert.Equal(["app:7:app"], RestoreService.PickSteps([Plan(RestoreAction.Restore, Saved(), DesiredState.Stopped)], new BackupManifest()).Select(s => s.Id).ToList());
    }

    [Fact]
    public void Restored_onto_this_host_its_steps_write_its_settings_here_then_make_it_here_with_its_data()
    {
        // M6e2: its server isn't here (or this host is picked): its data goes into volumes and databases of its own here.
        var plan = Plan(RestoreAction.Restore, Saved());
        plan.Here = true;
        var steps = RestoreService.PickSteps([plan], new BackupManifest());
        Assert.Equal(["app:7:app", "app:7:here"], steps.Select(s => s.Id).ToList());
        Assert.Equal("Shop: settings (restore), on this host", steps[0].Title);
        Assert.Equal("Shop: made on this host, its data from pve-test put in first", steps[1].Title);
        // Without its data in the file it's made here empty; saved stopped, it isn't made.
        var empty = Plan(RestoreAction.Copy, Saved("pve-test didn't answer"));
        empty.Here = true;
        Assert.Equal("Shop2: made on this host", RestoreService.PickSteps([empty], new BackupManifest())[1].Title);
        var stopped = Plan(RestoreAction.Restore, Saved(), DesiredState.Stopped);
        stopped.Here = true;
        Assert.Equal(["app:7:app"], RestoreService.PickSteps([stopped], new BackupManifest()).Select(s => s.Id).ToList());
    }

    [Fact]
    public void A_missing_server_is_said_in_one_sentence_and_each_pick_says_where_it_goes()
    {
        var said = RestoreService.MissingServer("Shop", Saved());
        Assert.Equal("Shop ran on pve-test, which isn't in Settings › Engines here: it comes back on this host, its data in volumes and databases of its own here "
            + "(add that server first to bring it back there).", said);

        Assert.Equal("Comes back on pve-test, its data with it.", BackupText.Where("on pve-test", RestoreAction.Restore));
        Assert.StartsWith("Replaced on pve-test", BackupText.Where("on pve-test", RestoreAction.Replace), StringComparison.Ordinal);
        Assert.StartsWith("The copy runs on pve-test, as a new app there", BackupText.Where("on pve-test", RestoreAction.Copy), StringComparison.Ordinal);
        Assert.Equal("Comes back on this host.", BackupText.Where("on this host", RestoreAction.Restore));
    }

    [Fact]
    public async Task A_whole_restore_seals_the_files_key_for_its_apps_on_servers_and_its_second_phase_hands_their_data_to_their_deploys()
    {
        // M6d2: phase one stages the saved Gitberth's keys; Gitberth runs on them after the restart, when phase two deploys.
        using var rig = new AppsRig();
        await rig.AddServerAsync();
        AppDefinition app;
        await using (var db = rig.Db.CreateDbContext())
        {
            app = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", DesiredState = DesiredState.Running };
            db.Apps.Add(app);
            await db.SaveChangesAsync();
        }
        var paths = new BackupPaths(rig.Options);
        var keys = new Gitberth.Security.SecretProtector(DataProtectionProvider.Create(
            new DirectoryInfo(Path.Combine(paths.Staged, "keys")), b => b.SetApplicationName("Gitberth")));
        keys.Protect("its key ring is made");
        var restore = new RestoreService(rig.Home, rig.Db, rig.Options, new RestoreGate(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RestoreService>.Instance,
            protector: keys, servers: rig.Servers);
        using var key = BackupKey.ForNewFile(BackupHost.Passphrase, 1000, 4096);
        var saved = Saved();
        saved.AppId = app.Id;
        var manifest = new BackupManifest { AppsOnServers = [saved] };
        Directory.CreateDirectory(paths.RestoreDir);
        await using (var file = File.Create(paths.Upload))
        using (var writer = new BackupWriter(file, key))
        {
            await writer.WritePartAsync(BackupPartKind.Manifest, "manifest.json", 0, new MemoryStream(manifest.ToBytes()), default);
            await writer.FinishAsync(default);
        }

        // Phase one: nothing is sealed for a backup without an app's data on a server; else the file's key, never in clear.
        Assert.Equal("", restore.SealServerKey(new BackupManifest(), key));
        Assert.False(File.Exists(paths.ServerKey));
        Assert.Contains("get their data back from the file", restore.SealServerKey(manifest, key), StringComparison.Ordinal);
        var sealedKey = await File.ReadAllTextAsync(paths.ServerKey);
        Assert.DoesNotContain(Convert.ToBase64String(key.Bytes), sealedKey, StringComparison.Ordinal);

        // Phase two: the app's deploy gets its data from the file while it runs, and only then.
        using (var fill = await restore.ServerFillAsync(app, default))
        {
            Assert.NotNull(fill);
            Assert.True(rig.Servers.FillOf(app.Id)!.Holds(null));
        }
        Assert.Null(rig.Servers.FillOf(app.Id));

        // Its deploy was cut short (Gitberth restarted, its mark still there): what it made there goes, and its data is handed
        // to the next one again.
        var r = new Gitberth.Engines.ServerAppRef(app.Id, "shop", await Gitberth.Deploy.InstallIds.GetAsync(rig.Db));
        var deploys = rig.Engines.Get("pve-1")!.Deploys!;
        var template = $"local:vztmpl/{Gitberth.Engines.ServerNames.TemplatePrefix(r)}000000000001.tar";
        // Its template each time: a removal takes the app's templates with its containers.
        Task<Gitberth.Engines.ServerContainer> MakeAsync()
        {
            rig.Proxmox.Templates[template] = 1;
            return deploys.CreateAsync(r, new Gitberth.Engines.ServerContainerSpec("gb-shop", template, "BC:24:11:0A:0B:0C", ["A=1"],
                new Dictionary<string, string>(), [(8080, "tcp")], "gitberth/shop:1", 2, 256, null, [new Gitberth.Engines.NewVolume("/data", false, 1)], [], "Shop."));
        }
        await MakeAsync();
        using (var again = await restore.ServerFillAsync(app, default))
        {
            Assert.NotNull(again);
            Assert.Empty(await deploys.ContainersAsync(r));
        }
        Assert.Contains(restore.LogLines(0), l => l.Contains("was cut short before it worked", StringComparison.Ordinal));

        // Its deploy worked (its mark goes): containers its server has then keep their data, as a volume that's here already
        // is kept here.
        restore.ServerFilled(app.Id);
        await MakeAsync();
        Assert.Null(await restore.ServerFillAsync(app, default));
        Assert.Contains(restore.LogLines(0), l => l.Contains("its data there is kept as it is", StringComparison.Ordinal));

        // It goes with the staged data, and so do the marks.
        await File.WriteAllTextAsync(Path.Combine(paths.RestoreDir, "server-fill-" + app.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)), "");
        await restore.DiscardUploadAsync();
        Assert.False(File.Exists(paths.ServerKey));
        Assert.Empty(Directory.EnumerateFiles(paths.RestoreDir, "server-fill-*"));
    }

    // Only a command in a container, written down with what it read (a stand-in for a server's deploys face).
    private sealed class Psql : Gitberth.Engines.IEngineDeploys
    {
        public List<(IReadOnlyList<string> Command, string Input, string? Password)> Ran { get; } = [];
        public string Name => "pve-test";
        public string? EnvProblem(string name, string value) => null;
        public Task<string?> WhyNotAppsAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string> ShipAsync(Gitberth.Engines.ServerAppRef app, string archive, string fileName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> TemplatesAsync(Gitberth.Engines.ServerAppRef app, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteTemplateAsync(Gitberth.Engines.ServerAppRef app, string template, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Gitberth.Engines.ServerContainer>> ContainersAsync(Gitberth.Engines.ServerAppRef app, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Gitberth.Engines.ServerContainer> CreateAsync(Gitberth.Engines.ServerAppRef app, Gitberth.Engines.ServerContainerSpec spec, CancellationToken ct = default) => throw new NotSupportedException();
        public Task StartAsync(Gitberth.Engines.ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task StopAsync(Gitberth.Engines.ServerAppRef app, int vmid, int timeoutSeconds, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MoveVolumeAsync(Gitberth.Engines.ServerAppRef app, int from, string key, int to, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Gitberth.Engines.ServerContainer> AddVolumesAsync(Gitberth.Engines.ServerAppRef app, int vmid, IReadOnlyList<Gitberth.Engines.NewVolume> volumes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenameAsync(Gitberth.Engines.ServerAppRef app, int vmid, string name, bool startsAtBoot, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DestroyAsync(Gitberth.Engines.ServerAppRef app, int vmid, bool withVolumes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> AddressAsync(Gitberth.Engines.ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RunningAsync(Gitberth.Engines.ServerAppRef app, int vmid, CancellationToken ct = default) => throw new NotSupportedException();

        public async Task<ExecResult> ExecAsync(Gitberth.Engines.ServerAppRef app, int vmid, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin,
            Stream? stdout, CancellationToken ct = default)
        {
            var input = new MemoryStream();
            if (stdin is not null) await stdin.CopyToAsync(input, ct);
            Ran.Add((command, System.Text.Encoding.UTF8.GetString(input.ToArray()), env?.GetValueOrDefault("PGPASSWORD")));
            return new ExecResult(0, "");
        }
    }

    [Fact]
    public async Task A_copys_postgres_takes_its_dump_then_the_saved_database_and_role_become_the_copys_own()
    {
        // M6d2: the copy's container was made with its own database and role (shop2), empty; its dump makes the saved ones (shop).
        using var key = BackupKey.ForNewFile(BackupHost.Passphrase, 1000, 4096);
        var file = new MemoryStream();
        using (var writer = new BackupWriter(file, key))
        {
            var dump = "CREATE ROLE shop;\nCREATE DATABASE shop OWNER shop;\n"u8.ToArray();
            await writer.WritePartAsync(BackupPartKind.Dump, "server/7/postgres", dump.Length, new MemoryStream(dump), default);
            await writer.FinishAsync(default);
        }
        var bytes = file.ToArray();
        var psql = new Psql();
        var fill = new ServerAppFill(Saved(), () => new MemoryStream(bytes), key, new ServerAppFill.Login("shop2", "copy-secret", "shop2", "shop", "shop"));
        var container = new Gitberth.Engines.ServerContainer(9005, "gb-shop2--postgres", true, "BC:24:11:00:00:05", [], new Dictionary<string, string>());

        var said = await fill.PutBackAsync("postgres", psql, new Gitberth.Engines.ServerAppRef(8, "shop2", "install", "postgres"), container, default);

        Assert.Equal(4, psql.Ran.Count);
        Assert.All(psql.Ran, r => Assert.Equal(("shop2", "copy-secret"), (r.Command[r.Command.ToList().IndexOf("-U") + 1], r.Password)));
        Assert.Contains("CREATE DATABASE shop OWNER shop;", psql.Ran[0].Input, StringComparison.Ordinal);
        Assert.Equal("DROP DATABASE IF EXISTS \"shop2\";\nALTER DATABASE \"shop\" RENAME TO \"shop2\";\nALTER DATABASE \"shop2\" OWNER TO \"shop2\";\n", psql.Ran[1].Input);
        Assert.Equal(("shop2", "REASSIGN OWNED BY \"shop\" TO \"shop2\";\nDROP OWNED BY \"shop\";\n"), (psql.Ran[2].Command[psql.Ran[2].Command.ToList().IndexOf("-d") + 1], psql.Ran[2].Input));
        Assert.EndsWith("DROP ROLE IF EXISTS \"shop\";\n", psql.Ran[3].Input, StringComparison.Ordinal);
        Assert.Equal("Its Postgres's dump is loaded. Its database shop is now the copy's own shop2, its objects shop2's; the saved role shop is gone.", said);

        // A restore that isn't a copy keeps the saved names: its dump is loaded, and nothing is renamed.
        var plain = new Psql();
        await new ServerAppFill(Saved(), () => new MemoryStream(bytes), key, new ServerAppFill.Login("shop", "secret", "shop"))
            .PutBackAsync("postgres", plain, new Gitberth.Engines.ServerAppRef(7, "shop", "install", "postgres"), container, default);
        Assert.Single(plain.Ran);
    }

    [Theory]
    [InlineData("/data", "/")]
    [InlineData("/data/", "/")]
    [InlineData("/var/lib/postgresql", "/var/lib")]
    [InlineData("/srv/app/storage", "/srv/app")]
    public void A_volumes_files_go_back_into_the_folder_its_path_is_in(string path, string parent) =>
        Assert.Equal(parent, ServerAppFill.Parent(path));

    [Fact]
    public async Task Phase_two_puts_back_no_data_whose_key_cant_be_read_or_that_the_backup_hasnt_and_a_key_that_doesnt_open_the_file_fails()
    {
        using var rig = new AppsRig();
        await rig.AddServerAsync();
        AppDefinition app;
        await using (var db = rig.Db.CreateDbContext())
        {
            app = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", DesiredState = DesiredState.Running };
            db.Apps.Add(app);
            await db.SaveChangesAsync();
        }
        var paths = new BackupPaths(rig.Options);
        var keys = new Gitberth.Security.SecretProtector(DataProtectionProvider.Create(
            new DirectoryInfo(Path.Combine(paths.Staged, "keys")), b => b.SetApplicationName("Gitberth")));
        var restore = new RestoreService(rig.Home, rig.Db, rig.Options, new RestoreGate(), Microsoft.Extensions.Logging.Abstractions.NullLogger<RestoreService>.Instance,
            protector: keys, servers: rig.Servers);
        using var key = BackupKey.ForNewFile(BackupHost.Passphrase, 1000, 4096);
        // What was saved of it on its server: its settings alone, and why.
        var saved = Saved("pve-test didn't answer");
        saved.AppId = app.Id;
        Directory.CreateDirectory(paths.RestoreDir);
        await using (var file = File.Create(paths.Upload))
        using (var writer = new BackupWriter(file, key))
        {
            await writer.WritePartAsync(BackupPartKind.Manifest, "manifest.json", 0, new MemoryStream(new BackupManifest { AppsOnServers = [saved] }.ToBytes()), default);
            await writer.FinishAsync(default);
        }

        // A sealed key that isn't one (not base64), and one these keys can't open: nothing to put back, said once each.
        await File.WriteAllTextAsync(paths.ServerKey, keys.Protect("not a key!"));
        Assert.Null(await restore.ServerFillAsync(app, default));
        await File.WriteAllTextAsync(paths.ServerKey, "sealed by keys that are gone");
        Assert.Null(await restore.ServerFillAsync(app, default));
        Assert.Equal(2, restore.LogLines(0).Count(l => l.Contains("Shop: the backup file's key can't be read any more, so its data isn't put back on its server.", StringComparison.Ordinal)));

        // The file's own key: its data wasn't saved, and the restore says why.
        // (Phase one seals none for a backup without such data: sealed here as it would be.)
        Assert.Equal("", restore.SealServerKey(new BackupManifest { AppsOnServers = [saved] }, key));
        await File.WriteAllTextAsync(paths.ServerKey, keys.Protect(Convert.ToBase64String(key.Bytes)));
        Assert.Null(await restore.ServerFillAsync(app, default));
        Assert.Contains(restore.LogLines(0), l => l.EndsWith("Shop: pve-test didn't answer", StringComparison.Ordinal));

        // Another file's key of the same size: the file doesn't open with it, and the restore says so.
        using var other = BackupKey.ForNewFile("another passphrase entirely", 1000, 4096);
        await File.WriteAllTextAsync(paths.ServerKey, keys.Protect(Convert.ToBase64String(other.Bytes)));
        await Assert.ThrowsAnyAsync<Exception>(() => restore.ServerFillAsync(app, default));
        await restore.DiscardUploadAsync();
    }
}
