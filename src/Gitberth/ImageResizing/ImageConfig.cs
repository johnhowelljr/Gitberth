using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gitberth.ImageResizing;

/// <summary>One of remotePatterns: the absolute URLs /_vercel/image may fetch. Null parts aren't checked.</summary>
public sealed record RemotePattern(string? Protocol, string Hostname, string? Port, string? Pathname, string? Search);

/// <summary>One of localPatterns: the site's own paths /_vercel/image may resize. Null parts aren't checked.</summary>
public sealed record LocalPattern(string? Pathname, string? Search);

/// <summary>Why /_vercel/image won't answer with an image: the status and Vercel's (Next.js's) own words.</summary>
public sealed class ImageRefusal(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>What a request to /_vercel/image asks, once its checks passed.</summary>
/// <param name="Url">The url parameter as it came (decoded once): a path of the site's, or an absolute URL.</param>
/// <param name="Remote">The absolute URL, parsed; null for a path of the site's.</param>
/// <param name="Format">The format to answer with ("webp", "avif"), or null for the image's own.</param>
public sealed record ImageAsk(string Url, Uri? Remote, int Width, int Quality, string? Format);

/// <summary>
/// vercel.json's <c>images</c>, the way Vercel's Build Output API takes it, checked and in one shape: what
/// <c>/_vercel/image?url=…&amp;w=…&amp;q=…</c> may answer (<see cref="Check"/>). It travels with the app's routing (the site's
/// nginx, or the routes label the edge reads), and goes with each request to Gitberth's image front in a header
/// (<see cref="Header"/>), so the front keeps nothing of its own.
/// <list type="bullet">
/// <item><c>sizes</c>: the widths w may be (required); <c>qualities</c>: the q values it may be (unset: 1 to 100);</item>
/// <item><c>domains</c> and <c>remotePatterns</c>: the absolute URLs it may fetch; <c>localPatterns</c>: the site's own
/// paths (unset: every path, [] none). A hostname or pathname that starts with ^ is a regular expression (the Build
/// Output API's form), anything else a pattern as Next.js writes them: * one label or path segment, ** any number;</item>
/// <item><c>formats</c> (image/avif, image/webp): what it answers with when the browser's Accept names one;</item>
/// <item><c>minimumCacheTTL</c> (seconds, 60 unset), <c>dangerouslyAllowSVG</c>, <c>contentSecurityPolicy</c>,
/// <c>contentDispositionType</c> (inline or attachment; attachment unset, as Next.js).</item>
/// </list>
/// </summary>
public sealed partial class ImageConfig
{
    /// <summary>The most widths, qualities and patterns of each kind taken.</summary>
    public const int MaxEntries = 50;

    /// <summary>The widest w taken.</summary>
    public const int MaxWidth = 10000;

    /// <summary>How long an image is kept when vercel.json says nothing (Next.js's own default).</summary>
    public const int DefaultTtl = 60;

    /// <summary>The longest minimumCacheTTL taken: a year.</summary>
    public const int MaxTtl = 31_536_000;

    /// <summary>The Content-Security-Policy an image is served with when vercel.json gives none (Next.js's).</summary>
    public const string DefaultPolicy = "script-src 'none'; frame-src 'none'; sandbox;";

    /// <summary>The longest url parameter taken (Next.js's limit).</summary>
    public const int MaxUrl = 3072;

    /// <summary>The longest the checked JSON may be: it goes in a header with every request.</summary>
    public const int MaxJson = 8 * 1024;

    /// <summary>The quality a request without q gets (or the allowed one closest to it).</summary>
    public const int DefaultQuality = 75;

    /// <summary>The formats vercel.json may name, in its words.</summary>
    public static readonly IReadOnlyList<string> KnownFormats = ["image/avif", "image/webp"];

    public required IReadOnlyList<int> Sizes { get; init; }
    public IReadOnlyList<int>? Qualities { get; init; }
    public IReadOnlyList<string> Domains { get; init; } = [];
    public IReadOnlyList<RemotePattern> RemotePatterns { get; init; } = [];
    public IReadOnlyList<LocalPattern>? LocalPatterns { get; init; }
    public int MinimumCacheTtl { get; init; } = DefaultTtl;
    public IReadOnlyList<string> Formats { get; init; } = [];
    public bool DangerouslyAllowSvg { get; init; }
    /// <summary>contentSecurityPolicy: the policy the answers go out with; null for Vercel's default.</summary>
    public string? SecurityPolicy { get; init; }
    public string ContentDispositionType { get; init; } = "attachment";

    // The patterns, compiled once (a request's checks run them).
    private Regex[]? _remoteHosts, _remotePaths, _localPaths;

    /// <summary>What image resizing is, in a few words, for the deploy log: "image resizing at /_vercel/image (widths 640, 1080)".</summary>
    public string Summary => $"image resizing at /_vercel/image (widths {string.Join(", ", Sizes.Select(s => s.ToString(CultureInfo.InvariantCulture)))})";

    // ---- vercel.json's images, read ----

    /// <summary>
    /// vercel.json's images, checked: what can't be taken goes in <paramref name="skipped"/>, one line each, as the routing's
    /// do. Null when there's nothing to serve (no sizes Gitberth can use, or it isn't an object).
    /// </summary>
    public static ImageConfig? Parse(JsonElement images, List<string> skipped)
    {
        if (images.ValueKind == JsonValueKind.Null) return null;
        if (images.ValueKind != JsonValueKind.Object)
        {
            skipped.Add("Skipped: images: it isn't an object.");
            return null;
        }
        var sizes = Numbers(images, "sizes", 1, MaxWidth, skipped, "widths");
        if (sizes is not { Count: > 0 })
        {
            skipped.Add("Skipped: images: it has no sizes (the widths /_vercel/image may answer with), which Vercel requires.");
            return null;
        }
        var qualities = Numbers(images, "qualities", 1, 100, skipped, "qualities");
        var domains = new List<string>();
        foreach (var (item, n) in Items(images, "domains", skipped))
        {
            if (item.ValueKind == JsonValueKind.String && Host(item.GetString()) is { } host) domains.Add(host);
            else skipped.Add($"Skipped: images.domains #{n}: it isn't a host name.");
        }
        var remote = new List<RemotePattern>();
        foreach (var (item, n) in Items(images, "remotePatterns", skipped))
        {
            var what = $"images.remotePatterns #{n}";
            if (item.ValueKind != JsonValueKind.Object) { skipped.Add($"Skipped: {what}: it isn't an object."); continue; }
            var protocol = Text(item, "protocol");
            if (protocol is not null) protocol = protocol.TrimEnd(':').ToLowerInvariant();
            if (protocol is not (null or "http" or "https")) { skipped.Add($"Skipped: {what}: its protocol isn't http or https."); continue; }
            if (Text(item, "hostname") is not { Length: > 0 } hostname) { skipped.Add($"Skipped: {what}: it has no hostname, which Vercel requires."); continue; }
            var port = Text(item, "port") ?? (item.TryGetProperty("port", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetRawText() : null);
            var pattern = new RemotePattern(protocol, hostname, port, Text(item, "pathname"), Text(item, "search"));
            if (Compiles(pattern.Hostname, host: true, what, skipped) && (pattern.Pathname is null || Compiles(pattern.Pathname, host: false, what, skipped))) remote.Add(pattern);
        }
        List<LocalPattern>? local = null;
        if (images.TryGetProperty("localPatterns", out var localList) && localList.ValueKind != JsonValueKind.Null)
        {
            local = [];
            foreach (var (item, n) in Items(images, "localPatterns", skipped))
            {
                var what = $"images.localPatterns #{n}";
                if (item.ValueKind != JsonValueKind.Object) { skipped.Add($"Skipped: {what}: it isn't an object."); continue; }
                var pattern = new LocalPattern(Text(item, "pathname"), Text(item, "search"));
                if (pattern.Pathname is null || Compiles(pattern.Pathname, host: false, what, skipped)) local.Add(pattern);
            }
            // A list that wasn't one takes every path, as no list does.
            if (localList.ValueKind != JsonValueKind.Array) local = null;
        }
        var ttl = DefaultTtl;
        if (images.TryGetProperty("minimumCacheTTL", out var t) && t.ValueKind != JsonValueKind.Null)
        {
            if (t.ValueKind == JsonValueKind.Number && t.TryGetDouble(out var seconds) && seconds >= 0)
                ttl = (int)Math.Min(Math.Floor(seconds), MaxTtl);
            else skipped.Add("Skipped: images.minimumCacheTTL: it isn't a number of seconds; images are kept for 60 seconds.");
        }
        var formats = new List<string>();
        foreach (var (item, n) in Items(images, "formats", skipped))
        {
            var format = item.ValueKind == JsonValueKind.String ? item.GetString()!.Trim().ToLowerInvariant() : null;
            if (format is not null && KnownFormats.Contains(format)) { if (!formats.Contains(format)) formats.Add(format); }
            else skipped.Add($"Skipped: images.formats #{n}: it isn't image/avif or image/webp.");
        }
        var svg = images.TryGetProperty("dangerouslyAllowSVG", out var s) && s.ValueKind == JsonValueKind.True;
        var policy = Text(images, "contentSecurityPolicy");
        if (policy is not null && (policy.Length > 1000 || policy.Any(char.IsControl)))
        {
            skipped.Add("Skipped: images.contentSecurityPolicy: it's longer than 1,000 characters or has a line break; the default one is used.");
            policy = null;
        }
        var disposition = "attachment";
        if (Text(images, "contentDispositionType") is { } d)
        {
            if (d.ToLowerInvariant() is "inline" or "attachment") disposition = d.ToLowerInvariant();
            else skipped.Add("Skipped: images.contentDispositionType: it isn't inline or attachment.");
        }
        return new ImageConfig
        {
            Sizes = sizes, Qualities = qualities is { Count: > 0 } ? qualities : null, Domains = domains, RemotePatterns = remote, LocalPatterns = local,
            MinimumCacheTtl = ttl, Formats = formats, DangerouslyAllowSvg = svg, SecurityPolicy = policy, ContentDispositionType = disposition,
        };
    }

    // A list of whole numbers from low to high, each once, in order; null when it isn't there.
    private static List<int>? Numbers(JsonElement e, string key, int low, int high, List<string> skipped, string what)
    {
        if (!e.TryGetProperty(key, out var list) || list.ValueKind == JsonValueKind.Null) return null;
        var numbers = new List<int>();
        foreach (var (item, n) in Items(e, key, skipped))
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var v) && v >= low && v <= high) { if (!numbers.Contains(v)) numbers.Add(v); }
            else skipped.Add($"Skipped: images.{key} #{n}: it isn't a whole number from {low} to {high.ToString("N0", CultureInfo.InvariantCulture)}.");
        }
        return numbers;
    }

    private static IEnumerable<(JsonElement Item, int Number)> Items(JsonElement e, string key, List<string> skipped)
    {
        if (!e.TryGetProperty(key, out var list) || list.ValueKind == JsonValueKind.Null) yield break;
        if (list.ValueKind != JsonValueKind.Array)
        {
            skipped.Add($"Skipped: images.{key}: it isn't a list.");
            yield break;
        }
        var n = 0;
        foreach (var item in list.EnumerateArray())
        {
            if (++n > MaxEntries)
            {
                skipped.Add($"Skipped: images.{key} after the first {MaxEntries}.");
                yield break;
            }
            yield return (item, n);
        }
    }

    private static string? Text(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // A host name as Uri reads one: lower case, IDNA's form. Null when it isn't one.
    private static string? Host(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('/') || text.Contains('@') || text.Contains(':')) return null;
        return Uri.TryCreate("http://" + text.Trim(), UriKind.Absolute, out var uri) && uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 ? uri.IdnHost.ToLowerInvariant() : null;
    }

    private static bool Compiles(string pattern, bool host, string what, List<string> skipped)
    {
        try
        {
            _ = PatternRegex(pattern, host);
            return true;
        }
        catch (ArgumentException)
        {
            skipped.Add($"Skipped: {what}: {pattern} isn't a regular expression Gitberth can read.");
            return false;
        }
        catch (NotSupportedException)
        {
            skipped.Add($"Skipped: {what}: {pattern} has a lookaround, a backreference or another part that can take too long to run: write it without one.");
            return false;
        }
    }

    // ---- the one shape, and the header ----

    /// <summary>The checked config as compact JSON, in vercel.json's own names: what travels with the routing.</summary>
    public string ToJson()
    {
        var o = new JsonObject { ["sizes"] = new JsonArray(Sizes.Select(v => (JsonNode)v).ToArray()) };
        if (Qualities is not null) o["qualities"] = new JsonArray(Qualities.Select(v => (JsonNode)v).ToArray());
        if (Domains.Count > 0) o["domains"] = new JsonArray(Domains.Select(v => (JsonNode)v).ToArray());
        if (RemotePatterns.Count > 0)
            o["remotePatterns"] = new JsonArray(RemotePatterns.Select(p => (JsonNode)Strip(new JsonObject
            {
                ["protocol"] = p.Protocol, ["hostname"] = p.Hostname, ["port"] = p.Port, ["pathname"] = p.Pathname, ["search"] = p.Search,
            })).ToArray());
        if (LocalPatterns is not null)
            o["localPatterns"] = new JsonArray(LocalPatterns.Select(p => (JsonNode)Strip(new JsonObject { ["pathname"] = p.Pathname, ["search"] = p.Search })).ToArray());
        if (MinimumCacheTtl != DefaultTtl) o["minimumCacheTTL"] = MinimumCacheTtl;
        if (Formats.Count > 0) o["formats"] = new JsonArray(Formats.Select(v => (JsonNode)v).ToArray());
        if (DangerouslyAllowSvg) o["dangerouslyAllowSVG"] = true;
        if (SecurityPolicy is not null) o["contentSecurityPolicy"] = SecurityPolicy;
        if (ContentDispositionType != "attachment") o["contentDispositionType"] = ContentDispositionType;
        return o.ToJsonString();
    }

    private static JsonObject Strip(JsonObject o)
    {
        foreach (var key in o.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList()) o.Remove(key);
        return o;
    }

    /// <summary>The config as the front gets it with each request: its JSON in base64url, which nginx can quote as it is.</summary>
    public string Header => Convert.ToBase64String(Encoding.UTF8.GetBytes(ToJson())).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The longest part of <see cref="Header"/> in one header: nginx reads no word of its configuration longer than 4 KB.</summary>
    public const int HeaderPart = 3000;

    /// <summary>
    /// <see cref="Header"/> in parts of <see cref="HeaderPart"/> characters at most, in order: the first goes in
    /// X-Gitberth-Images, the next in X-Gitberth-Images-2, and so on; the front puts them together again.
    /// </summary>
    public IReadOnlyList<string> HeaderParts => Header.Chunk(HeaderPart).Select(c => new string(c)).ToList();

    /// <summary>The config a request's header carries; null when it isn't one.</summary>
    public static ImageConfig? FromHeader(string? header)
    {
        if (string.IsNullOrWhiteSpace(header) || header.Length > MaxJson * 2) return null;
        try
        {
            var text = header.Trim().Replace('-', '+').Replace('_', '/');
            text = text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(text));
            return Parse(doc.RootElement, []);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    // ---- a request ----

    /// <summary>
    /// A request's url, w and q (each as many times as it came) and its Accept, checked as Vercel checks them (Next.js's
    /// image optimizer's words): w one of the sizes, q 1 to 100 (75 when it's not given, or the allowed one closest to it)
    /// and one of the qualities when they're set, url a path of the site's that localPatterns allow (never /_vercel/image
    /// itself, and never one that climbs out with ..) or an http(s) URL that domains or remotePatterns allow. The format is
    /// the first of formats the Accept names (with the highest q), else the image's own.
    /// </summary>
    /// <exception cref="ImageRefusal">A check failed: 400 with what's wrong.</exception>
    public ImageAsk Check(IReadOnlyList<string> url, IReadOnlyList<string> w, IReadOnlyList<string> q, string? accept)
    {
        if (url.Count == 0 || string.IsNullOrEmpty(url[0])) throw Bad("\"url\" parameter is required");
        if (url.Count > 1) throw Bad("\"url\" parameter cannot be an array");
        var u = url[0];
        if (u.Length > MaxUrl) throw Bad("\"url\" parameter is too long");
        if (u.StartsWith("//", StringComparison.Ordinal)) throw Bad("\"url\" parameter cannot be a protocol-relative URL (//)");
        Uri? remote = null;
        if (u.StartsWith('/'))
        {
            if (!LocalPathOk(u)) throw Bad("\"url\" parameter is invalid");
            var (path, search) = SplitQuery(u);
            if (Recursive(path)) throw Bad("\"url\" parameter cannot be recursive");
            if (!LocalAllowed(path, search)) throw Bad("\"url\" parameter is not allowed");
        }
        else
        {
            if (!Uri.TryCreate(u, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length > 0
                || parsed.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
                throw Bad("\"url\" parameter is invalid");
            if (!RemoteAllowed(parsed)) throw Bad("\"url\" parameter is not allowed");
            remote = parsed;
        }

        if (w.Count == 0 || string.IsNullOrEmpty(w[0])) throw Bad("\"w\" parameter (width) is required");
        if (w.Count > 1) throw Bad("\"w\" parameter (width) cannot be an array");
        if (!Digits(w[0]) || !int.TryParse(w[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width <= 0)
            throw Bad("\"w\" parameter (width) must be an integer greater than 0");
        int quality;
        if (q.Count == 0 || string.IsNullOrEmpty(q[0]))
        {
            quality = Qualities is { Count: > 0 } allowed ? allowed.OrderBy(v => Math.Abs(v - DefaultQuality)).ThenByDescending(v => v).First() : DefaultQuality;
        }
        else
        {
            if (q.Count > 1) throw Bad("\"q\" parameter (quality) cannot be an array");
            if (!Digits(q[0]) || !int.TryParse(q[0], NumberStyles.None, CultureInfo.InvariantCulture, out quality) || quality is < 1 or > 100)
                throw Bad("\"q\" parameter (quality) must be an integer between 1 and 100");
        }
        if (!Sizes.Contains(width)) throw Bad($"\"w\" parameter (width) of {width.ToString(CultureInfo.InvariantCulture)} is not allowed");
        if (Qualities is { Count: > 0 } qs && !qs.Contains(quality)) throw Bad($"\"q\" parameter (quality) of {quality.ToString(CultureInfo.InvariantCulture)} is not allowed");
        return new ImageAsk(u, remote, width, quality, FormatFor(accept));
    }

    private static ImageRefusal Bad(string message) => new(400, message);

    private static bool Digits(string s) => s.Length is > 0 and <= 9 && s.All(char.IsAsciiDigit);

    /// <summary>
    /// A path of the site's that's fetched as it is: no backslash or control character, and no "." or ".." segment however
    /// often it's percent-decoded (the site's server would read %2e%2e and %2F as the real thing, past what was checked).
    /// </summary>
    internal static bool LocalPathOk(string url)
    {
        var path = SplitQuery(url).Path;
        var text = path;
        for (var i = 0; i < 4; i++)
        {
            if (text.Any(c => char.IsControl(c) || c == '\\')) return false;
            if (text.Split('/').Any(segment => segment is "." or "..")) return false;
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(text);
            }
            catch (UriFormatException)
            {
                return false;
            }
            if (decoded == text) return true;
            text = decoded;
        }
        return false;
    }

    private static (string Path, string Search) SplitQuery(string url)
    {
        var at = url.IndexOf('?');
        return at < 0 ? (url, "") : (url[..at], url[at..]);
    }

    // /_vercel/image asking for itself (also written with %2F, or with /_next/image's name, as Next.js refuses).
    private static bool Recursive(string path)
    {
        string decoded;
        try { decoded = Uri.UnescapeDataString(path); }
        catch (UriFormatException) { decoded = path; }
        return RecursivePattern().IsMatch(decoded);
    }

    // The path of an image optimizer: /_vercel/image (or /_next/image), as the whole path or with more after a slash.
    [GeneratedRegex(@"^/+_(vercel|next)/image(/|\z)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RecursivePattern();

    internal bool LocalAllowed(string path, string search)
    {
        if (LocalPatterns is null) return true;
        _localPaths ??= LocalPatterns.Select(p => PatternRegex(p.Pathname ?? "**", host: false)).ToArray();
        for (var i = 0; i < LocalPatterns.Count; i++)
        {
            if (LocalPatterns[i].Search is { } s && s != search) continue;
            if (Matches(_localPaths[i], path)) return true;
        }
        return false;
    }

    internal bool RemoteAllowed(Uri url)
    {
        var host = url.IdnHost.ToLowerInvariant();
        if (Domains.Contains(host)) return true;
        _remoteHosts ??= RemotePatterns.Select(p => PatternRegex(p.Hostname, host: true)).ToArray();
        _remotePaths ??= RemotePatterns.Select(p => PatternRegex(p.Pathname ?? "**", host: false)).ToArray();
        var port = url.IsDefaultPort ? "" : url.Port.ToString(CultureInfo.InvariantCulture);
        var search = url.Query;
        for (var i = 0; i < RemotePatterns.Count; i++)
        {
            var p = RemotePatterns[i];
            if (p.Protocol is { } protocol && protocol != url.Scheme) continue;
            if (p.Port is { } wanted && wanted != port) continue;
            if (p.Search is { } s && s != search) continue;
            if (!Matches(_remoteHosts[i], host)) continue;
            if (!Matches(_remotePaths[i], url.AbsolutePath)) continue;
            return true;
        }
        return false;
    }

    private static bool Matches(Regex regex, string text)
    {
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// A hostname or pathname pattern as a regular expression that must match the whole text: one that starts with ^ as it
    /// is (the Build Output API's form), any other as Next.js's patterns read: * one label of a host or one segment of a
    /// path, ** any number of them, everything else as written. A host is matched without regard to case.
    /// </summary>
    /// <exception cref="ArgumentException">A ^ pattern that isn't a regular expression .NET reads.</exception>
    /// <exception cref="NotSupportedException">A ^ pattern that only runs with backtracking (a lookaround, a backreference).</exception>
    internal static Regex PatternRegex(string pattern, bool host)
    {
        string body;
        if (pattern.StartsWith('^')) body = pattern;
        else
        {
            var sb = new StringBuilder();
            for (var i = 0; i < pattern.Length; i++)
            {
                if (pattern[i] == '*')
                {
                    var two = i + 1 < pattern.Length && pattern[i + 1] == '*';
                    if (two) i++;
                    sb.Append(two ? ".*" : host ? "[^.]+" : "[^/]*");
                }
                else sb.Append(Regex.Escape(pattern[i].ToString()));
            }
            body = sb.ToString();
        }
        var options = RegexOptions.CultureInvariant | (host ? RegexOptions.IgnoreCase : RegexOptions.None);
        // Only ever without backtracking, so no pattern runs on and on: one that needs it (a lookaround, a backreference)
        // isn't run at all (the security review of phase A: fifty of them took 12.5 seconds of CPU a request).
        return new Regex("^(?:" + body + ")$", options | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(250));
    }

    /// <summary>
    /// The format the browser's Accept takes of <see cref="Formats"/>: named there by itself (a wildcard doesn't count, as
    /// on Vercel), with q above 0; the highest q wins, then the order of formats. Null: the image's own format.
    /// </summary>
    internal string? FormatFor(string? accept)
    {
        if (Formats.Count == 0 || string.IsNullOrWhiteSpace(accept)) return null;
        var named = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in accept.Split(','))
        {
            var bits = part.Split(';');
            var type = bits[0].Trim();
            var weight = 1.0;
            foreach (var param in bits.Skip(1))
            {
                var kv = param.Split('=', 2);
                if (kv.Length == 2 && kv[0].Trim().Equals("q", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(kv[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var qv)) weight = qv;
            }
            if (type.Length > 0) named[type] = Math.Max(weight, named.GetValueOrDefault(type));
        }
        string? best = null;
        var bestWeight = 0.0;
        foreach (var format in Formats)
            if (named.TryGetValue(format, out var weight) && weight > bestWeight)
            {
                best = format;
                bestWeight = weight;
            }
        return best?["image/".Length..];
    }
}
