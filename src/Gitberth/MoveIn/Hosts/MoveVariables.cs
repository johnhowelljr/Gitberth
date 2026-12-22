using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Security;

namespace Gitberth.MoveIn.Hosts;

/// <summary>What every host's variables share: how one comes over, and which ones are a database's address.</summary>
public static class MoveVariables
{
    /// <summary>
    /// A variable as it comes over: Secret when the host says so, when its value can't be read, or when its name or value
    /// looks it (<see cref="Masking.IsSecret"/>); BuildTime when the host says the build uses it (<paramref name="buildTime"/>:
    /// a site's variables on Netlify) or its name says the build bakes it in (NEXT_PUBLIC_…, VITE_…).
    /// </summary>
    public static MoveVariable Make(string key, string? value, EnvScope scope = EnvScope.All, bool secret = false, bool unreadable = false,
        string? pointsAt = null, string? note = null, bool buildTime = false, string environment = "") => new()
    {
        Key = key,
        Value = unreadable ? null : value,
        Scope = scope,
        Environment = scope == EnvScope.Environment ? environment : "",
        Secret = secret || unreadable || Masking.IsSecret(key, value ?? ""),
        BuildTime = buildTime || EnvRules.IsBuildTimePrefix(key),
        Unreadable = unreadable,
        PointsAt = pointsAt,
        Note = note,
    };

    /// <summary>
    /// The host hands every variable to the build as well as to the running app: Vercel, Heroku, Render and Railway do (a
    /// Next.js page made at build time reads DATABASE_URL in `next build`). Fly.io's secrets reach only the machines (its
    /// builds get [build.args]), and Netlify says per variable whether builds get it: theirs keep what the host said.
    /// </summary>
    public static bool BuildsWithEvery(HostKind host) => host is HostKind.Vercel or HostKind.Heroku or HostKind.Render or HostKind.Railway;

    /// <summary>
    /// Whether a variable from <paramref name="host"/> reaches the app's build here: as the host marked it, or every one of a
    /// host that builds with them all (<see cref="BuildsWithEvery"/>). Not NODE_ENV, which would leave out the
    /// devDependencies a build installs (Next.js and Vite set it for their builds themselves), nor a name no shell can read.
    /// </summary>
    public static bool AtBuild(HostKind host, MoveVariable v) =>
        v.BuildTime || BuildsWithEvery(host) && v.Key != "NODE_ENV" && IsShellName(v.Key);

    // A name a build step can read as a variable: letters, digits and underscores, not starting with a digit.
    private static bool IsShellName(string key) =>
        key.Length > 0 && (char.IsAsciiLetter(key[0]) || key[0] == '_') && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>
    /// The part of a Postgres address a well-known variable holds, by its name: the whole URL (DATABASE_URL,
    /// DATABASE_URL_UNPOOLED, POSTGRES_URL, POSTGRES_URL_NON_POOLING, POSTGRES_PRISMA_URL, POSTGRES_URL_NO_SSL, and Netlify DB's
    /// NETLIFY_DATABASE_URL and NETLIFY_DATABASE_URL_UNPOOLED) or one piece (POSTGRES_HOST and PGHOST, PGHOST_UNPOOLED, PGPORT,
    /// POSTGRES_USER and PGUSER, POSTGRES_PASSWORD and PGPASSWORD, POSTGRES_DATABASE and PGDATABASE). Null for any other name.
    /// </summary>
    public static DatastorePart? PostgresPart(string key) => key switch
    {
        "DATABASE_URL" or "DATABASE_URL_UNPOOLED" or "POSTGRES_URL" or "POSTGRES_URL_NON_POOLING" or "POSTGRES_PRISMA_URL" or "POSTGRES_URL_NO_SSL"
            or "NETLIFY_DATABASE_URL" or "NETLIFY_DATABASE_URL_UNPOOLED" => DatastorePart.Url,
        "POSTGRES_HOST" or "PGHOST" or "PGHOST_UNPOOLED" => DatastorePart.Host,
        "POSTGRES_PORT" or "PGPORT" => DatastorePart.Port,
        "POSTGRES_USER" or "PGUSER" => DatastorePart.User,
        "POSTGRES_PASSWORD" or "PGPASSWORD" => DatastorePart.Password,
        "POSTGRES_DATABASE" or "PGDATABASE" => DatastorePart.Database,
        _ => null,
    };

    /// <summary>A connection string straight to the database, not through a pooler: the one a copy of the data reads from.</summary>
    public static bool IsDirectPostgresUrl(string key) => key is "DATABASE_URL_UNPOOLED" or "POSTGRES_URL_NON_POOLING" or "NETLIFY_DATABASE_URL_UNPOOLED";

