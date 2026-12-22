using System.Globalization;
using System.Text;
using Gitberth.Data;

namespace Gitberth.Databases;

/// <summary>
/// What Gitberth says to a MySQL or MariaDB server, and the commands it runs inside the server's container to say it: the
/// client (mysql, or MariaDB's mariadb), its dump tool and its admin tool, each with what they're given. The SQL goes on the
/// client's standard input; a password only ever through its environment (MYSQL_PWD), never a command line; every name and
/// text in the SQL is quoted here. Pure.
/// </summary>
public static class MySqlSql
{
    /// <summary>Where MySQL and MariaDB listen.</summary>
    public const int Port = 3306;

    /// <summary>
    /// The longest name Gitberth gives an app's database and its user (the same name): MySQL's longest user name. A database's
    /// name may be 64 characters, a user's 32.
    /// </summary>
    public const int MaxName = 32;

    /// <summary>Whether a kind is one of the MySQL family's: MySQL or MariaDB.</summary>
    public static bool IsMySql(DatabaseKind kind) => kind is DatabaseKind.MySql or DatabaseKind.MariaDb;

    /// <summary>"MySQL" or "MariaDB".</summary>
    public static string Word(DatabaseKind kind) => kind == DatabaseKind.MariaDb ? "MariaDB" : "MySQL";

    /// <summary>The client: mysql, or MariaDB's mariadb.</summary>
    public static string Client(DatabaseKind kind) => kind == DatabaseKind.MariaDb ? "mariadb" : "mysql";

    /// <summary>The dump tool: mysqldump, or MariaDB's mariadb-dump.</summary>
    public static string DumpTool(DatabaseKind kind) => kind == DatabaseKind.MariaDb ? "mariadb-dump" : "mysqldump";

    /// <summary>The admin tool: mysqladmin, or MariaDB's mariadb-admin.</summary>
    public static string AdminTool(DatabaseKind kind) => kind == DatabaseKind.MariaDb ? "mariadb-admin" : "mysqladmin";

    /// <summary>The variable the password goes in, which both clients read.</summary>
    public const string PasswordVariable = "MYSQL_PWD";

