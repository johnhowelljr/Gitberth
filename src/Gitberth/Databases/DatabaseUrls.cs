using System.Globalization;
using System.Text.RegularExpressions;

namespace Gitberth.Databases;

/// <summary>A postgres:// (or postgresql://) URL's parts, unescaped, with what follows its path (?sslmode=…) as it was written.</summary>
/// <param name="Port">Null when it names none (5432 then).</param>
/// <param name="Rest">Its query and fragment as written, "" for none: a preview's URL keeps them.</param>
public sealed record PostgresUrl(string Scheme, string? User, string? Password, string Host, int? Port, string? Database, string Rest);

/// <summary>
/// The Postgres that Import data copies from, read from its connection string (<see cref="DatabaseUrls.ReadImportSource"/>):
/// each part unescaped, as libpq takes them one by one from the environment of the command that reads it. It's kept in
/// memory only, and its text form never holds the user or the password.
/// </summary>
/// <param name="Password">"" for none.</param>
/// <param name="Database">The URL's, else the user's name, as libpq takes it.</param>
/// <param name="SslMode">The URL's ?sslmode=, else require: the connection is encrypted unless the URL says otherwise.</param>
public sealed record ImportSource(string Host, int Port, string User, string Password, string Database, string SslMode)
{
    /// <summary>db.example.com:5432/shop: never the user or the password.</summary>
    public override string ToString() => $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}/{Database}";
}

/// <summary>Connection URLs: written for a database Gitberth made, read from one an app has, and rewritten for a preview. Pure.</summary>
public static partial class DatabaseUrls
{
    /// <summary>postgres://role:password@host:5432/database, each part escaped.</summary>
    public static string Postgres(string user, string password, string host, int port, string database) =>
        $"postgres://{Esc(user)}:{Esc(password)}@{UrlHost(host)}:{port.ToString(CultureInfo.InvariantCulture)}/{Esc(database)}";

    /// <summary>mysql://user:password@host:3306/database, each part escaped: what Prisma, Rails 7.2 and later, dj-database-url and the Node drivers read.</summary>
    public static string MySql(string user, string password, string host, int port, string database) =>
        $"mysql://{Esc(user)}:{Esc(password)}@{UrlHost(host)}:{port.ToString(CultureInfo.InvariantCulture)}/{Esc(database)}";