    /// <summary>The kind of database a connection string is for, by its scheme (postgres://, mysql://, mongodb+srv://, rediss://…); null for anything else.</summary>
    public static DatastoreKind? KindOfUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        static bool Is(string v, string scheme) => v.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase);
        if (Is(v, "postgres") || Is(v, "postgresql")) return DatastoreKind.Postgres;
        if (Is(v, "mysql") || Is(v, "mysql2") || Is(v, "mariadb")) return DatastoreKind.MySql;
        if (Is(v, "mongodb") || Is(v, "mongodb+srv")) return DatastoreKind.Mongo;
        if (Is(v, "redis") || Is(v, "rediss")) return DatastoreKind.Redis;
        return null;
    }

    /// <summary>
    /// The databases a project's variables name by their connection strings alone (mysql://, mongodb+srv://…): one MySQL and
    /// one MongoDB at most, each used by those variables, each copied here from that address (Suggested Copy).
    /// </summary>
    public static List<MoveDatastore> Kept(IEnumerable<(string ServiceKey, string Key, string? Value)> vars, List<MoveNote> notes)
    {
        var all = vars.ToList();
        var stores = new List<MoveDatastore>();
        foreach (var kind in new[] { DatastoreKind.MySql, DatastoreKind.Mongo })
        {
            var users = all.Where(v => KindOfUrl(v.Value) == kind).ToList();
            if (users.Count == 0) continue;
            var label = kind == DatastoreKind.MySql ? "MySQL" : "MongoDB";
            var keys = users.Select(u => u.Key).Distinct().ToList();
            if (kind is DatastoreKind.MySql or DatastoreKind.Mongo)
            {
                var copied = new MoveDatastore
                {
                    Key = kind == DatastoreKind.MySql ? "mysql" : "mongo", Kind = kind, Name = DatabaseName(users[0].Value) ?? label, Url = users[0].Value!.Trim(), Suggested = DataChoice.Copy,
                };
                copied.UsedBy.AddRange(users.Select(u => new DatastoreUse(u.ServiceKey, u.Key)).Distinct());
                stores.Add(copied);
                continue;
            }
            var store = new MoveDatastore
            {
                Key = kind == DatastoreKind.MySql ? "mysql" : "mongo",
                Kind = kind,
                Name = DatabaseName(users[0].Value) ?? label,
                Unreachable = $"Gitberth doesn't make {label} databases yet: it stays where it is, and {string.Join(", ", keys)} keep{(keys.Count == 1 ? "s" : "")} pointing at it.",
                Suggested = DataChoice.Keep,
            };
            store.UsedBy.AddRange(users.Select(u => new DatastoreUse(u.ServiceKey, u.Key)).Distinct());
            stores.Add(store);
            notes.Add(new MoveNote(NoteKind.Info, $"The {label} database stays where it is: Gitberth doesn't make {label} databases yet."));
        }
        return stores;
    }

    /// <summary>
    /// The connection string with sslmode=require added, unless it says its own sslmode: for a database that takes only TLS
    /// connections from outside (Heroku Postgres, whose DATABASE_URL says nothing of it).
    /// </summary>
    public static string RequireSsl(string url) =>
        url.Contains("sslmode=", StringComparison.OrdinalIgnoreCase) ? url : url + (url.Contains('?') ? "&" : "?") + "sslmode=require";

    /// <summary>
    /// The host a value names, lower case: a URL's (http://shop-api:10000/v1 → shop-api), a host and port's
    /// (shop-api:10000), or the value itself when it's a bare host name (shop-api, api.railway.internal); null for anything
    /// else (a sentence, a path, a number). What a host's private names are matched against.
    /// </summary>
    public static string? HostIn(string? value)
    {
        var v = (value ?? "").Trim();
        if (v.Length == 0 || v.Length > 2048) return null;
        if (v.Contains("://", StringComparison.Ordinal))
            return Uri.TryCreate(v, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host.ToLowerInvariant() : null;
        var colon = v.LastIndexOf(':');
        var host = colon < 0 ? v : v[..colon];
        if (colon >= 0 && (colon == v.Length - 1 || !v[(colon + 1)..].All(char.IsAsciiDigit))) return null;
        if (host.Length is 0 or > 253 || !char.IsAsciiLetterOrDigit(host[0]) || !char.IsAsciiLetterOrDigit(host[^1])) return null;
        if (!host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.')) return null;
        // A number alone (8080, 1.5) is no host.
        return host.Any(char.IsAsciiLetter) ? host.ToLowerInvariant() : null;
    }

    /// <summary>The database a connection string names (its path: neondb in postgres://…/neondb?sslmode=require); null when it names none.</summary>
    public static string? DatabaseName(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.AbsolutePath.Trim('/') is { Length: > 0 } name && !name.Contains('/')
            ? Uri.UnescapeDataString(name)
            : null;

    /// <summary>
    /// A pooled Neon connection string made direct: Neon's pooler is the endpoint's host with -pooler in its first label
    /// (ep-cool-name-123456-pooler.us-east-2.aws.neon.tech), and the endpoint itself is the same host without it. Any other
    /// URL comes back as it is.
    /// </summary>
    public static string Unpooled(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.Host.EndsWith(".neon.tech", StringComparison.OrdinalIgnoreCase)) return url;
        var dot = uri.Host.IndexOf('.');
        var first = uri.Host[..dot];
        if (!first.EndsWith("-pooler", StringComparison.OrdinalIgnoreCase)) return url;
        var direct = first[..^"-pooler".Length] + uri.Host[dot..];
        var at = url.IndexOf(uri.Host, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? url : url[..at] + direct + url[(at + uri.Host.Length)..];
    }
}
