using System.Globalization;
using System.Text;

namespace Gitberth.Databases;

/// <summary>
/// The SQL Gitberth sends a Postgres server (on psql's standard input, never its command line). Names are always quoted as
/// identifiers and values as literals, so nothing in them is ever read as SQL; a password is only ever a SCRAM verifier
/// (<see cref="Scram"/>). Pure.
/// </summary>
public static partial class PostgresSql
{
    /// <summary>The first version with DROP DATABASE … WITH (FORCE): 13.</summary>
    public const int ForceVersion = 130000;

    /// <summary>A name as a quoted identifier: "shop", "a""b".</summary>
    /// <exception cref="ArgumentException">It's empty, too long, or holds a NUL, which no Postgres name can.</exception>
    public static string Ident(string name)
    {
        if (name.Length == 0 || name.Length > DatabaseNames.MaxLength || name.Contains('\0'))
            throw new ArgumentException($"'{name}' can't be a Postgres name.", nameof(name));
        return "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>A value as a quoted literal: 'it''s'. Backslashes are plain characters (standard_conforming_strings).</summary>
    /// <exception cref="ArgumentException">It holds a NUL.</exception>
    public static string Literal(string text)
    {
        if (text.Contains('\0')) throw new ArgumentException("A Postgres value can't hold a NUL.", nameof(text));
        return "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    /// <summary>What Gitberth asks first: the server's version number, and whether it signed in as a superuser ("180001|t").</summary>
    public const string Probe = "SELECT current_setting('server_version_num') || '|' || (SELECT CASE WHEN rolsuper THEN 't' ELSE 'f' END FROM pg_roles WHERE rolname = current_user);";

    /// <summary>Every database and role name on the server, one a line: d:shop, r:shop.</summary>
    public const string Names = "SELECT 'd:' || datname FROM pg_database UNION ALL SELECT 'r:' || rolname FROM pg_roles;";

    /// <summary><see cref="Create"/>'s statements, one a line, by their line: the role, the database, then the REVOKE.</summary>
    public const int CreateRoleStatement = 1, CreateDatabaseStatement = 2, CreateRevokeStatement = 3;

    /// <summary>
    /// The line of the script whose statement psql stopped at (ON_ERROR_STOP): "psql:&lt;stdin&gt;:2: ERROR: …" is 2. Null when
    /// it doesn't say (it couldn't sign in, say): nothing of the script ran then.
    /// </summary>
    public static int? FailedStatement(string? error) =>
        error is not null && FailedLine().Match(error) is { Success: true } m
        && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var line) ? line : null;

    [System.Text.RegularExpressions.GeneratedRegex(@"psql:<stdin>:(\d+):")]
    private static partial System.Text.RegularExpressions.Regex FailedLine();

    /// <summary>
    /// A database and its own role: the role signs in with the password (sent as its verifier), owns the database, and is the
    /// only one but superusers who may connect to it. One statement a line (<see cref="FailedStatement"/>).
    /// </summary>
    /// <summary>
    /// Every database Gitberth makes is a copy of template0, which takes no connections: template1, the default, is one an
    /// app's role may connect to, and until Postgres 15 create in, so whatever it put there (an operator a query of another
    /// app would run, a users table with its row) would be in each new database; and a session it keeps open there would
    /// stop every create (the security review of 2026-12-17).
    /// </summary>
    public const string FromClean = " TEMPLATE template0";

    public static string Create(string database, string role, string verifier)
    {
        if (!verifier.StartsWith("SCRAM-SHA-256$", StringComparison.Ordinal)) throw new ArgumentException("A password goes to Postgres as a SCRAM verifier only.", nameof(verifier));
        var sb = new StringBuilder();
        sb.Append("CREATE ROLE ").Append(Ident(role)).Append(" LOGIN PASSWORD ").Append(Literal(verifier)).Append(";\n");
        sb.Append("CREATE DATABASE ").Append(Ident(database)).Append(" OWNER ").Append(Ident(role)).Append(FromClean).Append(";\n");
        sb.Append("REVOKE CONNECT, TEMPORARY ON DATABASE ").Append(Ident(database)).Append(" FROM PUBLIC;\n");
        return sb.ToString();
    }

    /// <summary>
    /// The database (with whoever is connected to it) and its role. Before Postgres 13, which can't force it, its sessions are
    /// ended first.
    /// </summary>
    public static string Drop(string database, string? role, int serverVersion)
    {
        var sb = new StringBuilder();
        sb.Append("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = ").Append(Literal(database)).Append(" AND pid <> pg_backend_pid();\n");
        sb.Append("DROP DATABASE IF EXISTS ").Append(Ident(database)).Append(serverVersion >= ForceVersion ? " WITH (FORCE);\n" : ";\n");
        if (role is not null) sb.Append("DROP ROLE IF EXISTS ").Append(Ident(role)).Append(";\n");
        return sb.ToString();
    }

    /// <summary>Only the role, for a create that made it but not its database.</summary>
    public static string DropRole(string role) => "DROP ROLE IF EXISTS " + Ident(role) + ";\n";

    /// <summary>Each of the databases' size in bytes, one a line: shop:7861015.</summary>
    public static string Sizes(IEnumerable<string> databases) =>
        "SELECT datname || ':' || pg_database_size(datname) FROM pg_database WHERE datname IN (" + string.Join(", ", databases.Select(Literal)) + ");";

    /// <summary>Lines of <see cref="Names"/>: (databases, roles).</summary>
    public static (HashSet<string> Databases, HashSet<string> Roles) ParseNames(string output)
    {
        var databases = new HashSet<string>(StringComparer.Ordinal);
        var roles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = line.TrimEnd('\r');
            if (text.StartsWith("d:", StringComparison.Ordinal)) databases.Add(text[2..]);
            else if (text.StartsWith("r:", StringComparison.Ordinal)) roles.Add(text[2..]);
        }
        return (databases, roles);
    }