    /// <summary>A mysql://, mysql2:// or mariadb:// URL's parts; null for anything else.</summary>
    public static PostgresUrl? ParseMySql(string? value)
    {
        if (value is null || MySqlPattern().Match(value.Trim()) is not { Success: true } m) return null;
        var host = m.Groups["host"].Value;
        if (host.Length == 0) return null;
        int? port = m.Groups["port"].Success && int.TryParse(m.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;
        string? Part(string name) => m.Groups[name].Success ? Unesc(m.Groups[name].Value) : null;
        var database = Part("db");
        return new PostgresUrl(m.Groups["scheme"].Value, Part("user") is { Length: > 0 } user ? user : null, Part("pass"), host.Trim('[', ']'), port,
            database is { Length: > 0 } ? database : null, m.Groups["rest"].Value);
    }

    /// <summary>What Import data says when the connection string isn't a MySQL one.</summary>
    public const string NotMySql = "That isn't a MySQL connection string: it starts with mysql:// (or mariadb://).";

    /// <summary>
    /// The MySQL or MariaDB a connection string names, for Import data, or why it can't be used, said so its owner can fix it:
    /// a mysql://, mysql2:// or mariadb:// URL with a host, a user and a database; an @, : or / in its user or password is
    /// written %40, %3A, %2F; its port is 3306 unless it names one. TLS is on unless its options turn it off (ssl-mode=DISABLED,
    /// sslmode=disable, ssl=false or 0). The text is never part of what it says.
    /// </summary>
    public static (MySqlSource? Source, string? Refusal) ReadMySqlSource(string? text)
    {
        var value = text?.Trim() ?? "";
        if (value.Length == 0) return (null, "Paste the connection string of the database to copy from: mysql://user:password@host:3306/database.");
        if (ParseMySql(value) is not { } url)
            return value.Contains("://", StringComparison.Ordinal) && !value.StartsWith("mysql", StringComparison.OrdinalIgnoreCase) && !value.StartsWith("mariadb", StringComparison.OrdinalIgnoreCase)
                ? (null, NotMySql)
                : (null, "That connection string can't be read. It's mysql://user:password@host:3306/database, with an @, : or / in the user or password written as %40, %3A or %2F.");
        if (url.Host.Contains('@')) return (null, "It has more than one @: write an @ in the user or password as %40.");
        if (url.User is not { } user) return (null, "It names no user: mysql://user:password@host:3306/database.");
        if (url.Database is not { } database) return (null, "It names no database: mysql://user:password@host:3306/database.");
        if (url.Port is 0 or > 65535) return (null, $"{url.Port} isn't a port: it's from 1 to 65535.");
        var tls = true;
        foreach (var (key, given) in Query(url.Rest))
        {
            var k = key.ToLowerInvariant().Replace("_", "-", StringComparison.Ordinal);
            var v = given.Trim().ToLowerInvariant();
            if (k is "ssl-mode" or "sslmode" && v is "disabled" or "disable") tls = false;
            if (k is "ssl" or "tls" or "usessl" && v is "false" or "0") tls = false;
        }
        return (new MySqlSource(url.Host, url.Port ?? MySqlSql.Port, user, url.Password ?? "", database, tls), null);
    }

    /// <summary>
    /// A MySQL URL's options that ask for TLS (ssl-mode, sslmode, sslaccept, ssl, tls, ssl-ca and the like): a server on
    /// Gitberth's own network has a certificate no client can check, so a move drops them.
    /// </summary>
    public static bool IsMySqlTlsOption(string key)
    {
        var k = key.ToLowerInvariant().Replace("_", "-", StringComparison.Ordinal);
        return k.StartsWith("ssl", StringComparison.Ordinal) || k is "tls" or "usessl" or "requiressl" or "verifyservercertificate" or "verify-server-cert" or "trustservercertificate";
    }

    /// <summary>redis://:password@host:6379 (Redis has no user of its own here: the default one, with the password).</summary>
    public static string Redis(string password, string host, int port) =>
        $"redis://:{Esc(password)}@{UrlHost(host)}:{port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>A postgres:// or postgresql:// URL's parts; null for anything else (a libpq key=value string, a .NET connection string).</summary>
    public static PostgresUrl? ParsePostgres(string? value)
    {
        if (value is null || PostgresPattern().Match(value.Trim()) is not { Success: true } m) return null;
        var host = m.Groups["host"].Value;
        if (host.Length == 0) return null;
        int? port = m.Groups["port"].Success && int.TryParse(m.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;
        string? Part(string name) => m.Groups[name].Success ? Unesc(m.Groups[name].Value) : null;
        var database = Part("db");
        return new PostgresUrl(m.Groups["scheme"].Value, Part("user") is { Length: > 0 } user ? user : null, Part("pass"), host.Trim('[', ']'), port,
            database is { Length: > 0 } ? database : null, m.Groups["rest"].Value);
    }

    /// <summary>The sslmode values libpq knows, from no encryption to a certificate checked against the host's name.</summary>
    public static readonly IReadOnlyList<string> SslModes = ["disable", "allow", "prefer", "require", "verify-ca", "verify-full"];

    /// <summary>What Import data says when the connection string isn't a Postgres one.</summary>
    public const string NotPostgres = "That isn't a Postgres connection string: it starts with postgres:// or postgresql://.";

    /// <summary>
    /// The Postgres a connection string names, for Import data, or why it can't be used, said so its owner can fix it: it's
    /// a postgres:// or postgresql:// URL with a host and a user; an @, : or / in its user or password is written %40, %3A,
    /// %2F; its port is 5432 unless it names one; its database is the user's name unless it names one (as libpq takes it);
    /// its ?sslmode= is one libpq knows, require when it names none. The text is never part of what it says.
    /// </summary>
    public static (ImportSource? Source, string? Refusal) ReadImportSource(string? text)
    {
        var value = text?.Trim() ?? "";
        if (value.Length == 0) return (null, "Paste the connection string of the database to copy from: postgres://user:password@host:5432/database.");
        if (!value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) && !value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            return (null, NotPostgres);
        if (ParsePostgres(value) is not { } url)
            return (null, "That connection string can't be read. It's postgres://user:password@host:5432/database, with an @, : or / in the user or password written as %40, %3A or %2F.");
        // libpq takes the first @ for the end of the user and password: one more is the password's own, unescaped.
        if (url.Host.Contains('@')) return (null, "It has more than one @: write an @ in the user or password as %40.");
        if (url.User is not { } user) return (null, "It names no user: postgres://user:password@host:5432/database.");
        if (url.Port is 0 or > 65535) return (null, $"{url.Port} isn't a port: it's from 1 to 65535.");
        var sslMode = "require";
        foreach (var (key, given) in Query(url.Rest))
        {
            if (key != "sslmode") continue;
            sslMode = given.ToLowerInvariant();
            if (!SslModes.Contains(sslMode))
                return (null, $"sslmode={given} isn't one Postgres knows: it's {string.Join(", ", SslModes.Take(SslModes.Count - 1))} or {SslModes[^1]}.");
        }
        return (new ImportSource(url.Host, url.Port ?? 5432, user, url.Password ?? "", url.Database ?? user, sslMode), null);
    }

    // A URL's query (?a=b&c=d, before any #fragment) as its keys and values, each unescaped.
    private static IEnumerable<(string Key, string Value)> Query(string rest)
    {
        if (!rest.StartsWith('?')) yield break;
        var query = rest[1..];
        var hash = query.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0) query = query[..hash];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            yield return equals < 0 ? (Unesc(pair), "") : (Unesc(pair[..equals]), Unesc(pair[(equals + 1)..]));
        }
    }

