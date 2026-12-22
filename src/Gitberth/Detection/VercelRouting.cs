using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gitberth.Detection;

/// <summary>Where a has or missing item looks. Method is the older routes' methods: the request's method.</summary>
public enum RouteField { Host, Header, Query, Cookie, Method }

/// <summary>A piece of a destination or a header value: text as written, or the value an nginx variable holds.</summary>
/// <param name="Var">The variable (gb_r1_1, host, http_x_user): a part of the path a rule matched, or a condition's value. Null for text.</param>
public sealed record RoutePart(string Text, string? Var = null)
{
    public static RoutePart Of(string variable) => new("", variable);
}

/// <summary>One has or missing item, ready for nginx.</summary>
/// <param name="Key">The header (lower case), query or cookie name; null for the host and the method.</param>
/// <param name="Regex">The pattern the whole value must match, its named groups renamed after nginx variables; null: present is enough.</param>
/// <param name="Capture">The variable a query or cookie value is read into (unique to the item), so a destination can use it.</param>
public sealed record RouteCondition(RouteField Field, string? Key, string? Regex, string? Capture = null);

/// <summary>Which requests a rule takes.</summary>
/// <param name="Source">The source as vercel.json writes it, for messages.</param>
/// <param name="Regex">The path regex, anchored, every group named after an nginx variable (gb_r1_1).</param>
public sealed record RouteMatch(string Source, string Regex, IReadOnlyList<RouteCondition> Has, IReadOnlyList<RouteCondition> Missing);

/// <summary>
/// A redirect: the destination, and the status it answers with (301, 302, 303, 307 or 308). Without a destination, an
/// answer with the status alone (the older routes' { "src": "/old", "status": 410 }).
/// </summary>
public sealed record RedirectRule(RouteMatch Match, IReadOnlyList<RoutePart> Destination, int Status)
{
    public bool StatusOnly => Destination.Count == 0;
}

/// <summary>
/// What applies once the files (or, at the edge, the app) have nothing at the address: a rewrite to a path of the app, or,
/// <paramref name="External"/>, to an absolute URL, which is proxied, answered with its own <paramref name="Status"/> when
/// it has one (a rewrite's statusCode); or, from the older routes after handle "filesystem", a redirect
/// (<paramref name="Redirect"/>) or an answer with a status alone (no destination).
/// </summary>
public sealed record RewriteRule(RouteMatch Match, IReadOnlyList<RoutePart> Destination, bool External, int? Status = null, bool Redirect = false)
{
    public bool StatusOnly => Destination.Count == 0;
}

/// <summary>When a header rule's headers apply: on every answer, only on one that isn't an error (the older routes' handle "hit"), or only on an error (handle "error").</summary>
public enum HeaderWhen { Always, Hit, Error }

/// <summary>Headers set on every response a source matches (or, with <paramref name="When"/>, on its hits or its errors).</summary>
public sealed record HeaderRule(RouteMatch Match, IReadOnlyList<RouteHeader> Headers, HeaderWhen When = HeaderWhen.Always);

public sealed record RouteHeader(string Key, IReadOnlyList<RoutePart> Value);

/// <summary>
/// An error page, from the older routes' handle "error": when the answer at an address it matches is an error with
/// <paramref name="Status"/> (with none: 404, 500, 502, 503 or 504), the destination, a path of the app's, is served in
/// its place, with the error's status.
/// </summary>
public sealed record ErrorRule(RouteMatch Match, IReadOnlyList<RoutePart> Destination, int? Status)
{
    /// <summary>The errors a page without a status of its own is for.</summary>
    public static readonly int[] EveryError = [404, 500, 502, 503, 504];

    public IReadOnlyList<int> Statuses => Status is int s ? [s] : EveryError;
}