    /// <summary>The users and databases a server keeps for itself: never an app's, never saved apart, never dropped.</summary>
    public static readonly IReadOnlySet<string> SystemDatabases = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "mysql", "information_schema", "performance_schema", "sys",
    };

    /// <summary>Whether a user is one the server keeps for itself (root, mysql.sys, mariadb.sys, the MariaDB image's healthcheck).</summary>
    public static bool IsSystemUser(string user) =>
        user.Length == 0 || user == "root" || user == "healthcheck" || user.StartsWith("mysql.", StringComparison.Ordinal) || user.StartsWith("mariadb.", StringComparison.Ordinal);

    // ---- Quoting ----

    /// <summary>A name in backticks, a backtick in it doubled: `shop`.</summary>
    public static string Ident(string name) => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";

    /// <summary>
    /// A text in single quotes, as both servers read it with their default SQL mode: a quote doubled, a backslash doubled (a
    /// backslash escapes there), and NUL as \0.
    /// </summary>
    public static string Literal(string text) =>
        "'" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal).Replace("\0", "\\0", StringComparison.Ordinal) + "'";

    /// <summary>An app's account: 'shop'@'%' (it signs in from any container on Gitberth's network).</summary>
    public static string Account(string user) => Literal(user) + "@'%'";

    /// <summary>
    /// A database's name as a grant on it is written (GRANT … ON `name`.*): in backticks, with \, _ and % escaped (`api\_2`).
    /// A database-level grant reads _ and % in the name as wildcards, so `api_2`.* would also reach apiv2 and any database
    /// whose name fits api?2, and a name like my_ql the server's own mysql (the security review of 2026-12-21).
    /// </summary>
    public static string GrantName(string database) =>
        Ident(database.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal));

    /// <summary>Whether a grant on the name written as it is would be a pattern: it has _ or % (or \, which escapes).</summary>
    public static bool IsPattern(string database) => database.AsSpan().IndexOfAny('_', '%', '\\') >= 0;

    // ---- Commands (each through sh only where a value must come from the environment) ----

    /// <summary>
    /// The client as root, on the server's own socket, its rows tab-separated without headers and unescaped (-N -B -r), going
    /// on past nothing: the script on its standard input stops at its first error. Root's password, when it has one, is in
    /// MYSQL_PWD.
    /// </summary>
    public static IReadOnlyList<string> AsRoot(DatabaseKind kind) => [Client(kind), "-uroot", "-N", "-B", "-r", "--default-character-set=utf8mb4"];

    /// <summary>The client as root going on past each error (--force), for a script whose statements stand on their own.</summary>
    public static IReadOnlyList<string> AsRootEach(DatabaseKind kind) => [Client(kind), "-uroot", "-N", "-B", "-r", "--force", "--default-character-set=utf8mb4"];

    /// <summary>
    /// The client as an app's user, in its database, its rows as <see cref="AsRoot"/>'s. The user's name and the database come
    /// from the environment (DB_USER, DB_NAME), its password from MYSQL_PWD.
    /// </summary>
    public static IReadOnlyList<string> AsUser(DatabaseKind kind) =>
        ["sh", "-c", $"exec {Client(kind)} -N -B -r --default-character-set=utf8mb4 -u \"$DB_USER\" -D \"$DB_NAME\"", "sh"];

    /// <summary>
    /// A dump loaded as an app's user into its database, from the standard input: --binary-mode, so no client command in it
    /// (system, source, \!) ever runs, only SQL; --force, so it goes on past what the user may not do (said as warnings).
    /// The user and database from DB_USER and DB_NAME, the password from MYSQL_PWD.
    /// </summary>
    public static IReadOnlyList<string> Load(DatabaseKind kind) =>
        ["sh", "-c", $"exec {Client(kind)} --binary-mode --force --default-character-set=utf8mb4 -u \"$DB_USER\" -D \"$DB_NAME\"", "sh"];

    /// <summary>A dump loaded as root into a database (one Gitberth keeps for no app), as <see cref="Load"/> but as root; DB_NAME names it.</summary>
    public static IReadOnlyList<string> LoadAsRoot(DatabaseKind kind) =>
        ["sh", "-c", $"exec {Client(kind)} --binary-mode --force --default-character-set=utf8mb4 -uroot -D \"$DB_NAME\"", "sh"];

    /// <summary>
    /// The dump's options: one consistent read (--single-transaction) with its routines, triggers and events, never the
    /// server's tablespaces (which need PROCESS) or MySQL's GTIDs (whose statement needs SUPER to load).
    /// </summary>
    public static IReadOnlyList<string> DumpOptions(DatabaseKind kind, bool routines = true) =>
    [
        "--single-transaction", .. routines ? new[] { "--routines", "--events" } : [], "--triggers", "--no-tablespaces", "--default-character-set=utf8mb4",
        .. kind == DatabaseKind.MariaDb ? Array.Empty<string>() : ["--set-gtid-purged=OFF"],
    ];

    /// <summary>A database dumped as an app's user (DB_USER, DB_NAME, MYSQL_PWD from the environment), to the standard output.</summary>
    public static IReadOnlyList<string> Dump(DatabaseKind kind) =>
        ["sh", "-c", $"exec {DumpTool(kind)} {string.Join(' ', DumpOptions(kind))} -u \"$DB_USER\" -- \"$DB_NAME\"", "sh"];

    /// <summary>A database dumped as root (one Gitberth keeps for no app): DB_NAME names it.</summary>
    public static IReadOnlyList<string> DumpAsRoot(DatabaseKind kind) =>
        ["sh", "-c", $"exec {DumpTool(kind)} {string.Join(' ', DumpOptions(kind))} -uroot -- \"$DB_NAME\"", "sh"];

    /// <summary>
    /// Import data's source dumped from inside the server's container: its host, port, user and database from SOURCE_HOST,
    /// SOURCE_PORT, SOURCE_USER and SOURCE_DATABASE, its password from MYSQL_PWD; TLS as <paramref name="tls"/> says (on unless
    /// the connection string turned it off). The dump tool has no time limit of its own to connect: the probe before it
    /// (<see cref="SourceProbe"/>) has.
    /// </summary>
    public static IReadOnlyList<string> SourceDump(DatabaseKind kind, bool tls, bool routines = true) =>
        ["sh", "-c", $"exec {DumpTool(kind)} {string.Join(' ', DumpOptions(kind, routines))} {SourceConnect(kind, tls)} -- \"$SOURCE_DATABASE\"", "sh"];

    /// <summary>Import data's first question to its source: its version, asked as <see cref="SourceDump"/> connects, 15 seconds to connect.</summary>
    public static IReadOnlyList<string> SourceProbe(DatabaseKind kind, bool tls) =>
        ["sh", "-c", $"exec {Client(kind)} -N -B -r --connect-timeout=15 {SourceConnect(kind, tls)} -e 'SELECT VERSION()'", "sh"];

    private static string SourceConnect(DatabaseKind kind, bool tls) =>
        "-h \"$SOURCE_HOST\" -P \"$SOURCE_PORT\" -u \"$SOURCE_USER\" "
        + (tls ? kind == DatabaseKind.MariaDb ? "--ssl --skip-ssl-verify-server-cert" : "--ssl-mode=REQUIRED" : kind == DatabaseKind.MariaDb ? "--skip-ssl" : "--ssl-mode=DISABLED");

    /// <summary>Whether the server takes connections over TCP (as apps reach it), asked as root.</summary>
    public static IReadOnlyList<string> Ping(DatabaseKind kind) => [AdminTool(kind), "ping", "-h", "127.0.0.1", "--protocol=tcp", "-uroot", "--silent"];

    // ---- SQL ----

    /// <summary>The server's version, and whether root may make users and grant what it has: "8.4.7\tY\tY".</summary>
    public const string Probe = "SELECT VERSION(), (SELECT MAX(Create_user_priv) FROM mysql.user WHERE User = 'root'), (SELECT MAX(Grant_priv) FROM mysql.user WHERE User = 'root');\n";

    /// <summary>The probe's answer: (version, whether root may make users and grant); null when it can't be read.</summary>
    public static (string Version, bool Admin)? ParseProbe(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (line is null) return null;
        var parts = line.Split('\t');
        if (parts.Length < 3 || parts[0].Length == 0) return null;
        return (parts[0], parts[1] == "Y" && parts[2] == "Y");
    }

    /// <summary>"8.4.7" of "8.4.7", "11.4.9" of "11.4.9-MariaDB-ubu2404".</summary>
    public static string VersionText(string version)
    {
        var end = version.IndexOfAny(['-', '+', ' ']);
        return end > 0 ? version[..end] : version;
    }

    /// <summary>Every database and every user on the server, a line each: d &lt;name&gt; or u &lt;name&gt;.</summary>
    public const string Names = "SELECT CONCAT('d ', SCHEMA_NAME) FROM information_schema.SCHEMATA UNION ALL SELECT DISTINCT CONCAT('u ', User) FROM mysql.user;\n";

    /// <summary>The names' answer: (databases, users).</summary>
    public static (HashSet<string> Databases, HashSet<string> Users) ParseNames(string output)
    {
        var databases = new HashSet<string>(StringComparer.Ordinal);
        var users = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var text = line.TrimEnd('\r');
            if (text.StartsWith("d ", StringComparison.Ordinal)) databases.Add(text[2..]);
            else if (text.StartsWith("u ", StringComparison.Ordinal)) users.Add(text[2..]);
        }
        return (databases, users);
    }

    /// <summary>
    /// An app's database and its user, which reaches only that database: the database (utf8mb4), the user with its password,
    /// and every right on the database's tables, views, routines and events (ALL ON db.*), none beyond it.
    /// </summary>
    public static string Create(string database, string user, string password) =>
        $"CREATE DATABASE {Ident(database)} CHARACTER SET utf8mb4;\n"
        + $"CREATE USER {Account(user)} IDENTIFIED BY {Literal(password)};\n"
        + $"GRANT ALL PRIVILEGES ON {GrantName(database)}.* TO {Account(user)};\n";

    /// <summary>Which statement of <see cref="Create"/> failed, from the client's "ERROR 1007 (HY000) at line 2": 1, 2 or 3; 0 when it can't tell.</summary>
    public static int FailedLine(string stderr)
    {
        var at = stderr.IndexOf(" at line ", StringComparison.Ordinal);
        if (at < 0) return 0;
        var digits = new string(stderr[(at + " at line ".Length)..].TakeWhile(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var line) ? line : 0;
    }

    /// <summary>The database and the user gone, each when it's there: the user's sessions first (<see cref="Sessions"/> gives them).</summary>
    public static string Drop(string database, string? user) =>
        $"DROP DATABASE IF EXISTS {Ident(database)};\n" + (user is null ? "" : $"DROP USER IF EXISTS {Account(user)};\n");

    /// <summary>The user alone gone (a create that failed after it was made).</summary>
    public static string DropUser(string user) => $"DROP USER IF EXISTS {Account(user)};\n";

    /// <summary>The sessions a user has open now, by ID, a line each: each is ended (KILL) before its user and database go.</summary>
    public static string Sessions(string user) => $"SELECT ID FROM information_schema.PROCESSLIST WHERE USER = {Literal(user)};\n";

    /// <summary>KILL for each session ID the answer of <see cref="Sessions"/> gave.</summary>
    public static string Kill(string output) =>
        string.Concat(output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.All(char.IsAsciiDigit) && l.Length > 0).Select(id => $"KILL {id};\n"));

    /// <summary>
    /// Each database's size in bytes (its tables' data and indexes), one per line: &lt;name&gt;\t&lt;bytes&gt;. MySQL's figures are
    /// read fresh, not from its day-long cache.
    /// </summary>
    public static string Sizes(DatabaseKind kind, IEnumerable<string> databases) =>
        (kind == DatabaseKind.MySql ? "SET SESSION information_schema_stats_expiry = 0;\n" : "")
        + "SELECT s.SCHEMA_NAME, COALESCE(SUM(t.DATA_LENGTH + t.INDEX_LENGTH), 0) FROM information_schema.SCHEMATA s "
        + "LEFT JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = s.SCHEMA_NAME "
        + $"WHERE s.SCHEMA_NAME IN ({string.Join(", ", databases.Select(Literal))}) GROUP BY s.SCHEMA_NAME;\n";

    /// <summary>The sizes' answer: each database the server has, with its bytes.</summary>
    public static Dictionary<string, long> ParseSizes(string output)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length == 2 && decimal.TryParse(parts[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var bytes)) sizes[parts[0]] = (long)bytes;
        }
        return sizes;
    }

    /// <summary>How many tables and views the database it's asked in holds (its routines aside).</summary>
    public const string Tables = "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE();\n";

    /// <summary>A number on the first line of an answer; null when there's none.</summary>
    public static long? ParseNumber(string output) =>
        long.TryParse(output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n : null;

    /// <summary>The database made again, empty (its user's rights on it stay: they're by its name).</summary>
    public static string Remake(string database) =>
        $"DROP DATABASE IF EXISTS {Ident(database)};\nCREATE DATABASE {Ident(database)} CHARACTER SET utf8mb4;\n";

    /// <summary>A database made when it isn't there (a restore's, a preview's).</summary>
    public static string CreateDatabase(string database) => $"CREATE DATABASE IF NOT EXISTS {Ident(database)} CHARACTER SET utf8mb4;\n";

    /// <summary>
    /// An app's user made when it isn't there, its password set either way, with every right on its database: for a restore
    /// that brings the app's database back with its own user. A grant it has on its database's name read as a pattern
    /// (<paramref name="granted"/>, from <see cref="DatabaseGrants"/>: one an older Gitberth made, or a backup's) goes.
    /// </summary>
    public static string EnsureUser(string database, string user, string password, IEnumerable<string>? granted = null) =>
        $"CREATE USER IF NOT EXISTS {Account(user)} IDENTIFIED BY {Literal(password)};\n"
        + $"ALTER USER {Account(user)} IDENTIFIED BY {Literal(password)};\n"
        + $"GRANT ALL PRIVILEGES ON {GrantName(database)}.* TO {Account(user)};\n"
        + (granted is not null && IsPattern(database) && granted.Contains(database, StringComparer.Ordinal) ? $"REVOKE ALL PRIVILEGES ON {Ident(database)}.* FROM {Account(user)};\n" : "");

    /// <summary>
    /// The grants on databases these users have (their accounts from any host, '%'), a line each: &lt;user&gt;\t&lt;database&gt;,
    /// the database as the grant wrote it (a pattern as it is, an escaped name with its \).
    /// </summary>
    public static string DatabaseGrants(IEnumerable<string> users) =>
        $"SELECT User, Db FROM mysql.db WHERE Host = '%' AND User IN ({string.Join(", ", users.Select(Literal))}) ORDER BY User, Db;\n";

    /// <summary>The grants' answer: (user, database) pairs.</summary>
    public static List<(string User, string Database)> ParseDatabaseGrants(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('\t')).Where(p => p.Length == 2).Select(p => (p[0], p[1])).ToList();

    /// <summary>
    /// A user's grant on its database's name read as a pattern made one on the name alone: the escaped name granted first
    /// (its app never loses its own database), then the pattern's grant revoked. Empty when it has no such grant
    /// (<paramref name="granted"/>: its databases from <see cref="DatabaseGrants"/>).
    /// </summary>
    public static string Escape(string database, string user, IEnumerable<string> granted) =>
        IsPattern(database) && granted.Contains(database, StringComparer.Ordinal)
            ? $"GRANT ALL PRIVILEGES ON {GrantName(database)}.* TO {Account(user)};\nREVOKE ALL PRIVILEGES ON {Ident(database)}.* FROM {Account(user)};\n"
            : "";

    /// <summary>A user's password set (a restore loads as the user with a password of its own for the while, then puts the saved one back).</summary>
    public static string SetPassword(string user, string host, string password) =>
        $"ALTER USER {Literal(user)}@{Literal(host)} IDENTIFIED BY {Literal(password)};\n";

    // ---- A server saved a database at a time ----

    /// <summary>
    /// The databases a save keeps apart (every one but the server's own and <paramref name="excluded"/>, previews'), a line
    /// each.
    /// </summary>
    public static string Databases(IReadOnlyCollection<string> excluded) =>
        "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME NOT IN ('mysql', 'information_schema', 'performance_schema', 'sys'"
        + string.Concat(excluded.Select(e => ", " + Literal(e))) + ") ORDER BY SCHEMA_NAME;\n";

    /// <summary>Every account but the server's own, a line each: &lt;user&gt;\t&lt;host&gt;.</summary>
    public const string Accounts = "SELECT User, Host FROM mysql.user ORDER BY User, Host;\n";

    /// <summary>The accounts' answer, less the server's own (<see cref="IsSystemUser"/>).</summary>
    public static List<(string User, string Host)> ParseAccounts(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('\t')).Where(p => p.Length == 2 && !IsSystemUser(p[0]))
            .Select(p => (p[0], p[1])).ToList();

    /// <summary>
    /// What a save asks of each account: SHOW CREATE USER (its password as the server keeps it, MySQL's printed in hex so it
    /// reads back) and SHOW GRANTS.
    /// </summary>
    public static string ShowAccounts(DatabaseKind kind, IEnumerable<(string User, string Host)> accounts)
    {
        var sb = new StringBuilder();
        if (kind == DatabaseKind.MySql) sb.Append("SET SESSION print_identified_with_as_hex = ON;\n");
        foreach (var (user, host) in accounts)
            sb.Append("SHOW CREATE USER ").Append(Literal(user)).Append('@').Append(Literal(host)).Append(";\nSHOW GRANTS FOR ")
                .Append(Literal(user)).Append('@').Append(Literal(host)).Append(";\n");
        return sb.ToString();
    }

    /// <summary>
    /// The accounts' script a restore loads as root, from what <see cref="ShowAccounts"/> printed: each account made when it
    /// isn't there and its saved password put back (CREATE USER IF NOT EXISTS, then ALTER USER), then its grants. Loaded once
    /// before the databases (each user exists to load its own) and once after (each saved password back).
    /// </summary>
    public static string AccountsScript(string shown)
    {
        var sb = new StringBuilder();
        foreach (var raw in shown.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("CREATE USER ", StringComparison.Ordinal))
            {
                var rest = line["CREATE USER ".Length..];
                sb.Append("CREATE USER IF NOT EXISTS ").Append(rest).Append(";\n");
                sb.Append("ALTER USER ").Append(rest).Append(";\n");
            }
            else if (line.StartsWith("GRANT ", StringComparison.Ordinal)) sb.Append(OwnNameOnly(line)).Append(";\n");
            else if (line.StartsWith("SET DEFAULT ROLE ", StringComparison.Ordinal)) sb.Append(line).Append(";\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// A saved grant of an app's user on its own database (the user and the database have one name, as Gitberth names them)
    /// that names the database as a pattern (a backup an older Gitberth made: GRANT … ON `api_2`.* TO `api_2`@`%`), made
    /// one on that name alone; any other grant as it is.
    /// </summary>
    internal static string OwnNameOnly(string grant)
    {
        var on = grant.IndexOf(" ON `", StringComparison.Ordinal);
        var end = on < 0 ? -1 : grant.IndexOf("`.* TO ", on + 5, StringComparison.Ordinal);
        if (end < 0) return grant;
        var database = grant[(on + 5)..end].Replace("``", "`", StringComparison.Ordinal);
        var to = grant[(end + "`.* TO ".Length)..];
        if (to.Length < 2 || to[0] is not ('`' or '\'')) return grant;
        var close = to.IndexOf(to[0], 1);
        if (close < 0 || to[1..close] != database || !to[(close + 1)..].StartsWith("@", StringComparison.Ordinal) || !IsPattern(database)) return grant;
        return grant[..on] + " ON " + GrantName(database) + ".* TO " + to;
    }

    /// <summary>What a client said went wrong, a message each ("ERROR 1227 (42000) at line 12: Access denied…" as "Access denied…").</summary>
    public static List<string> Errors(string stderr) =>
        stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.StartsWith("ERROR", StringComparison.Ordinal) || l.Contains(": Got error", StringComparison.Ordinal) || l.Contains("Couldn't execute", StringComparison.Ordinal))
            .Select(Said).ToList();

    /// <summary>A client's error line without its code and line: "ERROR 1045 (28000): Access denied…" as "Access denied…".</summary>
    public static string Said(string line)
    {
        var text = line.Trim();
        foreach (var tool in new[] { "mysqldump: ", "mariadb-dump: ", "mysql: ", "mariadb: " })
            if (text.StartsWith(tool, StringComparison.Ordinal)) text = text[tool.Length..];
        if (text.StartsWith("ERROR", StringComparison.Ordinal) && text.IndexOf(": ", StringComparison.Ordinal) is var colon and > 0) text = text[(colon + 2)..];
        if (text.StartsWith("Got error: ", StringComparison.Ordinal)) text = text["Got error: ".Length..];
        // mysqldump's "Got error: 1153: Got a packet…": its code goes too.
        var digits = text.TakeWhile(char.IsAsciiDigit).Count();
        if (digits > 0 && text.Length > digits + 1 && text[digits] == ':') text = text[(digits + 1)..].TrimStart();
        return text.TrimEnd('.');
    }

    /// <summary>
    /// The errors a load as an app's user can't go on past (it couldn't sign in or reach its database, or lost the server): the
    /// rest are statements the user may not run, said as warnings.
    /// </summary>
    public static bool Fatal(string stderr) =>
        stderr.Split('\n').Any(l => l.TrimStart().StartsWith("ERROR", StringComparison.Ordinal)
            && (l.Contains("ERROR 1045 ", StringComparison.Ordinal) || l.Contains("ERROR 1044 ", StringComparison.Ordinal) || l.Contains("ERROR 2002 ", StringComparison.Ordinal)
                || l.Contains("ERROR 2003 ", StringComparison.Ordinal) || l.Contains("ERROR 2005 ", StringComparison.Ordinal) || l.Contains("ERROR 2013 ", StringComparison.Ordinal)
                || l.Contains("ERROR 2006 ", StringComparison.Ordinal) || l.Contains("ERROR 1049 ", StringComparison.Ordinal)));
}
