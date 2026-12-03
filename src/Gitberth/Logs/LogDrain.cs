using System.Text.Json.Serialization;

namespace Gitberth.Logs;

/// <summary>Where a copy of the logs goes. Saved by name: only ever appended.</summary>
public enum DrainKind { Loki, Syslog, Http }

/// <summary>How syslog messages travel: UDP (one message a datagram), TCP or TLS (each message's length first, RFC 6587).</summary>
public enum SyslogTransport { Udp, Tcp, Tls }

/// <summary>How Gitberth signs in to Loki: not at all, with a user name and password, or with a bearer token.</summary>
public enum DrainAuth { None, Basic, Bearer }

/// <summary>An app a destination covers: its name, and the keys its lines are kept under (<see cref="LogSources.KeysFor"/>).</summary>
public sealed record DrainApp(string Title, IReadOnlyList<string> Keys);

/// <summary>
/// One place Gitberth sends a copy of the logs it keeps (Settings › Logs › Send logs to): Grafana Loki's push API, a syslog
/// server, or any URL that takes JSON. It covers every app, or the ones chosen. Saved encrypted, with the other
/// destinations, as one setting: passwords and tokens are in it.
/// </summary>
public sealed record LogDrain
{
    public string Id { get; init; } = NewId();
    public DrainKind Kind { get; init; }

    /// <summary>What the list calls it; the kind's name when empty.</summary>
    public string Name { get; init; } = "";

    /// <summary>Loki's push URL (http://loki:3100/loki/api/v1/push), or the URL JSON is posted to.</summary>
    public string Url { get; init; } = "";

    /// <summary>The syslog server's name or address.</summary>
    public string Host { get; init; } = "";

    public int Port { get; init; } = 514;
    public SyslogTransport Transport { get; init; } = SyslogTransport.Udp;
    public DrainAuth Auth { get; init; } = DrainAuth.None;
    public string? User { get; init; }
    public string? Password { get; init; }

    /// <summary>Loki's or a URL's bearer token, sent as Authorization: Bearer.</summary>
    public string? Token { get; init; }

    /// <summary>Every app's lines (and every container's but Gitberth's own); otherwise only <see cref="Apps"/>'.</summary>
    public bool AllApps { get; init; } = true;

    public IReadOnlyList<DrainApp> Apps { get; init; } = [];

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    [JsonIgnore]
    public string Title => Name.Trim() is { Length: > 0 } name ? name : DrainText.KindName(Kind);

    /// <summary>Whether it takes the lines of a source (<see cref="LogSource.Key"/>).</summary>
    public bool Covers(string key) => AllApps || Apps.Any(a => LogSources.Covers(a.Keys, key));

    /// <summary>
    /// Whether it takes a source's lines: every app's leaves out Gitberth's own container, whose lines may one day carry what
    /// shouldn't leave this host; chosen apps take Gitberth's when it's one of them.
    /// </summary>
    public bool Covers(LogSource source) => AllApps ? !source.Own : Apps.Any(a => LogSources.Covers(a.Keys, source.Key));
}

/// <summary>Names, checks and what's safe to show of a destination, as Settings shows them.</summary>
public static class DrainText
{
    public const string LokiPath = "/loki/api/v1/push";

    public static string KindName(DrainKind kind) => kind switch
    {
        DrainKind.Loki => "Loki",
        DrainKind.Syslog => "Syslog",
        _ => "HTTP",
    };

    public static string TransportName(SyslogTransport t) => t switch
    {
        SyslogTransport.Tcp => "TCP",
        SyslogTransport.Tls => "TLS",
        _ => "UDP",
    };

    /// <summary>Where it sends, safe to show: the URL's scheme, host and path (never a token), or the syslog server.</summary>
    public static string Target(LogDrain d) => d.Kind switch
    {
        DrainKind.Syslog => $"{d.Host}:{d.Port} over {TransportName(d.Transport)}",
        _ when Uri.TryCreate(d.Url, UriKind.Absolute, out var u) => $"{u.Scheme}://{u.Host}{(u.IsDefaultPort ? "" : $":{u.Port}")}{u.AbsolutePath}",
        _ => "",
    };