/// <summary>
/// The routing in an app's vercel.json, with Vercel's meaning, ready for nginx (<see cref="NginxRouting"/>). Anything that
/// can't be done is in <see cref="Skipped"/>, one line each, for the deploy log: no rule is ever dropped silently.
/// </summary>
/// <param name="CleanUrls">cleanUrls: /about.html and /about/index.html redirect to /about, which serves about.html.</param>
/// <param name="TrailingSlash">trailingSlash: true adds a slash to addresses without a file extension, false takes it off; null leaves both.</param>
/// <param name="Errors">The older routes' error pages (handle "error"); null for none.</param>
/// <param name="Images">vercel.json's images: /_vercel/image resizes images as Vercel's does (<see cref="ImageResizing.ImageConfig"/>); null for none.</param>
public sealed record RoutingRules(IReadOnlyList<RedirectRule> Redirects, IReadOnlyList<RewriteRule> Rewrites, IReadOnlyList<HeaderRule> Headers,
    bool CleanUrls, bool? TrailingSlash, IReadOnlyList<string> Skipped, IReadOnlyList<ErrorRule>? Errors = null, ImageResizing.ImageConfig? Images = null)
{
    public static RoutingRules None { get; } = new([], [], [], false, null, []);

    public IReadOnlyList<ErrorRule> ErrorPages => Errors ?? [];

    /// <summary>Whether there's anything to apply.</summary>
    public bool Any => Redirects.Count > 0 || Rewrites.Count > 0 || Headers.Count > 0 || ErrorPages.Count > 0 || CleanUrls || TrailingSlash is not null || Images is not null;

    /// <summary>What the rules are, in a few words: "2 redirects, 1 rewrite, 3 header rules and clean URLs".</summary>
    public string Summary
    {
        get
        {
            var redirects = Redirects.Count(r => !r.StatusOnly) + Rewrites.Count(r => r.Redirect);
            var rewrites = Rewrites.Count(r => !r.Redirect && !r.StatusOnly);
            var answers = Redirects.Count(r => r.StatusOnly) + Rewrites.Count(r => !r.Redirect && r.StatusOnly);
            var parts = new List<string>();
            if (redirects > 0) parts.Add(Count(redirects, "redirect"));
            if (rewrites > 0) parts.Add(Count(rewrites, "rewrite"));
            if (answers > 0) parts.Add(Count(answers, "status answer"));
            if (Headers.Count > 0) parts.Add(Count(Headers.Count, "header rule"));
            if (ErrorPages.Count > 0) parts.Add(Count(ErrorPages.Count, "error page"));
            if (CleanUrls) parts.Add("clean URLs");
            if (TrailingSlash is bool slash) parts.Add(slash ? "trailing slashes added" : "trailing slashes taken off");
            if (Images is not null) parts.Add(Images.Summary);
            return parts.Count <= 1 ? string.Concat(parts) : string.Join(", ", parts[..^1]) + " and " + parts[^1];
        }
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
}

/// <summary>
/// Reads vercel.json's redirects, rewrites, headers, cleanUrls and trailingSlash (and the older routes) the way Vercel does
/// (@vercel/routing-utils): sources are path-to-regexp 6 patterns, strict and case-sensitive, with "/" as the only
/// delimiter; has and missing look at the host, a header, a query value or a cookie, and their value is a regex or an
/// object of conditions (eq, neq, inc, ninc, pre, suf, re, gt, gte, lt, lte); a redirect is 308 when permanent (the
/// default) and 307 when not, unless statusCode says otherwise; a rewrite to an absolute URL is proxied, and its own
/// statusCode is the status it answers with; a rewrite whose destination path uses none of the source's named parts gets
/// them in its query.
/// </summary>
public static partial class VercelRouting
{
    /// <summary>More rules than this of one kind are left out (Vercel takes 1,024 too).</summary>
    public const int MaxRules = 1024;

    /// <summary>The routing JSON an image's label carries at most: it goes on docker build's command line.</summary>
    public const int MaxLabelChars = 64 * 1024;

    /// <summary>The keys that are routing, and travel with the image.</summary>
    internal static readonly string[] Keys = ["redirects", "rewrites", "headers", "cleanUrls", "trailingSlash", "routes", "images"];

    private const int MaxConditions = 20;

    /// <summary>The value object's conditions, as vercel.json names them.</summary>
    private static readonly string[] ValueConditions = ["eq", "neq", "inc", "ninc", "pre", "suf", "re", "gt", "gte", "lt", "lte"];

    /// <summary>The older routes' phases a handle starts. Before any, a route is in Vercel's first phase.</summary>
    private static readonly string[] Phases = ["filesystem", "miss", "rewrite", "resource", "hit", "error"];

    /// <summary>
    /// The routing part of the vercel.json that configures the app in <paramref name="appDir"/> (its own, or the repo root's
    /// when that one's rootDirectory points at the folder), as compact JSON with only the routing keys; null when it has none.
    /// </summary>
    public static (string? Json, string? File) ReadFor(string repoRoot, string appDir)
    {
        var warnings = new List<string>();
        if (ProjectAnalyzer.NormalizeDir(appDir) is not { } dir || CronJobs.Find(repoRoot, dir, warnings) is not (var config, var file)) return (null, null);
        return (RoutingJson(config), file);
    }

    /// <summary>What <see cref="ReadFor(string, string, string?)"/> calls the routing that comes from the app's build settings.</summary>
    public const string SettingsFile = "its build settings";

    /// <summary>
    /// The same, or else the routing in the app's build settings (<paramref name="settingsRouting"/>, in vercel.json's own
    /// format: a host's dashboard redirects, moved in) when the repo's vercel.json has none: its file is then
    /// <see cref="SettingsFile"/>. Settings' routing that isn't a JSON object counts as none.
    /// </summary>
    public static (string? Json, string? File) ReadFor(string repoRoot, string appDir, string? settingsRouting)
    {
        var (json, file) = ReadFor(repoRoot, appDir);
        if (json is not null || string.IsNullOrWhiteSpace(settingsRouting)) return (json, file);
        try
        {
            using var doc = JsonDocument.Parse(settingsRouting, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return doc.RootElement.ValueKind == JsonValueKind.Object && RoutingJson(doc.RootElement) is { } own ? (own, SettingsFile) : (null, null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>"vercel.json's routing", or "the routing in its build settings", for the deploy log.</summary>
    public static string RoutingOf(string file) => file == SettingsFile ? "the routing in its build settings" : $"{file}'s routing";

    /// <summary>The routing keys of a vercel.json, as compact JSON; null when it has none.</summary>
    internal static string? RoutingJson(JsonElement config)
    {
        var routing = new JsonObject();
        foreach (var key in Keys)
            if (config.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null) routing[key] = JsonNode.Parse(value.GetRawText());
        return routing.Count == 0 ? null : routing.ToJsonString();
    }

    /// <summary>The rules in the routing JSON (<see cref="RoutingJson"/>, or an image's label). Null or unreadable JSON has none.</summary>
    public static RoutingRules Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return RoutingRules.None;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Parse(doc.RootElement) : RoutingRules.None;
        }
        catch (JsonException)
        {
            return RoutingRules.None with { Skipped = ["Skipped: vercel.json's routing: it isn't valid JSON."] };
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or FormatException)
        {
            // Never a reason for the edge's routes, every app's, not to be written: this one's rules are left out, with why.
            return RoutingRules.None with { Skipped = [$"Skipped: vercel.json's routing: Gitberth couldn't read it ({ex.Message.TrimEnd('.')})."] };
        }
    }

    internal static RoutingRules Parse(JsonElement root)
    {
        var skipped = new List<string>();
        var redirects = new List<RedirectRule>();
        var rewrites = new List<RewriteRule>();
        var headers = new List<HeaderRule>();
        var errors = new List<ErrorRule>();

        foreach (var (entry, n) in Entries(root, "redirects", skipped))
        {
            if (redirects.Count == MaxRules) { skipped.Add($"Skipped: redirects after the first {MaxRules}: that's as many as Vercel takes."); break; }
            if (Redirect(entry, $"gb_r{redirects.Count + 1}", skipped, n) is { } r) redirects.Add(r);
        }
        foreach (var (entry, n) in Entries(root, "rewrites", skipped))
        {
            if (rewrites.Count == MaxRules) { skipped.Add($"Skipped: rewrites after the first {MaxRules}: that's as many as Vercel takes."); break; }
            if (Rewrite(entry, $"gb_w{rewrites.Count + 1}", skipped, n) is { } r) rewrites.Add(r);
        }
        foreach (var (entry, n) in Entries(root, "headers", skipped))
        {
            if (headers.Count == MaxRules) { skipped.Add($"Skipped: header rules after the first {MaxRules}: that's as many as Vercel takes."); break; }
            if (Headers(entry, $"gb_h{headers.Count + 1}", skipped, n) is { } h) headers.Add(h);
        }

        var cleanUrls = false;
        if (root.TryGetProperty("cleanUrls", out var clean))
        {
            if (clean.ValueKind is JsonValueKind.True or JsonValueKind.False) cleanUrls = clean.GetBoolean();
            else if (clean.ValueKind != JsonValueKind.Null) skipped.Add("Skipped: cleanUrls: it isn't true or false.");
        }
        bool? trailingSlash = null;
        if (root.TryGetProperty("trailingSlash", out var slash))
        {
            if (slash.ValueKind is JsonValueKind.True or JsonValueKind.False) trailingSlash = slash.GetBoolean();
            else if (slash.ValueKind != JsonValueKind.Null) skipped.Add("Skipped: trailingSlash: it isn't true or false.");
        }

        // Vercel takes routes next to the newer keys too: its routes come after theirs.
        if (root.TryGetProperty("routes", out var routes) && routes.ValueKind != JsonValueKind.Null)
        {
            if (routes.ValueKind != JsonValueKind.Array) skipped.Add("Skipped: routes: it isn't a list.");
            else LegacyRoutes(routes, redirects, rewrites, headers, errors, skipped);
        }
        StatusesFit(rewrites, skipped);
        // vercel.json's images: /_vercel/image, checked into the one shape the image front takes.
        var images = root.TryGetProperty("images", out var imagesValue) ? ImageResizing.ImageConfig.Parse(imagesValue, skipped) : null;
        if (images is not null && images.ToJson().Length > ImageResizing.ImageConfig.MaxJson)
        {
            skipped.Add($"Skipped: images: it's longer than {ImageResizing.ImageConfig.MaxJson / 1024} KB once checked, more than goes with each request to Gitberth's image resizing.");
            images = null;
        }
        return new RoutingRules(redirects, rewrites, headers, cleanUrls, trailingSlash, skipped, errors.Count == 0 ? null : errors, images);
    }

    /// <summary>The most different statuses rewrites may answer with in one vercel.json: nginx gives each a code of its own.</summary>
    internal const int MaxStatuses = 39;

    // A rewrite's own status takes one of nginx's inner codes (NginxRouting): past MaxStatuses different ones, the rest go.
    private static void StatusesFit(List<RewriteRule> rewrites, List<string> skipped)
    {
        var statuses = new HashSet<int>();
        for (var i = 0; i < rewrites.Count; i++)
        {
            if (rewrites[i] is not { Status: int s, Redirect: false, StatusOnly: false } r || statuses.Contains(s)) continue;
            if (statuses.Count < MaxStatuses) { statuses.Add(s); continue; }
            skipped.Add($"Skipped: the rewrite of {r.Match.Source}: Gitberth takes up to {MaxStatuses} different statusCodes, and this would be one more.");
            rewrites.RemoveAt(i--);
        }
    }

    private static IEnumerable<(JsonElement Entry, int Number)> Entries(JsonElement root, string key, List<string> skipped)
    {
        if (!root.TryGetProperty(key, out var list) || list.ValueKind == JsonValueKind.Null) yield break;
        if (list.ValueKind != JsonValueKind.Array)
        {
            skipped.Add($"Skipped: {key}: it isn't a list.");
            yield break;
        }
        var n = 0;
        foreach (var entry in list.EnumerateArray())
        {
            n++;
            if (entry.ValueKind != JsonValueKind.Object) { skipped.Add($"Skipped: {key} #{n}: it isn't an object."); continue; }
            yield return (entry, n);
        }
    }

    // ---- the three kinds of rules ----

    private static RedirectRule? Redirect(JsonElement e, string prefix, List<string> skipped, int n)
    {
        var source = Str(e, "source");
        var what = $"the redirect {(source is null ? $"#{n}" : $"from {source}")}";
        if (Destination(e, what, skipped) is not { } destination) return null;
        if (Match(e, source, prefix, what, skipped) is not var (match, segments)) return null;
        int status;
        if (e.TryGetProperty("permanent", out var permanent) && permanent.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            // Vercel reads permanent first: when it's there, statusCode isn't looked at.
            status = permanent.GetBoolean() ? 308 : 307;
        }
        else if (e.TryGetProperty("statusCode", out var code) && code.ValueKind != JsonValueKind.Null)
        {
            if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out status) || !IsRedirect(status))
            {
                skipped.Add($"Skipped: {what}: its statusCode isn't 301, 302, 303, 307 or 308.");
                return null;
            }
        }
        else
        {
            status = 308;
        }
        if (Template(destination, segments, isRedirect: true, what, skipped) is not { } parts) return null;
        return new RedirectRule(match, parts, status);
    }

    private static RewriteRule? Rewrite(JsonElement e, string prefix, List<string> skipped, int n)
    {
        var source = Str(e, "source");
        var what = $"the rewrite {(source is null ? $"#{n}" : $"of {source}")}";
        if (Destination(e, what, skipped) is not { } destination) return null;
        if (Match(e, source, prefix, what, skipped) is not var (match, segments)) return null;
        int? status = null;
        if (e.TryGetProperty("statusCode", out var code) && code.ValueKind != JsonValueKind.Null)
        {
            // The status the rewritten answer goes out with (a custom 404 page, say): one nginx can answer with.
            if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var s) || !IsAnswer(s))
            {
                skipped.Add($"Skipped: {what}: its statusCode isn't one Gitberth answers with (200 to 559).");
                return null;
            }
            status = s;
        }
        if (Template(destination, segments, isRedirect: false, what, skipped) is not { } parts) return null;
        var external = IsAbsolute(destination);
        if (external && (ProxyProblem(destination) ?? (AuthorityFixed(parts) ? null : PickedByRequest)) is { } problem)
        {
            skipped.Add($"Skipped: {what}: {problem}.");
            return null;
        }
        return new RewriteRule(match, parts, External: external, Status: status);
    }

    private static HeaderRule? Headers(JsonElement e, string prefix, List<string> skipped, int n)
    {
        var source = Str(e, "source");
        var what = $"the headers {(source is null ? $"#{n}" : $"for {source}")}";
        if (Match(e, source, prefix, what, skipped) is not var (match, segments)) return null;
        if (!e.TryGetProperty("headers", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            skipped.Add($"Skipped: {what}: it has no list of headers.");
            return null;
        }
        var headers = new List<RouteHeader>();
        foreach (var h in list.EnumerateArray())
        {
            var key = Str(h, "key");
            var value = h.ValueKind == JsonValueKind.Object && h.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : null;
            if (key is null || value is null)
            {
                skipped.Add($"Skipped: a header in {what}: it needs a key and a value.");
                continue;
            }
            if (Header(key, value, segments, legacy: false, HeaderWhen.Always, what, skipped) is { } header) headers.Add(header);
        }
        return headers.Count == 0 ? null : new HeaderRule(match, headers);
    }

    // One header of a rule, or null with a Skipped line.
    private static RouteHeader? Header(string key, string value, Segments segments, bool legacy, HeaderWhen when, string what, List<string> skipped)
    {
        if (HeaderProblem(key, value) is { } problem)
        {
            skipped.Add($"Skipped: the header {key} in {what}: {problem}");
            return null;
        }
        var parts = legacy ? LegacyParts(value, segments) : Parts(value, segments, segmentsOnly: true);
        if (IsContentType(key))
        {
            // nginx gives a file its type itself: a rule's takes its place as text written out, for every answer.
            if (parts.Any(p => p.Var is not null))
            {
                skipped.Add($"Skipped: the header {key} in {what}: Gitberth sets Content-Type to text as it's written, without parts of the address in it.");
                return null;
            }
            if (when != HeaderWhen.Always)
            {
                skipped.Add($"Skipped: the header {key} in {what}: Gitberth sets Content-Type for every answer at an address, not only in the {(when == HeaderWhen.Hit ? "hit" : "error")} phase.");
                return null;
            }
        }
        return new RouteHeader(key, parts);
    }

    internal static bool IsContentType(string key) => key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase);

    /// <summary>Why a header can't be set by Gitberth's nginx, or null when it can.</summary>
    internal static string? HeaderProblem(string key, string value) =>
        !HeaderName().IsMatch(key) ? "its name can only have letters, digits and dashes."
        : key.ToLowerInvariant() switch
        {
            "date" or "server" => "nginx sets it itself.",
            "content-length" or "transfer-encoding" => "nginx sets it from the body it sends.",
            "connection" or "keep-alive" or "upgrade" => "it's about the connection, which nginx keeps itself.",
            "location" => "nginx writes it on redirects, which a redirect rule sets.",
            _ => null,
        }
        ?? (value.Length > 8192 ? "its value is longer than 8,192 characters."
        : value.Any(char.IsControl) ? "its value has a line break or another control character."
        : null);

    private static bool IsRedirect(int status) => status is 301 or 302 or 303 or 307 or 308;

    // What a rule can answer with: 200 to 559 (nginx keeps the codes from 560 up for itself, NginxRouting.FirstInnerCode).
    private static bool IsAnswer(int status) => status >= 200 && status < NginxRouting.FirstInnerCode;

    // ---- what a rule matches: its source, has and missing ----

    /// <summary>A part of the source a destination can use: a named group (or none, for $1), or a condition's value.</summary>
    private sealed record Segments(IReadOnlyList<string?> Groups, string Prefix, IReadOnlyDictionary<string, string> Conditions);

    private static (RouteMatch Match, Segments Segments)? Match(JsonElement e, string? source, string prefix, string what, List<string> skipped)
    {
        if (source is null)
        {
            skipped.Add($"Skipped: {what}: it has no source.");
            return null;
        }
        if (!source.StartsWith('/'))
        {
            skipped.Add($"Skipped: {what}: its source must start with /.");
            return null;
        }
        string regex;
        List<string?> groups;
        try
        {
            (regex, groups) = SourceRegex(source, prefix);
        }
        catch (FormatException ex)
        {
            skipped.Add($"Skipped: {what}: {ex.Message}");
            return null;
        }
        if (RegexProblem(regex) is { } bad)
        {
            skipped.Add($"Skipped: {what}: its source isn't a pattern Gitberth can use ({bad}).");
            return null;
        }
        var conditions = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Conditions(e, "has", prefix, conditions, what, skipped) is not { } has) return null;
        if (Conditions(e, "missing", prefix, null, what, skipped) is not { } missing) return null;
        if (has.Count + missing.Count > MaxConditions)
        {
            skipped.Add($"Skipped: {what}: it has more than {MaxConditions} has and missing items.");
            return null;
        }
        return (new RouteMatch(source, regex, has, missing), new Segments(groups, prefix, conditions));
    }

    /// <param name="captures">For has: the names a destination can use for the items' values, filled in; null for missing.</param>
    private static List<RouteCondition>? Conditions(JsonElement e, string name, string prefix, Dictionary<string, string>? captures, string what, List<string> skipped)
    {
        var list = new List<RouteCondition>();
        if (!e.TryGetProperty(name, out var items) || items.ValueKind == JsonValueKind.Null) return list;
        if (items.ValueKind != JsonValueKind.Array)
        {
            skipped.Add($"Skipped: {what}: its {name} isn't a list.");
            return null;
        }
        var j = 0;
        foreach (var item in items.EnumerateArray())
        {
            j++;
            var type = Str(item, "type");
            RouteField? field = type switch { "host" => RouteField.Host, "header" => RouteField.Header, "query" => RouteField.Query, "cookie" => RouteField.Cookie, _ => null };
            if (field is not { } f)
            {
                skipped.Add($"Skipped: {what}: its {name} item #{j} has type {(type is null ? "none" : $"\"{type}\"")}, and Gitberth knows host, header, query and cookie.");
                return null;
            }
            var key = f == RouteField.Host ? null : Str(item, "key");
            if (f != RouteField.Host && (key is null || !KeyName().IsMatch(key)))
            {
                skipped.Add($"Skipped: {what}: its {name} {type} item #{j} needs a key of letters, digits, dashes, dots or underscores.");
                return null;
            }
            if (f == RouteField.Header)
            {
                key = key!.ToLowerInvariant();
                if (!HeaderName().IsMatch(key))
                {
                    skipped.Add($"Skipped: {what}: its {name} header {key}: nginx only reads headers of letters, digits and dashes.");
                    return null;
                }
            }
            string? valueRegex = null;
            if (item.TryGetProperty("value", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                // Named groups give the destination their values (:sub); unnamed ones are only matched. Each is renamed, in
                // any spelling, so none takes the name of one of nginx's variables ($host) or Gitberth's ($gb_up).
                var (regex, problem) = value.ValueKind switch
                {
                    JsonValueKind.String => TextValue(value.GetString()!, $"{prefix}_h_", captures),
                    JsonValueKind.Object => ObjectValue(value, $"{prefix}_h_", captures),
                    _ => (null, " gives its value as something other than text or an object."),
                };
                if (regex is null)
                {
                    skipped.Add($"Skipped: {what}: its {name} {type} item #{j}{problem}");
                    return null;
                }
                valueRegex = regex;
                if (f == RouteField.Host) captures?.TryAdd("host", "host");
            }
            var capture = f is RouteField.Query or RouteField.Cookie ? $"{prefix}_{(name == "has" ? "c" : "m")}{j}" : null;
            // Without a value, the item's own value can go into the destination by its key (:key).
            if (valueRegex is null && key is not null && ParamName().IsMatch(key))
                captures?.TryAdd(key, f == RouteField.Header ? "http_" + key.Replace('-', '_') : capture!);
            list.Add(new RouteCondition(f, key, valueRegex, capture));
        }
        return list;
    }

    /// <summary>A value given as text: a regex the whole value must match, as Vercel anchors it (^(?:value)$).</summary>
    private static (string? Regex, string? Problem) TextValue(string raw, string groupPrefix, Dictionary<string, string>? captures)
    {
        if (raw.Any(char.IsControl)) return (null, "'s value has a line break or another control character.");
        var renamed = RenameGroups(raw, groupPrefix, captures);
        if (RegexProblem("^(?:" + renamed + ")$") is { } bad) return (null, $"'s value isn't a pattern Gitberth can use ({bad}).");
        return (renamed, null);
    }

    /// <summary>
    /// A value given as an object of conditions, which must all hold (Vercel's): eq and neq (the value, or a number), inc and
    /// ninc (one of a list), pre and suf (how it starts and ends), re (a regex found anywhere in it), and gt, gte, lt and lte
    /// (compared as a number). Each is a lookahead, so the whole is one regex the value must match.
    /// </summary>
    private static (string? Regex, string? Problem) ObjectValue(JsonElement value, string groupPrefix, Dictionary<string, string>? captures)
    {
        var sb = new StringBuilder();
        foreach (var p in value.EnumerateObject())
        {
            var v = p.Value;
            switch (p.Name)
            {
                case "eq" or "neq":
                {
                    var exact = v.ValueKind == JsonValueKind.Number ? NumberOf(v) is decimal number ? NumberPattern.Compare("eq", number) : null
                        : v.ValueKind == JsonValueKind.String && !v.GetString()!.Any(char.IsControl) ? Literal(v.GetString()!) : null;
                    if (exact is null) return (null, $"'s value has {p.Name} that isn't text or a number Gitberth can compare.");
                    sb.Append(p.Name == "eq" ? "(?=(?:" : "(?!(?:").Append(exact).Append(")$)");
                    break;
                }
                case "inc" or "ninc":
                {
                    if (v.ValueKind != JsonValueKind.Array) return (null, $"'s value has {p.Name} that isn't a list.");
                    var options = new List<string>();
                    foreach (var option in v.EnumerateArray())
                    {
                        var text = option.ValueKind switch { JsonValueKind.String => option.GetString(), JsonValueKind.Number => option.GetRawText(), _ => null };
                        if (text is null || text.Any(char.IsControl)) return (null, $"'s value has {p.Name} with something other than text in it.");
                        options.Add(Literal(text));
                    }
                    // Nothing is in an empty list.
                    if (options.Count == 0) sb.Append(p.Name == "inc" ? "(?!)" : "");
                    else sb.Append(p.Name == "inc" ? "(?=(?:" : "(?!(?:").Append(string.Join('|', options)).Append(")$)");
                    break;
                }
                case "pre" or "suf":
                {
                    if (v.ValueKind != JsonValueKind.String || v.GetString()!.Any(char.IsControl)) return (null, $"'s value has {p.Name} that isn't text.");
                    sb.Append(p.Name == "pre" ? "(?=" + Literal(v.GetString()!) + ")" : @"(?=[\s\S]*" + Literal(v.GetString()!) + "$)");
                    break;
                }
                case "re":
                {
                    if (v.ValueKind != JsonValueKind.String || v.GetString()!.Any(char.IsControl)) return (null, "'s value has re that isn't text.");
                    var renamed = RenameGroups(v.GetString()!, groupPrefix, captures);
                    if (RegexProblem(renamed) is { } bad) return (null, $"'s value has re, which isn't a pattern Gitberth can use ({bad}).");
                    // Found anywhere in the value, as Vercel's re is.
                    sb.Append(@"(?=[\s\S]*?(?:").Append(renamed).Append("))");
                    break;
                }
                case "gt" or "gte" or "lt" or "lte":
                {
                    if (NumberOf(v) is not decimal number) return (null, $"'s value has {p.Name} that isn't a number Gitberth can compare.");
                    sb.Append("(?=(?:").Append(NumberPattern.Compare(p.Name, number)).Append(")$)");
                    break;
                }
                default:
                    return (null, $"'s value has {p.Name}, and Gitberth knows {string.Join(", ", ValueConditions[..^1])} and {ValueConditions[^1]}.");
            }
        }
        var regex = sb.Append(@"[\s\S]*").ToString();
        if (RegexProblem("^(?:" + regex + ")$") is { } problem) return (null, $"'s value isn't a pattern Gitberth can use ({problem}).");
        return (regex, null);
    }

    // A number in a value object: a JSON number, or text that's a plain number.
    private static decimal? NumberOf(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => NumberPattern.Parse(v.GetRawText()),
        JsonValueKind.String => NumberPattern.PlainNumber().IsMatch(v.GetString()!) ? NumberPattern.Parse(v.GetString()!) : null,
        _ => null,
    };

    /// <summary>Text as a regex that matches just it.</summary>
    private static string Literal(string text) => EscapeString(text);

    /// <summary>
    /// A has value's regex with every named group renamed &lt;prefix&gt;&lt;name&gt; (gb_r1_h_sub), however it's written:
    /// (?&lt;name&gt;…), (?'name'…) or (?P&lt;name&gt;…). Each name a destination can use (:sub) goes into
    /// <paramref name="captures"/>. Escaped characters and character classes are left alone.
    /// </summary>
    internal static string RenameGroups(string pattern, string prefix, Dictionary<string, string>? captures)
    {
        var sb = new StringBuilder();
        var at = 0;
        foreach (var (start, length, name) in NamedGroups(pattern))
        {
            // A name nginx can't take (a number, a balancing group) stays as it is, for RegexProblem to say so.
            if (!GroupName().IsMatch(name)) continue;
            sb.Append(pattern, at, start - at);
            var variable = prefix + name;
            captures?.TryAdd(name, variable);
            sb.Append("(?<").Append(variable).Append('>');
            at = start + length;
        }
        return sb.Append(pattern, at, pattern.Length - at).ToString();
    }

    /// <summary>
    /// Every named group's opening in a regex, written (?&lt;name&gt;, (?'name' or (?P&lt;name&gt;, with its name as written
    /// (anything up to the closing &gt; or '): where it starts, how long the opening is. The regex is read as nginx's PCRE2
    /// reads it (<see cref="Scan"/>).
    /// </summary>
    internal static IEnumerable<(int Start, int Length, string Name)> NamedGroups(string pattern) =>
        Scan(pattern).Groups.Where(g => g.Name is not null).Select(g => (g.Start, g.Length, g.Name!));

    /// <summary>
    /// A regex as nginx's PCRE2 reads it: where each capturing group opens, an unnamed ( (Name null) or a named one with its
    /// name as written, and whether an options group turns extended mode on ((?x), (?ix-s:…)). Passed over as PCRE2 passes
    /// them: an escaped character (\c with the one after it: \c[ is one character, ESC), a character class (a ] first in it
    /// is one of its characters, and a POSIX [:name:] inside it is read whole), a (?#…) comment (to the first ), with no
    /// escapes), and every other (? group: lookarounds, (?:…, options. Read any other way, a group nginx makes a variable of
    /// could go unseen, and keep a name every site at the edge shares.
    /// </summary>
    private static (List<(int Start, int Length, string? Name)> Groups, bool Extended) Scan(string pattern)
    {
        var groups = new List<(int Start, int Length, string? Name)>();
        var extended = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\')
            {
                i = EscapeEnd(pattern, i);
                continue;
            }
            if (c == '[')
            {
                i = ClassEnd(pattern, i);
                continue;
            }
            if (c != '(') continue;
            if (i + 1 >= pattern.Length || pattern[i + 1] != '?')
            {
                groups.Add((i, 1, null));
                continue;
            }
            var at = i + 2;
            if (at < pattern.Length && pattern[at] == '#')
            {
                // A comment runs to the first ), whatever is in it.
                var close = pattern.IndexOf(')', at);
                i = close < 0 ? pattern.Length : close;
                continue;
            }
            var open = at >= pattern.Length ? 0 : pattern[at] switch
            {
                '<' when at + 1 < pattern.Length && pattern[at + 1] is not ('=' or '!') => 3,
                '\'' => 3,
                'P' when at + 1 < pattern.Length && pattern[at + 1] == '<' => 4,
                _ => 0,
            };
            if (open > 0)
            {
                var end = pattern.IndexOf(pattern[i + open - 1] == '\'' ? '\'' : '>', i + open);
                if (end < 0) continue;
                groups.Add((i, end + 1 - i, pattern[(i + open)..end]));
                i = end;
                continue;
            }
            // Options, like (?i) or (?x-s:…): the letters before any - are the ones turned on.
            var j = at;
            while (j < pattern.Length && (char.IsAsciiLetter(pattern[j]) || pattern[j] == '^')) j++;
            if (pattern.AsSpan(at, j - at).IndexOfAny('x', 'X') >= 0) extended = true;
        }
        return (groups, extended);
    }

    // The last character of the escape at i: a \ and the character after it, or \c and the two after it (\c[ is ESC).
    private static int EscapeEnd(string pattern, int i) => i + (i + 2 < pattern.Length && pattern[i + 1] == 'c' ? 2 : 1);

    // Where the character class that opens at i ends: its ], or the pattern's end when it has none.
    private static int ClassEnd(string pattern, int i)
    {
        i++;
        if (i < pattern.Length && pattern[i] == '^') i++;
        // A ] first in a class is one of its characters.
        if (i < pattern.Length && pattern[i] == ']') i++;
        for (; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\') i = EscapeEnd(pattern, i);
            else if (pattern[i] == ']') return i;
            else if (pattern[i] == '[' && PosixEnd(pattern, i) is int end) i = end;
        }
        return pattern.Length;
    }

    // Where a POSIX class like [:alpha:] (or [.x.] or [=x=], which PCRE2 refuses) that starts at i in a character class
    // ends, as PCRE2's check_posix_syntax finds it: at the terminator and ], before any other ] or [: ; null for none.
    private static int? PosixEnd(string pattern, int i)
    {
        if (i + 1 >= pattern.Length || pattern[i + 1] is not (':' or '.' or '=') || pattern.Length - (i + 1) < 3) return null;
        var terminator = pattern[i + 1];
        for (var j = i + 2; j + 1 < pattern.Length; j++)
        {
            if (pattern[j] == '\\' && pattern[j + 1] is ']' or '\\') j++;
            else if ((pattern[j] == '[' && pattern[j + 1] == terminator) || pattern[j] == ']') return null;
            else if (pattern[j] == terminator && pattern[j + 1] == ']') return j + 1;
        }
        return null;
    }

    // ---- path-to-regexp 6, as Vercel calls it ----

    /// <summary>
    /// The regex for a source, as path-to-regexp 6 makes it with strict, sensitive and delimiter "/": its groups named
    /// &lt;prefix&gt;_1, &lt;prefix&gt;_2… (so nginx keeps each in a variable of its own), and each group's parameter name, or
    /// null for an unnamed one like (.*).
    /// </summary>
    /// <exception cref="FormatException">The source isn't a pattern Vercel takes, with path-to-regexp's reason.</exception>
    internal static (string Regex, List<string?> Groups) SourceRegex(string source, string prefix)
    {
        var tokens = Tokens(source);
        var sb = new StringBuilder("^");
        var groups = new List<string?>();
        foreach (var token in tokens)
        {
            if (token.Text is { } text)
            {
                sb.Append(EscapeString(text));
                continue;
            }
            var p = EscapeString(token.Prefix);
            var s = EscapeString(token.Suffix);
            if (token.Pattern.Length == 0)
            {
                sb.Append("(?:").Append(p).Append(s).Append(')').Append(token.Modifier);
                continue;
            }
            groups.Add(token.Name);
            var g = $"(?<{prefix}_{groups.Count}>";
            if (p.Length > 0 || s.Length > 0)
            {
                if (token.Modifier is "+" or "*")
                    sb.Append("(?:").Append(p).Append(g).Append("(?:").Append(token.Pattern).Append(")(?:").Append(s).Append(p).Append("(?:")
                        .Append(token.Pattern).Append("))*)").Append(s).Append(')').Append(token.Modifier == "*" ? "?" : "");
                else
                    sb.Append("(?:").Append(p).Append(g).Append(token.Pattern).Append(')').Append(s).Append(')').Append(token.Modifier);
            }
            else if (token.Modifier is "+" or "*")
            {
                sb.Append(g).Append("(?:").Append(token.Pattern).Append(')').Append(token.Modifier).Append(')');
            }
            else
            {
                sb.Append(g).Append(token.Pattern).Append(')').Append(token.Modifier);
            }
        }
        return (sb.Append('$').ToString(), groups);
    }

    /// <summary>A piece of a parsed pattern: plain text, or a parameter (named, or a pattern of its own) with what's around it.</summary>
    private sealed record PathToken(string? Text, string? Name = null, string Prefix = "", string Suffix = "", string Pattern = "", string Modifier = "");

    private const string DefaultPattern = "[^\\/]+?";

    /// <summary>path-to-regexp 6's lexer and parse, with prefixes "./".</summary>
    private static List<PathToken> Tokens(string str)
    {
        var lexed = Lex(str);
        var result = new List<PathToken>();
        var i = 0;
        var path = "";
        string? TryConsume(char type) => i < lexed.Count && lexed[i].Type == type ? lexed[i++].Value : null;
        string MustConsume(char type) => TryConsume(type)
            ?? throw new FormatException($"it has {LexName(lexed[i].Type)} at {lexed[i].Index} where path-to-regexp expects {LexName(type)}.");
        string ConsumeText()
        {
            var text = "";
            while ((TryConsume('C') ?? TryConsume('E')) is { } value) text += value;
            return text;
        }

        while (i < lexed.Count)
        {
            var ch = TryConsume('C');
            var name = TryConsume('N');
            var pattern = TryConsume('P');
            if (name is not null || pattern is not null)
            {
                var pre = ch ?? "";
                if (!"./".Contains(pre, StringComparison.Ordinal) || pre.Length == 0)
                {
                    path += pre;
                    pre = "";
                }
                if (path.Length > 0)
                {
                    result.Add(new PathToken(path));
                    path = "";
                }
                result.Add(new PathToken(null, name, pre, "", pattern ?? DefaultPattern, TryConsume('M') ?? ""));
                continue;
            }
            var value = ch ?? TryConsume('E');
            if (value is not null)
            {
                path += value;
                continue;
            }
            if (path.Length > 0)
            {
                result.Add(new PathToken(path));
                path = "";
            }
            if (TryConsume('{') is not null)
            {
                var prefix = ConsumeText();
                var groupName = TryConsume('N') ?? "";
                var groupPattern = TryConsume('P') ?? "";
                var suffix = ConsumeText();
                MustConsume('}');
                result.Add(new PathToken(null, groupName.Length > 0 ? groupName : null, prefix, suffix,
                    groupName.Length > 0 && groupPattern.Length == 0 ? DefaultPattern : groupPattern, TryConsume('M') ?? ""));
                continue;
            }
            MustConsume('Z');
        }
        return result;
    }

    private static string LexName(char type) => type switch
    {
        'M' => "a modifier", 'E' => "an escaped character", '{' => "\"{\"", '}' => "\"}\"", 'N' => "a parameter name", 'P' => "a pattern", 'C' => "a character", _ => "the end",
    };

    private sealed record Lexed(char Type, int Index, string Value);

    /// <summary>path-to-regexp 6's lexer: M modifier, E escaped character, { and }, N name, P pattern, C character, Z end.</summary>
    private static List<Lexed> Lex(string str)
    {
        var tokens = new List<Lexed>();
        var i = 0;
        while (i < str.Length)
        {
            var c = str[i];
            if (c is '*' or '+' or '?') { tokens.Add(new('M', i, str[i++].ToString())); continue; }
            if (c == '\\')
            {
                if (i + 1 >= str.Length) throw new FormatException($"it ends with a lone \\ at {i}.");
                tokens.Add(new('E', i, str[i + 1].ToString()));
                i += 2;
                continue;
            }
            if (c == '{') { tokens.Add(new('{', i, str[i++].ToString())); continue; }
            if (c == '}') { tokens.Add(new('}', i, str[i++].ToString())); continue; }
            if (c == ':')
            {
                var j = i + 1;
                while (j < str.Length && (char.IsAsciiLetterOrDigit(str[j]) || str[j] == '_')) j++;
                if (j == i + 1) throw new FormatException($"it has a \":\" without a name after it at {i}.");
                tokens.Add(new('N', i, str[(i + 1)..j]));
                i = j;
                continue;
            }
            if (c == '(')
            {
                var count = 1;
                var pattern = new StringBuilder();
                var j = i + 1;
                if (j < str.Length && str[j] == '?') throw new FormatException($"its pattern at {j} can't start with \"?\".");
                while (j < str.Length)
                {
                    if (str[j] == '\\')
                    {
                        pattern.Append(str[j]);
                        if (j + 1 < str.Length) pattern.Append(str[j + 1]);
                        j += 2;
                        continue;
                    }
                    if (str[j] == ')')
                    {
                        count--;
                        if (count == 0) { j++; break; }
                    }
                    else if (str[j] == '(')
                    {
                        count++;
                        if (j + 1 >= str.Length || str[j + 1] != '?') throw new FormatException($"it has a capturing group inside a pattern at {j}, which path-to-regexp doesn't allow.");
                    }
                    pattern.Append(str[j++]);
                }
                if (count != 0) throw new FormatException($"its pattern at {i} isn't closed.");
                if (pattern.Length == 0) throw new FormatException($"it has an empty pattern at {i}.");
                // Named groups inside a pattern would number the groups differently from Vercel's.
                if (NamedGroups(pattern.ToString()).Any()) throw new FormatException($"its pattern at {i} names a group, which Gitberth can't number the way Vercel does.");
                tokens.Add(new('P', i, pattern.ToString()));
                i = j;
                continue;
            }
            tokens.Add(new('C', i, str[i++].ToString()));
        }
        tokens.Add(new('Z', i, ""));
        return tokens;
    }

    /// <summary>path-to-regexp's escapeString: every character a regex gives a meaning gets a backslash.</summary>
    internal static string EscapeString(string s) => RegexSpecial().Replace(s, @"\$1");

    /// <summary>
    /// Why a pattern can't go into nginx, or null when it can: .NET can't compile it (PCRE and JavaScript agree with it on
    /// everything vercel.json uses), or it uses what .NET takes and nginx's PCRE2 refuses (a group named with a number, or
    /// with more than letters, digits and _, or longer than 128, two groups named alike, .NET's balancing groups), or reads
    /// otherwise (extended mode), or it has a named group Gitberth didn't name: nginx makes a variable of every named group,
    /// and every site at the edge shares it, Gitberth's own ($gb_connection) and nginx's ($args) included.
    /// </summary>
    internal static string? RegexProblem(string pattern)
    {
        if (pattern.Contains('\n') || pattern.Contains('\r') || pattern.Contains('\0')) return "it has a line break";
        // PCRE's verbs and conditionals, and .NET's balancing groups, are no JavaScript.
        if (pattern.Contains("(*", StringComparison.Ordinal) || pattern.Contains("(?(", StringComparison.Ordinal)) return "it uses PCRE-only syntax";
        var (groups, extended) = Scan(pattern);
        // Nor is extended mode, and PCRE2's (?xx) reads a character class otherwise than .NET does.
        if (extended) return "it turns on extended mode, (?x), which JavaScript doesn't have";
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in groups.Select(g => g.Name).OfType<string>())
        {
            if (name.Contains('-')) return "it uses a .NET balancing group";
            if (name.Length > 0 && char.IsAsciiDigit(name[0])) return "it names a group with a number";
            if (!GroupName().IsMatch(name)) return "a group's name has more than letters, digits and _";
            if (name.Length > 128) return "a group's name is longer than 128 characters";
            if (!names.Add(name)) return "it names two groups alike";
        }
        Regex compiled;
        try
        {
            compiled = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            var why = ex.Message.Split('\n')[0].Trim();
            return why.Length > 160 ? why[..160] + "…" : why;
        }
        // Every named group is one Gitberth named (or renamed), as nginx's PCRE2 reads the regex (above) and as .NET does: a
        // group either reading finds under another name would keep that name in nginx.
        if (names.Concat(compiled.GetGroupNames().Where(n => !int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out _))).Any(n => !OwnGroupName().IsMatch(n)))
            return "it names a group in a way Gitberth can't rename";
        return null;
    }

    // ---- destinations and header values ----

    private static string? Destination(JsonElement e, string what, List<string> skipped) => CheckDestination(Str(e, "destination"), what, skipped);

    private static string? CheckDestination(string? destination, string what, List<string> skipped)
    {
        if (destination is null)
        {
            skipped.Add($"Skipped: {what}: it has no destination.");
            return null;
        }
        if (destination.Any(char.IsControl) || destination.Any(char.IsWhiteSpace))
        {
            skipped.Add($"Skipped: {what}: its destination has a space or a line break.");
            return null;
        }
        if (!destination.StartsWith('/') && !IsAbsolute(destination))
        {
            skipped.Add($"Skipped: {what}: its destination must start with / or be an http or https URL.");
            return null;
        }
        if (destination.StartsWith("//", StringComparison.Ordinal))
        {
            skipped.Add($"Skipped: {what}: its destination starts with //, which browsers read as another site.");
            return null;
        }
        return destination;
    }

    /// <summary>
    /// Why a rewrite isn't proxied to this other site, or null when it may be: a site by its name, which the rule itself
    /// says (no part of the request picks it), and not a name only a private network has. The edge, which proxies it, is on
    /// Gitberth's network and the host's: a rewrite to 10.1.1.80:2375, a container's name or localhost would let anyone on
    /// the internet reach that through the app's domain (the security review of 2026-12-17). A public name that leads to a
    /// private address isn't caught here.
    /// </summary>
    internal static string? ProxyProblem(string destination)
    {
        var start = destination.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = destination.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? destination[start..] : destination[start..end];
        if (authority.Contains('@')) return "its address has a user name in it";
        if (authority.StartsWith('[')) return ByIp;
        for (var n = 0; n < authority.Length; n++)
            if (authority[n] == '$' || authority[n] == ':' && n + 1 < authority.Length && !char.IsAsciiDigit(authority[n + 1]))
                return PickedByRequest;
        string host;
        try
        {
            var uri = new Uri(destination, UriKind.Absolute);
            if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) return ByIp;
            if (uri.HostNameType is not UriHostNameType.Dns) return NotAName;
            host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        }
        catch (UriFormatException)
        {
            // A name the URL parser takes but IDNA refuses (a fullwidth solidus, a joiner…).
            return NotAName;
        }
        var labels = host.Split('.');
        if (labels.All(l => l.Length > 0 && (l.All(char.IsAsciiDigit) || l.StartsWith("0x", StringComparison.Ordinal)))) return ByIp;
        if (labels.Length < 2 || PrivateSuffixes.Any(p => host.EndsWith(p, StringComparison.Ordinal)))
            return $"{host} is a name only a private network has, and Gitberth proxies a rewrite only to a public site";
        return null;
    }

    private const string ByIp = "it goes to an IP address, and Gitberth proxies a rewrite only to a site by its name";
    private const string NotAName = "its address isn't a site's name Gitberth can read";
    private const string PickedByRequest = "the request would pick the site it's proxied to";

    /// <summary>
    /// Whether a rewrite's other site is all in its first part, as text: its scheme, its host and its port, before any part
    /// of the request (a :name, a $1, a has value), which can only come after the /, ? or # that ends them. A part in the
    /// host or the port (":8080" read as a named part, say) would let each request pick a site of its own.
    /// </summary>
    internal static bool AuthorityFixed(IReadOnlyList<RoutePart> parts)
    {
        if (parts.Count == 0 || parts[0].Var is not null) return false;
        var text = parts[0].Text;
        var start = text.IndexOf("://", StringComparison.Ordinal);
        return start >= 0 && (parts.Count == 1 || text.IndexOfAny(['/', '?', '#'], start + 3) >= 0);
    }

    // Names no public site has: the reserved ones, and what home routers and companies give their own networks.
    private static readonly string[] PrivateSuffixes =
        [".localhost", ".local", ".internal", ".lan", ".home", ".arpa", ".localdomain", ".intranet", ".corp", ".private", ".invalid", ".test", ".example"];

    internal static bool IsAbsolute(string destination) =>
        Uri.TryCreate(destination, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0
        && (destination.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || destination.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A destination as nginx parts (Vercel's replaceSegments): :name for a part of the source or a condition's value, and
    /// $1, $2… for the source's groups by number. A rewrite whose path (and host and fragment) uses no named part gets every
    /// named part in its query, unless the query names it already.
    /// </summary>
    private static List<RoutePart>? Template(string destination, Segments segments, bool isRedirect, string what, List<string> skipped)
    {
        var (origin, path, query, hash) = SplitUrl(destination);
        var named = Named(segments);
        bool Uses(string text) => ParamRef().Matches(text).Any(m => named.ContainsKey(m.Groups[1].Value));
        var parts = new List<RoutePart>();
        parts.AddRange(Parts(origin, segments, segmentsOnly: false));
        parts.AddRange(Parts(path, segments, segmentsOnly: false));
        var queryParts = query is null ? new List<RoutePart>() : Parts(query, segments, segmentsOnly: false);
        if (!isRedirect && !Uses(origin) && !Uses(path) && !Uses(hash ?? ""))
        {
            var keys = (query ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')[0]).ToHashSet(StringComparer.Ordinal);
            foreach (var (name, variable) in named.Where(n => !keys.Contains(n.Key)))
            {
                if (queryParts.Count > 0) queryParts.Add(new RoutePart("&"));
                queryParts.Add(new RoutePart(Uri.EscapeDataString(name) + "="));
                queryParts.Add(RoutePart.Of(variable));
            }
        }
        if (queryParts.Count > 0 || query is not null)
        {
            parts.Add(new RoutePart("?"));
            parts.AddRange(queryParts);
        }
        // A fragment never reaches a server: only a redirect's Location takes one.
        if (hash is not null)
        {
            if (!isRedirect)
            {
                skipped.Add($"Skipped: the fragment of {what}'s destination: a rewrite has no browser to give it to. The rest of the rule applies.");
            }
            else
            {
                parts.Add(new RoutePart("#"));
                parts.AddRange(Parts(hash, segments, segmentsOnly: false));
            }
        }
        return Merge(parts);
    }

    /// <summary>The names a destination can use: the source's named parts, and the conditions' values.</summary>
    private static Dictionary<string, string> Named(Segments segments)
    {
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < segments.Groups.Count; i++)
            if (segments.Groups[i] is { } name) named.TryAdd(name, $"{segments.Prefix}_{i + 1}");
        foreach (var (name, variable) in segments.Conditions) named.TryAdd(name, variable);
        return named;
    }

    /// <summary>Text with :name and $1 in it, as parts. <paramref name="segmentsOnly"/>: only :name (a header value), as Vercel's.</summary>
    private static List<RoutePart> Parts(string text, Segments segments, bool segmentsOnly)
    {
        var named = Named(segments);
        var parts = new List<RoutePart>();
        var at = 0;
        foreach (Match m in (segmentsOnly ? ParamRef() : RefOrGroup()).Matches(text))
        {
            string? variable = null;
            if (m.Groups[1].Success && named.TryGetValue(m.Groups[1].Value, out var v)) variable = v;
            else if (m.Groups.Count > 3 && m.Groups[3].Success && int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number >= 1 && number <= segments.Groups.Count) variable = $"{segments.Prefix}_{number}";
            if (variable is null) continue;
            if (m.Index > at) parts.Add(new RoutePart(text[at..m.Index]));
            parts.Add(RoutePart.Of(variable));
            at = m.Index + m.Length;
        }
        if (at < text.Length) parts.Add(new RoutePart(text[at..]));
        return parts;
    }

    private static List<RoutePart> Merge(List<RoutePart> parts)
    {
        var merged = new List<RoutePart>();
        foreach (var part in parts)
        {
            if (part.Var is null && part.Text.Length == 0) continue;
            if (part.Var is null && merged.Count > 0 && merged[^1].Var is null) merged[^1] = new RoutePart(merged[^1].Text + part.Text);
            else merged.Add(part);
        }
        return merged;
    }

    /// <summary>A destination as its scheme and host (empty for a path), path, query (after ?) and fragment (after #).</summary>
    private static (string Origin, string Path, string? Query, string? Hash) SplitUrl(string destination)
    {
        var origin = "";
        var rest = destination;
        if (IsAbsolute(destination))
        {
            var start = destination.IndexOf("//", StringComparison.Ordinal) + 2;
            var end = destination.IndexOfAny(['/', '?', '#'], start);
            origin = end < 0 ? destination : destination[..end];
            rest = end < 0 ? "" : destination[end..];
        }
        string? hash = null;
        var h = rest.IndexOf('#');
        if (h >= 0) (rest, hash) = (rest[..h], rest[(h + 1)..]);
        string? query = null;
        var q = rest.IndexOf('?');
        if (q >= 0) (rest, query) = (rest[..q], rest[(q + 1)..]);
        return (origin, rest, query, hash);
    }

    // ---- the older routes ----

    /// <summary>
    /// The older routes, in order, by Vercel's phases: before any handle, redirects (a 3xx status with a Location header)
    /// and answers with a status apply before the files, and rewrites after them, as rewrites do; after handle
    /// "filesystem" (or "miss", "rewrite", "resource") each applies only once the files have nothing at the address; after
    /// "hit", headers apply to answers that aren't errors; after "error", headers apply to errors, and a route with a
    /// destination is the page for its status's errors. A route's headers apply where it matches. methods limits it to
    /// those methods; caseSensitive true makes src match case; check makes no difference (a rewrite's destination is
    /// always looked up first).
    /// </summary>
    private static void LegacyRoutes(JsonElement routes, List<RedirectRule> redirects, List<RewriteRule> rewrites, List<HeaderRule> headers, List<ErrorRule> errors,
        List<string> skipped)
    {
        string? phase = null;
        var n = 0;
        foreach (var route in routes.EnumerateArray())
        {
            n++;
            var what = $"routes #{n}";
            if (route.ValueKind != JsonValueKind.Object) { skipped.Add($"Skipped: {what}: it isn't an object."); continue; }
            if (route.TryGetProperty("handle", out var handleValue) && handleValue.ValueKind != JsonValueKind.Null)
            {
                var handle = handleValue.ValueKind == JsonValueKind.String ? handleValue.GetString() : null;
                if (handle is null || !Phases.Contains(handle))
                {
                    skipped.Add($"Skipped: {what}: handle {(handle is null ? "isn't text" : $"\"{handle}\" isn't one of Vercel's phases")}, so the routes after it stay in the phase before it.");
                    continue;
                }
                phase = handle;
                if (route.EnumerateObject().Any(p => p.Name != "handle"))
                    skipped.Add($"Skipped: {what}'s src, dest and status: a handle entry starts the \"{handle}\" phase, which is all Gitberth reads of it.");
                continue;
            }
            if (rewrites.Count + redirects.Count + headers.Count + errors.Count >= 4 * MaxRules) { skipped.Add($"Skipped: routes from #{n} on: that's more rules than Gitberth takes."); break; }
            LegacyRoute(route, what, phase, redirects, rewrites, headers, errors, skipped);
        }
    }

    private static readonly HashSet<string> RouteKeys = new(StringComparer.Ordinal)
    {
        "src", "source", "dest", "destination", "headers", "status", "statusCode", "continue", "has", "missing", "methods", "check", "caseSensitive",
    };

    private static void LegacyRoute(JsonElement route, string what, string? phase, List<RedirectRule> redirects, List<RewriteRule> rewrites, List<HeaderRule> headers,
        List<ErrorRule> errors, List<string> skipped)
    {
        var unknown = route.EnumerateObject().Select(p => p.Name).FirstOrDefault(k => !RouteKeys.Contains(k));
        if (unknown is not null)
        {
            skipped.Add($"Skipped: {what}: Gitberth reads src, dest, headers, status, methods, has, missing, continue, check and caseSensitive, not {unknown}.");
            return;
        }
        var src = Str(route, "src") ?? Str(route, "source");
        if (src is null) { skipped.Add($"Skipped: {what}: it has no src."); return; }
        var dest = Str(route, "dest") ?? Str(route, "destination");
        int? status = null;
        if ((route.TryGetProperty("status", out var s) || route.TryGetProperty("statusCode", out s)) && s.ValueKind != JsonValueKind.Null)
        {
            if (s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out var code)) { skipped.Add($"Skipped: {what}: its status isn't a number."); return; }
            status = code;
        }
        var keepGoing = route.TryGetProperty("continue", out var c) && c.ValueKind == JsonValueKind.True;
        var caseSensitive = route.TryGetProperty("caseSensitive", out var cs) && cs.ValueKind == JsonValueKind.True;
        var set = new List<(string Key, string Value)>();
        if (route.TryGetProperty("headers", out var h) && h.ValueKind != JsonValueKind.Null)
        {
            if (h.ValueKind != JsonValueKind.Object) { skipped.Add($"Skipped: {what}: its headers aren't an object."); return; }
            foreach (var p in h.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) set.Add((p.Name, p.Value.GetString()!));
                else skipped.Add($"Skipped: the header {p.Name} in {what}: its value isn't text.");
            }
        }
        var location = set.FirstOrDefault(x => x.Key.Equals("Location", StringComparison.OrdinalIgnoreCase)).Value;
        set.RemoveAll(x => x.Key.Equals("Location", StringComparison.OrdinalIgnoreCase));

        List<string>? methods = null;
        if (route.TryGetProperty("methods", out var m) && m.ValueKind != JsonValueKind.Null)
        {
            if (m.ValueKind != JsonValueKind.Array || m.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || !MethodName().IsMatch(x.GetString()!)))
            {
                skipped.Add($"Skipped: {what}: its methods aren't a list of HTTP methods, like GET and POST.");
                return;
            }
            methods = m.EnumerateArray().Select(x => x.GetString()!).Distinct(StringComparer.Ordinal).ToList();
            if (methods.Count == 0) { skipped.Add($"Skipped: {what}: its methods list is empty, so it never applies."); return; }
        }

        // What the route does, and where.
        string kind;
        string? why = null;
        if (location is not null)
        {
            kind = "redirect";
            if (status is not int code || !IsRedirect(code)) why = "a Location header goes with a 301, 302, 303, 307 or 308 status";
            else if (dest is not null) why = "it has both a dest and a Location header";
            else if (keepGoing) why = "a redirect with continue changes the answer the routes after it make, which Gitberth doesn't follow";
        }
        else if (dest is not null)
        {
            kind = "rewrite";
            if (keepGoing) why = "with continue, a dest changes the path the routes after it see, which Gitberth's rules don't follow";
            else if (status is int code && IsRedirect(code)) why = "its 3xx status has no Location header, which a redirect needs";
            else if (status is int other && !IsAnswer(other)) why = "its status isn't one Gitberth answers with (200 to 559)";
        }
        else if (status is not null)
        {
            kind = "status";
            if (keepGoing) why = "with continue, a status changes the answer the routes after it make, which Gitberth doesn't follow";
            else if (IsRedirect(status.Value)) why = "its 3xx status has no Location header, which a redirect needs";
            else if (!IsAnswer(status.Value)) why = "its status isn't one Gitberth answers with (200 to 559)";
        }
        else if (set.Count > 0)
        {
            kind = "headers";
        }
        else
        {
            skipped.Add($"Skipped: {what}: it has no dest, status or headers, so it does nothing Gitberth can apply.");
            return;
        }
        // Each phase takes what it can.
        why ??= (phase, kind) switch
        {
            ("hit", not "headers") => "in the hit phase Gitberth only sets headers: a file was found",
            ("error", "redirect" or "status") => "in the error phase Gitberth takes error pages (a dest) and headers",
            ("error", "rewrite") when status is int e && e < 400 => "an error page's status is the error's, from 400 to 559",
            ("error", "rewrite") when IsAbsolute(dest!) => "an error page is a path of the app's, not another site",
            _ => null,
        };
        if (why is not null) { skipped.Add($"Skipped: {what}: {why}."); return; }

        // The match, made for each rule it becomes: each has groups of its own.
        (RouteMatch Match, Segments Segments)? Build(string prefix)
        {
            var anchored = (src.StartsWith('^') ? "" : "^") + src + (src.EndsWith('$') ? "" : "$");
            var (numbered, groups) = NumberGroups(anchored, prefix);
            // Vercel also matches the path without its first /, and case-insensitively unless caseSensitive is true.
            var regex = (caseSensitive ? "" : "(?i)") + "^/?(?:" + numbered[1..] + ")";
            if (RegexProblem(regex) is { } bad) { skipped.Add($"Skipped: {what}: its src isn't a pattern Gitberth can use ({bad})."); return null; }
            var conditions = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Conditions(route, "has", prefix, conditions, what, skipped) is not { } has || Conditions(route, "missing", prefix, null, what, skipped) is not { } missing) return null;
            if (methods is not null) has.Add(new RouteCondition(RouteField.Method, null, string.Join('|', methods.Select(Literal))));
            return (new RouteMatch(src, regex, has, missing), new Segments(groups, prefix, conditions));
        }

        var afterFiles = phase is not null;
        switch (kind)
        {
            case "redirect":
            {
                if (CheckDestination(location, what, skipped) is not { } target) return;
                if (afterFiles)
                {
                    if (Build($"gb_w{rewrites.Count + 1}") is not var (match, segments)) return;
                    rewrites.Add(new RewriteRule(match, LegacyParts(target, segments), External: false, status, Redirect: true));
                }
                else
                {
                    if (Build($"gb_r{redirects.Count + 1}") is not var (match, segments)) return;
                    redirects.Add(new RedirectRule(match, LegacyParts(target, segments), status!.Value));
                }
                break;
            }
            case "rewrite":
            {
                if (CheckDestination(dest, what, skipped) is not { } target) return;
                if (phase == "error")
                {
                    if (Build($"gb_e{errors.Count + 1}") is not var (match, segments)) return;
                    errors.Add(new ErrorRule(match, LegacyParts(target, segments), status));
                }
                else
                {
                    if (Build($"gb_w{rewrites.Count + 1}") is not var (match, segments)) return;
                    var parts = LegacyParts(target, segments);
                    if (IsAbsolute(target) && (ProxyProblem(target) ?? (AuthorityFixed(parts) ? null : PickedByRequest)) is { } problem)
                    {
                        skipped.Add($"Skipped: {what}: {problem}.");
                        return;
                    }
                    rewrites.Add(new RewriteRule(match, parts, IsAbsolute(target), status));
                }
                break;
            }
            case "status":
            {
                if (afterFiles)
                {
                    if (Build($"gb_w{rewrites.Count + 1}") is not var (match, _)) return;
                    rewrites.Add(new RewriteRule(match, [], External: false, status));
                }
                else
                {
                    if (Build($"gb_r{redirects.Count + 1}") is not var (match, _)) return;
                    redirects.Add(new RedirectRule(match, [], status!.Value));
                }
                break;
            }
        }
        if (set.Count == 0) return;
        if (Build($"gb_h{headers.Count + 1}") is not var (headerMatch, headerSegments)) return;
        var when = phase switch { "hit" => HeaderWhen.Hit, "error" => HeaderWhen.Error, _ => HeaderWhen.Always };
        var list = set.Select(x => Header(x.Key, x.Value, headerSegments, legacy: true, when, what, skipped)).OfType<RouteHeader>().ToList();
        if (list.Count > 0) headers.Add(new HeaderRule(headerMatch, list, when));
    }

    /// <summary>A routes destination: $1 for a group by number, $name for one by name.</summary>
    private static List<RoutePart> LegacyParts(string text, Segments segments)
    {
        var parts = new List<RoutePart>();
        var at = 0;
        foreach (Match m in LegacyRef().Matches(text))
        {
            string? variable = null;
            if (int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                if (number >= 1 && number <= segments.Groups.Count) variable = $"{segments.Prefix}_{number}";
            }
            else
            {
                var name = m.Groups[1].Value;
                var index = segments.Groups.ToList().IndexOf(name);
                if (index >= 0) variable = $"{segments.Prefix}_{index + 1}";
                else if (segments.Conditions.TryGetValue(name, out var v)) variable = v;
            }
            if (variable is null) continue;
            if (m.Index > at) parts.Add(new RoutePart(text[at..m.Index]));
            parts.Add(RoutePart.Of(variable));
            at = m.Index + m.Length;
        }
        if (at < text.Length) parts.Add(new RoutePart(text[at..]));
        return Merge(parts);
    }

    /// <summary>
    /// A regex with every capturing group named &lt;prefix&gt;_N in the order they open, as both PCRE and JavaScript number
    /// them, and the names the groups had (null for an unnamed one).
    /// </summary>
    internal static (string Regex, List<string?> Groups) NumberGroups(string pattern, string prefix)
    {
        var sb = new StringBuilder();
        var groups = new List<string?>();
        var at = 0;
        foreach (var (start, length, name) in Scan(pattern).Groups)
        {
            // A name nginx can't take (a number, a balancing group) stays as it is, for RegexProblem to say so.
            if (name is not null && !GroupName().IsMatch(name)) continue;
            groups.Add(name);
            sb.Append(pattern, at, start - at).Append($"(?<{prefix}_{groups.Count}>");
            at = start + length;
        }
        return (sb.Append(pattern, at, pattern.Length - at).ToString(), groups);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"([.+*?=^!:${}()[\]|/\\])")]
    private static partial Regex RegexSpecial();

    [GeneratedRegex("^[A-Za-z0-9-]{1,128}$")]
    private static partial Regex HeaderName();

    [GeneratedRegex(@"^[A-Za-z0-9._~-]{1,128}$")]
    private static partial Regex KeyName();

    [GeneratedRegex("^[A-Za-z0-9_]+$")]
    private static partial Regex ParamName();

    // What nginx's PCRE2 takes as a group's name.
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex GroupName();

    // The names Gitberth gives groups in a regex it checks: a source's and a route's by number (gb_r1_2), a has value's after
    // its own (gb_r1_h_slug). None is a variable Gitberth or nginx has otherwise.
    [GeneratedRegex("^gb_[rwhe][0-9]+_(?:[0-9]+|h_[A-Za-z_][A-Za-z0-9_]*)$")]
    private static partial Regex OwnGroupName();

    // An HTTP method, as routes' methods name them.
    [GeneratedRegex("^[A-Za-z]{1,32}$")]
    private static partial Regex MethodName();

    // :name, with path-to-regexp's optional modifier (which a single value ignores).
    [GeneratedRegex(@":([A-Za-z0-9_]+)([*+?])?")]
    private static partial Regex ParamRef();

    [GeneratedRegex(@":([A-Za-z0-9_]+)([*+?])?|\$(\d+)")]
    private static partial Regex RefOrGroup();

    [GeneratedRegex(@"\$(\d+|[A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex LegacyRef();
}
