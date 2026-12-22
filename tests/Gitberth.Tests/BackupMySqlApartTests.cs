using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Databases;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A MySQL or MariaDB server saved a database at a time (its accounts as root, then each app's database dumped as that app's
/// user, one no app has as root) comes back with every database whichever way it's restored: the whole backup, the server
/// picked as it was or as a copy, an app's copy. Each database is loaded as its own user, with only that user's rights (one
/// no app had, as root), and each account gets its saved password back after.
/// </summary>
public sealed class BackupMySqlApartTests
{
    private const string RootPassword = "r00t-pw-4e1a";
    private const string ShopPassword = "shop-pw-8c2d";
    private const string SitePassword = "site-pw-1f7b";

    private static string ServerName(bool maria) => maria ? "mariadb" : "mysql";

    // The server's image, by its tag, with a registry's digest of it (so a save pulls it again rather than keep it).
    private static void Image(BackupTestEngine engine, bool maria)
    {
        var (tag, id, repository) = maria ? ("mariadb:11.4", "sha256:maria", "mariadb") : ("mysql:8.4", "sha256:mysql", "mysql");
        engine.AddImage(id, tag, $"{repository}@sha256:" + new string('c', 64));
        engine.Registry[tag] = "sha256:" + new string('c', 64);
    }

    private static JsonObject Container(BackupTestEngine engine, bool maria, string name) => maria
        ? engine.AddContainer(name, "mariadb:11.4", "sha256:maria", env: ["MARIADB_ROOT_PASSWORD=" + RootPassword], volumes: [$"{name}-data:/var/lib/mysql"])
        : engine.AddContainer(name, "mysql:8.4", "sha256:mysql", env: ["MYSQL_ROOT_PASSWORD=" + RootPassword], volumes: [$"{name}-data:/var/lib/mysql"]);

    // The host the backup is made on: the server with shop's and site's databases (each with its app's user, granted it
    // alone) and legacy (no app's), and the two apps, all saved. The file, and shop's ID.
    private static async Task<(byte[] File, int Shop)> SaveAsync(bool maria)
    {
        using var old = new BackupHost(migrated: true);
        var name = ServerName(maria);
        Image(old.Engine, maria);
        Container(old.Engine, maria, name);
        var server = new FakeMySql(old.Engine, name, maria, RootPassword);
        server.Seed("shop", "shop", ShopPassword, "shop-row-1", "shop-row-2");
        server.Seed("site", "site", SitePassword, "site-row-1");
        server.Seed("legacy", null, null, "legacy-row-1");
        var kind = maria ? DatabaseKind.MariaDb : DatabaseKind.MySql;
        int shopId;
        await using (var db = old.Db.CreateDbContext())
        {
            var shop = new AppDefinition { Name = "shop", Slug = "shop" };
            var site = new AppDefinition { Name = "site", Slug = "site" };
            db.Apps.AddRange(shop, site);
            await db.SaveChangesAsync();
            shopId = shop.Id;
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                AppId = shop.Id, Kind = kind, Server = name, Name = "shop", Role = "shop", ProtectedPassword = old.Protector.Protect(ShopPassword), Variable = "DATABASE_URL",
            });
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                AppId = site.Id, Kind = kind, Server = name, Name = "site", Role = "site", ProtectedPassword = old.Protector.Protect(SitePassword), Variable = "DATABASE_URL",
            });
            await db.SaveChangesAsync();
        }
        // With Gitberth's protector, as it runs: it reads each app's user's password to dump its database as that user.
        var service = new BackupService(old.Home(), old.Db, old.Options, NullLogger<BackupService>.Instance, protector: old.Protector) { Iterations = 1000, ChunkSize = 4096 };
        var items = await service.ItemsAsync();
        var ticket = await service.StartSaveAsync(new BackupChoice(items.Select(i => i.Id).ToHashSet(), false), BackupHost.Passphrase);
        var file = new MemoryStream();
        await service.WriteAsync(service.Claim(ticket.Id)!, file, default);
        Assert.Equal("Saved", service.Progress(ticket.Id)!.Phase);
        // Saved apart: shop's and site's databases each dumped as its own user, legacy as root.
        Assert.Equal([("legacy", "root"), ("shop", "shop"), ("site", "site")], server.Dumps);
        return (file.ToArray(), shopId);
    }

    // A Gitberth with no apps and the server's image (and what more), the file uploaded and opened.
    private static async Task<(BackupHost Host, RestoreService Restore)> HereAsync(byte[] file, bool maria, Action<BackupHost>? more = null)
    {
        var host = new BackupHost();
        Image(host.Engine, maria);
        more?.Invoke(host);
        var restore = host.Restore();
        await restore.ReceiveAsync(new MemoryStream(file), default);
        Assert.Equal(UploadProblem.None, (await restore.CheckAsync(BackupHost.Passphrase)).Problem);
        return (host, restore);
    }

    // The restore's log, once it's over: nothing failed, and no password is in it.
    private static async Task<string> FinishedAsync(RestoreService restore)
    {
        await restore.PhaseOne;
        var log = string.Join("\n", restore.LogLines(0));
        var status = restore.Status()!;
        Assert.True(status.Steps.All(s => s.State != RestoreStepState.Failed), log);
        foreach (var secret in new[] { RootPassword, ShopPassword, SitePassword }) Assert.DoesNotContain(secret, log, StringComparison.Ordinal);
        return log;
    }

    // Every database back with its rows: shop's and site's each loaded as its own user, signed in with a password of the
    // restore's own for the while (never the saved one), legacy as root; then each account has its saved password again,
    // and reaches its own database alone.
    private static void EveryDatabaseBack(FakeMySql server, string note)
    {
        Assert.Equal(["shop-row-1", "shop-row-2"], server.Rows("shop"));
        Assert.Equal(["site-row-1"], server.Rows("site"));
        Assert.Equal(["legacy-row-1"], server.Rows("legacy"));
        Assert.Equal([("legacy", "root"), ("shop", "shop"), ("site", "site")], server.Loads.Select(l => (l.Database, l.User)).Order());
        Assert.DoesNotContain(server.Loads, l => l.Password == ShopPassword || l.Password == SitePassword);
        Assert.Equal((ShopPassword, "shop"), (server.Accounts["shop"].Password, string.Join(",", server.Accounts["shop"].Grants)));
        Assert.Equal((SitePassword, "site"), (server.Accounts["site"].Password, string.Join(",", server.Accounts["site"].Grants)));
        Assert.Contains("its databases restored a database at a time. legacy: restored. shop: restored with shop's rights. site: restored with site's rights.", note,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_picked_from_a_backup_that_saved_it_a_database_at_a_time_gets_every_database_back(bool maria)
    {
        var (file, _) = await SaveAsync(maria);
        var (host, restore) = await HereAsync(file, maria);
        using (host)
        {
            var name = ServerName(maria);
            var server = new FakeMySql(host.Engine, name, maria, RootPassword);
            await restore.StartAsync(BackupHost.Passphrase, [new RestorePick($"container:{name}", RestoreAction.Restore)]);
            await FinishedAsync(restore);

            var step = restore.Status()!.Steps.Single(s => s.Id == $"container:{name}:dump");
            Assert.Equal(RestoreStepState.Done, step.State);
            Assert.Contains(host.Engine.Calls, c => c == $"create {name}");
            EveryDatabaseBack(server, step.Note!);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copy_of_the_server_gets_every_database_back_and_the_original_is_left_alone(bool maria)
    {
        var name = ServerName(maria);
        var (file, _) = await SaveAsync(maria);
        FakeMySql? original = null;
        var (host, restore) = await HereAsync(file, maria, here =>
        {
            Container(here.Engine, maria, name);
            original = new FakeMySql(here.Engine, name, maria, RootPassword);
            original.Seed("shop", "shop", "the-originals-pw", "the original's row");
        });
        using (host)
        {
            var copy = new FakeMySql(host.Engine, name + "2", maria, RootPassword);
            await restore.StartAsync(BackupHost.Passphrase, [new RestorePick($"container:{name}", RestoreAction.Copy, name + "2")]);
            await FinishedAsync(restore);

            EveryDatabaseBack(copy, restore.Status()!.Steps.Single(s => s.Id == $"container:{name}:dump").Note!);
            Assert.Contains(host.Engine.Calls, c => c == $"create {name}2");
            Assert.Contains($"{name}2-data", host.Engine.Volumes.Keys);
            Assert.Equal(["the original's row"], original!.Rows("shop"));
            Assert.Empty(original.Loads);
            Assert.Equal("the-originals-pw", original.Accounts["shop"].Password);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_whole_backup_restored_brings_every_database_of_the_server_back(bool maria)
    {
        var (file, _) = await SaveAsync(maria);
        var (host, restore) = await HereAsync(file, maria);
        using (host)
        {
            var name = ServerName(maria);
            var server = new FakeMySql(host.Engine, name, maria, RootPassword);
            await restore.StartAsync(BackupHost.Passphrase);
            await FinishedAsync(restore);

            var step = restore.Status()!.Steps.Single(s => s.Id == "database:" + name);
            Assert.Equal(RestoreStepState.Done, step.State);
            EveryDatabaseBack(server, step.Note!);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copy_of_an_app_gets_its_database_out_of_its_own_part_as_a_new_user_of_its_own(bool maria)
    {
        var name = ServerName(maria);
        var (file, shopId) = await SaveAsync(maria);
        FakeMySql? server = null;
        var (host, restore) = await HereAsync(file, maria, here =>
        {
            // The server runs here, with shop's own database as it is now.
            Container(here.Engine, maria, name);
            server = new FakeMySql(here.Engine, name, maria, RootPassword);
            server.Seed("shop", "shop", ShopPassword, "shop's row now");
        });
        using (host)
        {
            await restore.StartAsync(BackupHost.Passphrase, [new RestorePick($"app:{shopId}", RestoreAction.Copy, "shop2")]);
            await FinishedAsync(restore);

            // Its own database and user, named after it, granted that database alone, with a new password; its rows loaded
            // as that user. shop's database here is as it was.
            Assert.Equal(["shop-row-1", "shop-row-2"], server!.Rows("shop2"));
            var load = Assert.Single(server.Loads);
            Assert.Equal(("shop2", "shop2"), (load.Database, load.User));
            Assert.Equal("shop2", string.Join(",", server.Accounts["shop2"].Grants));
            Assert.Equal(["shop's row now"], server.Rows("shop"));
            Assert.Equal(ShopPassword, server.Accounts["shop"].Password);
            await using var db = host.Db.CreateDbContext();
            var copy = await db.Apps.SingleAsync(a => a.Slug == "shop2");
            var row = await db.ManagedDatabases.SingleAsync(d => d.AppId == copy.Id);
            Assert.Equal((maria ? DatabaseKind.MariaDb : DatabaseKind.MySql, name, "shop2", "shop2"), (row.Kind, row.Server, row.Name, row.Role));
            Assert.Equal(server.Accounts["shop2"].Password, host.Protector.TryUnprotect(row.ProtectedPassword));
            Assert.NotEqual(ShopPassword, server.Accounts["shop2"].Password);
        }
    }
}

/// <summary>
/// A MySQL or MariaDB server in a <see cref="BackupTestEngine"/>'s container, answering what Gitberth runs in it as the real
/// tools would: only its own client, dump tool and admin tool (a MariaDB has no mysql, a MySQL no mariadb), each signing in
/// as root or a user with the password in MYSQL_PWD. As root, the client runs the SQL on its standard input (its version,
/// databases and accounts with their grants; making databases and accounts); a user reaches only the databases it was
/// granted. A database holds a table's rows, dumped as INSERTs and loaded back from them. An account's password, as the
/// server keeps it, is its hex (MySQL's AS 0x…, MariaDB's PASSWORD '*…'), so an accounts script puts it back.
/// </summary>
internal sealed class FakeMySql
{
    public sealed class Account
    {
        public required string Password { get; set; }
        public SortedSet<string> Grants { get; } = new(StringComparer.Ordinal);
    }

    private static readonly string[] Own = ["information_schema", "mysql", "performance_schema", "sys"];

    private static readonly Regex AccountLine = new(
        "^(CREATE USER IF NOT EXISTS|ALTER USER) (?:`([^`]+)`@`[^`]+`|'([^']+)'@'[^']+') IDENTIFIED (?:WITH '[^']+' AS 0x([0-9A-Fa-f]+)|BY PASSWORD '\\*([0-9A-Fa-f]+)'|BY '([^']*)')");

    private static readonly Regex GrantLine = new("^GRANT ALL PRIVILEGES ON `([^`]+)`\\.\\* TO (?:`([^`]+)`|'([^']+)')@");

    private readonly Dictionary<string, List<string>> _databases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tables = new(StringComparer.Ordinal);
    private readonly bool _maria;
    private readonly string _rootPassword;

    public FakeMySql(BackupTestEngine engine, string container, bool maria, string rootPassword)
    {
        _maria = maria;
        _rootPassword = rootPassword;
        foreach (var name in Own) _databases[name] = [];
        var before = engine.ExecWithEnv;
        engine.ExecWithEnv = (c, command, env, stdin, stdout) =>
            c == container ? AnswerAsync(command, env, stdin, stdout) : before?.Invoke(c, command, env, stdin, stdout) ?? Task.FromResult<ExecResult?>(null);
    }

    public string Version => _maria ? "11.4.9-MariaDB-ubu2404" : "8.4.7";

    /// <summary>Its accounts but its own (root and the like), by user, each at '%'.</summary>
    public Dictionary<string, Account> Accounts { get; } = new(StringComparer.Ordinal);

    /// <summary>Every dump, in order: the database, and who signed in.</summary>
    public List<(string Database, string User)> Dumps { get; } = [];

    /// <summary>Every dump loaded, in order: the database, who signed in, and with what password.</summary>
    public List<(string Database, string User, string Password)> Loads { get; } = [];

    /// <summary>A database's rows (none when it isn't there).</summary>
    public IReadOnlyList<string> Rows(string database) => _databases.TryGetValue(database, out var rows) ? rows : [];

    /// <summary>A database with a table holding the rows, and its app's user granted it alone (when there's one).</summary>
    public void Seed(string database, string? user, string? password, params string[] rows)
    {
        _databases[database] = [.. rows];
        _tables.Add(database);
        if (user is not null) Accounts[user] = new Account { Password = password!, Grants = { database } };
    }

    // The program a command runs: its first word, or what sh -c execs (of the either-or wrapper, the one this server has).
    private string Program(IReadOnlyList<string> command)
    {
        if (command[0] != "sh") return command[0];
        var script = command[2];
        if (script.StartsWith("exec ", StringComparison.Ordinal)) return script["exec ".Length..].Split(' ')[0];
        var either = Regex.Match(script, "^if command -v (\\S+) >/dev/null 2>&1; then exec \\S+ \"\\$@\"; else exec (\\S+) \"\\$@\"; fi$");
        return !either.Success ? "sh" : Has(either.Groups[1].Value) ? either.Groups[1].Value : either.Groups[2].Value;
    }

    private bool Has(string program) => program.StartsWith(_maria ? "mariadb" : "mysql", StringComparison.Ordinal);

    private async Task<ExecResult?> AnswerAsync(IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? env, Stream? stdin, Stream? stdout)
    {
        var program = Program(command);
        if (!program.StartsWith("mysql", StringComparison.Ordinal) && !program.StartsWith("mariadb", StringComparison.Ordinal)) return null;
        if (!Has(program)) return new ExecResult(127, $"sh: 1: exec: {program}: not found");
        if (program.EndsWith("admin", StringComparison.Ordinal)) return new ExecResult(0, "");
        var words = string.Join(' ', command.Skip(command[0] == "sh" ? 2 : 0));
        var user = words.Contains("-uroot", StringComparison.Ordinal) || command.SkipWhile(a => a != "-u").Skip(1).FirstOrDefault() == "root" ? "root"
            : words.Contains("-u \"$DB_USER\"", StringComparison.Ordinal) ? env?.GetValueOrDefault("DB_USER") ?? "" : "";
        var password = env?.GetValueOrDefault("MYSQL_PWD");
        var signedIn = user == "root" ? password == _rootPassword : Accounts.TryGetValue(user, out var account) && account.Password == password;
        if (!signedIn) return new ExecResult(1, $"ERROR 1045 (28000): Access denied for user '{user}'@'localhost' (using password: {(password is null ? "NO" : "YES")})");
        var database = env?.GetValueOrDefault("DB_NAME") ?? "";
        if (program.EndsWith("dump", StringComparison.Ordinal)) return await DumpAsync(program, user, database, stdout);
        var input = stdin is null ? "" : await new StreamReader(stdin).ReadToEndAsync();
        if (words.Contains("--binary-mode", StringComparison.Ordinal)) return Load(user, password!, database, input);
        return user == "root" ? await ScriptAsync(input, words.Contains("--force", StringComparison.Ordinal), stdout) : new ExecResult(1, "ERROR the stand-in runs scripts as root alone");
    }

    private async Task<ExecResult> DumpAsync(string program, string user, string database, Stream? stdout)
    {
        if (!_databases.TryGetValue(database, out var rows))
            return new ExecResult(2, $"{program}: Got error: 1049: Unknown database '{database}' when selecting the database");
        if (user != "root" && !Accounts[user].Grants.Contains(database))
            return new ExecResult(2, $"{program}: Got error: 1044: Access denied for user '{user}'@'%' to database '{database}' when selecting the database");
        Dumps.Add((database, user));
        var dump = new StringBuilder($"-- {program} of {database}\n");
        if (_tables.Contains(database)) dump.Append("CREATE TABLE `t` (`note` varchar(100) NOT NULL);\n");
        foreach (var row in rows) dump.Append("INSERT INTO `t` VALUES ('").Append(row).Append("');\n");
        if (stdout is not null) await stdout.WriteAsync(Encoding.UTF8.GetBytes(dump.ToString()));
        return new ExecResult(0, "");
    }

    private ExecResult Load(string user, string password, string database, string dump)
    {
        if (!_databases.TryGetValue(database, out var rows)) return new ExecResult(1, $"ERROR 1049 (42000): Unknown database '{database}'");
        if (user != "root" && !Accounts[user].Grants.Contains(database))
            return new ExecResult(1, $"ERROR 1044 (42000): Access denied for user '{user}'@'%' to database '{database}'");
        Loads.Add((database, user, password));
        foreach (var line in dump.Split('\n'))
        {
            if (line.StartsWith("CREATE TABLE ", StringComparison.Ordinal)) _tables.Add(database);
            else if (Regex.Match(line, "^INSERT INTO `t` VALUES \\('([^']*)'\\);$") is { Success: true } insert) rows.Add(insert.Groups[1].Value);
        }
        return new ExecResult(0, "");
    }

    // The SQL Gitberth sends as root, a statement at a time; one it doesn't know fails, and the script stops there unless it
    // goes on past errors (--force), failing all the same.
    private async Task<ExecResult> ScriptAsync(string sql, bool force, Stream? stdout)
    {
        var output = new StringBuilder();
        var errors = new List<string>();
        foreach (var statement in sql.Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Run(statement, output) is not { } error) continue;
            errors.Add(error);
            if (!force) break;
        }
        if (stdout is not null) await stdout.WriteAsync(Encoding.UTF8.GetBytes(output.ToString()));
        return new ExecResult(errors.Count == 0 ? 0 : 1, string.Join("\n", errors));
    }

    private string Hash(string password) => _maria ? "BY PASSWORD '*" + Convert.ToHexString(Encoding.UTF8.GetBytes(password)) + "'"
        : "WITH 'caching_sha2_password' AS 0x" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(password));

    private string? Run(string statement, StringBuilder output)
    {
        if (statement == "SELECT VERSION()")
        {
            output.Append(Version).Append('\n');
            return null;
        }
        if (statement.StartsWith("SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME NOT IN (", StringComparison.Ordinal))
        {
            var left = Regex.Matches(statement, "'([^']*)'").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            foreach (var name in _databases.Keys.Where(n => !left.Contains(n)).Order(StringComparer.Ordinal)) output.Append(name).Append('\n');
            return null;
        }
        if (statement == MySqlSql.Accounts.TrimEnd('\n', ';'))
        {
            string[] own = _maria
                ? ["healthcheck\t127.0.0.1", "healthcheck\tlocalhost", "mariadb.sys\tlocalhost", "root\t%", "root\tlocalhost"]
                : ["mysql.infoschema\tlocalhost", "mysql.session\tlocalhost", "mysql.sys\tlocalhost", "root\t%", "root\tlocalhost"];
            foreach (var line in own.Concat(Accounts.Keys.Select(u => u + "\t%")).Order(StringComparer.Ordinal)) output.Append(line).Append('\n');
            return null;
        }
        if (statement == "SET SESSION print_identified_with_as_hex = ON")
            return _maria ? "ERROR 1193 (HY000) at line 1: Unknown system variable 'print_identified_with_as_hex'" : null;
        if (Regex.Match(statement, "^SHOW (CREATE USER|GRANTS FOR) '([^']+)'@'%'$") is { Success: true } show)
        {
            if (!Accounts.TryGetValue(show.Groups[2].Value, out var shown)) return $"ERROR 1396 (HY000): Operation {show.Groups[1].Value} failed for '{show.Groups[2].Value}'@'%'";
            var who = $"`{show.Groups[2].Value}`@`%`";
            if (show.Groups[1].Value == "CREATE USER")
                output.Append("CREATE USER ").Append(who).Append(" IDENTIFIED ").Append(Hash(shown.Password))
                    .Append(_maria ? "\n" : " REQUIRE NONE PASSWORD EXPIRE DEFAULT ACCOUNT UNLOCK PASSWORD HISTORY DEFAULT\n");
            else
            {
                output.Append("GRANT USAGE ON *.* TO ").Append(who).Append(_maria ? " IDENTIFIED " + Hash(shown.Password) : "").Append('\n');
                foreach (var granted in shown.Grants) output.Append("GRANT ALL PRIVILEGES ON `").Append(granted).Append("`.* TO ").Append(who).Append('\n');
            }
            return null;
        }
        if (AccountLine.Match(statement) is { Success: true } account)
        {
            var user = account.Groups[2].Success ? account.Groups[2].Value : account.Groups[3].Value;
            var hex = account.Groups[4].Success ? account.Groups[4].Value : account.Groups[5].Success ? account.Groups[5].Value : null;
            var password = hex is null ? account.Groups[6].Value : Encoding.UTF8.GetString(Convert.FromHexString(hex));
            if (account.Groups[1].Value == "CREATE USER IF NOT EXISTS") Accounts.TryAdd(user, new Account { Password = password });
            else if (Accounts.TryGetValue(user, out var altered)) altered.Password = password;
            else return $"ERROR 1396 (HY000): Operation ALTER USER failed for '{user}'@'%'";
            return null;
        }
        if (GrantLine.Match(statement) is { Success: true } grant)
        {
            var user = grant.Groups[2].Success ? grant.Groups[2].Value : grant.Groups[3].Value;
            if (!Accounts.TryGetValue(user, out var to)) return "ERROR 1410 (42000): You are not allowed to create a user with GRANT";
            to.Grants.Add(grant.Groups[1].Value);
            return null;
        }
        if (statement.StartsWith("GRANT USAGE ON *.* TO ", StringComparison.Ordinal)) return null;
        // The database-level grants of the users asked about (mysql.db), as a restore reads them before it gives its own.
        if (statement.StartsWith("SELECT User, Db FROM mysql.db WHERE Host = '%' AND User IN (", StringComparison.Ordinal))
        {
            foreach (Match asked in Regex.Matches(statement[statement.IndexOf('(')..], "'([^']+)'"))
                if (Accounts.TryGetValue(asked.Groups[1].Value, out var of))
                    foreach (var granted in of.Grants) output.Append(asked.Groups[1].Value).Append('\t').Append(granted).Append('\n');
            return null;
        }
        if (statement == MySqlSql.Names.TrimEnd('\n', ';'))
        {
            foreach (var name in _databases.Keys) output.Append("d ").Append(name).Append('\n');
            foreach (var user in Accounts.Keys.Prepend("root")) output.Append("u ").Append(user).Append('\n');
            return null;
        }
        if (Regex.Match(statement, "^SELECT COUNT\\(\\*\\) FROM information_schema.TABLES WHERE TABLE_SCHEMA = '([^']*)'$") is { Success: true } count)
        {
            output.Append(_tables.Contains(count.Groups[1].Value) ? "1\n" : "0\n");
            return null;
        }
        if (Regex.Match(statement, "^CREATE DATABASE (IF NOT EXISTS )?`([^`]+)` CHARACTER SET utf8mb4$") is { Success: true } create)
        {
            if (_databases.ContainsKey(create.Groups[2].Value))
                return create.Groups[1].Success ? null : $"ERROR 1007 (HY000): Can't create database '{create.Groups[2].Value}'; database exists";
            _databases[create.Groups[2].Value] = [];
            return null;
        }
        if (Regex.Match(statement, "^DROP DATABASE IF EXISTS `([^`]+)`$") is { Success: true } drop)
        {
            _databases.Remove(drop.Groups[1].Value);
            _tables.Remove(drop.Groups[1].Value);
            return null;
        }
        return $"ERROR 1064 (42000): the stand-in doesn't know {statement}";
    }
}
