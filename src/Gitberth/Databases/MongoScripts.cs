using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Gitberth.Databases;

/// <summary>
/// What Gitberth runs inside a MongoDB server's container (mongosh, mongodump and mongorestore, through docker exec), and how
/// it reads what they say. Every name and password reaches them through the exec's environment, never a command line: the
/// scripts mongosh runs read process.env, and the tools read their password (or a source's connection string) from a config
/// given on a file descriptor of their own (--config /dev/fd/3, a here-document of the environment's GB_CONFIG). Pure.
/// </summary>
public static class MongoScripts
{
    /// <summary>Where MongoDB listens.</summary>
    public const int Port = 27017;

    /// <summary>The longest name Gitberth gives an app's database and its user (MongoDB's database names are under 64 characters).</summary>
    public const int MaxName = 63;

    /// <summary>The databases a server keeps for itself: never an app's, never saved apart, never dropped.</summary>
    public static readonly IReadOnlySet<string> SystemDatabases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "admin", "local", "config" };

    /// <summary>The variables a tool's config and the scripts read: what the config file holds, the admin's sign-in, an app's user and database.</summary>
    public const string ConfigVariable = "GB_CONFIG";

    /// <summary>The address the scripts and tools reach the server at, inside its own container.</summary>
    private const string Local = "mongodb://127.0.0.1:27017/?directConnection=true&serverSelectionTimeoutMS=15000";

    // ---- Configs (YAML, one line each): a password, or a whole connection string ----

    /// <summary>A tool's config with a password in it, quoted as YAML's single-quoted text ('' for a quote).</summary>
    public static string PasswordConfig(string password) => "password: " + Yaml(password) + "\n";

    /// <summary>A tool's config with a connection string in it (an import's source): its password never on a command line.</summary>
    public static string UriConfig(string uri) => "uri: " + Yaml(uri) + "\n";

    private static string Yaml(string text) => "'" + text.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";

    // The tool reads its config from file descriptor 3: a here-document of GB_CONFIG, whose value the shell writes as it is
    // (an expansion's result is never read again).
    private static IReadOnlyList<string> Sh(string command) =>
        ["sh", "-c", "exec " + command + " --config /dev/fd/3 3<<GBEOF\n$" + ConfigVariable + "\nGBEOF\n", "sh"];

    // ---- mongosh: a script of its own, the values in its environment ----

    /// <summary>mongosh running <paramref name="body"/> with no connection of its own: the body makes it, from the environment.</summary>
    public static IReadOnlyList<string> Shell(string body) => ["mongosh", "--quiet", "--nodb", "--norc", "--eval", Wrap(body)];

    // Each script prints its answer as one line, GB {json}; what went wrong as GBERR <the first line>, and exits 2.
    private static string Wrap(string body) =>
        "function gbOut(x) { print('GB ' + JSON.stringify(x)); }\n"
        + "function gbAdmin() { const c = new Mongo('" + Local + "'); c.getDB(process.env.GB_ADMIN_DB || 'admin').auth(process.env.GB_ADMIN_USER, process.env.GB_ADMIN_PASSWORD); return c; }\n"
        + "function gbUser() { const c = new Mongo('" + Local + "'); const d = c.getDB(process.env.DB_NAME); d.auth(process.env.DB_USER, process.env.DB_PASSWORD); return d; }\n"
        + "try {\n" + body + "\n} catch (e) { print('GBERR ' + String((e && e.message) || e).split('\\n')[0]); quit(2); }\n";

    /// <summary>The admin's environment: its name, the database it's kept in, and its password.</summary>
    public static Dictionary<string, string> AdminEnv(MongoLogin login, IReadOnlyDictionary<string, string>? more = null)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GB_ADMIN_USER"] = login.User, ["GB_ADMIN_PASSWORD"] = login.Password, ["GB_ADMIN_DB"] = login.AuthDatabase,
        };
        foreach (var (k, v) in more ?? new Dictionary<string, string>()) env[k] = v;
        return env;
    }

    /// <summary>An app's user's environment: its database (where the user is kept too), its name and its password.</summary>
    public static Dictionary<string, string> UserEnv(string database, string user, string password) => new(StringComparer.Ordinal)
    {
        ["DB_NAME"] = database, ["DB_USER"] = user, ["DB_PASSWORD"] = password,
    };

    /// <summary>
    /// The server's version and whether its admin may make users and give them roles (root, or userAdminAnyDatabase):
    /// GB {"version":"8.0.4","admin":true}. <paramref name="outside"/> asks it at the container's own name rather than
    /// 127.0.0.1, where the image's first, passing server (bound to 127.0.0.1 alone while it makes the admin) answers too.
    /// </summary>
    public static string Probe(bool outside = false) =>
        (outside ? "const c = new Mongo('mongodb://' + os.hostname() + ':27017/?directConnection=true&serverSelectionTimeoutMS=5000'); c.getDB(process.env.GB_ADMIN_DB || 'admin').auth(process.env.GB_ADMIN_USER, process.env.GB_ADMIN_PASSWORD);\n"
            : "const c = gbAdmin();\n")
        + "const a = c.getDB('admin');\n"
        + "const roles = (a.runCommand({ connectionStatus: 1 }).authInfo || {}).authenticatedUserRoles || [];\n"
        + "gbOut({ version: a.runCommand({ buildInfo: 1 }).version, admin: roles.some(r => r.db === 'admin' && (r.role === 'root' || r.role === 'userAdminAnyDatabase')) });";

    /// <summary>Every database the server lists, and every user with the database it's kept in: GB {"databases":[…],"users":[{"user":…,"db":…}]}.</summary>
    public const string Names =
        "const c = gbAdmin();\n"
        + "const dbs = c.getDB('admin').runCommand({ listDatabases: 1, nameOnly: true }).databases.map(d => d.name);\n"
        + "const users = c.getDB('admin').getCollection('system.users').find({}, { user: 1, db: 1 }).toArray().map(u => ({ user: u.user, db: u.db }));\n"
        + "gbOut({ databases: dbs, users: users });";

    /// <summary>The names' answer: (databases, users and the databases they're kept in).</summary>
    public static (HashSet<string> Databases, List<(string User, string Db)> Users)? ParseNames(string output)
    {
        if (Answer(output) is not { } json) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var databases = doc.RootElement.GetProperty("databases").EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);
            var users = doc.RootElement.GetProperty("users").EnumerateArray()
                .Select(e => (e.GetProperty("user").GetString() ?? "", e.GetProperty("db").GetString() ?? "")).ToList();
            return (databases, users);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// An app's user, kept in its own database, with readWrite on that database alone (GB_DB, GB_USER, GB_PASSWORD): its
    /// connection string says authSource=&lt;its database&gt;. The database itself comes to be with the first thing written in it.
    /// </summary>
    public const string Create =
        "const c = gbAdmin();\n"
        + "c.getDB(process.env.GB_DB).createUser({ user: process.env.GB_USER, pwd: process.env.GB_PASSWORD, roles: [{ role: 'readWrite', db: process.env.GB_DB }] });\n"
        + "gbOut(true);";

    /// <summary>The user made when it isn't there, its password and its one role set either way (a restore's, a copy's).</summary>
    public const string EnsureUser =
        "const c = gbAdmin();\n"
        + "const d = c.getDB(process.env.GB_DB);\n"
        + "const roles = [{ role: 'readWrite', db: process.env.GB_DB }];\n"
        + "if (d.getUser(process.env.GB_USER)) d.updateUser(process.env.GB_USER, { pwd: process.env.GB_PASSWORD, roles: roles });\n"
        + "else d.createUser({ user: process.env.GB_USER, pwd: process.env.GB_PASSWORD, roles: roles });\n"
        + "gbOut(true);";

    /// <summary>The database dropped, and its user with it when GB_USER names one (a user that isn't there is fine).</summary>
    public const string Drop =
        "const c = gbAdmin();\n"
        + "const d = c.getDB(process.env.GB_DB);\n"
        + "d.dropDatabase();\n"
        + "if (process.env.GB_USER) { try { d.dropUser(process.env.GB_USER); } catch (e) { if (!(e && (e.code === 11 || /not found/i.test(String(e.message))))) throw e; } }\n"
        + "gbOut(true);";

    /// <summary>The database emptied (dropped: its user stays, kept in admin's list of users), for Replace what's there.</summary>
    public const string Remake =
        "const c = gbAdmin();\n"
        + "c.getDB(process.env.GB_DB).dropDatabase();\n"
        + "gbOut(true);";

    /// <summary>
    /// Each database's size on disk (its collections' and indexes' storage, from dbStats), and whether a user is kept in it:
    /// GB [{"name":…,"bytes":…,"user":true}]. GB_DBS is a JSON array of the names.
    /// </summary>
    public const string Sizes =
        "const c = gbAdmin();\n"
        + "const users = c.getDB('admin').getCollection('system.users').find({}, { db: 1 }).toArray().map(u => u.db);\n"
        + "gbOut(JSON.parse(process.env.GB_DBS).map(n => { const s = c.getDB(n).runCommand({ dbStats: 1 }); "
        + "return { name: n, bytes: Number(s.storageSize || 0) + Number(s.indexSize || 0), user: users.includes(n) }; }));";

    /// <summary>The sizes' answer: each database's bytes, and whether a user is kept in it.</summary>
    public static Dictionary<string, (long Bytes, bool User)> ParseSizes(string output)
    {
        var sizes = new Dictionary<string, (long, bool)>(StringComparer.Ordinal);
        if (Answer(output) is not { } json) return sizes;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var e in doc.RootElement.EnumerateArray())
                sizes[e.GetProperty("name").GetString() ?? ""] = ((long)e.GetProperty("bytes").GetDouble(), e.GetProperty("user").GetBoolean());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            sizes.Clear();
        }
        return sizes;
    }

    /// <summary>How many collections and views the database holds (system ones aside), asked as its own user: GB 3.</summary>
    public const string Collections =
        "const d = gbUser();\n"
        + "gbOut(d.getCollectionNames().filter(n => !n.startsWith('system.')).length);";

    /// <summary>
    /// Import data's source asked, at its own connection string (SOURCE_URI): its version, the databases its user may read
    /// (the server's own aside), and how many collections and views it sees in SOURCE_DB, or in its one database when
    /// SOURCE_DB is empty: GB {"version":"8.0.4","databases":["shop"],"collections":3}.
    /// </summary>
    public const string SourceProbe =
        "const c = new Mongo(process.env.SOURCE_URI);\n"
        + "const a = c.getDB('admin');\n"
        + "const v = a.runCommand({ buildInfo: 1 }).version;\n"
        + "let dbs = [];\n"
        + "try { dbs = a.runCommand({ listDatabases: 1, nameOnly: true, authorizedDatabases: true }).databases.map(d => d.name).filter(n => !['admin', 'local', 'config'].includes(n)); } catch (e) { dbs = []; }\n"
        + "const name = process.env.SOURCE_DB || (dbs.length === 1 ? dbs[0] : '');\n"
        + "gbOut({ version: v, databases: dbs, collections: name ? c.getDB(name).getCollectionNames().filter(n => !n.startsWith('system.')).length : 0 });";

    /// <summary>The line a script printed its answer on (GB …), without the GB; null when there's none.</summary>
    public static string? Answer(string output) =>
        output.Split('\n').Select(l => l.TrimEnd('\r')).LastOrDefault(l => l.StartsWith("GB ", StringComparison.Ordinal)) is { } line ? line[3..] : null;

    /// <summary>What a script said went wrong (GBERR …), else the first line of what mongosh said; null when it said nothing.</summary>
    public static string? Error(string stdout, string? stderr)
    {
        var said = stdout.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.StartsWith("GBERR ", StringComparison.Ordinal));
        if (said is not null) return Said(said[6..]);
        var line = (stderr ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return line is null ? null : Said(line);
    }

    /// <summary>The probe's answer: (version, whether the admin may make users); null when it can't be read.</summary>
    public static (string Version, bool Admin)? ParseProbe(string output)
    {
        if (Answer(output) is not { } json) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var version = doc.RootElement.GetProperty("version").GetString();
            return version is { Length: > 0 } ? (version, doc.RootElement.GetProperty("admin").GetBoolean()) : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The source probe's answer: (version, the databases its user may read, how many collections); null when it can't be read.</summary>
    public static (string Version, IReadOnlyList<string> Databases, long Collections)? ParseSourceProbe(string output)
    {
        if (Answer(output) is not { } json) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var version = doc.RootElement.GetProperty("version").GetString();
            var databases = doc.RootElement.TryGetProperty("databases", out var list) ? list.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList() : [];
            return version is { Length: > 0 } ? (version, databases, doc.RootElement.GetProperty("collections").GetInt64()) : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>A number an answer holds (GB 3); null when there's none.</summary>
    public static long? ParseNumber(string output) =>
        Answer(output) is { } json && long.TryParse(json, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>Whether the server takes connections at its container's own address with the admin's sign-in (see <see cref="Probe"/>).</summary>
    public static IReadOnlyList<string> Ready => Shell(Probe(outside: true));

    // ---- mongodump and mongorestore ----

    /// <summary>
    /// A database dumped as an app's own user (DB_NAME, DB_USER; its password in the config), as an archive on the standard
    /// output, gzipped with <paramref name="gzip"/>. The user reads its own database alone, so nothing else can be in it.
    /// </summary>
    public static IReadOnlyList<string> Dump(bool gzip) =>
        Sh("mongodump --host 127.0.0.1 --port 27017 --username \"$DB_USER\" --authenticationDatabase \"$DB_NAME\" --db \"$DB_NAME\" --archive" + (gzip ? " --gzip" : ""));

    /// <summary>A database dumped as the server's admin (GB_ADMIN_USER, GB_ADMIN_DB; DB_NAME names it): one Gitberth keeps for no app.</summary>
    public static IReadOnlyList<string> DumpAsAdmin(bool gzip) =>
        Sh("mongodump --host 127.0.0.1 --port 27017 --username \"$GB_ADMIN_USER\" --authenticationDatabase \"$GB_ADMIN_DB\" --db \"$DB_NAME\" --archive" + (gzip ? " --gzip" : ""));

    /// <summary>
    /// A whole server dumped as its admin, gzipped, its users and roles with it: for a server that couldn't be saved a
    /// database at a time (mongodump can't leave a database out, so previews' come too).
    /// </summary>
    public static IReadOnlyList<string> WholeDump() =>
        Sh("mongodump --host 127.0.0.1 --port 27017 --username \"$GB_ADMIN_USER\" --authenticationDatabase \"$GB_ADMIN_DB\" --archive --gzip");

    /// <summary>A whole server's archive restored as its admin (<see cref="WholeDump"/>'s), its users and roles with it.</summary>
    public static IReadOnlyList<string> WholeRestore() =>
        Sh("mongorestore --host 127.0.0.1 --port 27017 --username \"$GB_ADMIN_USER\" --authenticationDatabase \"$GB_ADMIN_DB\" --archive --gzip");

    /// <summary>
    /// Import data's source dumped from inside the server's container: its whole connection string (mongodb:// or
    /// mongodb+srv://, whose SRV and TXT records the tool resolves itself) in the config, SOURCE_DB its one database.
    /// </summary>
    public static IReadOnlyList<string> SourceDump() => Sh("mongodump --archive --db \"$SOURCE_DB\"");

    /// <summary>
    /// An archive on the standard input restored as an app's own user into its database (DB_NAME, DB_USER; its password in
    /// the config): only the collections of FROM_DB are read from it (--nsInclude), each renamed into the app's database
    /// (--nsFrom, --nsTo). The user can write its own database alone, so nothing goes anywhere else whatever the archive holds.
    /// </summary>
    /// <param name="drop">Each collection dropped before it's restored (a database being replaced).</param>
    public static IReadOnlyList<string> Restore(bool gzip, bool drop = false) =>
        Sh("mongorestore --host 127.0.0.1 --port 27017 --username \"$DB_USER\" --authenticationDatabase \"$DB_NAME\" --archive" + (gzip ? " --gzip" : "")
           + (drop ? " --drop" : "") + " --nsInclude \"$FROM_NS\" --nsFrom \"$FROM_NS\" --nsTo \"$DB_NAME.*\"");

    /// <summary>An archive restored as the admin into DB_NAME (a database Gitberth keeps for no app), as <see cref="Restore"/> picks and renames.</summary>
    public static IReadOnlyList<string> RestoreAsAdmin(bool gzip) =>
        Sh("mongorestore --host 127.0.0.1 --port 27017 --username \"$GB_ADMIN_USER\" --authenticationDatabase \"$GB_ADMIN_DB\" --archive" + (gzip ? " --gzip" : "")
           + " --nsInclude \"$FROM_NS\" --nsFrom \"$FROM_NS\" --nsTo \"$DB_NAME.*\"");

    /// <summary>
    /// FROM_NS for a database's collections: its name with mongorestore's own marks escaped (* and \ written \* and \\), then .*
    /// </summary>
    public static string Namespaces(string database) => database.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("*", "\\*", StringComparison.Ordinal) + ".*";

    /// <summary>What a tool said went wrong, a message each: the text after "Failed: " (or an error line), without its time.</summary>
    public static List<string> Errors(string stderr) =>
        stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Untimed)
            .Where(l => l.StartsWith("Failed:", StringComparison.Ordinal) || l.StartsWith("error", StringComparison.OrdinalIgnoreCase) || l.Contains(" error ", StringComparison.OrdinalIgnoreCase)
                        || l.StartsWith("GBERR ", StringComparison.Ordinal))
            .Select(l => Said(l.StartsWith("Failed:", StringComparison.Ordinal) ? l["Failed:".Length..] : l.StartsWith("GBERR ", StringComparison.Ordinal) ? l[6..] : l))
            .Where(l => l.Length > 0).Distinct().ToList();

    /// <summary>How many documents a restore said it couldn't write ("3 document(s) failed to restore"); 0 when it said none.</summary>
    public static long FailedDocuments(string stderr)
    {
        foreach (var line in stderr.Split('\n').Select(Untimed))
        {
            var at = line.IndexOf(" document(s) failed to restore", StringComparison.Ordinal);
            if (at <= 0) continue;
            var start = line.LastIndexOf(' ', at - 1) + 1;
            if (long.TryParse(line[start..at], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return n;
        }
        return 0;
    }

    // "2026-12-21T03:28:33.446+0000	writing …": the line without its time.
    private static string Untimed(string line)
    {
        var text = line.TrimEnd('\r').Trim();
        var tab = text.IndexOf('\t', StringComparison.Ordinal);
        return tab > 0 && text.Length > 4 && char.IsAsciiDigit(text[0]) && text[..tab].Contains('T', StringComparison.Ordinal) ? text[(tab + 1)..].Trim() : text;
    }

    /// <summary>A message as Gitberth says it: without "MongoServerError: ", "error: " in front or a full stop at its end.</summary>
    public static string Said(string text)
    {
        var t = text.Trim();
        foreach (var prefix in new[] { "MongoServerError: ", "MongoServerSelectionError: ", "MongoNetworkError: ", "MongoError: ", "Error: ", "error: " })
            if (t.StartsWith(prefix, StringComparison.Ordinal)) t = t[prefix.Length..];
        return t.TrimEnd('.').Trim();
    }

    /// <summary>The text with a password (and with <paramref name="secrets"/>' others) masked wherever it's in it.</summary>
    public static string Scrub(string text, params string?[] secrets)
    {
        foreach (var s in secrets)
            if (s is { Length: >= 4 }) text = text.Replace(s, Security.Masking.Mask, StringComparison.Ordinal);
        return text;
    }

    /// <summary>Whether a password can go in a tool's config as it is: Gitberth's own (letters and digits) always can.</summary>
    public static bool Plain(string password) => password.Length > 0 && password.All(char.IsAsciiLetterOrDigit);

    /// <summary>"8.0.4" of "8.0.4", "8.0.4-ent".</summary>
    public static string VersionText(string version)
    {
        var end = version.IndexOfAny(['-', '+', ' ']);
        return end > 0 ? version[..end] : version;
    }

    /// <summary>The script's text, for a test: what <see cref="Shell"/> runs.</summary>
    internal static string Script(IReadOnlyList<string> command) => command.Count > 0 ? command[^1] : "";

    /// <summary>The GB_DBS value for <see cref="Sizes"/>: a JSON array of the names.</summary>
    public static string NamesJson(IEnumerable<string> names) => JsonSerializer.Serialize(names.ToArray());

    /// <summary>A config's bytes, for a stream.</summary>
    internal static byte[] Bytes(string config) => Encoding.UTF8.GetBytes(config);
}
