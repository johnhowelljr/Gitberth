using System.Globalization;
using System.Text;
using System.Text.Json;
using Gitberth.Databases;

namespace Gitberth.Backup;

/// <summary>One database of a Postgres server saved a database at a time (<see cref="SavedDatabase.Apart"/>).</summary>
/// <param name="Part">Its dump: pg_dump's custom format.</param>
/// <param name="Owner">Its owner (pg_database.datdba).</param>
/// <param name="DumpedAs">Who pg_dump signed in as: its owner, or the server's superuser when its owner can't sign in or read it all.</param>
public sealed record SavedPostgresDatabase(string Name, string Part, string Owner, string DumpedAs)
{
    // What pg_restore doesn't make again of a database (it's made before its load, and these made again after it).
    public string? Encoding { get; init; }
    public string? Collate { get; init; }
    public string? Ctype { get; init; }

    /// <summary>pg_database.datlocprovider: c (libc), i (ICU) or b (builtin); null before Postgres 15.</summary>
    public string? Provider { get; init; }

    /// <summary>Its ICU or builtin locale.</summary>
    public string? Locale { get; init; }

    public string? IcuRules { get; init; }
    public int ConnectionLimit { get; init; } = -1;
    public bool IsTemplate { get; init; }

    /// <summary>Its privileges, aclexplode's; null when they're the default ones (CONNECT and TEMPORARY for PUBLIC).</summary>
    public IReadOnlyList<SavedGrant>? Grants { get; init; }

    /// <summary>Its own settings (ALTER DATABASE … SET), as pg_db_role_setting has them: "name=value".</summary>
    public IReadOnlyList<string>? Settings { get; init; }

    /// <summary>Its roles' settings in it (ALTER ROLE … IN DATABASE … SET), by role.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? RoleSettings { get; init; }

    public string? Comment { get; init; }

    /// <summary>Its extensions a superuser owns, in the order they were made: made again before its load (its owner can't).</summary>
    public IReadOnlyList<SavedExtension>? Extensions { get; init; }
}

/// <summary>A privilege on a database: its grantee ("" is PUBLIC), the privilege (CREATE, CONNECT, TEMPORARY), and whether it may be granted on.</summary>
public sealed record SavedGrant(string Grantee, string Privilege, bool Grantable);

/// <summary>An extension and its schema.</summary>
public sealed record SavedExtension(string Name, string Schema);

/// <summary>A database as a Postgres server's catalog says it is (<see cref="PostgresApart.Databases"/>).</summary>
internal sealed record ServerDatabase(string Name, string Owner, bool OwnerSuper, string? Encoding, string? Collate, string? Ctype, string? Provider,
    string? Locale, string? IcuRules, int ConnectionLimit, bool IsTemplate, List<SavedGrant>? Grants, List<string>? Settings,
    Dictionary<string, List<string>>? RoleSettings, string? Comment, bool Subscriptions);

/// <summary>What a database holds that decides who dumps it, and its extensions a superuser made (<see cref="PostgresApart.Inside"/>).</summary>
internal sealed record DatabaseInside(long Unreadable, List<SavedExtension> Extensions);

/// <summary>A Postgres server's roles: whether each has more than an app's rights (<see cref="PostgresSql.Privileged"/>'s test).</summary>
internal sealed class PgRoles(IReadOnlyDictionary<string, bool> privileged)
{
    public bool Has(string role) => privileged.ContainsKey(role);

    /// <summary>A role that's here and has more than an app's rights (a superuser, a member of one…), or that isn't here.</summary>
    public bool Privileged(string role) => privileged.GetValueOrDefault(role, true);

    /// <summary>No role that signs in has only an app's rights: nothing on it can reach more than it has already.</summary>
    public bool SingleTenant => privileged.All(r => r.Value || r.Key.StartsWith("pg_", StringComparison.Ordinal));

    /// <summary>
    /// The roles whose objects mustn't be loaded with more than their rights: every one without them but pg_database_owner,
    /// which only a database's owner acts as.
    /// </summary>
    public IEnumerable<string> Tenants => privileged.Where(r => !r.Value && r.Key != "pg_database_owner").Select(r => r.Key);
}

