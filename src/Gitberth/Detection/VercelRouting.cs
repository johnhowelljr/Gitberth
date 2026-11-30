using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gitberth.Detection;

/// <summary>Where a has or missing item looks.</summary>
public enum RouteField { Host, Header, Query, Cookie }

/// <summary>A piece of a destination or a header value: text as written, or the value an nginx variable holds.</summary>
/// <param name="Var">The variable (gb_r1_1, host, http_x_user): a part of the path a rule matched, or a condition's value. Null for text.</param>
public sealed record RoutePart(string Text, string? Var = null)
{
    public static RoutePart Of(string variable) => new("", variable);
}

/// <summary>One has or missing item, ready for nginx.</summary>
/// <param name="Key">The header (lower case), query or cookie name; null for the host.</param>
/// <param name="Regex">The pattern the whole value must match, its named groups renamed after nginx variables; null: present is enough.</param>
/// <param name="Capture">The variable a query or cookie value is read into (unique to the item), so a destination can use it.</param>
public sealed record RouteCondition(RouteField Field, string? Key, string? Regex, string? Capture = null);

/// <summary>Which requests a rule takes.</summary>
/// <param name="Source">The source as vercel.json writes it, for messages.</param>
/// <param name="Regex">The path regex, anchored, every group named after an nginx variable (gb_r1_1).</param>
public sealed record RouteMatch(string Source, string Regex, IReadOnlyList<RouteCondition> Has, IReadOnlyList<RouteCondition> Missing);

/// <summary>A redirect: the destination, and the status it answers with (301, 302, 303, 307 or 308).</summary>
public sealed record RedirectRule(RouteMatch Match, IReadOnlyList<RoutePart> Destination, int Status);

/// <summary>A rewrite: to a path of the app, or, <paramref name="External"/>, to an absolute URL, which is proxied.</summary>
public sealed record RewriteRule(RouteMatch Match, IReadOnlyList<RoutePart> Destination, bool External);

/// <summary>Headers set on every response a source matches.</summary>
public sealed record HeaderRule(RouteMatch Match, IReadOnlyList<RouteHeader> Headers);

public sealed record RouteHeader(string Key, IReadOnlyList<RoutePart> Value);

/// <summary>
/// The routing in an app's vercel.json, with Vercel's meaning, ready for nginx (<see cref="NginxRouting"/>). Anything that
/// can't be done is in <see cref="Skipped"/>, one line each, for the deploy log: no rule is ever dropped silently.
/// </summary>
/// <param name="CleanUrls">cleanUrls: /about.html and /about/index.html redirect to /about, which serves about.html.</param>
/// <param name="TrailingSlash">trailingSlash: true adds a slash to addresses without a file extension, false takes it off; null leaves both.</param>
public sealed record RoutingRules(IReadOnlyList<RedirectRule> Redirects, IReadOnlyList<RewriteRule> Rewrites, IReadOnlyList<HeaderRule> Headers,
    bool CleanUrls, bool? TrailingSlash, IReadOnlyList<string> Skipped)
{
    public static RoutingRules None { get; } = new([], [], [], false, null, []);

    /// <summary>Whether there's anything to apply.</summary>
    public bool Any => Redirects.Count > 0 || Rewrites.Count > 0 || Headers.Count > 0 || CleanUrls || TrailingSlash is not null;

    /// <summary>What the rules are, in a few words: "2 redirects, 1 rewrite, 3 header rules and clean URLs".</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Redirects.Count > 0) parts.Add(Count(Redirects.Count, "redirect"));
            if (Rewrites.Count > 0) parts.Add(Count(Rewrites.Count, "rewrite"));
            if (Headers.Count > 0) parts.Add(Count(Headers.Count, "header rule"));
            if (CleanUrls) parts.Add("clean URLs");
            if (TrailingSlash is bool slash) parts.Add(slash ? "trailing slashes added" : "trailing slashes taken off");
            return parts.Count <= 1 ? string.Concat(parts) : string.Join(", ", parts[..^1]) + " and " + parts[^1];
        }
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
}