    /// <summary>The apps it covers, in a few words: "Every app", "web and api", "web, api and 3 more".</summary>
    public static string Covered(LogDrain d)
    {
        if (d.AllApps) return "Every app";
        var names = d.Apps.Select(a => a.Title).ToList();
        return names.Count switch
        {
            0 => "No app",
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            3 => $"{names[0]}, {names[1]} and {names[2]}",
            _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
        };
    }

    /// <summary>The destination as it's kept: trimmed, with the fields its kind doesn't use left out.</summary>
    public static LogDrain Clean(LogDrain d)
    {
        static string? T(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        var id = string.IsNullOrWhiteSpace(d.Id) ? LogDrain.NewId() : d.Id;
        var apps = d.AllApps ? [] : d.Apps.Where(a => a.Keys.Count > 0).ToList();
        return d.Kind switch
        {
            DrainKind.Syslog => new LogDrain
            {
                Id = id, Kind = d.Kind, Name = d.Name.Trim(), Host = d.Host.Trim(), Port = d.Port, Transport = d.Transport, AllApps = d.AllApps, Apps = apps,
            },
            DrainKind.Loki => new LogDrain
            {
                Id = id, Kind = d.Kind, Name = d.Name.Trim(), Url = LokiUrl(d.Url.Trim()), Auth = d.Auth,
                User = d.Auth == DrainAuth.Basic ? T(d.User) : null,
                Password = d.Auth == DrainAuth.Basic && !string.IsNullOrEmpty(d.Password) ? d.Password : null,
                Token = d.Auth == DrainAuth.Bearer ? T(d.Token) : null,
                AllApps = d.AllApps, Apps = apps,
            },
            _ => new LogDrain
            {
                Id = id, Kind = d.Kind, Name = d.Name.Trim(), Url = d.Url.Trim(), Auth = T(d.Token) is null ? DrainAuth.None : DrainAuth.Bearer,
                Token = T(d.Token), AllApps = d.AllApps, Apps = apps,
            },
        };
    }

    /// <summary>Loki's address as typed, with its push API's path added when only the server was given.</summary>
    public static string LokiUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.AbsolutePath is "" or "/" ? url.TrimEnd('/') + LokiPath : url;

    /// <summary>
    /// Whether an edit keeps the saved URL (an empty field keeps it). Only then does a password or token left empty keep the
    /// saved one, so a mistyped new URL never gets it.
    /// </summary>
    public static bool SameUrl(LogDrain saved, DrainKind kind, string typed) =>
        typed.Trim().Length == 0 || string.Equals(kind == DrainKind.Loki ? LokiUrl(typed.Trim()) : typed.Trim(), saved.Url, StringComparison.Ordinal);

    /// <summary>What's wrong with a destination as it would be saved, or null when it can be used.</summary>
    public static string? Problem(LogDrain d)
    {
        if (d.Name.Length > 60) return "Keep the name to 60 characters.";
        if (!d.AllApps && d.Apps.Count == 0) return "Choose at least one app, or send every app's logs.";
        switch (d.Kind)
        {
            case DrainKind.Syslog:
                if (string.IsNullOrWhiteSpace(d.Host)) return "Enter the syslog server's name or address, like logs.example.com or 192.168.1.20.";
                if (d.Host.Contains("://", StringComparison.Ordinal) || d.Host.Trim().Contains(' ') || d.Host.Contains('/'))
                    return "Enter only the server's name or address, without udp:// or a path.";
                if (d.Port is < 1 or > 65535) return "The port is a number from 1 to 65535.";
                return null;
            case DrainKind.Loki:
                if (UrlProblem(d.Url, "Loki's push URL, like http://loki:3100/loki/api/v1/push") is { } bad) return bad;
                if (d.Auth == DrainAuth.Basic && (string.IsNullOrWhiteSpace(d.User) || string.IsNullOrEmpty(d.Password)))
                    return "Enter the user name and the password, or choose no sign-in.";
                if (d.Auth == DrainAuth.Bearer && string.IsNullOrWhiteSpace(d.Token)) return "Enter the token, or choose no sign-in.";
                return null;
            default:
                return UrlProblem(d.Url, "the URL to send the lines to");
        }
    }

    private static string? UrlProblem(string? url, string what)
    {
        if (string.IsNullOrWhiteSpace(url)) return $"Enter {what}.";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0)
            return $"Enter {what}, starting with http:// or https://.";
        if (u.UserInfo.Length > 0) return "Leave the user name and password out of the URL: Gitberth has fields for them.";
        return null;
    }
}
