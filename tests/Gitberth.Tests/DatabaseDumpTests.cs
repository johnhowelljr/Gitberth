using System.IO.Compression;
using System.Text;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Security;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Import data from an uploaded dump: the file taken by its name and kept in the data folder (never past its cap), what it
/// holds told by its first bytes, each format loaded as the database's own role (plain and gzipped SQL by psql in its
/// restricted mode, custom and tar by pg_restore) with what was gone on past as warnings, the same empty and Replace rules
/// as a copy from a connection string, audited by the file's name, and the file removed whatever came of it.
/// </summary>
public sealed class DatabaseDumpTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-dump-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Factory _db;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly PostgresHost _host = new();
    private readonly BackupTestEngine _engine = new();
    private readonly DatabaseService _service;
    private readonly Audit.AuditLog _audit = new();
    private readonly int _shopId;
    private readonly ManagedDatabase _row;

    // What the server answers, and what each load got.
    private long _relations;
    private ExecResult _load = new(0, "");
    private readonly List<(IReadOnlyList<string> Command, string Input)> _loads = [];
    private readonly List<string> _steps = [];

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    public DatabaseDumpTests()
    {
        Directory.CreateDirectory(_dir);
        var options = new GitberthOptions { DataDir = _dir };
        _db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "gitberth.db")}").Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            var shop = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop" };
            db.Apps.Add(shop);
            db.SaveChanges();
            _shopId = shop.Id;
            _row = new ManagedDatabase
            {
                AppId = shop.Id, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "shop", Role = "shop", Variable = "DATABASE_URL",
                ProtectedPassword = _protector.Protect("app-pass-not-real"), Created = true,
            };
            db.ManagedDatabases.Add(_row);
            db.SaveChanges();
        }
        _host.Databases.Add("shop");
        _host.Roles.Add("shop");
        _host.Answers = e =>
        {
            if (e.Stdin == PostgresSql.Relations) return Step("count", new ProcessResult(0, $"{_relations}\n", ""));
            if (e.Stdin?.StartsWith("CREATE DATABASE", StringComparison.Ordinal) == true) return Step("remake", new ProcessResult(0, "", ""));
            return null;
        };
        _engine.Exec = ExecAsync;
        var docker = new DockerCli(options) { Runner = _host.RunAsync };
        var servers = new DatabaseServers(TestEngines.Home(cli: docker), new SettingsService(_db, _protector), options, NullLogger<DatabaseServers>.Instance);
        _service = new DatabaseService(_db, TestEngines.Home(cli: docker, backup: _engine), _protector, servers, options, NullLogger<DatabaseService>.Instance,
            audit: _audit, appLocks: new Deploy.AppLocks()) { DumpLimit = 64 * 1024 };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private ProcessResult Step(string name, ProcessResult answer)
    {
        _steps.Add(name);
        return answer;
    }

    // The streaming exec: Replace's keep (pg_dump out), and the load (the file in).
    private async Task<ExecResult?> ExecAsync(string container, IReadOnlyList<string> command, Stream? stdin, Stream? stdout)
    {
        Assert.Equal("postgres", container);
        if (command[0] == "pg_dump")
        {
            _steps.Add("keep");
            await stdout!.WriteAsync("PGDMP kept"u8.ToArray());
            return new ExecResult(0, "");
        }
        _steps.Add("load");
        var input = new MemoryStream();
        await stdin!.CopyToAsync(input);
        _loads.Add((command, Encoding.UTF8.GetString(input.ToArray())));
        return _load;
    }

    private const string Sql = "CREATE TABLE customers (id serial PRIMARY KEY, name text);\nCOPY customers (id, name) FROM stdin;\n1\tAnn\n\\.\n";

    private async Task<UploadedDump> UploadAsync(string name, byte[] content) =>
        await _service.ReceiveDumpAsync(_shopId, _row.Id, name, new MemoryStream(content), default);

    private static byte[] Gzip(string text)
    {
        var packed = new MemoryStream();
        using (var gz = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(Encoding.UTF8.GetBytes(text));
        return packed.ToArray();
    }

    private static byte[] Tar()
    {
        var tar = new byte[1024];
        "toc.dat"u8.CopyTo(tar);
        "ustar"u8.CopyTo(tar.AsSpan(257));
        return tar;
    }

    private string DumpsLeft => Directory.Exists(Path.Combine(_dir, "imports")) ? string.Join(",", Directory.EnumerateFileSystemEntries(Path.Combine(_dir, "imports"))) : "";

    [Fact]
    public async Task Each_format_is_loaded_as_the_databases_role_and_the_file_goes_after()
    {
        var cases = new (string Name, byte[] Content, string Tool, string Format, string Input)[]
        {
            ("shop.sql", Encoding.UTF8.GetBytes(Sql), "psql", "plain SQL", Sql),
            ("shop.sql.gz", Gzip(Sql), "psql", "gzipped SQL", Sql),
            ("shop.dump", Encoding.UTF8.GetBytes("PGDMP custom archive"), "pg_restore", "pg_dump's custom format", "PGDMP custom archive"),
            // A custom archive by any of the names taken: what it holds decides, not its name.
            ("shop.backup", Encoding.UTF8.GetBytes("PGDMP from a host's backup"), "pg_restore", "pg_dump's custom format", "PGDMP from a host's backup"),
            ("shop.tar", Tar(), "pg_restore", "pg_dump's tar format", Encoding.UTF8.GetString(Tar())),
        };
        foreach (var (name, content, tool, format, input) in cases)
        {
            _loads.Clear();
            var dump = await UploadAsync(name, content);
            Assert.Equal((name, (long)content.Length), (dump.Name, dump.Size));
            Assert.True(File.Exists(Path.Combine(_dir, "imports", dump.Id, "dump")));

            var result = await _service.ImportDumpAsync(_shopId, _row.Id, dump.Id, replace: false);

            Assert.True(result.Ok, result.Message);
            Assert.Equal($"Loaded {name} into shop.", result.Message);
            var (command, fed) = Assert.Single(_loads);
            // Signed in as the database's role, never the server's superuser; its password only in the environment (the
            // test engine refuses a secret on a command line).
            Assert.DoesNotContain("postgres", command);
            Assert.Equal(input, fed);
            if (tool == "psql")
            {
                // Through sh: a psql that only enters restricted mode first (the load stops there when it can't), then the
                // one that reads the file, as shop, with a fresh key.
                Assert.Equal("sh", command[0]);
                Assert.Contains("exec psql -X -q -w -v ON_ERROR_STOP=0 -U \"$1\" -d \"$2\"", command[2], StringComparison.Ordinal);
                Assert.Equal(["shop", "shop"], command.Skip(4).Take(2));
                Assert.Matches("^[0-9a-f]{32}$", command[6]);
            }
            else
            {
                Assert.Equal(tool, command[0]);
                Assert.Equal("shop", command[command.ToList().IndexOf("-U") + 1]);
                Assert.Contains(format.Contains("tar", StringComparison.Ordinal) ? "--format=tar" : "--format=custom", command);
                Assert.Contains("--no-owner", command);
            }
            var entry = _audit.Entries.Last(e => e.Action == "app.database.imported");
            Assert.Equal($"Imported data into Shop's database shop from an uploaded file {name}.", entry.Summary);
            Assert.Contains(entry.Changes, c => c.Field == "Source" && c.To!.Contains(format, StringComparison.Ordinal));
            // Gone once it's been tried.
            Assert.Equal("", DumpsLeft);
            Assert.Null(_service.FindDump(dump.Id, _shopId, _row.Id));
        }
    }

    [Fact]
    public async Task What_psql_went_on_past_is_said_and_a_load_that_stopped_or_a_broken_gzip_fails()
    {
        // psql goes on past each error: the server's refusals are listed first, then psql's own.
        _load = new ExecResult(0, "psql:<stdin>:5: error: backslash commands are restricted; only \\unrestrict is allowed\n"
            + "psql:<stdin>:26: ERROR:  permission denied to create extension \"pg_stat_statements\"\n");
        var warned = await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.sql", Encoding.UTF8.GetBytes(Sql))).Id, replace: false);
        Assert.True(warned.Ok);
        Assert.Equal("Loaded shop.sql into shop, without what psql went on past below.", warned.Message);
        Assert.StartsWith("psql:<stdin>:26: ERROR:  permission denied", warned.Warnings[0], StringComparison.Ordinal);
        Assert.Equal(2, warned.Warnings.Count);

        // psql itself stopping (it couldn't sign in): a failure, audited.
        _load = new ExecResult(2, "psql: error: connection to server on socket \"/var/run/postgresql/.s.PGSQL.5432\" failed: FATAL:  password authentication failed for user \"shop\"\n");
        var stopped = await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.sql", Encoding.UTF8.GetBytes(Sql))).Id, replace: false);
        Assert.False(stopped.Ok);
        Assert.StartsWith("shop.sql couldn't be loaded: connection to server on socket", stopped.Message, StringComparison.Ordinal);
        Assert.Equal(Audit.AuditOutcome.Failed, _audit.Entries.Last().Outcome);

        // A gzip cut short: part of it may have gone in, so it isn't taken for a whole load.
        _load = new ExecResult(0, "");
        var gz = Gzip(Sql + new string('x', 5000));
        var broken = await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.sql.gz", gz[..(gz.Length / 2)])).Id, replace: false);
        Assert.False(broken.Ok);
        Assert.Contains("isn't a whole gzip file", broken.Message);

        // pg_restore going on past some: taken, with what it said.
        _load = new ExecResult(1, "pg_restore: error: could not execute query: ERROR:  extension \"postgis\" is not available\npg_restore: warning: errors ignored on restore: 1\n");
        var restored = await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.dump", "PGDMP x"u8.ToArray())).Id, replace: false);
        Assert.True(restored.Ok);
        Assert.Equal("Loaded shop.dump into shop, without what pg_restore went on past below.", restored.Message);
        Assert.Equal("", DumpsLeft);
    }

    [Fact]
    public async Task Plain_sql_loads_only_when_the_containers_own_psql_restricts_and_stops_before_the_file_when_restrict_fails()
    {
        // The server runs 18.1, but its container's psql is 17.5, from before \restrict: refused before anything changes.
        _host.PsqlVersion = "psql (PostgreSQL) 17.5 (Debian 17.5-1.pgdg120+1)\n";
        _relations = 4;
        var old = await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.sql", Encoding.UTF8.GetBytes(Sql))).Id, replace: true);
        Assert.False(old.Ok);
        Assert.Equal("postgres's psql is 17.5, which can't keep a SQL file's own commands from running: update the server to the release of August 2025 or later "
            + "(18, 17.6, 16.10, 15.14, 14.19, 13.22), or upload pg_dump's custom format (pg_dump -Fc).", old.Message);
        Assert.Empty(_loads);
        Assert.DoesNotContain("keep", _steps);
        // The custom format doesn't need it.
        Assert.True((await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.dump", "PGDMP x"u8.ToArray())).Id, replace: true)).Ok);

        // A psql that says 18 but can't \restrict after all: its first psql stops at that line, so the file never runs.
        _host.PsqlVersion = "psql (PostgreSQL) 18.1\n";
        _relations = 0;
        _loads.Clear();
        _load = new ExecResult(97, "psql: error: invalid command \\restrict\nTry \\? for help.\n");
        var stopped = await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.sql", Encoding.UTF8.GetBytes(Sql))).Id, replace: false);
        Assert.False(stopped.Ok);
        Assert.Equal("shop.sql couldn't be loaded: psql here can't keep the file's own commands from running (invalid command \\restrict), so none of it ran.", stopped.Message);
        // One exec: a psql that only enters restricted mode, stopping at its first error, before the one that reads the file.
        var (command, _) = Assert.Single(_loads);
        Assert.Equal(["sh", "-c"], command.Take(2));
        Assert.Equal(["sh", "shop", "shop"], command.Skip(3).Take(3));
        Assert.Matches("^[0-9a-f]{32}$", command[6]);
        var script = command[2];
        var check = script[..script.IndexOf("||", StringComparison.Ordinal)];
        Assert.Contains("ON_ERROR_STOP=1", check, StringComparison.Ordinal);
        Assert.Contains("-c \"\\\\restrict $3\"", check, StringComparison.Ordinal);
        Assert.DoesNotContain("-f", check, StringComparison.Ordinal);
        Assert.Contains("|| exit 97; exec psql -X -q -w -v ON_ERROR_STOP=0 -U \"$1\" -d \"$2\" -c \"\\\\restrict $3\" -f -", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dumps_left_behind_are_swept_at_startup_and_on_a_timer_not_only_by_the_next_upload()
    {
        var fresh = await UploadAsync("new.sql", Encoding.UTF8.GetBytes(Sql));
        // One whose dialog went away without it (a closed tab), past its hour; one whose upload broke off two hours ago (no
        // upload.json); one still coming in (no upload.json, written to now).
        var left = await UploadAsync("old.sql", Encoding.UTF8.GetBytes(Sql));
        await File.WriteAllTextAsync(Path.Combine(_dir, "imports", left.Id, "upload.json"), System.Text.Json.JsonSerializer.Serialize(left with { At = DateTime.UtcNow.AddHours(-2) }));
        var broken = Path.Combine(_dir, "imports", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(broken);
        await File.WriteAllTextAsync(Path.Combine(broken, "dump"), "CREATE TABLE half");
        File.SetLastWriteTimeUtc(Path.Combine(broken, "dump"), DateTime.UtcNow.AddHours(-2));
        Directory.SetLastWriteTimeUtc(broken, DateTime.UtcNow.AddHours(-2));
        var coming = Path.Combine(_dir, "imports", "fedcba9876543210fedcba9876543210");
        Directory.CreateDirectory(coming);
        await File.WriteAllTextAsync(Path.Combine(coming, "dump"), "CREATE TABLE still");

        var sweeper = new DumpSweeper(_service, NullLogger<DumpSweeper>.Instance) { Every = TimeSpan.FromMilliseconds(50) };
        await sweeper.StartAsync(default);
        try
        {
            await Eventually.UntilAsync(() => !Directory.Exists(Path.Combine(_dir, "imports", left.Id)) && !Directory.Exists(broken), "the dumps left behind are swept");
        }
        finally
        {
            await sweeper.StopAsync(default);
        }

        Assert.NotNull(_service.FindDump(fresh.Id, _shopId, _row.Id));
        Assert.True(Directory.Exists(coming));
    }

    [Fact]
    public async Task The_same_empty_and_replace_rules_hold_as_for_a_connection_string()
    {
        _relations = 4;
        var refused = await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.sql", Encoding.UTF8.GetBytes(Sql))).Id, replace: false);
        Assert.False(refused.Ok);
        Assert.StartsWith("shop isn't empty: it holds 4 tables, views or sequences. Choose Replace what's there", refused.Message, StringComparison.Ordinal);
        Assert.Empty(_loads);

        _steps.Clear();
        var replaced = await _service.ImportDumpAsync(_shopId, _row.Id, (await UploadAsync("shop.sql.gz", Gzip(Sql))).Id, replace: true);
        Assert.True(replaced.Ok, replaced.Message);
        // What it held is kept first, then it's made again, empty, then the file goes in.
        Assert.Equal(["count", "keep", "remake", "load"], _steps);
        var kept = Assert.Single(Directory.GetFiles(Path.Combine(_dir, "dumps", "postgres")));
        Assert.Matches(@"^shop-\d{8}T\d{6}Z\.dump$", Path.GetFileName(kept));
        Assert.Equal("PGDMP kept", File.ReadAllText(kept));
        Assert.Equal($"Replaced what shop held with shop.sql.gz. What it held before is kept in {kept} (Gitberth's data folder) until you delete it.", replaced.Message);
        Assert.Equal("Imported data into Shop's database shop from an uploaded file shop.sql.gz, replacing what it held.", _audit.Entries.Last().Summary);
    }

    [Fact]
    public async Task A_file_is_taken_by_its_name_up_to_its_cap_for_one_of_the_apps_postgres_databases_and_waits_an_hour_at_most()
    {
        var wrong = await Assert.ThrowsAsync<UploadRefusedException>(() => UploadAsync("shop.zip", [1, 2, 3]));
        Assert.Equal("Upload a .sql, .sql.gz, .dump, .backup or .tar file: plain SQL, gzipped SQL, or pg_dump's custom or tar format.", wrong.Message);
        var big = await Assert.ThrowsAsync<UploadRefusedException>(() => UploadAsync("shop.sql", new byte[65 * 1024]));
        Assert.StartsWith("The file is larger than 64 KB, the most Gitberth takes in an upload", big.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<UploadRefusedException>(() => UploadAsync("shop.sql", []));
        // Nothing of a refused one is left behind.
        Assert.Equal("", DumpsLeft);
        // Another app's database, or one that isn't there: refused before the file is read.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ReceiveDumpAsync(_shopId + 1, _row.Id, "shop.sql", new MemoryStream([1]), default));

        // Found only for its own database, and only within its hour.
        var dump = await UploadAsync("SHOP.SQL", Encoding.UTF8.GetBytes(Sql));
        Assert.NotNull(_service.FindDump(dump.Id, _shopId, _row.Id));
        Assert.Null(_service.FindDump(dump.Id, _shopId, _row.Id + 1));
        Assert.Null(_service.FindDump("../../etc", _shopId, _row.Id));
        var gone = await _service.ImportDumpAsync(_shopId, _row.Id, "0123456789abcdef0123456789abcdef", replace: false);
        Assert.Equal("The uploaded file is gone (it waits an hour at most): upload it again.", gone.Message);
        _service.DiscardDump(dump.Id);
        Assert.Equal("", DumpsLeft);
    }

    [Fact]
    public void What_a_file_holds_is_told_by_its_first_bytes_and_psqls_restricted_mode_by_the_servers_version()
    {
        Assert.Equal(DumpFormat.Custom, DumpFiles.Sniff("PGDMP\x01\x10"u8));
        Assert.Equal(DumpFormat.GzipSql, DumpFiles.Sniff(new byte[] { 0x1f, 0x8b, 8, 0 }));
        Assert.Equal(DumpFormat.Tar, DumpFiles.Sniff(Tar()));
        Assert.Equal(DumpFormat.Sql, DumpFiles.Sniff("--\n-- PostgreSQL database dump\n"u8));
        Assert.Equal(DumpFormat.Sql, DumpFiles.Sniff([]));
        Assert.Null(DumpFiles.NameProblem("db.SQL.GZ"));
        Assert.NotNull(DumpFiles.NameProblem("db.gz"));
        // \restrict came with the release of August 2025.
        Assert.True(PostgresSql.Restricts(180000));
        Assert.True(PostgresSql.Restricts(170006));
        Assert.False(PostgresSql.Restricts(170005));
        Assert.True(PostgresSql.Restricts(160010));
        Assert.False(PostgresSql.Restricts(150013));
        Assert.True(PostgresSql.Restricts(130022));
        Assert.False(PostgresSql.Restricts(120020));
        Assert.False(PostgresSql.Restricts(90624));
        Assert.Equal(["pg_restore", "-w", "-U", "shop", "-d", "shop", "--format=tar", "--no-owner", "--no-privileges"],
            PostgresSql.LoadDump("shop", "shop", DumpFormat.Tar, "k1"));
        Assert.Equal(["sh", "-c", "psql -X -q -w -v ON_ERROR_STOP=1 -U \"$1\" -d \"$2\" -c \"\\\\restrict $3\" > /dev/null || exit 97; "
                + "exec psql -X -q -w -v ON_ERROR_STOP=0 -U \"$1\" -d \"$2\" -c \"\\\\restrict $3\" -f -", "sh", "shop", "shop", "k1"],
            PostgresSql.LoadDump("shop", "shop", DumpFormat.GzipSql, "k1"));
        // psql's own version, as psql --version says it.
        Assert.Equal((180001, 170005, 160010, 90624, (int?)null), (PostgresSql.ParsePsqlVersion("psql (PostgreSQL) 18.1 (Debian 18.1-1.pgdg13+2)\n")!.Value,
            PostgresSql.ParsePsqlVersion("psql (PostgreSQL) 17.5")!.Value, PostgresSql.ParsePsqlVersion("psql (PostgreSQL) 16.10")!.Value,
            PostgresSql.ParsePsqlVersion("psql (PostgreSQL) 9.6.24")!.Value, PostgresSql.ParsePsqlVersion("sh: psql: not found")));
        Assert.Equal(("1.5 MB", "64 KB", "12 bytes"), (DumpFiles.Size(1536 * 1024), DumpFiles.Size(64 * 1024), DumpFiles.Size(12)));
    }
}