/// <summary>
/// Reads vercel.json's redirects, rewrites, headers, cleanUrls and trailingSlash (and the simple shapes of the older
/// routes) the way Vercel does (@vercel/routing-utils): sources are path-to-regexp 6 patterns, strict and case-sensitive,
/// with "/" as the only delimiter; has and missing look at the host, a header, a query value or a cookie; a redirect is
/// 308 when permanent (the default) and 307 when not, unless statusCode says otherwise; a rewrite to an absolute URL is
/// proxied; a rewrite whose destination path uses none of the source's named parts gets them in its query.
/// </summary>
public static partial class VercelRouting
{
    /// <summary>More rules than this of one kind are left out (Vercel takes 1,024 too).</summary>
    public const int MaxRules = 1024;

    /// <summary>The routing JSON an image's label carries at most: it goes on docker build's command line.</summary>
    public const int MaxLabelChars = 64 * 1024;

    /// <summary>The keys that are routing, and travel with the image.</summary>
    internal static readonly string[] Keys = ["redirects", "rewrites", "headers", "cleanUrls", "trailingSlash", "routes"];

    private const int MaxConditions = 20;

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
    }

    internal static RoutingRules Parse(JsonElement root)
    {
        var skipped = new List<string>();
        var redirects = new List<RedirectRule>();
        var rewrites = new List<RewriteRule>();
        var headers = new List<HeaderRule>();
        var hasNew = Keys.Take(5).Any(k => root.TryGetProperty(k, out var v) && v.ValueKind != JsonValueKind.Null);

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

        if (root.TryGetProperty("routes", out var routes) && routes.ValueKind != JsonValueKind.Null)
        {
            if (hasNew)
                skipped.Add("Skipped: routes: Vercel refuses it next to redirects, rewrites, headers, cleanUrls or trailingSlash, so Gitberth uses those.");
            else if (routes.ValueKind != JsonValueKind.Array)
                skipped.Add("Skipped: routes: it isn't a list.");
            else
                LegacyRoutes(routes, redirects, rewrites, headers, skipped);
        }
        return new RoutingRules(redirects, rewrites, headers, cleanUrls, trailingSlash, skipped);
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
            if (code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out status) || status is not (301 or 302 or 303 or 307 or 308))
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
        if (e.TryGetProperty("statusCode", out var code) && code.ValueKind != JsonValueKind.Null)
        {
            skipped.Add($"Skipped: {what}: a rewrite with its own statusCode isn't something Gitberth can do.");
            return null;
        }
        if (Template(destination, segments, isRedirect: false, what, skipped) is not { } parts) return null;
        return new RewriteRule(match, parts, External: IsAbsolute(destination));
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
            if (HeaderProblem(key, value) is { } problem)
            {
                skipped.Add($"Skipped: the header {key} in {what}: {problem}");
                continue;
            }
            headers.Add(new RouteHeader(key, Parts(value, segments, segmentsOnly: true)));
        }
        return headers.Count == 0 ? null : new HeaderRule(match, headers);
    }

    /// <summary>Why a header can't be set by Gitberth's nginx, or null when it can.</summary>
    internal static string? HeaderProblem(string key, string value) =>
        !HeaderName().IsMatch(key) ? "its name can only have letters, digits and dashes."
        : NginxOwned.Contains(key) ? "nginx sets it itself."
        : value.Length > 8192 ? "its value is longer than 8,192 characters."
        : value.Any(char.IsControl) ? "its value has a line break or another control character."
        : null;

    private static readonly HashSet<string> NginxOwned = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive", "Upgrade", "Date", "Server", "Location",
    };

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
                if (value.ValueKind != JsonValueKind.String)
                {
                    skipped.Add($"Skipped: {what}: its {name} {type} item #{j} gives its value as {(value.ValueKind == JsonValueKind.Object ? "an object" : "something other than text")}, which Gitberth can't match yet.");
                    return null;
                }
                var raw = value.GetString()!;
                if (raw.Any(char.IsControl) || RegexProblem("^(?:" + raw + ")$") is { } bad)
                {
                    skipped.Add($"Skipped: {what}: its {name} {type} item #{j}'s value isn't a pattern Gitberth can use.");
                    return null;
                }
                // Named groups give the destination their values (:sub); unnamed ones are only matched. Each is renamed, in
                // either spelling, so none takes the name of one of nginx's variables ($host) or Gitberth's ($gb_up).
                valueRegex = NamedGroup().Replace(raw, m =>
                {
                    var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    var variable = $"{prefix}_h_{name}";
                    captures?.TryAdd(name, variable);
                    return $"(?<{variable}>";
                });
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
                if (InnerNamedGroup().IsMatch(pattern.ToString())) throw new FormatException($"its pattern at {i} names a group, which Gitberth can't number the way Vercel does.");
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

    /// <summary>Why .NET can't compile a pattern (PCRE and JavaScript agree with it on everything vercel.json uses), or null.</summary>
    internal static string? RegexProblem(string pattern)
    {
        if (pattern.Contains('\n') || pattern.Contains('\r') || pattern.Contains('\0')) return "it has a line break";
        // PCRE's verbs and conditionals, and .NET's balancing groups, are no JavaScript.
        if (pattern.Contains("(*", StringComparison.Ordinal) || pattern.Contains("(?(", StringComparison.Ordinal)) return "it uses PCRE-only syntax";
        try
        {
            _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
            return null;
        }
        catch (ArgumentException ex)
        {
            var why = ex.Message.Split('\n')[0].Trim();
            return why.Length > 160 ? why[..160] + "…" : why;
        }
    }

    // ---- destinations and header values ----

    private static string? Destination(JsonElement e, string what, List<string> skipped)
    {
        var destination = Str(e, "destination");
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

    // ---- the older routes, as far as they map onto the rules above ----

    private static void LegacyRoutes(JsonElement routes, List<RedirectRule> redirects, List<RewriteRule> rewrites, List<HeaderRule> headers, List<string> skipped)
    {
        var n = 0;
        foreach (var route in routes.EnumerateArray())
        {
            n++;
            var what = $"routes #{n}";
            if (route.ValueKind != JsonValueKind.Object) { skipped.Add($"Skipped: {what}: it isn't an object."); continue; }
            // The file system comes before rewrites anyway.
            if (Str(route, "handle") is { } handle)
            {
                if (handle != "filesystem") skipped.Add($"Skipped: {what}: handle \"{handle}\" is Vercel's own step, which Gitberth doesn't have.");
                continue;
            }
            var unknown = route.EnumerateObject().Select(p => p.Name).FirstOrDefault(k => k is not ("src" or "dest" or "headers" or "status" or "continue" or "has" or "missing"));
            if (unknown is not null) { skipped.Add($"Skipped: {what}: Gitberth reads src, dest, headers, status and continue, not {unknown}."); continue; }
            var src = Str(route, "src");
            if (src is null) { skipped.Add($"Skipped: {what}: it has no src."); continue; }
            var dest = Str(route, "dest");
            var status = route.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var code) ? code : (int?)null;
            var keepGoing = route.TryGetProperty("continue", out var c) && c.ValueKind == JsonValueKind.True;
            var set = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (route.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Object)
                foreach (var p in h.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)) set[p.Name] = p.Value.GetString()!;

            var kind = status is >= 300 and < 400 && set.ContainsKey("Location") && dest is null ? "r"
                : dest is not null && status is null && set.Count == 0 && !keepGoing ? "w"
                : dest is null && status is null && set.Count > 0 && keepGoing ? "h"
                : null;
            if (kind is null)
            {
                skipped.Add($"Skipped: {what}: Gitberth takes a redirect (a 3xx status with a Location header), a rewrite (src and dest) or headers with continue, not this mix.");
                continue;
            }
            var prefix = kind switch { "r" => $"gb_r{redirects.Count + 1}", "w" => $"gb_w{rewrites.Count + 1}", _ => $"gb_h{headers.Count + 1}" };
            var anchored = (src.StartsWith('^') ? "" : "^") + src + (src.EndsWith('$') ? "" : "$");
            var (regex, groups) = NumberGroups(anchored, prefix);
            if (RegexProblem(regex) is { } bad) { skipped.Add($"Skipped: {what}: its src isn't a pattern Gitberth can use ({bad})."); continue; }
            var conditions = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Conditions(route, "has", prefix, conditions, what, skipped) is not { } has || Conditions(route, "missing", prefix, null, what, skipped) is not { } missing) continue;
            var match = new RouteMatch(src, regex, has, missing);
            var segments = new Segments(groups, prefix, conditions);
            if (kind == "h")
            {
                var list = new List<RouteHeader>();
                foreach (var (key, value) in set)
                {
                    if (HeaderProblem(key, value) is { } problem) skipped.Add($"Skipped: the header {key} in {what}: {problem}");
                    else list.Add(new RouteHeader(key, LegacyParts(value, segments)));
                }
                if (list.Count > 0) headers.Add(new HeaderRule(match, list));
                continue;
            }
            var target = kind == "r" ? set["Location"] : dest!;
            if (!target.StartsWith('/') && !IsAbsolute(target)) { skipped.Add($"Skipped: {what}: its destination must start with / or be an http or https URL."); continue; }
            if (kind == "r")
            {
                if (status is not (301 or 302 or 303 or 307 or 308)) { skipped.Add($"Skipped: {what}: its status isn't 301, 302, 303, 307 or 308."); continue; }
                redirects.Add(new RedirectRule(match, LegacyParts(target, segments), status.Value));
            }
            else
            {
                rewrites.Add(new RewriteRule(match, LegacyParts(target, segments), IsAbsolute(target)));
            }
        }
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
        var inClass = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                sb.Append(c).Append(pattern[++i]);
                continue;
            }
            if (inClass)
            {
                if (c == ']') inClass = false;
                sb.Append(c);
                continue;
            }
            if (c == '[')
            {
                inClass = true;
                sb.Append(c);
                // A ] right after [ or [^ is a character of the class.
                if (i + 1 < pattern.Length && pattern[i + 1] == '^') sb.Append(pattern[++i]);
                if (i + 1 < pattern.Length && pattern[i + 1] == ']') sb.Append(pattern[++i]);
                continue;
            }
            if (c != '(')
            {
                sb.Append(c);
                continue;
            }
            if (i + 1 < pattern.Length && pattern[i + 1] == '?')
            {
                var named = NamedAt().Match(pattern, i);
                if (named.Success && named.Index == i)
                {
                    groups.Add(named.Groups[1].Value);
                    sb.Append($"(?<{prefix}_{groups.Count}>");
                    i += named.Length - 1;
                    continue;
                }
                sb.Append(c);
                continue;
            }
            groups.Add(null);
            sb.Append($"(?<{prefix}_{groups.Count}>");
        }
        return (sb.ToString(), groups);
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

    // Vercel's namedGroupsRegex: the named groups in a has value. .NET and nginx's PCRE also take (?'name'…).
    [GeneratedRegex(@"\(\?(?:<([a-zA-Z][a-zA-Z0-9_]*)>|'([a-zA-Z][a-zA-Z0-9_]*)')")]
    private static partial Regex NamedGroup();

    [GeneratedRegex(@"\(\?(?:P?<(?![=!])|')")]
    private static partial Regex InnerNamedGroup();

    [GeneratedRegex(@"\G\(\?(?:P?<|')([A-Za-z_][A-Za-z0-9_]*)[>']")]
    private static partial Regex NamedAt();

    // :name, with path-to-regexp's optional modifier (which a single value ignores).
    [GeneratedRegex(@":([A-Za-z0-9_]+)([*+?])?")]
    private static partial Regex ParamRef();

    [GeneratedRegex(@":([A-Za-z0-9_]+)([*+?])?|\$(\d+)")]
    private static partial Regex RefOrGroup();

    [GeneratedRegex(@"\$(\d+|[A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex LegacyRef();
}
