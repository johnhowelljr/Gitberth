using Gitberth.Databases;

namespace Gitberth.MoveIn;

/// <summary>
/// The connection strings of a database moved here, for the variables that held the old one's: the new database's address,
/// with what the old URL asked of its connection kept where a Postgres here takes it. Pure.
/// </summary>
public static class MovedUrls
{
    /// <summary>
    /// What a Postgres here can't take from an old URL's query: TLS (Gitberth's network has none, and its servers take plain
    /// connections), where and as whom to connect (they're the new database's now: a hostaddr, a user or password in the query
    /// would reach past it), and what only the old host's proxy reads (Supabase's supa=). Neon's endpoint in options= goes
    /// too (<see cref="PostgresQuery"/>). Anything else worked with the app's client before and stays: connect_timeout,
    /// application_name, Prisma's schema, pgbouncer and connection_limit.
    /// </summary>
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "sslmode", "ssl", "sslrootcert", "sslcert", "sslkey", "sslpassword", "sslcrl", "sslcrldir", "sslsni", "sslcompression", "sslnegotiation",
        "ssl_min_protocol_version", "ssl_max_protocol_version", "requiressl", "sslaccept", "sslidentity", "channel_binding", "gssencmode", "gssdelegation",
        "krbsrvname", "gsslib", "require_auth", "requirepeer",
        "host", "hostaddr", "port", "dbname", "user", "password", "passfile", "service", "servicefile", "target_session_attrs", "load_balance_hosts",
        "supa",
    };

    /// <summary>What a Postgres here needs of its connection: no TLS on Gitberth's network, whatever the app's client would ask by default.</summary>
    public const string NoTls = "sslmode=disable";

    /// <summary>
    /// The query a variable that held the old database's URL gets with the new one's (without its ?): the old query's own
    /// parameters as they were written, less those a Postgres here can't take (<see cref="Dropped"/>; Neon's
    /// options=endpoint%3D…, keeping any other option there), then sslmode=disable. A value that isn't a postgres:// URL has
    /// none to keep.
    /// </summary>
    public static string PostgresQuery(string? old)
    {
        var kept = new List<string>();
        foreach (var (raw, key, value) in Pairs(DatabaseUrls.ParsePostgres(old)?.Rest))
        {
            if (key.Length == 0 || Dropped.Contains(key)) continue;
            if (key.Equals("options", StringComparison.OrdinalIgnoreCase))
            {
                // Neon reads the endpoint (or project) from options when a client can't send it by SNI: not a Postgres option.
                var options = value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Where(o => !o.StartsWith("endpoint=", StringComparison.OrdinalIgnoreCase) && !o.StartsWith("project=", StringComparison.OrdinalIgnoreCase)).ToList();
                if (options.Count == 0) continue;
                if (options.Count < value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length)
                {
                    kept.Add("options=" + Uri.EscapeDataString(string.Join(' ', options)));
                    continue;
                }
            }
            kept.Add(raw);
        }
        kept.Add(NoTls);
        return string.Join('&', kept);
    }

    /// <summary>
    /// The new database's URL for a variable that held a whole URL of the old one (<paramref name="old"/>, when it was
    /// readable): its scheme, role, password, host, port and database, and the old one's query fixed for a server here
    /// (<see cref="PostgresQuery"/>). Pooled or direct before, it's the same database now: there's no pooler here.
    /// </summary>
    public static string Postgres(string fresh, string? old) => WithoutQuery(fresh) + "?" + PostgresQuery(old);

    /// <summary>
    /// A Redis's new URL for a variable that held the old one's: redis://, as Gitberth's network has no TLS, and none of the
    /// old one's query (a TLS setting, Railway's family=6 for its IPv6-only network).
    /// </summary>
    public static string Redis(string fresh) => WithoutQuery(fresh);

    /// <summary>
    /// A MySQL's new URL for a variable that held a whole URL of the old one: the new database's mysql:// URL, with the old
    /// query's own parameters kept (connection_limit, pool_timeout, charset…) less those a MySQL here can't take: TLS
    /// (ssl-mode, sslaccept, ssl={…}: its certificate is one no client can check) and where and as whom to connect. A value
    /// that isn't a mysql:// URL has none to keep.
    /// </summary>
    public static string MySql(string fresh, string? old)
    {
        var kept = Pairs(DatabaseUrls.ParseMySql(old)?.Rest)
            .Where(p => p.Key.Length > 0 && !DatabaseUrls.IsMySqlTlsOption(p.Key) && !MySqlDropped.Contains(p.Key))
            .Select(p => p.Raw).ToList();
        return WithoutQuery(fresh) + (kept.Count == 0 ? "" : "?" + string.Join('&', kept));
    }

    /// <summary>
    /// A MongoDB's new URL for a variable that held a whole URL of the old one: the new database's mongodb:// URL (its
    /// authSource its own database), with the old query's own options kept (retryWrites, w, appName, maxPoolSize…) less those
    /// a server here refuses or has no use for (<see cref="DatabaseUrls.IsMongoDroppedOption"/>: TLS, SRV's, a replica set,
    /// where to sign in). A value that isn't a MongoDB URL has none to keep.
    /// </summary>
    public static string Mongo(string fresh, string? old)
    {
        var kept = Pairs(DatabaseUrls.ParseMongo(old)?.Rest)
            .Where(p => p.Key.Length > 0 && !DatabaseUrls.IsMongoDroppedOption(p.Key))
            .Select(p => p.Raw).ToList();
        if (kept.Count == 0) return fresh;
        return fresh + (fresh.Contains('?', StringComparison.Ordinal) ? "&" : "?") + string.Join('&', kept);
    }

    // Where and as whom a MySQL URL's query could connect: the new database's own now.
    private static readonly HashSet<string> MySqlDropped = new(StringComparer.OrdinalIgnoreCase) { "host", "port", "user", "password", "database", "socket", "socketPath" };

    /// <summary>The URL without its query or fragment.</summary>
    public static string WithoutQuery(string url)
    {
        var at = url.IndexOfAny(['?', '#']);
        return at < 0 ? url : url[..at];
    }

    // A query's parameters as written (?a=b&c=d, before any #), each with its unescaped key and value.
    private static IEnumerable<(string Raw, string Key, string Value)> Pairs(string? rest)
    {
        if (rest is null || !rest.StartsWith('?')) yield break;
        var query = rest[1..];
        var hash = query.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0) query = query[..hash];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var key = Unescape(equals < 0 ? pair : pair[..equals]).Trim();
            yield return (pair, key, equals < 0 ? "" : Unescape(pair[(equals + 1)..]));
        }
    }

    private static string Unescape(string text) => Uri.UnescapeDataString(text.Replace('+', ' '));
}