/// <summary>
/// A Postgres server saved a database at a time, and loaded back so (the security review of 2026-12-17): its roles with
/// pg_dumpall --globals-only (roles hold no code), each database with pg_dump's custom format signed in as its owner when it
/// can, and loaded by pg_restore signed in as a throwaway role that may act only as its owner, never as the server's
/// superuser, whose --role is only a SET ROLE that SQL in the dump (a CHECK's function, say) can RESET. The SQL around it,
/// and the reading of Postgres's answers. Names are always quoted identifiers, values literals. Pure.
/// </summary>
internal static class PostgresApart
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A database's name as psql's, pg_dump's and pg_restore's -d takes it whatever it is: a connection string of its name
    /// alone, quoted, so a name with an = or a postgresql:// in it is never read as one of its own.
    /// </summary>
    public static string DbArg(string name) => "dbname='" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Every database pg_dumpall would dump (all that take connections, but template0), but <paramref name="excluded"/>,
    /// with what pg_restore doesn't make again: its owner, encoding and locale, privileges, settings and comment, and
    /// whether it has subscriptions (only a superuser's pg_dump reads them). JSON, an array; as the superuser, on
    /// <see cref="PostgresSql.CatalogOnly"/>'s search_path. Postgres 10 and later (pg_subscription).
    /// </summary>
    public static string Databases(IReadOnlyCollection<string> excluded) =>
        "SELECT coalesce(json_agg(x.j ORDER BY x.n), '[]') FROM (SELECT d.datname::text AS n, json_build_object("
        + "'name', d.datname, 'owner', o.rolname, 'ownerSuper', o.rolsuper, "
        + "'encoding', pg_encoding_to_char(d.encoding), 'collate', d.datcollate::text, 'ctype', d.datctype::text, "
        + "'provider', to_jsonb(d) ->> 'datlocprovider', 'locale', coalesce(to_jsonb(d) ->> 'datlocale', to_jsonb(d) ->> 'daticulocale'), "
        + "'icuRules', to_jsonb(d) ->> 'daticurules', 'connectionLimit', d.datconnlimit, 'isTemplate', d.datistemplate, "
        + "'grants', CASE WHEN d.datacl IS NULL THEN NULL ELSE (SELECT coalesce(json_agg(json_build_object("
        + "'grantee', CASE WHEN a.grantee = 0 THEN '' ELSE pg_get_userbyid(a.grantee)::text END, 'privilege', a.privilege_type, "
        + "'grantable', a.is_grantable) ORDER BY a.grantee, a.privilege_type), '[]') FROM aclexplode(d.datacl) a) END, "
        + "'settings', (SELECT s.setconfig FROM pg_db_role_setting s WHERE s.setdatabase = d.oid AND s.setrole = 0), "
        + "'roleSettings', (SELECT json_object_agg(pg_get_userbyid(s.setrole), s.setconfig) FROM pg_db_role_setting s "
        + "WHERE s.setdatabase = d.oid AND s.setrole <> 0), "
        + "'comment', shobj_description(d.oid, 'pg_database'), "
        + "'subscriptions', EXISTS (SELECT 1 FROM pg_subscription u WHERE u.subdbid = d.oid)) AS j "
        + "FROM pg_database d JOIN pg_roles o ON o.oid = d.datdba WHERE d.datallowconn AND d.datname <> 'template0'"
        + (excluded.Count == 0 ? "" : " AND d.datname::text <> ALL (ARRAY[" + string.Join(", ", excluded.Select(PostgresSql.Literal)) + "]::text[])")
        + ") x;";

    /// <summary><see cref="Databases"/>'s answer; null when it isn't one.</summary>
    public static List<ServerDatabase>? ParseDatabases(string output)
    {
        try
        {
            return JsonSerializer.Deserialize<List<ServerDatabase>>(output.Trim(), Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Asked inside a database as the superuser: how much of it its owner can't read, which pg_dump signed in as it would
    /// stop at (a table, sequence, materialized view or foreign table it may not select from, or behind row security it
    /// doesn't skip; a large object of another role's); and its extensions a superuser owns, in the order they were made.
    /// JSON, one object.
    /// </summary>
    public static string Inside(string owner)
    {
        var who = PostgresSql.Literal(owner);
        return "SELECT json_build_object('unreadable', (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace "
            + "WHERE c.relkind IN ('r', 'p', 'S', 'm', 'f') AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_' "
            + $"AND NOT (has_schema_privilege({who}, n.oid, 'USAGE') AND has_table_privilege({who}, c.oid, 'SELECT') "
            + $"AND NOT (c.relrowsecurity AND (c.relforcerowsecurity OR NOT pg_has_role({who}, c.relowner, 'USAGE'))))) "
            + $"+ (SELECT count(*) FROM pg_largeobject_metadata m WHERE NOT pg_has_role({who}, m.lomowner, 'USAGE')), "
            + "'extensions', (SELECT coalesce(json_agg(json_build_object('name', e.extname, 'schema', n.nspname) ORDER BY e.oid), '[]') "
            + "FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace JOIN pg_roles r ON r.oid = e.extowner "
            + "WHERE r.rolsuper AND e.extname <> 'plpgsql'));";
    }

    /// <summary><see cref="Inside"/>'s answer; null when it isn't one.</summary>
    public static DatabaseInside? ParseInside(string output)
    {
        try
        {
            return JsonSerializer.Deserialize<DatabaseInside>(output.Trim(), Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What a database becomes in a backup's manifest.</summary>
    public static SavedPostgresDatabase ToSaved(ServerDatabase d, string part, string dumpedAs, IReadOnlyList<SavedExtension> extensions) =>
        new(d.Name, part, d.Owner, dumpedAs)
        {
            Encoding = d.Encoding, Collate = d.Collate, Ctype = d.Ctype, Provider = d.Provider, Locale = d.Locale, IcuRules = d.IcuRules,
            ConnectionLimit = d.ConnectionLimit, IsTemplate = d.IsTemplate, Grants = d.Grants, Settings = d.Settings,
            RoleSettings = d.RoleSettings?.ToDictionary(r => r.Key, r => (IReadOnlyList<string>)r.Value, StringComparer.Ordinal),
            Comment = d.Comment, Extensions = extensions.Count == 0 ? null : extensions,
        };

    /// <summary>
    /// psql signed in as a database's owner over the server's own socket, with no password (-w): whether it may sign in so
    /// (the official images trust their socket), and pg_dump can sign in as it.
    /// </summary>
    public static IReadOnlyList<string> SignIn(string role, string database) =>
        ["psql", "-X", "-q", "-w", "-t", "-A", "-U", role, "-d", DbArg(database), "-c", "SELECT 1"];

    /// <summary>
    /// pg_dump of a database in its custom format, uncompressed (the backup compresses every part), signed in as
    /// <paramref name="role"/>, never asking for a password.
    /// </summary>
    public static IReadOnlyList<string> Dump(string role, string database) => ["pg_dump", "-w", "-Fc", "-Z0", "-U", role, "-d", DbArg(database)];

    /// <summary>
    /// psql's arguments for a script of Gitberth's own that goes on past each error (each statement on its own), on
    /// <see cref="PostgresSql.CatalogOnly"/>'s search_path; its errors are on its standard error, one a line.
    /// </summary>
    public static IReadOnlyList<string> PsqlEach(string user, string database) =>
        ["psql", "-X", "-q", "-v", "ON_ERROR_STOP=0", "-t", "-A", "-U", user, "-d", database, "-c", PostgresSql.CatalogOnly, "-f", "-"];

    /// <summary>pg_dumpall of a server's roles, role settings and tablespaces alone, as its superuser.</summary>
    public static IReadOnlyList<string> Globals(string admin) => ["pg_dumpall", "-U", admin, "--globals-only"];

    /// <summary>Every role on a server, with whether it has more than an app's rights: JSON, one object ({"shop": false}).</summary>
    public const string Roles = "SELECT coalesce(json_object_agg(r.rolname, " + PostgresSql.PrivilegedTest + "), '{}') FROM pg_catalog.pg_roles r;";

    /// <summary><see cref="Roles"/>'s answer; null when it isn't one.</summary>
    public static PgRoles? ParseRoles(string output)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, bool>>(output.Trim(), Json) is { } roles ? new PgRoles(roles) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The names Gitberth gives what a restore makes for itself on a server: databases being loaded, and the roles that load them.</summary>
    public const string Restoring = "gitberth_restoring_", Loading = "gitberth_loading_";

    /// <summary>Whether a name is one of <see cref="Restoring"/>'s or <see cref="Loading"/>'s (12 hex digits after it): left by a restore that stopped.</summary>
    public static bool Leftover(string name, string prefix) =>
        name.Length == prefix.Length + 12 && name.StartsWith(prefix, StringComparison.Ordinal) && name[prefix.Length..].All(char.IsAsciiHexDigitLower);

    /// <summary>
    /// A database made for a restore, empty (a copy of template0), with the saved one's encoding and locale, owned by the
    /// superuser until it's loaded; no role but the superuser may connect to it meanwhile (CONNECT is taken from PUBLIC).
    /// Without <paramref name="locale"/>, with the server's own (when the saved one isn't here).
    /// </summary>
    public static string Create(SavedPostgresDatabase db, string name, bool locale)
    {
        var sb = new StringBuilder("CREATE DATABASE ").Append(PostgresSql.Ident(name)).Append(PostgresSql.FromClean);
        if (locale)
        {
            if (db.Encoding is { Length: > 0 } encoding) sb.Append(" ENCODING ").Append(PostgresSql.Literal(encoding));
            if (db.Collate is { Length: > 0 } collate) sb.Append(" LC_COLLATE ").Append(PostgresSql.Literal(collate));
            if (db.Ctype is { Length: > 0 } ctype) sb.Append(" LC_CTYPE ").Append(PostgresSql.Literal(ctype));
            if (db is { Provider: "i", Locale: { Length: > 0 } icu })
            {
                sb.Append(" LOCALE_PROVIDER icu ICU_LOCALE ").Append(PostgresSql.Literal(icu));
                if (db.IcuRules is { Length: > 0 } rules) sb.Append(" ICU_RULES ").Append(PostgresSql.Literal(rules));
            }
            else if (db is { Provider: "b", Locale: { Length: > 0 } builtin })
                sb.Append(" LOCALE_PROVIDER builtin BUILTIN_LOCALE ").Append(PostgresSql.Literal(builtin));
        }
        return sb.Append(";\nREVOKE CONNECT, TEMPORARY ON DATABASE ").Append(PostgresSql.Ident(name)).Append(" FROM PUBLIC;\n").ToString();
    }

    /// <summary>
    /// Inside a database being restored, as the superuser, before its load: the extensions a superuser made in the saved one
    /// (its owner can't make them, and the load's CREATE EXTENSION IF NOT EXISTS leaves them be), each in its schema, made
    /// first for <paramref name="owner"/> when it isn't public's or pg_catalog's. psql goes on past each error.
    /// </summary>
    public static string Extensions(IEnumerable<SavedExtension> extensions, string owner)
    {
        var sb = new StringBuilder();
        foreach (var e in extensions)
        {
            if (e.Schema is not ("public" or "pg_catalog"))
                sb.Append("CREATE SCHEMA IF NOT EXISTS ").Append(PostgresSql.Ident(e.Schema)).Append(" AUTHORIZATION ").Append(PostgresSql.Ident(owner)).Append(";\n");
            sb.Append("CREATE EXTENSION IF NOT EXISTS ").Append(PostgresSql.Ident(e.Name)).Append(" WITH SCHEMA ").Append(PostgresSql.Ident(e.Schema)).Append(";\n");
        }
        return sb.ToString();
    }

    private static readonly HashSet<string> DatabasePrivileges = new(StringComparer.Ordinal) { "CREATE", "CONNECT", "TEMPORARY" };

    /// <summary>
    /// What pg_restore doesn't bring back of a database, made again on <paramref name="name"/> as it was saved: its privileges
    /// (PUBLIC's default ones when it had no others), its settings and its roles' in it, its comment, connection limit, and
    /// whether it's a template. One statement a line, psql going on past each error (a grant to a role that isn't here).
    /// </summary>
    public static string Replay(SavedPostgresDatabase db, string name)
    {
        var d = PostgresSql.Ident(name);
        var sb = new StringBuilder();
        sb.Append("REVOKE ALL ON DATABASE ").Append(d).Append(" FROM PUBLIC;\n");
        if (db.Grants is not { } grants) sb.Append("GRANT CONNECT, TEMPORARY ON DATABASE ").Append(d).Append(" TO PUBLIC;\n");
        else
        {
            sb.Append("REVOKE ALL ON DATABASE ").Append(d).Append(" FROM ").Append(PostgresSql.Ident(db.Owner)).Append(";\n");
            foreach (var g in grants.Where(g => DatabasePrivileges.Contains(g.Privilege)))
                sb.Append("GRANT ").Append(g.Privilege).Append(" ON DATABASE ").Append(d).Append(" TO ")
                    .Append(g.Grantee.Length == 0 ? "PUBLIC" : PostgresSql.Ident(g.Grantee)).Append(g.Grantable ? " WITH GRANT OPTION;\n" : ";\n");
        }
        foreach (var item in db.Settings ?? []) sb.Append(AlterConfig("DATABASE " + d, item));
        foreach (var (role, items) in (db.RoleSettings ?? new Dictionary<string, IReadOnlyList<string>>()).OrderBy(r => r.Key, StringComparer.Ordinal))
            foreach (var item in items)
                sb.Append(AlterConfig("ROLE " + PostgresSql.Ident(role) + " IN DATABASE " + d, item));
        if (db.Comment is { } comment) sb.Append("COMMENT ON DATABASE ").Append(d).Append(" IS ").Append(PostgresSql.Literal(comment)).Append(";\n");
        if (db.ConnectionLimit != -1)
            sb.Append("ALTER DATABASE ").Append(d).Append(" CONNECTION LIMIT ").Append(db.ConnectionLimit.ToString(CultureInfo.InvariantCulture)).Append(";\n");
        if (db.IsTemplate) sb.Append("ALTER DATABASE ").Append(d).Append(" IS_TEMPLATE true;\n");
        return sb.ToString();
    }

    // The settings whose value is a list Postgres quoted item by item (GUC_LIST_QUOTE), as pg_dump knows them.
    private static readonly HashSet<string> ListQuoted = new(StringComparer.OrdinalIgnoreCase)
    {
        "local_preload_libraries", "search_path", "session_preload_libraries", "shared_preload_libraries", "temp_tablespaces", "unix_socket_directories",
    };

    /// <summary>
    /// One of pg_db_role_setting's "name=value" as the statement that sets it on <paramref name="target"/> (pg_dump's
    /// makeAlterConfigCommand): ALTER DATABASE "shop" SET "search_path" TO 'app', 'public'. A list setting is split into its
    /// items, each a literal; any other's value is one. Empty when it isn't one.
    /// </summary>
    public static string AlterConfig(string target, string item)
    {
        var eq = item.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0 || item.Contains('\0')) return "";
        var (name, value) = (item[..eq], item[(eq + 1)..]);
        var to = ListQuoted.Contains(name) && SplitList(value) is { Count: > 0 } items
            ? string.Join(", ", items.Select(PostgresSql.Literal))
            : PostgresSql.Literal(value);
        return $"ALTER {target} SET \"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\" TO {to};\n";
    }

    /// <summary>
    /// A list setting's value split into its items, as Postgres's SplitGUCList does: by commas, a double-quoted item taken
    /// as it is (its doubled quotes one), an unquoted one up to a comma or a space, as it is. Null when it isn't a list.
    /// </summary>
    public static List<string>? SplitList(string raw)
    {
        static bool Space(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';
        var items = new List<string>();
        var i = 0;
        while (i < raw.Length && Space(raw[i])) i++;
        if (i == raw.Length) return items;
        while (true)
        {
            if (raw[i] == '"')
            {
                var item = new StringBuilder();
                i++;
                while (true)
                {
                    var end = raw.IndexOf('"', i);
                    if (end < 0) return null;
                    item.Append(raw, i, end - i);
                    if (end + 1 < raw.Length && raw[end + 1] == '"')
                    {
                        item.Append('"');
                        i = end + 2;
                        continue;
                    }
                    i = end + 1;
                    break;
                }
                items.Add(item.ToString());
            }
            else
            {
                var start = i;
                while (i < raw.Length && raw[i] != ',' && !Space(raw[i])) i++;
                if (i == start) return null;
                items.Add(raw[start..i]);
            }
            while (i < raw.Length && Space(raw[i])) i++;
            if (i == raw.Length) return items;
            if (raw[i] != ',') return null;
            i++;
            while (i < raw.Length && Space(raw[i])) i++;
            if (i == raw.Length) return null;
        }
    }

    /// <summary>
    /// Whether pg_restore -l's list of a dump holds anything of one of <paramref name="roles"/>'s: each entry is a line that
    /// ends in its owner (with a newline in it a space). A line another role's name only seems to end so counts too.
    /// </summary>
    public static bool HeldBy(string list, IEnumerable<string> roles)
    {
        var endings = roles.Select(r => " " + r.Replace('\n', ' ').Replace('\r', ' ')).ToList();
        foreach (var raw in list.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == ';') continue;
            if (endings.Any(e => line.EndsWith(e, StringComparison.Ordinal))) return true;
        }
        return false;
    }

    /// <summary>
    /// What a pg_restore said went wrong, one message each: the server's errors on what it ran, but those a load expects (a
    /// database made fresh has some of what's made "already", a comment on an extension a superuser made first isn't its
    /// owner's to change), and pg_restore's own (it couldn't sign in, say). Its warnings, and its count of errors it went
    /// on past, aren't.
    /// </summary>
    public static List<string> RestoreErrors(string stderr)
    {
        var errors = new List<string>();
        foreach (var line in stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var server = line.IndexOf("ERROR:", StringComparison.Ordinal);
            if (server >= 0)
            {
                var message = line[(server + "ERROR:".Length)..].Trim();
                if (message.Contains("already exists", StringComparison.Ordinal) || message.StartsWith("must be owner of extension", StringComparison.Ordinal)) continue;
                errors.Add(message);
            }
            else if (line.StartsWith("pg_restore: error:", StringComparison.Ordinal)) errors.Add(line["pg_restore: error:".Length..].Trim());
        }
        return errors;
    }

    /// <summary>
    /// What went wrong in a pg_restore, by its exit and what it said: nothing when it worked, or went on past what a load
    /// expects; the errors it went on past otherwise (<paramref name="fatal"/> false); or what stopped it (true).
    /// </summary>
    public static List<string> Problems(ExecResult result, out bool fatal)
    {
        fatal = false;
        if (result.Ok) return [];
        var errors = RestoreErrors(result.StdErr);
        if (result.StdErr.Contains("errors ignored on restore", StringComparison.Ordinal)) return errors;
        fatal = true;
        return errors.Count > 0 ? errors : [FirstLine(result.StdErr) ?? $"exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}"];
    }

    private static string? FirstLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    /// <summary>The most of an older backup's pg_dumpall read for its roles: they're a few KB.</summary>
    public const int GlobalsMax = 64 << 20;

    /// <summary>
    /// The start of an older backup's pg_dumpall, up to its first line that starts "\connect " (pg_dumpall's, before each
    /// database): its roles, their settings and tablespaces, everything before its first database (read no further). What
    /// a line in a role's comment could make of it is less of it, never more. A dump with more than <see cref="GlobalsMax"/>
    /// before one isn't one Gitberth made.
    /// </summary>
    public static async Task<byte[]> GlobalsAsync(Stream dump, CancellationToken ct)
    {
        var mark = "\\connect "u8.ToArray();
        var kept = new MemoryStream();
        var buffer = new byte[64 * 1024];
        // How much of the marker the line's start has matched; -1 past a line's start.
        var matched = 0;
        int read;
        while ((read = await dump.ReadAsync(buffer, ct)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var b = buffer[i];
                if (matched >= 0)
                {
                    if (b == mark[matched])
                    {
                        if (++matched == mark.Length) return kept.ToArray();
                        continue;
                    }
                    kept.Write(mark, 0, matched);
                    matched = -1;
                }
                kept.WriteByte(b);
                if (b == (byte)'\n') matched = 0;
            }
            if (kept.Length > GlobalsMax) throw new InvalidOperationException("Its dump has more than 64 MB before its first database: it isn't one Gitberth made.");
        }
        if (matched > 0) kept.Write(mark, 0, matched);
        return kept.ToArray();
    }
}
