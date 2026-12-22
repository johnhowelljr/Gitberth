using System.Globalization;
using System.Text.RegularExpressions;

namespace Gitberth.Databases;

/// <summary>A mongodb:// or mongodb+srv:// URL's parts: its hosts (one or more, each with its port when it names one), and the rest as written.</summary>
public sealed record MongoUrl(string Scheme, string? User, string? Password, IReadOnlyList<(string Host, int? Port)> Hosts, string? Database, string Rest)
{
    /// <summary>Whether it's a mongodb+srv:// URL: its one host is a name whose SRV and TXT records give the servers and options.</summary>
    public bool Srv => Scheme.Equals("mongodb+srv", StringComparison.OrdinalIgnoreCase);

    /// <summary>Its first host.</summary>
    public string Host => Hosts[0].Host;
}

/// <summary>The MongoDB Import data copies from: its whole connection string (memory only), and what's said of it.</summary>
/// <param name="Uri">The connection string as given: the tool reads it from its config, never from a command line.</param>
/// <param name="Database">The database to copy: the one the connection string names, else "" until the source says the one it has.</param>
public sealed record MongoSource(string Uri, string Host, string Database, bool Srv, string? User, string? Password)
{
    /// <summary>cluster0.example.net/shop: never the user or the password.</summary>
    public override string ToString() => Database.Length == 0 ? Host : $"{Host}/{Database}";
}

public static partial class DatabaseUrls
{
    /// <summary>
    /// mongodb://user:password@host:27017/database?authSource=database, each part escaped: the user is kept in its own database,
    /// which is what MongoDB's drivers, Mongoose and Prisma read.
    /// </summary>
    public static string Mongo(string user, string password, string host, int port, string database) =>
        $"mongodb://{Esc(user)}:{Esc(password)}@{UrlHost(host)}:{port.ToString(CultureInfo.InvariantCulture)}/{Esc(database)}?authSource={Esc(database)}";

    /// <summary>A mongodb:// or mongodb+srv:// URL's parts; null for anything else.</summary>
    public static MongoUrl? ParseMongo(string? value)
    {
        if (value is null || MongoPattern().Match(value.Trim()) is not { Success: true } m) return null;
        var hosts = new List<(string, int?)>();
        foreach (var part in m.Groups["hosts"].Value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (part.Length == 0) return null;
            string host = part;
            int? port = null;
            var colon = part.StartsWith('[') ? part.IndexOf("]:", StringComparison.Ordinal) + 1 : part.LastIndexOf(':');
            if (colon > 0)
            {
                if (!int.TryParse(part[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is 0 or > 65535) return null;
                host = part[..colon];
                port = p;
            }
            host = host.Trim('[', ']');
            if (host.Length == 0) return null;
            hosts.Add((host, port));
        }
        if (hosts.Count == 0) return null;
        string? Part(string name) => m.Groups[name].Success ? Unesc(m.Groups[name].Value) : null;
        var database = Part("db");
        return new MongoUrl(m.Groups["scheme"].Value, Part("user") is { Length: > 0 } user ? user : null, Part("pass"), hosts, database is { Length: > 0 } ? database : null,
            m.Groups["rest"].Value);
    }

    /// <summary>What Import data says when the connection string isn't a MongoDB one.</summary>
    public const string NotMongo = "That isn't a MongoDB connection string: it starts with mongodb:// (or mongodb+srv://).";

    /// <summary>
    /// The MongoDB a connection string names, for Import data, or why it can't be used, said so its owner can fix it: a
    /// mongodb:// or mongodb+srv:// URL with a user, and the database to copy after the host (one that names none, as Atlas's
    /// and Railway's often don't, copies the one database its user has there); an @, : or / in its user or password is
    /// written %40, %3A, %2F. Its options are kept as they are (TLS, authSource,
    /// replicaSet…): the copy connects as the app's driver would. The text is never part of what it says.
    /// </summary>
    public static (MongoSource? Source, string? Refusal) ReadMongoSource(string? text)
    {
        var value = text?.Trim() ?? "";
        if (value.Length == 0) return (null, "Paste the connection string of the database to copy from: mongodb://user:password@host:27017/database.");
        if (ParseMongo(value) is not { } url)
            return value.Contains("://", StringComparison.Ordinal) && !value.StartsWith("mongodb", StringComparison.OrdinalIgnoreCase)
                ? (null, NotMongo)
                : (null, "That connection string can't be read. It's mongodb://user:password@host:27017/database (or mongodb+srv://), with an @, : or / in the user or password written as %40, %3A or %2F.");
        if (url.Hosts.Any(h => h.Host.Contains('@'))) return (null, "It has more than one @: write an @ in the user or password as %40.");
        if (url.User is null) return (null, "It names no user: mongodb://user:password@host:27017/database.");
        if (url.Srv && url.Hosts.Count > 1) return (null, "A mongodb+srv:// connection string names one host (its SRV record gives the servers).");
        if (url.Srv && url.Hosts[0].Port is not null) return (null, "A mongodb+srv:// connection string names no port (its SRV record gives them).");
        if (url.Database is { } named && (MongoScripts.SystemDatabases.Contains(named) || named.IndexOfAny(['/', '\\', '.', ' ', '"', '$']) >= 0))
            return (null, $"{named} isn't a database to copy: name the app's own after the host, as in mongodb+srv://user:password@cluster0.example.net/shop.");
        return (new MongoSource(value, url.Host, url.Database ?? "", url.Srv, url.User, url.Password), null);
    }

    /// <summary>
    /// A MongoDB URL's options a server on Gitberth's own network refuses or has no use for: TLS (tls, ssl and their
    /// certificates: it has none), SRV's (srvServiceName, srvMaxHosts), a replica set's name, and where and as whom to sign in
    /// (authSource, authMechanism: the new database's own now). A move drops them.
    /// </summary>
    public static bool IsMongoDroppedOption(string key)
    {
        var k = key.ToLowerInvariant();
        return k.StartsWith("tls", StringComparison.Ordinal) || k.StartsWith("ssl", StringComparison.Ordinal) || k.StartsWith("srv", StringComparison.Ordinal)
               || k is "replicaset" or "authsource" or "authmechanism" or "authmechanismproperties" or "loadbalanced" or "directconnection";
    }

    [GeneratedRegex(@"^(?<scheme>mongodb(?:\+srv)?)://(?:(?<user>[^:@/?#]*)(?::(?<pass>[^@/?#]*))?@)?(?<hosts>[^/?#@]+)(?:/(?<db>[^?#]*))?(?<rest>[?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex MongoPattern();
}