    /// <summary>
    /// A preview's URL from production's: the same scheme, host, port, query and fragment (?sslmode=disable&amp;schema=public
    /// stay), with the preview's own role, password and database in place of production's.
    /// </summary>
    public static string ForPreview(PostgresUrl production, string user, string password, string database) =>
        $"{production.Scheme}://{Esc(user)}:{Esc(password)}@{UrlHost(production.Host)}"
        + (production.Port is int port ? ":" + port.ToString(CultureInfo.InvariantCulture) : "")
        + "/" + Esc(database) + production.Rest;

    /// <summary>The URL with its password masked, for anything that's shown or logged.</summary>
    public static string Masked(string url) => PasswordPart().Replace(url, m => m.Groups[1].Value + ":" + Security.Masking.Mask + "@");

    /// <summary>The suffixes of a database variable's parts: V_HOST, V_PORT, V_NAME, V_USER, V_PASSWORD.</summary>
    public static readonly IReadOnlyList<string> PartSuffixes = ["_HOST", "_PORT", "_NAME", "_USER", "_PASSWORD"];

    /// <summary>
    /// The names a database variable's parts go by in a Compose app's .env: V_HOST, V_PORT, V_NAME, V_USER and V_PASSWORD for
    /// Postgres; V_HOST, V_PORT and V_PASSWORD for Redis, which has no database name or user of its own; none for file storage,
    /// whose variables are S3's already.
    /// </summary>
    public static IReadOnlyList<string> PartNames(string variable, Data.DatabaseKind kind) =>
        kind == Data.DatabaseKind.Storage ? []
        : PartSuffixes.Where(s => kind == Data.DatabaseKind.Postgres || s is "_HOST" or "_PORT" or "_PASSWORD").Select(s => variable + s).ToList();

    /// <summary>
    /// A database variable's connection string in parts, for an app that wants them one by one (DB_HOST, DB_PORT…) rather
    /// than as a URL: <paramref name="variable"/>_HOST, _PORT, _NAME and _USER (Postgres) and _PASSWORD, each unescaped. A
    /// postgres:// URL gives all five (its port 5432 when it names none); a redis:// one its host, port (6379) and
    /// password. Empty for anything else; a part the URL doesn't have isn't given.
    /// </summary>
    public static IReadOnlyList<(string Key, string Value)> Parts(string variable, string url)
    {
        var list = new List<(string, string)>();
        if (ParsePostgres(url) is { } pg)
        {
            list.Add((variable + "_HOST", pg.Host));
            list.Add((variable + "_PORT", (pg.Port ?? 5432).ToString(CultureInfo.InvariantCulture)));
            if (pg.Database is { } name) list.Add((variable + "_NAME", name));
            if (pg.User is { } user) list.Add((variable + "_USER", user));
            if (pg.Password is { Length: > 0 } password) list.Add((variable + "_PASSWORD", password));
            return list;
        }
        if (RedisPattern().Match(url.Trim()) is { Success: true } m && m.Groups["host"].Value.Length > 0)
        {
            list.Add((variable + "_HOST", m.Groups["host"].Value.Trim('[', ']')));
            list.Add((variable + "_PORT", m.Groups["port"].Success ? m.Groups["port"].Value : "6379"));
            if (m.Groups["pass"].Success && m.Groups["pass"].Value.Length > 0) list.Add((variable + "_PASSWORD", Unesc(m.Groups["pass"].Value)));
        }
        return list;
    }

    private static string Esc(string part) => Uri.EscapeDataString(part);

    // Uri.UnescapeDataString throws only for null (a Regex group's value never is): an escape it can't read (a lone %, %zz,
    // bytes that aren't UTF-8) is left as it is, which is what a password with such a part in it is taken as.
    private static string Unesc(string part) => Uri.UnescapeDataString(part);

    // An IPv6 address in a URL is bracketed.
    private static string UrlHost(string host) => host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    [GeneratedRegex(@"^(?<scheme>postgres(?:ql)?)://(?:(?<user>[^:@/?#]*)(?::(?<pass>[^@/?#]*))?@)?(?<host>\[[^\]]+\]|[^:/?#,]*)(?::(?<port>\d{1,5}))?(?:/(?<db>[^?#]*))?(?<rest>[?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex PostgresPattern();

    [GeneratedRegex(@"^(?<scheme>mysql2?|mariadb)://(?:(?<user>[^:@/?#]*)(?::(?<pass>[^@/?#]*))?@)?(?<host>\[[^\]]+\]|[^:/?#,]*)(?::(?<port>\d{1,5}))?(?:/(?<db>[^?#]*))?(?<rest>[?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex MySqlPattern();

    [GeneratedRegex(@"^([a-z][a-z0-9+.-]*://[^:@/?#]*):[^@/?#]*@", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordPart();

    [GeneratedRegex(@"^rediss?://(?:(?<user>[^:@/?#]*)(?::(?<pass>[^@/?#]*))?@)?(?<host>\[[^\]]+\]|[^:/?#,]*)(?::(?<port>\d{1,5}))?(?:/[^?#]*)?(?:[?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex RedisPattern();
}
