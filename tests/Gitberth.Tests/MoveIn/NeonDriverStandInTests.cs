using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.MoveIn;
using Gitberth.Security;
using Gitberth.Sources;
using Gitberth.Workbench;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// The Neon stand-in as the move asks it (NeonDriverStandIn): once inkwell's Neon database is copied here, its server's
/// stand-in is made and the database marked under the name its own variable had (Neon's pooler); the CA's certificate is
/// inkwell's config file; every other variable that held the database's address gets the stand-in's in each scope it had,
/// pooled or direct as its old value was (by its name when that couldn't be read), with the query the move gives it; the
/// port 5432; NODE_EXTRA_CA_CERTS for the app and its build. Nothing of a value reaches the log. Docker is a stand-in.
/// </summary>
public sealed class NeonDriverStandInTests : IDisposable
{
    private const string Pooled = "postgresql://neondb_owner:npg-not-real@ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech/neondb?sslmode=require&channel_binding=require";
    private const string Direct = "postgresql://neondb_owner:npg-not-real@ep-quiet-lab-123456.us-east-2.aws.neon.tech/neondb?sslmode=require&channel_binding=require";
    private const string Branch = "postgresql://preview_owner:branch-not-real@ep-branch-999999.us-east-2.aws.neon.tech/neondb?sslmode=require";
    private const string Prisma = "postgresql://neondb_owner:npg-not-real@ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech/neondb?connect_timeout=15&sslmode=require&pgbouncer=true&options=endpoint%3Dep-quiet-lab-123456";
    // The new database's connection string, as the move asks with it: the server's name, sslmode=disable.
    private const string Fresh = "postgres://inkwell:Fresh%2Fpw-not-real@postgres:5432/inkwell?sslmode=disable";
    private const string StandIn = "db.postgres.neon.gitberth.internal", StandInPooled = "db-pooler.postgres.neon.gitberth.internal";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-neondriver-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Factory _db;
    private readonly StandInDocker _docker = new();
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly LogLines<NeonDriverStandIn> _log = new();
    private readonly LogLines<NeonStandIn> _standInLog = new();
    private readonly NeonCertificates _certificates;
    private readonly ConfigFiles _files;
    private readonly NeonDriverStandIn _neon;
    private readonly int _inkwell, _admin, _database;

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    public NeonDriverStandInTests()
    {
        Directory.CreateDirectory(_dir);
        var options = new GitberthOptions { DataDir = _dir, OwnContainer = "gitberth" };
        _db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "gitberth.db")}").Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            var inkwell = new AppDefinition { Name = "inkwell", Slug = "inkwell", Owner = "acme", Repo = "inkwell" };
            var admin = new AppDefinition { Name = "admin", Slug = "admin", Owner = "acme", Repo = "admin" };
            db.Apps.AddRange(inkwell, admin);
            db.SaveChanges();
            (_inkwell, _admin) = (inkwell.Id, admin.Id);
            var row = new ManagedDatabase
            {
                AppId = inkwell.Id, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "inkwell", Role = "inkwell", Variable = "DATABASE_URL",
                ProtectedPassword = _protector.Protect("Fresh/pw-not-real"),
            };
            db.ManagedDatabases.Add(row);
            db.SaveChanges();
            _database = row.Id;
        }
        var cli = new DockerCli(options) { Runner = _docker.RunAsync };
        var self = new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance) { DataHostDir = _dir };
        _certificates = new NeonCertificates(options);
        var standIns = new NeonStandIn(cli, options, self, _certificates, _standInLog, _db);
        _files = new ConfigFiles(_db, _protector, self, options, NullLogger<ConfigFiles>.Instance);
        _neon = new NeonDriverStandIn(standIns, _files, _db, _log);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private static readonly HostDriver Neon = new("@neondatabase/serverless", "Neon's own driver");

    // inkwell's variables as the move asks with them: Vercel's Neon integration's, each scope's old value, and two whose
    // values Vercel never showed (Sensitive): those go by their names.
    private static List<StandInValue> InkwellOlds() =>
    [
        new("DATABASE_URL", DatastorePart.Url, EnvScope.Production, Pooled, true),
        new("DATABASE_URL", DatastorePart.Url, EnvScope.Preview, Branch, true),
        new("POSTGRES_URL", DatastorePart.Url, EnvScope.Production, Pooled, true),
        new("POSTGRES_URL", DatastorePart.Url, EnvScope.Preview, Pooled, true),
        new("DATABASE_URL_UNPOOLED", DatastorePart.Url, EnvScope.All, Direct, true),
        new("POSTGRES_URL_NON_POOLING", DatastorePart.Url, EnvScope.All, Direct, false),
        new("POSTGRES_PRISMA_URL", DatastorePart.Url, EnvScope.All, Prisma, true),
        new("POSTGRES_URL_NO_SSL", DatastorePart.Url, EnvScope.All, null, true),
        new("DIRECT_URL", DatastorePart.Url, EnvScope.All, null, true),
        new("PGHOST", DatastorePart.Host, EnvScope.All, "ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech", true),
        new("PGHOST_UNPOOLED", DatastorePart.Host, EnvScope.All, "ep-quiet-lab-123456.us-east-2.aws.neon.tech", true),
        new("PGPORT", DatastorePart.Port, EnvScope.All, "5432", true),
        new("PGUSER", DatastorePart.User, EnvScope.All, "neondb_owner", true),
        new("PGPASSWORD", DatastorePart.Password, EnvScope.All, "npg-not-real", true),
        new("PGDATABASE", DatastorePart.Database, EnvScope.All, "neondb", true),
    ];

    private StandInAsk Ask(int appId, string key, string name, IReadOnlyList<StandInValue> olds, HostDriver? driver = null, int? database = null) =>
        new(appId, key, name, database ?? _database, driver ?? Neon, Fresh, olds.Select(v => v.Key).Distinct().ToList(), olds);

    private async Task<string?> MarkAsync()
    {
        await using var db = _db.CreateDbContext();
        return (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == NeonStandIn.MarkKey(_database)))?.Value;
    }

    [Fact]
    public async Task A_copied_database_gets_its_stand_in_its_ca_on_the_app_and_every_variable_pointed_at_it_pooled_or_direct_as_it_was()
    {
        var ask = Ask(_inkwell, "gb-inkwell", "inkwell", InkwellOlds());

        var set = await _neon.VariablesAsync(ask);

        // The stand-in for the server, made once; the database marked with the pooled name, as DATABASE_URL was Neon's pooler.
        Assert.Single(_docker.Runs);
        Assert.True(_docker.Containers.ContainsKey("gitberth-neon-postgres"));
        Assert.Equal("pooled", await MarkAsync());
        // The CA's certificate, inkwell's config file: not secret, readable, at the path NODE_EXTRA_CA_CERTS names.
        var file = Assert.Single(await _files.ListAsync(_inkwell));
        Assert.Equal(("/etc/gitberth/neon-ca.pem", false, "0644"), (file.Path, file.Secret, file.Mode));
        Assert.Equal(_certificates.AuthorityPem(), file.Content);
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", file.Content, StringComparison.Ordinal);

        // DATABASE_URL is Gitberth's own variable of the database (the mark gives it its name): never one of inkwell's own.
        string Url(string host, string query = "sslmode=disable") => $"postgres://inkwell:Fresh%2Fpw-not-real@{host}:5432/inkwell?{query}";
        Assert.Equal(
        [
            ("POSTGRES_URL", Url(StandInPooled), true, true, EnvScope.Production),
            ("POSTGRES_URL", Url(StandInPooled), true, true, EnvScope.Preview),
            ("DATABASE_URL_UNPOOLED", Url(StandIn), true, true, EnvScope.All),
            ("POSTGRES_URL_NON_POOLING", Url(StandIn), true, false, EnvScope.All),
            // Its query as the move fixes it: Prisma's own options kept, TLS and Neon's endpoint gone, sslmode=disable.
            ("POSTGRES_PRISMA_URL", Url(StandInPooled, "connect_timeout=15&pgbouncer=true&sslmode=disable"), true, true, EnvScope.All),
            // Never shown by Vercel: by their names, POSTGRES_URL_NO_SSL is the pooler's (as @vercel/postgres's sql needs), DIRECT_URL not.
            ("POSTGRES_URL_NO_SSL", Url(StandInPooled), true, true, EnvScope.All),
            ("DIRECT_URL", Url(StandIn), true, true, EnvScope.All),
            ("PGHOST", StandInPooled, false, true, EnvScope.All),
            ("PGHOST_UNPOOLED", StandIn, false, true, EnvScope.All),
            ("PGPORT", "5432", false, true, EnvScope.All),
            ("PGUSER", "inkwell", false, true, EnvScope.All),
            ("PGPASSWORD", "Fresh/pw-not-real", true, true, EnvScope.All),
            ("PGDATABASE", "inkwell", false, true, EnvScope.All),
            // The certificate, for the app and for its build.
            ("NODE_EXTRA_CA_CERTS", "/etc/gitberth/neon-ca.pem", false, true, EnvScope.All),
        ], set.Select(v => (v.Key, v.Value, v.Secret == true, v.BuildTime, v.Scope)));

        // The log names the app, the database and the variables; never a value, old or new.
        var logged = string.Join("\n", _log.All.Concat(_standInLog.All));
        Assert.Contains("inkwell reaches inkwell on postgres through gitberth-neon-postgres: POSTGRES_URL, DATABASE_URL_UNPOOLED", logged, StringComparison.Ordinal);
        foreach (var value in new[] { "not-real", "npg-", "ep-quiet-lab", "ep-branch", "neondb_owner", "Fresh" })
            Assert.DoesNotContain(value, logged, StringComparison.Ordinal);
        // Nor does what the ask says of itself.
        Assert.DoesNotContain("not-real", ask.ToString(), StringComparison.Ordinal);
        Assert.All(ask.Olds, v => Assert.DoesNotContain("ep-quiet-lab", v.ToString(), StringComparison.Ordinal));
        Assert.Equal("StandInValue { Key = PGPASSWORD, Part = Password, Scope = All }", ask.Olds.Single(v => v.Key == "PGPASSWORD").ToString());
    }

    [Fact]
    public async Task Asked_again_or_for_another_app_the_stand_in_and_the_ca_file_stay_and_the_mark_keeps_its_owners_name()
    {
        // Asked for another app first (admin reaches inkwell's database): the mark starts with the direct name, as nothing
        // says the database's own variable was the pooler's yet.
        await _neon.VariablesAsync(Ask(_admin, "gb-admin", "admin", [new("DATABASE_URL", DatastorePart.Url, EnvScope.All, Pooled, true)]));
        Assert.Equal("direct", await MarkAsync());

        // inkwell's DATABASE_URL was the pooler's: the mark is too.
        await _neon.VariablesAsync(Ask(_inkwell, "gb-inkwell", "inkwell", InkwellOlds()));
        var file = Assert.Single(await _files.ListAsync(_inkwell));
        Assert.Equal("pooled", await MarkAsync());

        // Again (a move tried again): the same stand-in, the same file, nothing made twice.
        await _neon.VariablesAsync(Ask(_inkwell, "gb-inkwell", "inkwell", InkwellOlds()));
        Assert.Single(_docker.Runs);
        Assert.Equal("pooled", await MarkAsync());
        Assert.Equal(file.Id, Assert.Single(await _files.ListAsync(_inkwell)).Id);

        // admin reaches inkwell's database too, by its own DATABASE_URL (Neon's endpoint): it isn't admin's database, so the
        // variable is admin's own, pointed at the direct name; the mark stays inkwell's.
        var set = await _neon.VariablesAsync(Ask(_admin, "gb-admin", "admin", [new("DATABASE_URL", DatastorePart.Url, EnvScope.All, Direct, true)]));
        Assert.Equal(
        [
            ("DATABASE_URL", $"postgres://inkwell:Fresh%2Fpw-not-real@{StandIn}:5432/inkwell?sslmode=disable"),
            ("NODE_EXTRA_CA_CERTS", "/etc/gitberth/neon-ca.pem"),
        ], set.Select(v => (v.Key, v.Value)));
        Assert.Equal("pooled", await MarkAsync());
        Assert.Equal("/etc/gitberth/neon-ca.pem", Assert.Single(await _files.ListAsync(_admin)).Path);

        // inkwell's own variable with Neon's endpoint, asked after: the mark follows its owner.
        await _neon.VariablesAsync(Ask(_inkwell, "gb-inkwell", "inkwell", [new("DATABASE_URL", DatastorePart.Url, EnvScope.All, Direct, true)]));
        Assert.Equal("direct", await MarkAsync());
        // An ask with no values: only the certificate, and the mark as its own variable's name says (DATABASE_URL: pooled).
        Assert.Equal(["NODE_EXTRA_CA_CERTS"], (await _neon.VariablesAsync(Ask(_inkwell, "gb-inkwell", "inkwell", []))).Select(v => v.Key));
        Assert.Equal("pooled", await MarkAsync());
    }

    [Fact]
    public async Task A_driver_it_doesnt_stand_in_for_or_a_database_thats_gone_gets_nothing_and_what_cant_be_done_is_said()
    {
        // A driver the Neon stand-in doesn't serve, or a database that's gone (or a Redis): nothing made, nothing set.
        Assert.Empty(await _neon.VariablesAsync(Ask(_inkwell, "gb-inkwell", "inkwell", InkwellOlds(), new HostDriver("@neondatabase/not-served", "another driver"))));
        Assert.Empty(await _neon.VariablesAsync(Ask(_inkwell, "gb-inkwell", "inkwell", InkwellOlds(), database: 999)));
        int redis;
        await using (var db = _db.CreateDbContext())
        {
            var row = new ManagedDatabase { AppId = _inkwell, Kind = DatabaseKind.Redis, Server = "gb-inkwell-redis", Name = "inkwell-redis", Variable = "REDIS_URL" };
            db.ManagedDatabases.Add(row);
            await db.SaveChangesAsync();
            redis = row.Id;
        }
        Assert.Empty(await _neon.VariablesAsync(Ask(_inkwell, "gb-inkwell", "inkwell", InkwellOlds(), database: redis)));
        Assert.Empty(_docker.Runs);
        Assert.Empty(await _files.ListAsync(_inkwell));

        // Its server's gone: the stand-in can't be made, in plain words; nothing is set on the app.
        _docker.Containers.Remove("postgres");
        var gone = await Assert.ThrowsAsync<NeonStandInException>(() => _neon.VariablesAsync(Ask(_inkwell, "gb-inkwell", "inkwell", InkwellOlds())));
        Assert.Equal("There's no Postgres server called postgres.", gone.Message);
        Assert.Empty(await _files.ListAsync(_inkwell));

        // The app isn't Gitberth's (its key names none): the certificate can't be saved, and the move is told why.
        _docker.Containers["postgres"] = StandInDocker.Server("postgres");
        var unsaved = await Assert.ThrowsAsync<NeonStandInException>(() => _neon.VariablesAsync(Ask(_inkwell, "gb-nobody", "nobody", InkwellOlds())));
        Assert.Equal("its certificate couldn't be saved as nobody's config file /etc/gitberth/neon-ca.pem: There's no app called gb-nobody", unsaved.Message);
    }

    [Theory]
    [InlineData("DATABASE_URL", Pooled, true)]
    [InlineData("DATABASE_URL", Direct, false)]
    [InlineData("PGHOST", "ep-quiet-lab-123456-pooler.us-east-2.aws.neon.tech", true)]
    [InlineData("PGHOST_UNPOOLED", "ep-quiet-lab-123456.us-east-2.aws.neon.tech", false)]
    // A value that wasn't Neon's at all goes by what it is: no pooler in it, the direct name.
    [InlineData("POSTGRES_URL", "postgres://u:p@db.internal:5432/app", false)]
    // Never shown: by the name Neon and Vercel give it.
    [InlineData("DATABASE_URL", null, true)]
    [InlineData("POSTGRES_URL", "", true)]
    [InlineData("POSTGRES_PRISMA_URL", null, true)]
    [InlineData("DATABASE_URL_UNPOOLED", null, false)]
    [InlineData("POSTGRES_URL_NON_POOLING", null, false)]
    [InlineData("PGHOST_UNPOOLED", null, false)]
    [InlineData("DIRECT_URL", null, false)]
    [InlineData("DATABASE_URL_DIRECT", null, false)]
    public void Whether_a_variable_gets_the_pooled_name_goes_by_its_old_value_else_by_its_name(string key, string? old, bool pooled) =>
        Assert.Equal(pooled, NeonDriverStandIn.Pooled(key, old));
}