    /// <summary>Lines of <see cref="Sizes"/>, by database.</summary>
    public static Dictionary<string, long> ParseSizes(string output)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = line.TrimEnd('\r');
            var colon = text.LastIndexOf(':');
            if (colon > 0 && long.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)) sizes[text[..colon]] = bytes;
        }
        return sizes;
    }

    /// <summary>The probe's answer: (180001, true); null when it isn't one.</summary>
    public static (int Version, bool Superuser)? ParseProbe(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(l => l.Contains('|'));
        if (line is null) return null;
        var parts = line.Split('|');
        return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? (version, parts[1] == "t") : null;
    }

    /// <summary>A version number as people say it: 180001 is 18.1, 90624 is 9.6.24.</summary>
    public static string VersionText(int number) => number >= 100000
        ? $"{number / 10000}.{number % 10000}"
        : $"{number / 10000}.{number / 100 % 100}.{number % 100}";

    /// <summary>
    /// psql's arguments: no ~/.psqlrc, quiet, stop at the first error, rows as plain lines, a search_path of pg_catalog's
    /// alone first (<see cref="CatalogOnly"/>), and the script read from stdin as a file (<c>-f -</c>), so an error says the
    /// line it stopped at ("psql:&lt;stdin&gt;:2: ERROR: …", <see cref="FailedStatement"/>); a script piped in without it gets
    /// a bare "ERROR: …".
    /// </summary>
    public static IReadOnlyList<string> Psql(string user, string database) =>
        ["psql", "-X", "-q", "-v", "ON_ERROR_STOP=1", "-t", "-A", "-U", user, "-d", database, "-c", CatalogOnly, "-f", "-"];

    /// <summary>
    /// What every script of Gitberth's runs on first: no schema but pg_catalog's (and pg_temp's, last) for its names. Until
    /// Postgres 15 anyone may create in the postgres database's public schema, where the superuser signs in: an app's role
    /// could put an operator there that fits better than pg_catalog's (|| of two names, in <see cref="Names"/>), and have the
    /// superuser run it (CVE-2018-1058's kind; the security review of 2026-12-17). Before -f, as psql runs them in order (an
    /// older psql than 9.6 runs the last of them alone: the script).
    /// </summary>
    public const string CatalogOnly = "SET search_path = pg_catalog, pg_temp";

    /// <summary>
    /// The same pin as libpq's PGOPTIONS, which every psql passes on at sign-in, before any statement: a psql older than 9.6
    /// runs the -f script alone and drops the -c.
    /// </summary>
    public static readonly KeyValuePair<string, string> CatalogOnlyOptions = new("PGOPTIONS", "-c search_path=pg_catalog,pg_temp");

    /// <summary>
    /// Whether a role has more than an app's rights on its server, as psql prints a boolean ("t" or "f"; nothing when there's
    /// no such role): it, or a role it may SET ROLE to (a member of one, through any chain), is a superuser, makes roles,
    /// replicates or skips row security, or runs the server's programs, reads or writes its files, reads or writes every
    /// table, or ends other sessions. Gitberth never makes such a role, and never restores a dump as one.
    /// </summary>
    public static string Privileged(string role) => "SELECT " + PrivilegedTest + $" FROM pg_catalog.pg_roles r WHERE r.rolname = {Literal(role)};";

    /// <summary><see cref="Privileged"/>'s test, of the role pg_roles r is.</summary>
    public const string PrivilegedTest = "EXISTS (SELECT 1 FROM pg_catalog.pg_roles g WHERE pg_catalog.pg_has_role(r.oid, g.oid, 'MEMBER') "
        + "AND (g.rolsuper OR g.rolcreaterole OR g.rolreplication OR g.rolbypassrls OR g.rolname IN ('pg_execute_server_program', "
        + "'pg_read_server_files', 'pg_write_server_files', 'pg_read_all_data', 'pg_write_all_data', 'pg_signal_backend', 'pg_create_subscription')))";

    /// <summary>
    /// Whether a production URL's role may have its database copied into a preview: its password verifier when it may sign
    /// in (empty when it can't, or has none), and whether it owns the database (or is a member of its owner), was granted
    /// CONNECT on it (itself or through a role it's a member of, never only as PUBLIC), or is a superuser. One line,
    /// "SCRAM-SHA-256$…|t"; none when there's no such role or database. Only a superuser reads pg_authid, as Gitberth signs in.
    /// </summary>
    public static string CopyAccess(string role, string database) =>
        "SELECT CASE WHEN r.rolcanlogin AND (r.rolvaliduntil IS NULL OR r.rolvaliduntil > now()) THEN coalesce(r.rolpassword, '') ELSE '' END || '|' || "
        + "CASE WHEN r.rolsuper OR pg_has_role(r.oid, d.datdba, 'MEMBER') OR EXISTS (SELECT 1 FROM aclexplode(d.datacl) a "
        + "WHERE a.privilege_type = 'CONNECT' AND a.grantee <> 0 AND pg_has_role(r.oid, a.grantee, 'MEMBER')) THEN 't' ELSE 'f' END "
        + "FROM pg_authid r CROSS JOIN pg_database d WHERE r.rolname = " + Literal(role) + " AND d.datname = " + Literal(database) + ";";

    /// <summary><see cref="CopyAccess"/>'s answer: (the verifier, "" for none; whether it may read the database); null for no row.</summary>
    public static (string Verifier, bool Allowed)? ParseCopyAccess(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(l => l.Contains('|'));
        if (line is null) return null;
        var bar = line.LastIndexOf('|');
        return (line[..bar], line[(bar + 1)..] == "t");
    }

    /// <summary>
    /// A copy of one database into another, inside the server's container: pg_dump's custom format, signed in as the
    /// database's own role (<paramref name="fromRole"/>), piped into pg_restore signed in as the other's
    /// (<paramref name="toRole"/>), whose objects that role owns (without the source's owners or privileges). Neither signs in
    /// as the server's superuser, so nothing in the data (a CHECK's function, say) runs with more than its role's rights:
    /// pg_restore's --role would be only a SET ROLE, which such SQL can RESET. Each password reaches its own command alone,
    /// from the exec's environment (<see cref="CopyEnvironment"/>); the names go as the shell's arguments, never into its
    /// script; nothing ever asks for a password.
    /// </summary>
    public static IReadOnlyList<string> Copy(string fromRole, string from, string toRole, string to) =>
    [
        "sh", "-c", "PGPASSWORD=\"$FROM_PASSWORD\" pg_dump -w -U \"$1\" -d \"$2\" -Fc --no-owner --no-privileges"
            + " | PGPASSWORD=\"$TO_PASSWORD\" pg_restore -w -U \"$3\" -d \"$4\" --no-owner --no-privileges",
        "sh", fromRole, from, toRole, to,
    ];

    /// <summary><see cref="Copy"/>'s environment: each role's password by a name libpq doesn't read, handed to its command alone.</summary>
    public static IReadOnlyDictionary<string, string> CopyEnvironment(string fromPassword, string toPassword) => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["FROM_PASSWORD"] = fromPassword,
        ["TO_PASSWORD"] = toPassword,
    };

    // ---- Import data: another Postgres's data into one of Gitberth's ----

    /// <summary>
    /// The environment of the command that reads an import's source (<see cref="SourceProbe"/>, <see cref="Import"/>): its
    /// parts, by names libpq doesn't read (SOURCE_HOST…), so they reach no program in the server's container but the one
    /// <see cref="ToSource"/> hands them to. Never on a command line.
    /// </summary>
    public static IReadOnlyDictionary<string, string> SourceEnvironment(ImportSource source) => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["SOURCE_HOST"] = source.Host,
        ["SOURCE_PORT"] = source.Port.ToString(CultureInfo.InvariantCulture),
        ["SOURCE_USER"] = source.User,
        ["SOURCE_PASSWORD"] = source.Password,
        ["SOURCE_DATABASE"] = source.Database,
        ["SOURCE_SSLMODE"] = source.SslMode,
    };

    /// <summary>
    /// sh's words that hand the source's parts (<see cref="SourceEnvironment"/>) to the one command they come before, as the
    /// variables libpq reads, and to nothing else in the script. PGPASSWORD is always among them, even empty: the password
    /// of the database's role (the exec's own PGPASSWORD, for pg_restore) never reaches the source. A connection that isn't
    /// made in 15 seconds gives up.
    /// </summary>
    public const string ToSource = "PGHOST=\"$SOURCE_HOST\" PGPORT=\"$SOURCE_PORT\" PGUSER=\"$SOURCE_USER\" PGPASSWORD=\"$SOURCE_PASSWORD\" "
        + "PGDATABASE=\"$SOURCE_DATABASE\" PGSSLMODE=\"$SOURCE_SSLMODE\" PGCONNECT_TIMEOUT=15";

    /// <summary>getent's lookup of the source's host (SOURCE_HOST, from the exec's environment) inside the server's container.</summary>
    public static IReadOnlyList<string> Resolve() => ["sh", "-c", "exec getent ahosts \"$SOURCE_HOST\""];

    /// <summary>What an import asks its source first, through <see cref="SourceProbe"/>: its version number (170004).</summary>
    public const string SourceVersion = "SELECT current_setting('server_version_num');";

    /// <summary>
    /// psql on the import's source, inside the server's container, the query on its standard input: it never asks for a
    /// password (-w), and reads no ~/.psqlrc.
    /// </summary>
    public static IReadOnlyList<string> SourceProbe() => ["sh", "-c", ToSource + " exec psql -X -q -t -A -w -v ON_ERROR_STOP=1 -f -"];

    /// <summary>
    /// An import inside the server's container: pg_dump's custom format of the source (reached through
    /// <see cref="ToSource"/>) piped into pg_restore signed in as the database's own role (its password the exec's
    /// PGPASSWORD), so its objects are the role's (without the source's owners or privileges), and nothing in the source's
    /// data (a CHECK's function, say) runs with more than the role's rights: never as the server's superuser, whose
    /// pg_restore --role would be only a SET ROLE that such SQL can RESET. The names go as the shell's arguments, never into
    /// its script; nothing ever asks for a password.
    /// </summary>
    public static IReadOnlyList<string> Import(string role, string database) =>
    [
        "sh", "-c", ToSource + " pg_dump -w -Fc --no-owner --no-privileges | pg_restore -w -U \"$1\" -d \"$2\" --no-owner --no-privileges",
        "sh", role, database,
    ];

    /// <summary>
    /// An uploaded dump loaded from the command's standard input, inside the server's container, as the database's own role
    /// (signed in with its password, from the environment): never as the server's superuser, so nothing in the file can
    /// reach past the database it's for. Plain SQL goes to psql, going on past each error (said as a warning after), in
    /// psql's restricted mode, so no backslash command of the file's runs (\! and \connect among them): through sh, a psql
    /// that only enters that mode runs first, stopping at its first error, and the load stops there (exit
    /// <see cref="NoRestrictExit"/>) before the file runs, should this psql not have it (an older one takes \restrict for an
    /// invalid command and goes on); then the one that reads the file. pg_dump's custom and tar formats go to pg_restore,
    /// without the dump's owners or privileges.
    /// </summary>
    /// <param name="restrictKey">The key psql's restricted mode is entered with (<see cref="DumpFiles.RestrictKey"/>): letters and digits.</param>
    public static IReadOnlyList<string> LoadDump(string role, string database, DumpFormat format, string restrictKey) => format switch
    {
        DumpFormat.Custom or DumpFormat.Tar =>
            ["pg_restore", "-w", "-U", role, "-d", database, format == DumpFormat.Custom ? "--format=custom" : "--format=tar", "--no-owner", "--no-privileges"],
        _ => ["sh", "-c", RestrictedLoad, "sh", role, database, restrictKey],
    };

    /// <summary>What <see cref="LoadDump"/>'s plain SQL load exits with when its psql couldn't enter restricted mode: nothing of the file ran.</summary>
    public const int NoRestrictExit = 97;

    // The role, database and key are sh's arguments, never in its script.
    private const string RestrictedLoad = "psql -X -q -w -v ON_ERROR_STOP=1 -U \"$1\" -d \"$2\" -c \"\\\\restrict $3\" > /dev/null || exit 97; "
        + "exec psql -X -q -w -v ON_ERROR_STOP=0 -U \"$1\" -d \"$2\" -c \"\\\\restrict $3\" -f -";

    /// <summary>The version psql says it is (psql --version: "psql (PostgreSQL) 17.5 (Debian …)" is 170005); null when it doesn't say.</summary>
    public static int? ParsePsqlVersion(string? output)
    {
        if (output is null || PsqlVersionText().Match(output) is not { Success: true } m) return null;
        int Part(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value, NumberStyles.None, CultureInfo.InvariantCulture) : 0;
        var major = Part(1);
        return major >= 10 ? major * 10000 + Part(2) : major * 10000 + Part(2) * 100 + Part(3);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\(PostgreSQL\)\s+(\d{1,3})(?:\.(\d{1,4}))?(?:\.(\d{1,4}))?")]
    private static partial System.Text.RegularExpressions.Regex PsqlVersionText();

    /// <summary>
    /// Whether a psql of this version has restricted mode (\restrict, the release of August 2025: 18, 17.6, 16.10, 15.14,
    /// 14.19, 13.22): a plain SQL dump is loaded only with it.
    /// </summary>
    public static bool Restricts(int version)
    {
        // 9.6 and before (two-number majors) never got it.
        if (version < 100000) return false;
        var (major, minor) = (version / 10000, version % 10000);
        return major switch
        {
            >= 18 => true,
            17 => minor >= 6,
            16 => minor >= 10,
            15 => minor >= 14,
            14 => minor >= 19,
            13 => minor >= 22,
            _ => false,
        };
    }

    /// <summary>
    /// pg_dump of what a database holds, signed in as its own role (its password from the environment), in its custom format
    /// with its owners and privileges: what Replace keeps first. Never as the server's superuser, so nothing in the database
    /// runs with more than its role's rights.
    /// </summary>
    public static IReadOnlyList<string> KeepDump(string role, string database) => ["pg_dump", "-w", "-U", role, "-d", database, "-Fc"];

    /// <summary>
    /// <see cref="Psql"/> signed in as a database's own role, its password from the environment, and never asking for one
    /// (-w): for SQL Gitberth runs inside an app's database, which never runs as the server's superuser.
    /// </summary>
    public static IReadOnlyList<string> PsqlAs(string role, string database) => ["psql", "-X", "-q", "-w", "-v", "ON_ERROR_STOP=1", "-t", "-A", "-U", role, "-d", database, "-f", "-"];

    /// <summary>
    /// How many relations of its own a database holds: its tables, views, materialized views, sequences and foreign tables in
    /// every schema but the system's. 0 is an empty database, as Import data takes one. Asked inside the database as its own
    /// role (<see cref="PsqlAs"/>), on a search_path of pg_catalog's (the database's owner sets its own), with every name and
    /// operator pg_catalog's anyway: nothing of the database's by such a name is ever what's read.
    /// </summary>
    public const string Relations = "SET search_path = pg_catalog, pg_temp;\n"
        + "SELECT pg_catalog.count(*) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid OPERATOR(pg_catalog.=) c.relnamespace "
        + "WHERE c.relkind OPERATOR(pg_catalog.=) ANY ('{r,p,v,m,S,f}'::pg_catalog.\"char\"[]) AND n.nspname OPERATOR(pg_catalog.!~) '^pg_' "
        + "AND n.nspname OPERATOR(pg_catalog.<>) 'information_schema';";

    /// <summary><see cref="Remake"/>'s statements, one a line, by their line: the fresh database, the drop of the old one, the rename.</summary>
    public const int RemakeCreateStatement = 1, RemakeDropStatement = 4, RemakeRenameStatement = 5;

    /// <summary>
    /// A database made again, empty, as Gitberth makes one (owned by the role, CONNECT for none but it and superusers), so
    /// Replace leaves nothing of the old one (tables, functions, types, extensions, large objects): a fresh database is made
    /// first under <paramref name="fresh"/>, so a create that fails changes nothing; then the old one is dropped (whoever is
    /// connected to it: before 13, which can't force it, its sessions are ended first) and the fresh one takes its name. The
    /// role, its password and the app's connection string stay as they are. One statement a line (<see cref="FailedStatement"/>).
    /// </summary>
    public static string Remake(string database, string role, string fresh, int serverVersion)
    {
        var sb = new StringBuilder();
        sb.Append("CREATE DATABASE ").Append(Ident(fresh)).Append(" OWNER ").Append(Ident(role)).Append(FromClean).Append(";\n");
        sb.Append("REVOKE CONNECT, TEMPORARY ON DATABASE ").Append(Ident(fresh)).Append(" FROM PUBLIC;\n");
        sb.Append("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = ").Append(Literal(database)).Append(" AND pid <> pg_backend_pid();\n");
        sb.Append("DROP DATABASE IF EXISTS ").Append(Ident(database)).Append(serverVersion >= ForceVersion ? " WITH (FORCE);\n" : ";\n");
        sb.Append(Rename(fresh, database));
        return sb.ToString();
    }

    /// <summary>A database's new name.</summary>
    public static string Rename(string database, string to) => "ALTER DATABASE " + Ident(database) + " RENAME TO " + Ident(to) + ";\n";

    /// <summary>The first line's number (psql's -t -A answer to a count or a setting); null when it isn't one.</summary>
    public static long? ParseNumber(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { } line
        && long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>
    /// Whether a server of version <paramref name="source"/> is newer than <paramref name="tools"/>' major version, so the
    /// pg_dump of that version can't read it (pg_dump reads servers up to its own major version): 19.0 is newer than 18.1,
    /// 17.4 isn't. 9.6's majors were two numbers.
    /// </summary>
    public static bool Newer(int source, int tools) => MajorKey(source) > MajorKey(tools);

    private static int MajorKey(int version) => version >= 100000 ? version / 10000 * 100 : version / 100;

    /// <summary>A major version as people say it: 18, 9.6.</summary>
    public static string MajorText(int version) => version >= 100000
        ? (version / 10000).ToString(CultureInfo.InvariantCulture)
        : $"{version / 10000}.{version / 100 % 100}";
}
