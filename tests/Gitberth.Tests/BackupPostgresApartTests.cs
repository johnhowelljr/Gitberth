using System.Text;
using Gitberth.Backup;
using Gitberth.Docker;

namespace Gitberth.Tests;

/// <summary>
/// A Postgres server saved a database at a time, each signed in as its owner, and restored so, each loaded with only its
/// owner's rights (the security review of 2026-12-17): an app's code in its database (a CHECK's function, say) never runs
/// as the server's superuser. Backups made before it load through a throwaway server.
/// </summary>
public class BackupPostgresApartTests
{
    private const string Password = "pw-7c41-superuser";

    private static void Server(BackupTestEngine engine)
    {
        engine.AddImage("sha256:pg", "postgres:18", "postgres@sha256:" + new string('a', 64));
        engine.Registry["postgres:18"] = "sha256:" + new string('a', 64);
        engine.AddContainer("db", "postgres:18", "sha256:pg", env: ["POSTGRES_PASSWORD=" + Password], volumes: ["db-data:/var/lib/postgresql"]);
        engine.AddVolume("db-data", "the database's own files");
    }

    private static async Task<(byte[] File, SaveProgress Progress)> SaveAsync(BackupHost old)
    {
        Server(old.Engine);
        var service = old.Backup();
        var items = await service.ItemsAsync();
        var ticket = await service.StartSaveAsync(new BackupChoice(items.Select(i => i.Id).ToHashSet(), false), BackupHost.Passphrase);
        var file = new MemoryStream();
        await service.WriteAsync(service.Claim(ticket.Id)!, file, default);
        return (file.ToArray(), service.Progress(ticket.Id)!);
    }

    private static async Task<(BackupManifest Manifest, Dictionary<string, string> Parts)> ReadAsync(byte[] file)
    {
        using var reader = await BackupReader.OpenAsync(new MemoryStream(file), BackupHost.Passphrase);
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        BackupManifest? manifest = null;
        while (await reader.NextPartAsync() is { } part)
        {
            var content = new MemoryStream();
            await part.Content.CopyToAsync(content);
            if (part.Kind == BackupPartKind.Manifest) manifest = BackupManifest.Parse(content.ToArray());
            else if (part.Kind == BackupPartKind.Dump) parts[part.Name] = Encoding.UTF8.GetString(content.ToArray());
        }
        return (manifest!, parts);
    }

