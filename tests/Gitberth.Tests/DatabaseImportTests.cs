using System.Text;
using System.Text.Json;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Import data's pieces that need no server: a connection string read into the source's parts (or refused, saying how to
/// fix it), the commands and the environment that reach the source, Replace's SQL, and which versions pg_dump reads.
/// </summary>
public sealed class DatabaseImportPartsTests
{
    // Every character a shell or a URL could take for its own, and a core to look for.
    internal const string Password = "Zq9 p@ss:w/rd$'\"`\\;&|<>%#?x";

    internal static readonly string Url = $"postgresql://importer-7:{Uri.EscapeDataString(Password)}@db.example.com:6543/shop_prod?sslmode=verify-full&schema=public";

    [Fact]
    public void A_connection_string_is_read_into_the_sources_parts_each_unescaped()
    {
        var (source, refusal) = DatabaseUrls.ReadImportSource("  " + Url + "\n");

        Assert.Null(refusal);
        Assert.Equal(new ImportSource("db.example.com", 6543, "importer-7", Password, "shop_prod", "verify-full"), source);
        // Its text never holds the user or the password, wherever it's written.
        Assert.Equal("db.example.com:6543/shop_prod", source!.ToString());
        // An encrypted connection unless it says otherwise; 5432, and the user's own database, when it names none (as libpq).
        Assert.Equal(new ImportSource("db", 5432, "bob", "pw", "bob", "require"), DatabaseUrls.ReadImportSource("postgres://bob:pw@db").Source);
        Assert.Equal(new ImportSource("10.0.0.5", 5432, "bob", "", "app", "disable"), DatabaseUrls.ReadImportSource("postgres://bob@10.0.0.5/app?sslmode=DISABLE#x").Source);
    }

    [Theory]
    [InlineData("", "Paste the connection string of the database to copy from: postgres://user:password@host:5432/database.")]
    [InlineData("mysql://u:Zq9pw@db/app", DatabaseUrls.NotPostgres)]
    [InlineData("Host=db;Username=u;Password=Zq9pw", DatabaseUrls.NotPostgres)]
    [InlineData("postgres://u:Zq9p@ss@db/app", "It has more than one @: write an @ in the user or password as %40.")]
    [InlineData("postgres://db/app", "It names no user: postgres://user:password@host:5432/database.")]
    [InlineData("postgres://u:Zq9pw@db/app?sslmode=sometimes", "sslmode=sometimes isn't one Postgres knows: it's disable, allow, prefer, require, verify-ca or verify-full.")]
    [InlineData("postgres://u:Zq9pw@db:0/app", "0 isn't a port: it's from 1 to 65535.")]
    [InlineData("postgres://u:Zq9/pw@db/app", "That connection string can't be read. It's postgres://user:password@host:5432/database, with an @, : or / in the user or password written as %40, %3A or %2F.")]
    public void What_cant_be_read_is_refused_saying_how_to_fix_it_and_never_what_was_given(string text, string refusal)
    {
        var (source, why) = DatabaseUrls.ReadImportSource(text);

        Assert.Null(source);
        Assert.Equal(refusal, why);
        Assert.DoesNotContain("Zq9", why, StringComparison.Ordinal);
    }

    [Fact]
    public void The_source_is_reached_through_the_environment_of_pg_dump_alone_never_a_command_line()
    {
        var source = DatabaseUrls.ReadImportSource(Url).Source!;
        var env = PostgresSql.SourceEnvironment(source);

        Assert.Equal(new Dictionary<string, string>
        {
            ["SOURCE_HOST"] = "db.example.com", ["SOURCE_PORT"] = "6543", ["SOURCE_USER"] = "importer-7", ["SOURCE_PASSWORD"] = Password,
            ["SOURCE_DATABASE"] = "shop_prod", ["SOURCE_SSLMODE"] = "verify-full",
        }.OrderBy(p => p.Key), env.OrderBy(p => p.Key));
        // Names libpq never reads on its own: psql and pg_restore, which sign in to Gitberth's server, never see them as theirs.
        Assert.All(env.Keys, k => Assert.False(k.StartsWith("PG", StringComparison.Ordinal), k));

        // The copy: pg_dump of the source (handed its parts in the script, by name) into pg_restore signed in as the
        // database's own role, never as the server's superuser. The names are the shell's arguments.
        var import = PostgresSql.Import("shop", "shop");
        Assert.Equal(["sh", "-c",
            "PGHOST=\"$SOURCE_HOST\" PGPORT=\"$SOURCE_PORT\" PGUSER=\"$SOURCE_USER\" PGPASSWORD=\"$SOURCE_PASSWORD\" PGDATABASE=\"$SOURCE_DATABASE\" PGSSLMODE=\"$SOURCE_SSLMODE\" PGCONNECT_TIMEOUT=15"
            + " pg_dump -w -Fc --no-owner --no-privileges | pg_restore -w -U \"$1\" -d \"$2\" --no-owner --no-privileges",
            "sh", "shop", "shop"], import);
        // PGPASSWORD is always handed over, even empty: the role's own (the exec's PGPASSWORD, for pg_restore) never
        // reaches the source. And nothing anywhere asks for a password.
        Assert.Contains("PGPASSWORD=\"$SOURCE_PASSWORD\" ", PostgresSql.ToSource, StringComparison.Ordinal);
        Assert.Contains("pg_dump -w ", import[2], StringComparison.Ordinal);
        Assert.Equal(["sh", "-c", PostgresSql.ToSource + " exec psql -X -q -t -A -w -v ON_ERROR_STOP=1 -f -"], PostgresSql.SourceProbe());
        // No value of the source's is on either command line.
        foreach (var word in import.Concat(PostgresSql.SourceProbe()))
            Assert.DoesNotContain(env.Values.Where(v => v.Length > 3), v => word.Contains(v, StringComparison.Ordinal));

        // What Replace keeps first: everything, its owners and privileges included, as the database's own role.
        Assert.Equal(["pg_dump", "-w", "-U", "shop", "-d", "shop", "-Fc"], PostgresSql.KeepDump("shop", "shop"));
    }

    [Fact]
    public void Replace_makes_the_database_again_before_the_old_one_is_dropped()
    {
        Assert.Equal("CREATE DATABASE \"shop_import\" OWNER \"shop\" TEMPLATE template0;\n"
            + "REVOKE CONNECT, TEMPORARY ON DATABASE \"shop_import\" FROM PUBLIC;\n"
            + "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = 'shop' AND pid <> pg_backend_pid();\n"
            + "DROP DATABASE IF EXISTS \"shop\" WITH (FORCE);\n"
            + "ALTER DATABASE \"shop_import\" RENAME TO \"shop\";\n", PostgresSql.Remake("shop", "shop", "shop_import", 180001));
        // Its statements by their line, as psql says where it stopped.
        var lines = PostgresSql.Remake("shop", "shop", "shop_import", 180001).Split('\n');
        Assert.StartsWith("CREATE DATABASE", lines[PostgresSql.RemakeCreateStatement - 1], StringComparison.Ordinal);
        Assert.StartsWith("DROP DATABASE", lines[PostgresSql.RemakeDropStatement - 1], StringComparison.Ordinal);
        Assert.StartsWith("ALTER DATABASE", lines[PostgresSql.RemakeRenameStatement - 1], StringComparison.Ordinal);
        // Before 13 there's no FORCE: its sessions were ended the line before.
        Assert.Contains("DROP DATABASE IF EXISTS \"old\";\n", PostgresSql.Remake("old", "old", "old_import", 120015), StringComparison.Ordinal);
        Assert.Equal("SET search_path = pg_catalog, pg_temp;\n"
            + "SELECT pg_catalog.count(*) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) c.relnamespace "
            + "WHERE c.relkind OPERATOR(pg_catalog.=) ANY ('{r,p,v,m,S,f}'::pg_catalog.\"char\"[]) AND n.nspname OPERATOR(pg_catalog.!~) '^pg_' "
            + "AND n.nspname OPERATOR(pg_catalog.<>) 'information_schema';", PostgresSql.Relations);
    }

    [Fact]
    public void A_source_newer_than_the_servers_pg_dump_is_told_apart()
    {
        Assert.True(PostgresSql.Newer(190000, 180001));
        Assert.False(PostgresSql.Newer(180004, 180001));
        Assert.False(PostgresSql.Newer(170004, 180001));
        Assert.False(PostgresSql.Newer(90624, 100000));
        Assert.True(PostgresSql.Newer(100000, 90624));
        Assert.True(PostgresSql.Newer(90624, 90512));
        Assert.Equal(("18", "9.6"), (PostgresSql.MajorText(180001), PostgresSql.MajorText(90624)));
        Assert.Equal((170004L, 3L, (long?)null), (PostgresSql.ParseNumber("170004\n")!.Value, PostgresSql.ParseNumber(" 3 \r\n")!.Value, PostgresSql.ParseNumber("psql: error")));
    }
}

/// <summary>
/// Import data into an app's Postgres database on this host, against the test host's Postgres server (its psql, and the
/// import's shell): what's asked of the source and how, what's refused before anything changes, what Replace keeps first
/// and when it never empties anything, what pg_restore went past, and what the audit log keeps.
/// </summary>
public sealed class DatabaseImportTests : IDisposable
{
    private const string Password = DatabaseImportPartsTests.Password;
    private static readonly string Url = DatabaseImportPartsTests.Url;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-import-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Factory _db;
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly PostgresHost _host = new();
    private readonly BackupTestEngine _engine = new();
    private readonly DatabaseService _service;
    private readonly Audit.AuditLog _audit = new();
    private readonly int _shopId;
    private readonly ManagedDatabase _row;

    // What the source and the server answer, and the order things were asked in.
    private ProcessResult _source = new(0, "170004\n", "");
    private ProcessResult _import = new(0, "", "");
    private ProcessResult _remake = new(0, "", "");
    private ProcessResult _rename = new(0, "", "");
    private readonly Queue<long> _counts = new();
    private long _relations;
    private string _dump = "PGDMP shop";
    private ExecResult? _keepFails;
    private readonly List<string> _steps = [];

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    public DatabaseImportTests()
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
                ProtectedPassword = _protector.Protect("apppass"), Created = true,
            };
            db.ManagedDatabases.Add(_row);
            db.SaveChanges();
        }
        _host.Databases.Add("shop");
        _host.Roles.Add("shop");
        _host.Answers = Answer;
        _engine.Exec = KeepAsync;
        var docker = new DockerCli(options) { Runner = _host.RunAsync };
        var servers = new DatabaseServers(TestEngines.Home(cli: docker), new SettingsService(_db, _protector), options, NullLogger<DatabaseServers>.Instance);
        _service = new DatabaseService(_db, TestEngines.Home(cli: docker, backup: _engine), _protector, servers, options, NullLogger<DatabaseService>.Instance,
            audit: _audit, appLocks: new Deploy.AppLocks());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private ProcessResult? Answer(PostgresHost.Exec e)
    {
        // A name looked up in the server's container: one that's loopback there among others; the rest don't resolve.
        if (e.Command.SequenceEqual(PostgresSql.Resolve()))
            return e.Environment!["SOURCE_HOST"] == "db.loop.example" ? new ProcessResult(0, "10.0.0.9        STREAM db.loop.example\n127.0.0.1       STREAM \n", "") : new ProcessResult(2, "", "");
        if (e.Command[0] == "sh" && e.Command[2].Contains("exec psql", StringComparison.Ordinal)) return Step("probe", _source);
        if (e.Command[0] == "sh" && e.Command[2].Contains("pg_dump", StringComparison.Ordinal)) return Step("import", _import);
        if (e.Stdin == PostgresSql.Relations) return Step("count", new ProcessResult(0, $"{(_counts.Count > 0 ? _counts.Dequeue() : _relations)}\n", ""));
        if (e.Stdin?.StartsWith("CREATE DATABASE", StringComparison.Ordinal) == true) return Step("remake", _remake);
        if (e.Stdin?.StartsWith("ALTER DATABASE", StringComparison.Ordinal) == true) return Step("rename", _rename);
        return null;
    }

    private ProcessResult Step(string name, ProcessResult answer)
    {
        _steps.Add(name);
        return answer;
    }

    // Replace's keep: pg_dump in the server's container, its output streamed out.
    private async Task<ExecResult?> KeepAsync(string container, IReadOnlyList<string> command, Stream? stdin, Stream? stdout)
    {
        if (command[0] != "pg_dump") return null;
        _steps.Add("keep");
        Assert.Equal("postgres", container);
        // As shop, never as the server's superuser.
        Assert.Equal(PostgresSql.KeepDump("shop", "shop"), command);
        await stdout!.WriteAsync(Encoding.UTF8.GetBytes(_keepFails is null ? _dump : "PGD"));
        return _keepFails ?? new ExecResult(0, "");
    }

    // The dumps Replace kept, oldest first: one for each, never written over.
    private string[] KeptFiles => Directory.Exists(Path.Combine(_dir, "dumps", "postgres"))
        ? [.. Directory.GetFiles(Path.Combine(_dir, "dumps", "postgres")).Order(StringComparer.Ordinal)] : [];

    private static string KeptIn(string file) => $"kept in {file} (Gitberth's data folder) until you delete it";

    private IEnumerable<PostgresHost.Exec> Imports => _host.Execs.Where(e => e.Command[0] == "sh" && e.Command[2].Contains("pg_dump", StringComparison.Ordinal));

    private Audit.AuditRecord Audited() => Assert.Single(_audit.Entries, e => e.Action == "app.database.imported");

    [Fact]
    public async Task Data_goes_into_an_empty_database_its_source_reached_through_the_environment_alone()
    {
        Assert.True(await _service.IsEmptyAsync(_shopId, _row.Id));
        _steps.Clear();

        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: false);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(("Copied the data from db.example.com into shop.", 0), (result.Message, result.Warnings.Count));
        Assert.Equal(["probe", "count", "import"], _steps);
        // Asked its version first, with the source's parts alone: the server's own password never goes its way.
        var probe = _host.Execs.Single(e => e.Command[0] == "sh" && e.Command[2].Contains("exec psql", StringComparison.Ordinal));
        Assert.Equal((PostgresSql.SourceVersion, Password, "verify-full"), (probe.Stdin, probe.Environment!["SOURCE_PASSWORD"], probe.Environment["SOURCE_SSLMODE"]));
        Assert.False(probe.Environment.ContainsKey("PGPASSWORD"));
        // The copy, into shop as its own role; its password for pg_restore, the source's parts for pg_dump.
        var import = Assert.Single(Imports);
        Assert.Equal(PostgresSql.Import("shop", "shop"), import.Command);
        Assert.Equal(("apppass", Password, "importer-7", "db.example.com"),
            (import.Environment!["PGPASSWORD"], import.Environment["SOURCE_PASSWORD"], import.Environment["SOURCE_USER"], import.Environment["SOURCE_HOST"]));
        // Docker's command lines name the variables alone, never a value of the source's.
        Assert.Contains(_host.Commands, c => c.Contains("-e") && c.Contains("SOURCE_PASSWORD"));
        Assert.DoesNotContain(_host.Commands, c => c.Any(a => a.Contains("Zq9", StringComparison.Ordinal) || a.Contains("importer-7", StringComparison.Ordinal)
            || a.Contains("db.example.com", StringComparison.Ordinal)));
        // Audited by the source's host: never its user or password.
        var entry = Audited();
        Assert.Equal((Audit.AuditOutcome.Succeeded, "Imported data into Shop's database shop from db.example.com."), (entry.Outcome, entry.Summary));
        var json = JsonSerializer.Serialize(_audit.Entries);
        Assert.DoesNotContain("Zq9", json, StringComparison.Ordinal);
        Assert.DoesNotContain("importer-7", json, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_dir, "dumps")));
    }

    [Fact]
    public async Task The_copy_restores_as_the_databases_own_role_never_as_the_servers_superuser()
    {
        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: false);

        Assert.True(result.Ok, result.Message);
        var import = Assert.Single(Imports);
        // pg_restore signs in as shop, with shop's own password: never as the server's superuser with --role, which is only a
        // SET ROLE that the source's SQL (a CHECK's function, say) could RESET.
        Assert.DoesNotContain("--role", import.Command[2], StringComparison.Ordinal);
        Assert.EndsWith(" pg_dump -w -Fc --no-owner --no-privileges | pg_restore -w -U \"$1\" -d \"$2\" --no-owner --no-privileges", import.Command[2], StringComparison.Ordinal);
        Assert.Equal(new[] { "sh", "shop", "shop" }, import.Command.Skip(3));
        Assert.Equal("apppass", import.Environment!["PGPASSWORD"]);
        Assert.DoesNotContain("serverpass", import.Environment.Values);
    }

    [Fact]
    public async Task What_a_database_holds_is_counted_as_its_own_role_on_a_fixed_search_path()
    {
        Assert.True(await _service.IsEmptyAsync(_shopId, _row.Id));
        // And at an import, before it and after a copy that failed.
        _import = new ProcessResult(1, "", "pg_restore: error: could not read from input file: end of file\n");
        Assert.False((await _service.ImportAsync(_shopId, _row.Id, Url, replace: false)).Ok);

        var counts = _host.Execs.Where(e => e.Stdin == PostgresSql.Relations).ToList();
        Assert.Equal(3, counts.Count);
        // Inside shop as shop, with its password and never a prompt: never as the server's superuser, under a search_path
        // shop's owner sets.
        Assert.All(counts, c =>
        {
            Assert.Equal(("shop", "shop"), (c.Command[c.Command.ToList().IndexOf("-U") + 1], c.Command[c.Command.ToList().IndexOf("-d") + 1]));
            Assert.Contains("-w", c.Command);
            Assert.Equal("apppass", c.Environment!["PGPASSWORD"]);
        });
        Assert.StartsWith("SET search_path = pg_catalog, pg_temp;\n", PostgresSql.Relations, StringComparison.Ordinal);
        // Every name and operator pg_catalog's anyway.
        var query = PostgresSql.Relations[PostgresSql.Relations.IndexOf("SELECT", StringComparison.Ordinal)..];
        Assert.DoesNotMatch(@"(?<![.\w])(pg_class|pg_namespace|count)\b", query);
        Assert.DoesNotMatch(@"\s(=|<>|!~|IN)\s", query);
    }

    [Fact]
    public async Task Each_replace_keeps_what_the_database_held_in_a_file_of_its_own_never_written_over()
    {
        _relations = 3;
        var folder = Path.Combine(_dir, "dumps", "postgres");
        // A Replace whose copy stops part way: what shop held before is kept.
        _import = new ProcessResult(1, "", "pg_dump: error: connection to server lost\npg_restore: error: could not read from input file: end of file\n");
        var failed = await _service.ImportAsync(_shopId, _row.Id, Url, replace: true);
        Assert.False(failed.Ok);
        var first = Assert.Single(Directory.GetFiles(folder));
        Assert.Equal("PGDMP shop", await File.ReadAllTextAsync(first));
        Assert.EndsWith($"What it held before is {KeptIn(first)}.", failed.Message, StringComparison.Ordinal);

        // The retry the message advises keeps the part that went in under another name: the first stays as it was.
        _dump = "PGDMP part";
        _import = new ProcessResult(0, "", "");
        var retried = await _service.ImportAsync(_shopId, _row.Id, Url, replace: true);
        Assert.True(retried.Ok, retried.Message);
        var files = Directory.GetFiles(folder);
        Assert.Equal(2, files.Length);
        Assert.Equal("PGDMP shop", await File.ReadAllTextAsync(first));
        var second = Assert.Single(files, f => f != first);
        Assert.Equal("PGDMP part", await File.ReadAllTextAsync(second));
        Assert.EndsWith($"What it held before is {KeptIn(second)}.", retried.Message, StringComparison.Ordinal);
        Assert.Contains(_audit.Entries.Last(e => e.Action == "app.database.imported").Changes, c => c.Field == "Kept" && c.To == second);
        // Each named by its database and the time it was kept (UTC).
        Assert.All(files, f => Assert.Matches(@"^shop-\d{8}T\d{6}Z(-\d+)?\.dump$", Path.GetFileName(f)));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("0")]
    [InlineData("2130706433")]
    [InlineData("0x7f000001")]
    [InlineData("127.1")]
    [InlineData("[::]")]
    [InlineData("[::1]")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("[::ffff:7f00:1]")]
    [InlineData("LOCALHOST")]
    [InlineData("ip6-localhost")]
    [InlineData("shop.localhost")]
    [InlineData("postgres")]
    [InlineData("172.18.0.5")]
    [InlineData("db.loop.example")]
    public async Task A_source_that_would_be_the_server_itself_is_refused_in_any_spelling(string host)
    {
        // Loopback or unspecified in any spelling, the server's own name or address, or a name that resolves (where the copy
        // runs) to one: inside the server's container, any of them is the server, whose loopback may let any role in.
        var result = await _service.ImportAsync(_shopId, _row.Id, $"postgres://dev:Zq9pw@{host}:5432/shop_dev?sslmode=disable", replace: false);

        Assert.False(result.Ok);
        Assert.EndsWith(" would be postgres itself, where the copy runs: give the address the database is reached at from this host.", result.Message, StringComparison.Ordinal);
        Assert.Empty(_steps);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task A_source_elsewhere_is_asked_even_when_its_name_doesnt_resolve_where_the_copy_runs()
    {
        // db.example.com doesn't resolve in the server's container here, and 10.0.0.9 is another machine: both are asked.
        Assert.True((await _service.ImportAsync(_shopId, _row.Id, Url, replace: false)).Ok);
        Assert.True((await _service.ImportAsync(_shopId, _row.Id, "postgres://dev:Zq9pw@10.0.0.9:5432/shop_dev?sslmode=disable", replace: false)).Ok);
        Assert.Equal(["probe", "count", "import", "probe", "count", "import"], _steps);
    }

    [Fact]
    public async Task A_database_that_holds_something_is_refused_without_replace()
    {
        _relations = 3;
        Assert.False(await _service.IsEmptyAsync(_shopId, _row.Id));

        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: false);

        Assert.False(result.Ok);
        Assert.Equal("shop isn't empty: it holds 3 tables, views or sequences. Choose Replace what's there to empty it first (a copy of what it holds is kept).", result.Message);
        Assert.Empty(Imports);
        Assert.DoesNotContain("keep", _steps);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Replace_keeps_a_dump_first_then_makes_the_database_again_then_imports()
    {
        _relations = 3;

        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: true);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(["probe", "count", "keep", "remake", "import"], _steps);
        var kept = Assert.Single(KeptFiles);
        Assert.Equal(_service.KeptDumpsFolder(_row), Path.GetDirectoryName(kept));
        Assert.Equal("PGDMP shop", await File.ReadAllTextAsync(kept));
        Assert.Equal($"Replaced what shop held with the data from db.example.com. What it held before is {KeptIn(kept)}.", result.Message);
        // Made again as Gitberth makes one, under a name of its own first, before the old one is dropped.
        var remake = _host.Execs.Single(e => e.Stdin?.StartsWith("CREATE DATABASE", StringComparison.Ordinal) == true);
        Assert.Equal(PostgresSql.Remake("shop", "shop", "shop_import", 180001), remake.Stdin);
        var entry = Audited();
        Assert.Equal("Imported data into Shop's database shop from db.example.com, replacing what it held.", entry.Summary);
        Assert.Contains(entry.Changes, c => c.Field == "Kept" && c.To == kept);
        // Named by the database and the time (UTC); a second one the same second takes -2.
        Assert.Equal(Path.Combine(_service.KeptDumpsFolder(_row), "shop-20261216T193512Z.dump"), _service.KeptDumpPath(_row, new DateTime(2026, 12, 16, 19, 35, 12, DateTimeKind.Utc)));
        var at = DateTime.UtcNow;
        Directory.CreateDirectory(_service.KeptDumpsFolder(_row));
        await File.WriteAllTextAsync(_service.KeptDumpPath(_row, at), "PGDMP taken");
        var host = new DockerCli(new GitberthOptions { DataDir = _dir }) { Runner = _host.RunAsync };
        var admin = new PostgresAdmin(host, () => _engine);
        var (second, error) = await admin.KeepAsync(new ServerLogin("postgres", "postgres", "serverpass", 180001, "postgres"), "shop", "shop", "apppass", _service.KeptDumpPath(_row, at), default);
        Assert.Null(error);
        Assert.Equal(_service.KeptDumpPath(_row, at)[..^5] + "-2.dump", second);
        Assert.Equal("PGDMP taken", await File.ReadAllTextAsync(_service.KeptDumpPath(_row, at)));
        Assert.DoesNotContain(KeptFiles, f => f.EndsWith(".partial", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replace_never_empties_a_database_whose_copy_couldnt_be_kept()
    {
        _relations = 3;
        var before = Path.Combine(_dir, "dumps", "postgres", "shop-20261201T080000Z.dump");
        Directory.CreateDirectory(Path.GetDirectoryName(before)!);
        await File.WriteAllTextAsync(before, "PGDMP before");
        _keepFails = new ExecResult(1, "pg_dump: error: query failed: ERROR:  out of shared memory\n");

        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: true);

        Assert.False(result.Ok);
        Assert.Equal("Gitberth couldn't keep a copy of what shop holds, so nothing of it changed: pg_dump failed: out of shared memory.", result.Message);
        Assert.Equal(["probe", "count", "keep"], _steps);
        Assert.Empty(Imports);
        // The one kept before stays as it was, and nothing's left half written.
        Assert.Equal("PGDMP before", await File.ReadAllTextAsync(before));
        Assert.Equal([before], KeptFiles);
        Assert.Equal(Audit.AuditOutcome.Failed, Audited().Outcome);
    }

    [Fact]
    public async Task A_source_newer_than_the_servers_pg_dump_is_refused_before_anything_changes()
    {
        _source = new ProcessResult(0, "190001\n", "");
        _relations = 3;

        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: true);

        Assert.False(result.Ok);
        Assert.Equal("db.example.com runs Postgres 19.1, newer than postgres's Postgres 18.1, whose pg_dump reads servers up to Postgres 18.", result.Message);
        Assert.Equal(["probe"], _steps);
        Assert.Empty(KeptFiles);
    }

    [Fact]
    public async Task A_source_that_cant_be_reached_says_what_psql_said_its_password_never_in_it()
    {
        _source = new ProcessResult(2, "", "psql: error: connection to server at \"db.example.com\" (10.0.0.5), port 6543 failed: FATAL:  password authentication failed for user \"importer-7\"\n");

        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: false);

        Assert.Equal((false, "Gitberth couldn't reach the source at db.example.com: connection to server at \"db.example.com\" (10.0.0.5), port 6543 failed: FATAL:  password authentication failed for user \"importer-7\"."),
            (result.Ok, result.Message));
        Assert.Equal(["probe"], _steps);
        // The audit log keeps neither its user nor its password.
        Assert.Contains("for user \"••••\"", Audited().Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("importer-7", JsonSerializer.Serialize(_audit.Entries), StringComparison.Ordinal);

        // A server without TLS asked for it: what to do is said.
        _source = new ProcessResult(2, "", "psql: error: connection to server at \"db.example.com\" (10.0.0.5), port 6543 failed: server does not support SSL, but SSL was required\n");
        Assert.EndsWith("If it has no TLS (on your own network, say), add ?sslmode=disable to its connection string.",
            (await _service.ImportAsync(_shopId, _row.Id, Url, replace: false)).Message, StringComparison.Ordinal);

        // Should psql ever say the password, it's masked.
        _source = new ProcessResult(2, "", $"psql: error: something about {Password} went wrong\n");
        var echoed = await _service.ImportAsync(_shopId, _row.Id, Url, replace: false);
        Assert.Equal("Gitberth couldn't reach the source at db.example.com: something about •••• went wrong.", echoed.Message);
    }

    [Fact]
    public async Task What_pg_restore_went_past_is_a_warning_and_pg_dump_stopping_is_an_error()
    {
        _import = new ProcessResult(1, "", "pg_restore: error: could not execute query: ERROR:  extension \"postgis\" is not available\n"
            + "Command was: CREATE EXTENSION IF NOT EXISTS postgis WITH SCHEMA public;\npg_restore: warning: errors ignored on restore: 1\n");

        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: false);

        Assert.True(result.Ok, result.Message);
        Assert.Equal("Copied the data from db.example.com into shop, without what pg_restore went on past below.", result.Message);
        Assert.Equal(["pg_restore: error: could not execute query: ERROR:  extension \"postgis\" is not available", "pg_restore: warning: errors ignored on restore: 1"],
            result.Warnings);
        Assert.Equal("Imported data into Shop's database shop from db.example.com, some objects left out.", Audited().Summary);

        // pg_dump stopped partway: said, and what went in before it did.
        _import = new ProcessResult(1, "", "pg_dump: error: query failed: ERROR:  permission denied for table secrets\npg_restore: error: could not read from input file: end of file\n");
        _counts.Enqueue(0);
        _counts.Enqueue(2);
        var stopped = await _service.ImportAsync(_shopId, _row.Id, Url, replace: false);
        Assert.False(stopped.Ok);
        Assert.Equal("The data couldn't be copied from db.example.com: pg_dump stopped: permission denied for table secrets. "
            + "shop holds part of it now: import again with Replace what's there to start over.", stopped.Message);
    }

    [Fact]
    public async Task What_is_refused_before_the_source_is_asked_anything()
    {
        // Its own connection string.
        var own = await _service.ImportAsync(_shopId, _row.Id, "postgres://shop:apppass@postgres:5432/shop?sslmode=disable", replace: true);
        Assert.Equal("That's shop's own connection string: give the one of the database to copy from.", own.Message);
        // localhost is the server itself where the copy runs: copied from another computer, where it meant that one.
        Assert.Equal("localhost would be postgres itself, where the copy runs: give the address the database is reached at from this host.",
            (await _service.ImportAsync(_shopId, _row.Id, "postgres://dev:Zq9pw@localhost:5432/shop_dev", replace: false)).Message);
        Assert.StartsWith("127.0.0.1 would be postgres itself", (await _service.ImportAsync(_shopId, _row.Id, "postgres://dev:Zq9pw@127.0.0.1/shop_dev", replace: false)).Message,
            StringComparison.Ordinal);

        // One Gitberth didn't make is never emptied.
        await using (var db = _db.CreateDbContext())
            await db.ManagedDatabases.Where(d => d.Id == _row.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Created, false));
        Assert.Equal("Gitberth didn't make shop, so it never empties it: data goes into it only while it's empty.",
            (await _service.ImportAsync(_shopId, _row.Id, Url, replace: true)).Message);

        // A deploy under way, whose release command could reach the database.
        await using (var db = _db.CreateDbContext())
        {
            db.Deployments.Add(new Deployment { AppId = _shopId, Status = DeployStatus.Building });
            await db.SaveChangesAsync();
        }
        Assert.Equal("Shop is being deployed: import the data once its deploy is done, so its release command can't reach the database meanwhile.",
            (await _service.ImportAsync(_shopId, _row.Id, Url, replace: false)).Message);

        Assert.Equal("That database isn't the app's any more.", (await _service.ImportAsync(_shopId, _row.Id + 1, Url, replace: false)).Message);
        Assert.Equal(DatabaseUrls.NotPostgres, (await _service.ImportAsync(_shopId, _row.Id, "mysql://u:p@db/app", replace: false)).Message);
        Assert.Empty(_steps);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task A_replace_that_cant_make_the_fresh_database_changes_nothing_and_a_late_rename_is_asked_again()
    {
        _relations = 3;
        // The fresh one can't be made: nothing else ran, and nothing's dropped.
        _remake = new ProcessResult(3, "", "psql:<stdin>:1: ERROR:  source database \"template1\" is being accessed by other users\n");
        var result = await _service.ImportAsync(_shopId, _row.Id, Url, replace: true);
        Assert.Equal($"shop couldn't be emptied: source database \"template1\" is being accessed by other users. What it held is {KeptIn(Assert.Single(KeptFiles))}.", result.Message);
        Assert.Empty(Imports);
        Assert.DoesNotContain(_host.Execs, e => e.Stdin?.StartsWith("SELECT pg_terminate_backend", StringComparison.Ordinal) == true);

        // The old one couldn't be dropped: the fresh one goes again.
        _remake = new ProcessResult(3, "", "psql:<stdin>:4: ERROR:  database \"shop\" is being accessed by other users\n");
        Assert.False((await _service.ImportAsync(_shopId, _row.Id, Url, replace: true)).Ok);
        Assert.Contains(_host.Execs, e => e.Stdin == PostgresSql.Drop("shop_import", null, 180001));
        Assert.Empty(Imports);

        // Dropped, and the rename didn't take: asked again, and the data goes in.
        _remake = new ProcessResult(3, "", "psql:<stdin>:5: ERROR:  could not rename\n");
        Assert.True((await _service.ImportAsync(_shopId, _row.Id, Url, replace: true)).Ok);
        Assert.Contains(_host.Execs, e => e.Stdin == PostgresSql.Rename("shop_import", "shop"));
        Assert.Single(Imports);
    }
}