    // A fresh host (no apps) with the server's image, restoring the whole file: the database server's step.
    private static async Task<(RestoreStepView Step, string Log, BackupHost Host)> RestoreAsync(byte[] file, Action<BackupTestEngine>? here = null)
    {
        var host = new BackupHost();
        host.Engine.AddImage("sha256:pg", "postgres:18", "postgres@sha256:" + new string('a', 64));
        here?.Invoke(host.Engine);
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(file), default);
        var check = await restore.CheckAsync(BackupHost.Passphrase);
        Assert.Equal(UploadProblem.None, check.Problem);
        await restore.StartAsync(BackupHost.Passphrase);
        await restore.PhaseOne;
        var log = string.Join("\n", restore.LogLines(0));
        Assert.DoesNotContain(Password, log);
        return (restore.Status()!.Steps.Single(s => s.Id == "database:db"), log, host);
    }

    [Fact]
    public async Task A_postgres_is_saved_a_database_at_a_time_each_signed_in_as_its_owner_in_a_format_older_gitberths_refuse()
    {
        using var old = new BackupHost();
        old.Engine.PgDatabases[1] = old.Engine.PgDatabases[1] with { Extensions = ["pgcrypto"] };
        var (file, _) = await SaveAsync(old);

        var (manifest, parts) = await ReadAsync(file);
        // Above every file format a Gitberth before it reads: such a Gitberth refuses the file rather than restore db's roles alone.
        Assert.Equal(BackupFormat.DatabasesApart, manifest.Format);
        Assert.True(manifest.Format > BackupFormat.Newest);
        var db = Assert.Single(manifest.Databases);
        Assert.Equal("dump/db", db.Part);
        Assert.Equal("pg_dumpall -U postgres --globals-only, then pg_dump -Fc of each database as its owner", db.Command);
        Assert.Equal([("postgres", "dump/db/1", "postgres", "postgres"), ("shop", "dump/db/2", "shop", "shop"), ("site", "dump/db/3", "site", "site")],
            db.Apart!.Select(d => (d.Name, d.Part, d.Owner, d.DumpedAs)));
        // What pg_restore doesn't make again, from its catalog: its privileges, settings and locale, its extensions a superuser made.
        var shop = db.Apart![1];
        Assert.Equal([new SavedGrant("shop", "CONNECT", false)], shop.Grants);
        Assert.Equal(["work_mem=8MB"], shop.Settings);
        Assert.Equal(("UTF8", "en_US.utf8"), (shop.Encoding, shop.Collate));
        Assert.Equal([new SavedExtension("pgcrypto", "public")], shop.Extensions);

        // Its roles alone with pg_dumpall, as the superuser (roles hold no code); each database with pg_dump, as its owner
        // without a password (the server's socket), as the superuser with its password when it's the owner.
        Assert.Equal(old.Engine.Globals, parts["dump/db"]);
        Assert.StartsWith("PGDMP shop\n", parts["dump/db/2"], StringComparison.Ordinal);
        Assert.Contains("row-7f3a", parts["dump/db/2"], StringComparison.Ordinal);
        Assert.Equal([("postgres", "postgres", true), ("shop", "shop", false), ("site", "site", false)], old.Engine.Dumped);
        // Every look at its catalog on pg_catalog's names alone.
        Assert.All(old.Engine.Scripts, s => Assert.StartsWith("db: SELECT", s, StringComparison.Ordinal));
        Assert.Equal(4, old.Engine.Scripts.Count);
    }

    [Fact]
    public async Task A_database_its_owner_cant_dump_is_dumped_by_the_superuser()
    {
        // site's role can't sign in without a password; shop's may not read all of shop (another role's table): the
        // superuser dumps them, with its password.
        using var old = new BackupHost();
        old.Engine.PgNoSignIn.Add("site");
        old.Engine.PgUnreadable["shop"] = 1;
        var (file, _) = await SaveAsync(old);
        var (manifest, parts) = await ReadAsync(file);
        Assert.Equal(["postgres", "postgres", "postgres"], manifest.Databases[0].Apart!.Select(d => d.DumpedAs));
        Assert.Equal([("postgres", "postgres", true), ("shop", "postgres", true), ("site", "postgres", true)], old.Engine.Dumped);
        Assert.Contains("row-7f3a", parts["dump/db/2"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_owners_dump_that_stops_before_writing_anything_goes_again_as_the_superuser()
    {
        // shop's owner could read it all a moment ago; by its dump, a table of another role's was made.
        using var old = new BackupHost();
        old.Engine.Exec = (_, command, _, _) => Task.FromResult<ExecResult?>(command[0] == "pg_dump" && command[command.ToList().IndexOf("-U") + 1] == "shop"
            ? new ExecResult(1, "pg_dump: error: query failed: ERROR:  permission denied for table secret") : null);
        var (file, progress) = await SaveAsync(old);
        Assert.Equal("Saved", progress.Phase);
        var (_, parts) = await ReadAsync(file);
        Assert.Contains("row-7f3a", parts["dump/db/2"], StringComparison.Ordinal);
        Assert.Contains(("shop", "postgres", true), old.Engine.Dumped);
    }

    [Fact]
    public async Task A_database_dropped_while_the_save_runs_leaves_its_part_empty_and_both_ends_say_so()
    {
        using var old = new BackupHost();
        old.Engine.Exec = (_, command, _, _) => Task.FromResult<ExecResult?>(command[0] == "pg_dump" && command.Contains("dbname='site'")
            ? new ExecResult(1, "pg_dump: error: connection to server on socket \"/var/run/postgresql/.s.PGSQL.5432\" failed: FATAL:  database \"site\" does not exist") : null);
        var (file, progress) = await SaveAsync(old);
        Assert.Equal("Saved", progress.Phase);
        Assert.Equal(["The database site on db was dropped while the save ran, so it isn't in the file."], progress.Notes);
        var (_, parts) = await ReadAsync(file);
        Assert.Equal("", parts["dump/db/3"]);

        var (step, _, host) = await RestoreAsync(file);
        using (host)
        {
            Assert.Equal(RestoreStepState.Done, step.State);
            Assert.Contains("site was dropped while the backup was saved: it isn't in the file.", step.Note, StringComparison.Ordinal);
            Assert.DoesNotContain(host.Engine.Restored.Values, v => v.StartsWith("PGDMP site", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_postgres_older_than_10_is_dumped_whole_and_the_file_keeps_its_own_format()
    {
        using var old = new BackupHost();
        old.Engine.PgListFails = true;
        var (file, _) = await SaveAsync(old);
        var (manifest, parts) = await ReadAsync(file);
        Assert.Equal(BackupFormat.Version, manifest.Format);
        Assert.Null(manifest.Databases[0].Apart);
        Assert.Equal("pg_dumpall -U postgres", manifest.Databases[0].Command);
        Assert.Equal(old.Engine.Dump, Assert.Single(parts).Value);
        Assert.Empty(old.Engine.Dumped);
    }

    [Theory]
    [InlineData(BackupFormat.DatabasesApart, UploadProblem.None)]
    [InlineData(BackupFormat.MySqlApart, UploadProblem.None)]
    [InlineData(BackupFormat.NewestManifest + 1, UploadProblem.TooNew)]
    public async Task A_manifest_newer_than_this_gitberth_reads_is_refused(int format, UploadProblem problem)
    {
        using var key = BackupKey.ForNewFile(BackupHost.Passphrase, 1000);
        var output = new MemoryStream();
        using (var writer = new BackupWriter(output, key))
        {
            var manifest = new BackupManifest { Format = format, GitberthVersion = "9.9.9", Host = "homelab" }.ToBytes();
            await writer.WritePartAsync(BackupPartKind.Manifest, "manifest.json", manifest.Length, new MemoryStream(manifest), default);
            await writer.FinishAsync(default);
        }
        using var host = new BackupHost();
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(output.ToArray()), default);
        var check = await restore.CheckAsync(BackupHost.Passphrase);
        Assert.Equal(problem, check.Problem);
        if (problem == UploadProblem.TooNew) Assert.Contains("made by a newer Gitberth (9.9.9)", check.Message!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_apps_database_is_made_the_superusers_loaded_by_a_throwaway_role_that_goes_before_it_gets_its_name()
    {
        using var old = new BackupHost();
        old.Engine.PgDatabases[1] = old.Engine.PgDatabases[1] with { Extensions = ["pgcrypto"] };
        var (file, _) = await SaveAsync(old);
        var (step, _, host) = await RestoreAsync(file);
        using (host)
        {
            Assert.Equal(RestoreStepState.Done, step.State);
            var into = host.Engine.Restored.Single(r => r.Value.StartsWith("PGDMP shop\n", StringComparison.Ordinal)).Key;
            var temp = into["db/".Length..];
            var (loader, password) = host.Engine.RestoredBy[into];
            var scripts = host.Engine.Scripts;
            int At(string text)
            {
                var i = scripts.FindIndex(s => s.Contains(text, StringComparison.Ordinal));
                Assert.True(i >= 0, $"no script holds {text}: {string.Join(" | ", scripts)}");
                return i;
            }
            // Made from template0, the superuser's and closed to PUBLIC; the extension a superuser made, made in it; then it's
            // shop's, and the throwaway role a member of shop's alone.
            var made = At($"CREATE DATABASE \"{temp}\" TEMPLATE template0 ENCODING 'UTF8' LC_COLLATE 'en_US.utf8' LC_CTYPE 'en_US.utf8';\n"
                + $"REVOKE CONNECT, TEMPORARY ON DATABASE \"{temp}\" FROM PUBLIC;");
            var extension = At("CREATE EXTENSION IF NOT EXISTS \"pgcrypto\" WITH SCHEMA \"public\";");
            var granted = At($"GRANT \"shop\" TO \"{loader}\";\nALTER DATABASE \"{temp}\" OWNER TO \"shop\";");
            // After its load: what SQL in it made as the throwaway role becomes shop's; the role is made harmless and dropped;
            // then shop's privileges and settings are made again, and it gets its name.
            var reassigned = At($"REASSIGN OWNED BY \"{loader}\" TO \"shop\";\nDROP OWNED BY \"{loader}\";");
            var disarmed = At($"EXECUTE 'ALTER ROLE \"{loader}\" NOLOGIN PASSWORD NULL'");
            var dropped = scripts.IndexOf($"db: DROP ROLE \"{loader}\";\n");
            var replayed = At($"GRANT CONNECT ON DATABASE \"{temp}\" TO \"shop\";");
            Assert.Contains($"ALTER DATABASE \"{temp}\" SET \"work_mem\" TO '8MB';", scripts[replayed], StringComparison.Ordinal);
            var renamed = scripts.IndexOf($"db: ALTER DATABASE \"{temp}\" RENAME TO \"shop\";\n");
            Assert.True(made < extension && extension < granted && granted < reassigned && reassigned < disarmed && disarmed < dropped && dropped < replayed
                && replayed < renamed, string.Join(" | ", scripts));
            Assert.Equal("postgres", host.Engine.ScriptsBy[extension].User);
            Assert.False(string.IsNullOrEmpty(password));
            Assert.All(host.Engine.ScriptsBy, s => Assert.NotEqual(password, s.Password));
        }
    }

    [Fact]
    public async Task The_superusers_database_holding_an_apps_objects_isnt_restored_and_the_others_are()
    {
        // postgres is the superuser's, and shop's role made a table in it (until Postgres 15 any role may): loading it as the
        // superuser would run what shop made with the superuser's rights. Its list says so; it's left out, and said.
        using var old = new BackupHost();
        old.Engine.PgDatabases[0] = old.Engine.PgDatabases[0] with { Holds = ["shop"] };
        var (file, _) = await SaveAsync(old);

        var (step, _, host) = await RestoreAsync(file);
        using (host)
        {
            Assert.Equal(RestoreStepState.Done, step.State);
            Assert.Contains("postgres wasn't restored: its owner postgres has more than an app's rights, and it holds what a role with only an app's rights made",
                step.Note, StringComparison.Ordinal);
            Assert.False(host.Engine.Restored.ContainsKey("db/postgres"));
            Assert.Equal(["shop", "site"], host.Engine.Restored.Values.Select(v => v.Split('\n')[0]["PGDMP ".Length..]).Order(StringComparer.Ordinal));
            // Its dump was put in the server's container to be listed, and taken away again.
            Assert.Contains(host.Engine.Calls, c => c == "exec db pg_restore");
            Assert.Empty(host.Engine.Spooled);
        }
    }

    [Fact]
    public async Task A_server_whose_roles_all_have_more_than_an_apps_rights_is_restored_as_its_superuser_alone()
    {
        // One app's own Postgres: its user is the superuser, and owns its database. Nothing on it can reach more than it has.
        using var old = new BackupHost();
        old.Engine.PgDatabases.Clear();
        old.Engine.PgDatabases.Add(new FakePgDatabase("postgres", "postgres", ""));
        old.Engine.PgDatabases.Add(new FakePgDatabase("main", "postgres", "INSERT INTO t VALUES ('main-9d2e');\n", ["postgres"]));
        var (file, _) = await SaveAsync(old);

        var (step, _, host) = await RestoreAsync(file, here =>
        {
            here.PgRoles.Clear();
            here.PgRoles["postgres"] = true;
            here.PgRoles["pg_monitor"] = false;
        });
        using (host)
        {
            Assert.Equal(RestoreStepState.Done, step.State);
            var main = host.Engine.Restored.Single(r => r.Value.StartsWith("PGDMP main", StringComparison.Ordinal));
            Assert.EndsWith(" as postgres", main.Value, StringComparison.Ordinal);
            Assert.Equal(("postgres", Password), host.Engine.RestoredBy[main.Key]);
            Assert.EndsWith(" as postgres", host.Engine.Restored["db/postgres"], StringComparison.Ordinal);
            // No role of the restore's own, nothing put in its container to be listed.
            Assert.DoesNotContain(host.Engine.Scripts, s => s.Contains(PostgresApart.Loading, StringComparison.Ordinal));
            Assert.DoesNotContain(host.Engine.Calls, c => c.StartsWith("exec db sh", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_restore_that_stopped_drops_what_it_left_of_its_own_and_leaves_what_it_finished()
    {
        using var old = new BackupHost();
        var (file, _) = await SaveAsync(old);
        var (step, _, host) = await RestoreAsync(file, here =>
        {
            here.PgRelations["postgres"] = 2;
            here.PgNames.Clear();
            here.PgNames.AddRange(["d:postgres", "d:shop", "d:gitberth_restoring_0a1b2c3d4e5f", "d:keep_restoring_0a1b2c3d4e5f", "r:postgres", "r:shop", "r:site",
                "r:gitberth_loading_0a1b2c3d4e5f"]);
        });
        using (host)
        {
            Assert.Equal(RestoreStepState.Done, step.State);
            var scripts = string.Concat(host.Engine.Scripts);
            Assert.Contains("DROP DATABASE IF EXISTS \"gitberth_restoring_0a1b2c3d4e5f\";", scripts, StringComparison.Ordinal);
            Assert.Contains("ALTER ROLE \"gitberth_loading_0a1b2c3d4e5f\" NOLOGIN PASSWORD NULL;", scripts, StringComparison.Ordinal);
            Assert.Contains("DROP ROLE IF EXISTS \"gitberth_loading_0a1b2c3d4e5f\";", scripts, StringComparison.Ordinal);
            Assert.DoesNotContain("\"keep_restoring_0a1b2c3d4e5f\"", scripts, StringComparison.Ordinal);
            // shop got its name the last time: it's left as it is. site is restored.
            Assert.Contains("shop is here already: it's left as it is.", step.Note, StringComparison.Ordinal);
            // postgres holds what the last time loaded into it: it's left as it is too.
            Assert.Contains("postgres holds tables here already: it's left as it is.", step.Note, StringComparison.Ordinal);
            Assert.False(host.Engine.Restored.ContainsKey("db/postgres"));
            Assert.DoesNotContain(host.Engine.Restored.Values, v => v.StartsWith("PGDMP shop", StringComparison.Ordinal));
            Assert.Contains(host.Engine.Restored.Values, v => v.StartsWith("PGDMP site", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_database_whose_load_fails_leaves_nothing_of_it_and_the_others_restored()
    {
        using var old = new BackupHost();
        var (file, _) = await SaveAsync(old);
        var (step, log, host) = await RestoreAsync(file, here => here.Exec = (_, command, _, _) => Task.FromResult<ExecResult?>(command[0] == "pg_restore"
            && command.Contains("--role=shop") ? new ExecResult(1, "pg_restore: error: connection to server failed: FATAL:  too many connections for role") : null));
        using (host)
        {
            Assert.Equal(RestoreStepState.Failed, step.State);
            Assert.StartsWith("shop: its load failed: connection to server failed: FATAL:  too many connections for role.", step.Note, StringComparison.Ordinal);
            Assert.Contains("site: restored with site's rights.", step.Note, StringComparison.Ordinal);
            // shop's database being loaded, and its loading role, are gone; it never got its name.
            var made = host.Engine.Scripts.First(s => s.Contains("GRANT \"shop\" TO", StringComparison.Ordinal));
            var loader = System.Text.RegularExpressions.Regex.Match(made, "CREATE ROLE \"(gitberth_loading_[0-9a-f]{12})\"").Groups[1].Value;
            var temp = System.Text.RegularExpressions.Regex.Match(made, "ALTER DATABASE \"(gitberth_restoring_[0-9a-f]{12})\" OWNER TO \"shop\"").Groups[1].Value;
            var scripts = string.Concat(host.Engine.Scripts);
            Assert.Contains($"DROP DATABASE IF EXISTS \"{temp}\";", scripts, StringComparison.Ordinal);
            Assert.Contains($"DROP ROLE IF EXISTS \"{loader}\";", scripts, StringComparison.Ordinal);
            Assert.DoesNotContain($"ALTER DATABASE \"{temp}\" RENAME TO \"shop\";", scripts, StringComparison.Ordinal);
            Assert.Contains("failed. shop: its load failed", log, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_older_backups_server_whose_roles_all_have_more_than_an_apps_rights_takes_its_whole_dump_as_before()
    {
        using var old = new BackupHost();
        old.Engine.PgListFails = true;
        var (file, _) = await SaveAsync(old);
        var (step, _, host) = await RestoreAsync(file, here =>
        {
            here.PgRoles.Clear();
            here.PgRoles["postgres"] = true;
        });
        using (host)
        {
            Assert.Equal(RestoreStepState.Done, step.State);
            // Its roles first: the dump's start, up to its first database; then the whole of it.
            Assert.Equal(["CREATE ROLE shop;\nCREATE DATABASE shop OWNER shop;\n", old.Engine.Dump], host.Engine.Loaded);
            Assert.Equal("Made, and its dump loaded.", step.Note);
            Assert.DoesNotContain(host.Engine.Calls, c => c.StartsWith("create gitberth-helper-restore-db-", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task An_older_backups_server_that_apps_shared_comes_back_through_a_throwaway_server_each_database_with_its_owners_rights()
    {
        using var old = new BackupHost();
        old.Engine.PgListFails = true;
        old.Engine.PgDatabases.Add(new FakePgDatabase("ledger", "postgres", "INSERT INTO books VALUES (1);\n"));
        var (file, _) = await SaveAsync(old);
        // The throwaway server's catalog, as the dump made it (this host's engine answers for it).
        var (step, log, host) = await RestoreAsync(file, here =>
        {
            here.PgDatabases.Add(new FakePgDatabase("ledger", "postgres", "INSERT INTO books VALUES (1);\n"));
            here.PgRelations["ledger"] = 3;
        });
        using (host)
        {
            Assert.Equal(RestoreStepState.Done, step.State);
            Assert.Contains("can't be kept fully apart", log, StringComparison.Ordinal);
            // Its roles alone into db; the whole dump into a throwaway server of its image, with no network.
            Assert.Equal("CREATE ROLE shop;\nCREATE DATABASE shop OWNER shop;\n", Assert.Single(host.Engine.Loaded, l => l.Length < 100));
            var helper = host.Engine.Calls.Single(c => c.StartsWith("create gitberth-helper-restore-db-", StringComparison.Ordinal))["create ".Length..];
            Assert.Contains(old.Engine.Dump, host.Engine.Loaded);
            // shop and site copied out of it, each loaded as a role of the restore's own acting as its owner; their privileges
            // and settings made again with the owner's rights alone (the throwaway server's catalog is the dump's word).
            foreach (var name in new[] { "shop", "site" })
            {
                var (into, archive) = host.Engine.Restored.Single(r => r.Value == $"PGDMP {name} --role={name}");
                Assert.StartsWith("gitberth_loading_", host.Engine.RestoredBy[into].User, StringComparison.Ordinal);
                Assert.Contains(host.Engine.Scripts, s => s.StartsWith($"db: \\set ON_ERROR_STOP on\nSET ROLE \"{name}\";\n\\set ON_ERROR_STOP off\nREVOKE ALL ON DATABASE \"{into["db/".Length..]}\"",
                    StringComparison.Ordinal));
                Assert.Contains($"{name}: restored with {name}'s rights.", step.Note, StringComparison.Ordinal);
            }
            // The superuser's ledger holds tables, and anything in the dump could have changed it there: left out, and said.
            // The superuser's postgres is empty: no loss.
            Assert.Contains("ledger wasn't restored: its owner postgres has more than an app's rights, and the dump of this older backup was loaded as the superuser",
                step.Note, StringComparison.Ordinal);
            Assert.DoesNotContain(host.Engine.Restored.Keys, k => k is "db/postgres" or "db/ledger");
            Assert.Contains($"rm {helper}", host.Engine.Calls);
            Assert.Contains($"volume-rm {helper}-data", host.Engine.Calls);
            Assert.Empty(host.Engine.Spooled);
        }
    }
}
