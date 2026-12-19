using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Detection;
using Gitberth.MoveIn.Hosts;

namespace Gitberth.MoveIn.Files;

/// <summary>
/// Netlify's redirects and headers as vercel.json's own routing (what BuildSettings.Routing holds and VercelRouting reads):
/// the publish folder's _redirects and _headers, and netlify.toml's [[redirects]] and [[headers]], _redirects' rules first
/// as Netlify reads them. It's one list of vercel.json's routes, so Netlify's order stays (the first rule that matches
/// wins): the headers; then the rules Netlify forced (! or force = true), which apply even where a file is; then, after
/// {"handle": "filesystem"}, the others, which apply only where no file is, as on Netlify. A path's splat (*) and
/// placeholders (:name) are the route's named groups, which the destination uses as $splat and $name; trailing slashes
/// match either way, as Netlify's do. Query parameters (key=value, key=:name) and Cookie conditions become has items, a
/// domain's rule (https://old.example.com/*) a host item; a 200 to another site is a proxy, a 3xx a redirect, any other
/// status a rewrite answering with it. What can't be done here is left out with a Cant note: Country, Language and Role
/// conditions, rules into Netlify Functions or its image service, a password (Basic-Auth) in _headers, and whatever
/// VercelRouting can't apply. Pure: the files' text in; the deploy reads a repo's files through it too.
/// </summary>
public static class NetlifyRouting
{
    /// <summary>The routing as vercel.json's routes (null when there's none), how many rules it has, and notes on what doesn't come over.</summary>
    public sealed record Result(string? Json, int Rules, IReadOnlyList<MoveNote> Notes);

    /// <summary>The routing in netlify.toml, _redirects and _headers (any of them null when the repo hasn't it).</summary>
    public static Result Convert(string? netlifyToml, string? redirects, string? headers) =>
        FromToml(string.IsNullOrWhiteSpace(netlifyToml) ? null : Toml.Parse(netlifyToml), redirects, headers);

    /// <summary>The routing in a netlify.toml already read (NetlifyFiles reads it once), _redirects and _headers.</summary>
    internal static Result FromToml(Dictionary<string, object?>? toml, string? redirects, string? headers)
    {
        var notes = new List<MoveNote>();
        var rules = RedirectsFile(redirects, notes);
        rules.AddRange(TomlRedirects(toml, notes));
        var blocks = HeadersFile(headers, notes);
        blocks.AddRange(TomlHeaders(toml, notes));

        var headerRoutes = new List<JsonObject>();
        foreach (var block in blocks)
            if (HeaderRoute(block, notes) is { } route)
            {
                if (Problem(route, afterFiles: false) is { } problem) notes.Add(Cant($"The headers for {block.For} ({block.Where}) don't come over: {problem}"));
                else headerRoutes.Add(route);
            }

        var before = new List<JsonObject>();
        var after = new List<JsonObject>();
        var forced = new List<string>();
        var queried = new List<string>();
        foreach (var rule in rules)
        {
            if (rule.Problem is not null)
            {
                notes.Add(Cant(rule.Problem));
                continue;
            }
            var routes = Routes(rule, notes);
            if (routes.Count == 0) continue;
            var problem = routes.Select(r => Problem(r, afterFiles: !rule.Force)).FirstOrDefault(p => p is not null);
            if (problem is not null)
            {
                notes.Add(Cant($"{What(rule)} doesn't come over: {problem}"));
                continue;
            }
            (rule.Force ? before : after).AddRange(routes);
            if (rule.Signed)
                notes.Add(Cant($"{What(rule)} signed its requests for the site behind it (signed): here they go unsigned."));
            if (rule.ProxyHeaders)
                notes.Add(Cant($"{What(rule)} sent headers of its own with each request ([redirects.headers]): here it doesn't."));
            if (rule.Force && !IsRedirect(rule.Status)) forced.Add(rule.From);
            if (rule.Query.Count > 0) queried.Add(rule.From);
        }
        if (forced.Count > 0)
            notes.Add(Info($"On Netlify the {Plural(forced.Count, "rewrite")} of {Words(forced)} {(forced.Count == 1 ? "was" : "were")} forced (!), so even a file at the address gave way: here a file there is served first, as for any rewrite."));
        if (queried.Count > 0)
            notes.Add(Info($"The {Plural(queried.Count, "rule")} for {Words(queried)} {(queried.Count == 1 ? "matches" : "match")} on query parameters: here {(queried.Count == 1 ? "it matches" : "they match")} whenever those are there, other parameters or not."));

        var all = new JsonArray();
        foreach (var route in headerRoutes.Concat(before)) all.Add(route);
        if (after.Count > 0)
        {
            all.Add(new JsonObject { ["handle"] = "filesystem" });
            foreach (var route in after) all.Add(route);
        }
        var count = headerRoutes.Count + before.Count + after.Count;
        return new Result(count == 0 ? null : new JsonObject { ["routes"] = all }.ToJsonString(), count, notes);
    }

    // ---- the files ----

    /// <summary>
    /// One of Netlify's redirect rules, from either file. Where says which, for the notes ("_redirects line 3"); Problem,
    /// the note for one Gitberth couldn't read (in its place, so the notes keep the files' order).
    /// </summary>
    private sealed record Rule(string Where, string From, string To, int Status, bool Force, List<(string Key, string Value)> Query,
        Dictionary<string, List<string>> Conditions, bool Signed = false, bool ProxyHeaders = false, string? Problem = null)
    {
        public static Rule Unread(string where, string problem) => new(where, "", "", 0, false, [], new(), Problem: problem);
    }

    /// <summary>One path's headers, from either file, in their order (a name may come more than once).</summary>
    private sealed record Block(string Where, string For, List<(string Name, string Value)> Values);

    // _redirects: "from [key=value…] to [status][!] [Condition=a,b…]" a line, # comments.
    private static List<Rule> RedirectsFile(string? text, List<MoveNote> notes)
    {
        var rules = new List<Rule>();
        if (string.IsNullOrWhiteSpace(text)) return rules;
        var n = 0;
        foreach (var raw in text.Split('\n'))
        {
            n++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var where = $"_redirects line {n}";
            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).ToList();
            var comment = tokens.FindIndex(t => t.StartsWith('#'));
            if (comment >= 0) tokens.RemoveRange(comment, tokens.Count - comment);
            var from = tokens[0];
            var to = tokens.FindIndex(1, IsDestination);
            if (to < 0)
            {
                rules.Add(Rule.Unread(where, $"The rule for {from} ({where}) doesn't come over: it has no destination starting with /, http:// or https://."));
                continue;
            }
            var query = new List<(string, string)>();
            var unreadable = tokens.Skip(1).Take(to - 1).FirstOrDefault(t => t.IndexOf('=') <= 0);
            foreach (var token in tokens.Skip(1).Take(to - 1).Where(t => t.IndexOf('=') > 0))
                query.Add((token[..token.IndexOf('=')], token[(token.IndexOf('=') + 1)..]));
            var rest = tokens.Skip(to + 1).ToList();
            var (status, force) = (301, false);
            if (rest.Count > 0 && StatusOf(rest[0]) is { } parsed)
            {
                (status, force) = parsed;
                rest.RemoveAt(0);
            }
            var conditions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in rest)
            {
                var eq = token.IndexOf('=');
                if (eq <= 0)
                {
                    unreadable ??= token;
                    continue;
                }
                conditions[token[..eq]] = token[(eq + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            }
            if (unreadable is not null)
            {
                rules.Add(Rule.Unread(where, $"The rule for {from} ({where}) doesn't come over: Gitberth can't read \"{unreadable}\" in it (a status, key=value or Condition=value)."));
                continue;
            }
            rules.Add(new Rule(where, from, tokens[to], status, force, query, conditions));
        }
        return rules;
    }

    private static bool IsDestination(string token) => token.StartsWith('/') || IsUrl(token);

    private static bool IsUrl(string text) =>
        text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    // A status as _redirects writes it: three digits, and ! when it's forced.
    private static (int Status, bool Force)? StatusOf(string token)
    {
        var force = token.EndsWith('!');
        var digits = force ? token[..^1] : token;
        return digits.Length == 3 && digits.All(char.IsAsciiDigit) ? (int.Parse(digits, CultureInfo.InvariantCulture), force) : null;
    }

    // netlify.toml's [[redirects]]: from, to, status (301), force, query = {key = "value"}, conditions = {Country = [...]},
    // signed, and [redirects.headers] for a proxy.
    private static List<Rule> TomlRedirects(Dictionary<string, object?>? toml, List<MoveNote> notes)
    {
        var rules = new List<Rule>();
        if (Toml.Get(toml, "redirects") is not List<object?> list) return rules;
        var n = 0;
        foreach (var item in list)
        {
            n++;
            var where = $"netlify.toml's [[redirects]] #{n}";
            if (item is not Dictionary<string, object?> t) continue;
            var from = Toml.String(t, "from")?.Trim();
            var to = Toml.String(t, "to")?.Trim();
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
            {
                rules.Add(Rule.Unread(where, $"{where} doesn't come over: it needs a from and a to."));
                continue;
            }
            int status;
            switch (Toml.Get(t, "status"))
            {
                case null:
                    status = 301;
                    break;
                case long l when l is >= 100 and <= 999:
                    status = (int)l;
                    break;
                default:
                    rules.Add(Rule.Unread(where, $"The rule for {from} ({where}) doesn't come over: its status isn't a number Gitberth can read."));
                    continue;
            }
            var query = Toml.Table(t, "query") is { } q ? q.Select(p => (p.Key, Scalar(p.Value))).Where(p => p.Item2 is not null).Select(p => (p.Key, p.Item2!)).ToList() : [];
            var conditions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (Toml.Table(t, "conditions") is { } given)
                foreach (var (key, value) in given)
                    conditions[key] = value switch
                    {
                        List<object?> values => values.Select(Scalar).OfType<string>().ToList(),
                        _ => Scalar(value) is { } one ? one.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : [],
                    };
            rules.Add(new Rule(where, from, to, status, Toml.Get(t, "force") is true, query, conditions,
                Signed: Toml.Get(t, "signed") is string { Length: > 0 }, ProxyHeaders: Toml.Table(t, "headers") is { Count: > 0 }));
        }
        return rules;
    }

    // _headers: a path on a line of its own, then "Name: value" lines (indented), # comments.
    private static List<Block> HeadersFile(string? text, List<MoveNote> notes)
    {
        var blocks = new List<Block>();
        if (string.IsNullOrWhiteSpace(text)) return blocks;
        Block? current = null;
        var n = 0;
        foreach (var raw in text.Split('\n'))
        {
            n++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith('/') || IsUrl(line))
            {
                current = new Block($"_headers line {n}", line, []);
                blocks.Add(current);
                continue;
            }
            var colon = line.IndexOf(':');
            if (current is null || colon <= 0 || line[(colon + 1)..].Trim().Length == 0)
            {
                // Never the line itself: it may be a password (Basic-Auth: user:password).
                notes.Add(Cant($"_headers line {n} doesn't come over: Gitberth reads a path, then \"Name: value\" lines under it."));
                continue;
            }
            current.Values.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return blocks;
    }

    // netlify.toml's [[headers]]: for, and [headers.values] (a value may be a list, or span lines).
    private static List<Block> TomlHeaders(Dictionary<string, object?>? toml, List<MoveNote> notes)
    {
        var blocks = new List<Block>();
        if (Toml.Get(toml, "headers") is not List<object?> list) return blocks;
        var n = 0;
        foreach (var item in list)
        {
            n++;
            var where = $"netlify.toml's [[headers]] #{n}";
            if (item is not Dictionary<string, object?> t) continue;
            if (Toml.String(t, "for")?.Trim() is not { Length: > 0 } path)
            {
                notes.Add(Cant($"{where} doesn't come over: it has no for."));
                continue;
            }
            var values = new List<(string, string)>();
            if (Toml.Table(t, "values") is { } given)
                foreach (var (name, value) in given)
                {
                    var text = value is List<object?> many ? string.Join(", ", many.Select(Scalar).OfType<string>()) : Scalar(value);
                    if (text is not null) values.Add((name, Squash(text)));
                }
            blocks.Add(new Block(where, path, values));
        }
        return blocks;
    }

    private static string? Scalar(object? value) => value switch
    {
        string s => s,
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => null,
    };

    /// <summary>A value written over several lines (a long Content-Security-Policy) on one: each line break and the spaces around it a space.</summary>
    internal static string Squash(string value)
    {
        var sb = new StringBuilder(value.Length);
        var i = 0;
        while (i < value.Length)
        {
            if (char.IsWhiteSpace(value[i]))
            {
                var j = i;
                var newline = false;
                while (j < value.Length && char.IsWhiteSpace(value[j]))
                {
                    newline |= value[j] is '\n' or '\r';
                    j++;
                }
                sb.Append(newline ? " " : value[i..j]);
                i = j;
                continue;
            }
            sb.Append(value[i++]);
        }
        return sb.ToString().Trim();
    }

    // ---- redirect rules as routes ----

    /// <summary>
    /// A rule's routes (one, or one per cookie for a Cookie condition with several names, which Netlify matches on any of
    /// them); none, with a note, when it can't come over at all.
    /// </summary>
    private static List<JsonObject> Routes(Rule rule, List<MoveNote> notes)
    {
        foreach (var (condition, why) in new[] { ("Country", "Gitberth doesn't choose by the visitor's country"), ("Language", "Gitberth doesn't choose by the visitor's language"),
                     ("Role", "it's for the roles of Netlify Identity's users, which don't come over") })
            if (rule.Conditions.ContainsKey(condition))
            {
                notes.Add(Cant($"{What(rule)} doesn't come over: {why}."));
                return [];
            }
        if (rule.Conditions.Keys.FirstOrDefault(k => !k.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) is { } other)
        {
            notes.Add(Cant($"{What(rule)} doesn't come over: Gitberth doesn't know its {other} condition."));
            return [];
        }
        if (NetlifyOnly(rule.To) is { } only)
        {
            notes.Add(Cant($"{What(rule)} doesn't come over: it sends to {only}, which doesn't come over."));
            return [];
        }
        var status = rule.Status;
        if (!IsRedirect(status) && (status < 200 || status >= 300) && (status < 400 || status > 559))
        {
            notes.Add(Cant($"{What(rule)} doesn't come over: Gitberth answers with 200, a redirect (301, 302, 303, 307, 308), or a status from 400 to 559, not {status}."));
            return [];
        }

        // Where it matches: a path, or a domain's path.
        var path = rule.From;
        string? host = null;
        if (IsUrl(path))
        {
            var start = path.IndexOf("//", StringComparison.Ordinal) + 2;
            var slash = path.IndexOf('/', start);
            host = (slash < 0 ? path[start..] : path[start..slash]).ToLowerInvariant();
            var scheme = path[..(start - 3)].ToLowerInvariant();
            path = slash < 0 ? "/" : path[slash..];
            if (host.EndsWith(".netlify.app", StringComparison.Ordinal) || host.EndsWith(".netlify.com", StringComparison.Ordinal))
            {
                notes.Add(Info($"{What(rule)} is for {host}, Netlify's own address, which doesn't come over: it isn't needed here."));
                return [];
            }
            if (scheme == "http" && rule.To.StartsWith($"https://{host}", StringComparison.OrdinalIgnoreCase) && (rule.To.Length == $"https://{host}".Length || rule.To[$"https://{host}".Length] is '/' or '?'))
            {
                notes.Add(Info($"{What(rule)} sends http to https: Gitberth's domains answer on https already."));
                return [];
            }
        }
        else if (!path.StartsWith('/'))
        {
            notes.Add(Cant($"{What(rule)} doesn't come over: its from isn't a path (/…) or an address (https://…)."));
            return [];
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (PathRegex(path, names) is not { } regex)
        {
            notes.Add(Cant($"{What(rule)} doesn't come over: Netlify takes a * only at the end of a path."));
            return [];
        }

        var has = new JsonArray();
        if (host is not null) has.Add(new JsonObject { ["type"] = "host", ["value"] = Escape(host) });
        foreach (var (key, value) in rule.Query)
        {
            if (value.StartsWith(':') && IsName(value[1..]))
            {
                // The value, whatever it is, goes into the destination as $name.
                has.Add(new JsonObject { ["type"] = "query", ["key"] = key, ["value"] = $"(?<{value[1..]}>.*)" });
                names.Add(value[1..]);
            }
            else has.Add(new JsonObject { ["type"] = "query", ["key"] = key, ["value"] = Escape(value) });
        }

        var destination = Destination(rule.To, names);
        var route = new JsonObject { ["src"] = regex };
        if (IsRedirect(status))
        {
            route["status"] = status;
            route["headers"] = new JsonObject { ["Location"] = destination };
        }
        else
        {
            route["dest"] = destination;
            if (status != 200) route["status"] = status;
        }
        var cookies = rule.Conditions.FirstOrDefault(c => c.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)).Value ?? [];
        if (cookies.Count == 0)
        {
            if (has.Count > 0) route["has"] = has;
            return [route];
        }
        return cookies.Distinct(StringComparer.Ordinal).Select(cookie =>
        {
            var one = (JsonObject)route.DeepClone();
            var items = (JsonArray)has.DeepClone();
            items.Add(new JsonObject { ["type"] = "cookie", ["key"] = cookie });
            one["has"] = items;
            return one;
        }).ToList();
    }

    // What of Netlify's own a destination is, which isn't there here: its functions and its image service.
    private static string? NetlifyOnly(string to)
    {
        var path = to.StartsWith('/') ? to : "";
        if (path.StartsWith("/.netlify/functions/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/.netlify/builders/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/.netlify/edge-functions/", StringComparison.OrdinalIgnoreCase))
            return "a Netlify Function";
        if (path.StartsWith("/.netlify/images", StringComparison.OrdinalIgnoreCase)) return "Netlify's image service";
        if (path.StartsWith("/.netlify/", StringComparison.OrdinalIgnoreCase)) return "a path of Netlify's own";
        return null;
    }

    /// <summary>
    /// A rule's from path as an anchored regex: :name a segment (a named group), a * at the end the rest (the splat group,
    /// which /blog/* also matches /blog by), a trailing slash either way; the rest as it's written. Null for a * anywhere
    /// but the end. <paramref name="names"/> gets the groups' names.
    /// </summary>
    internal static string? PathRegex(string path, ISet<string> names)
    {
        var star = path.IndexOf('*');
        if (star >= 0 && star != path.Length - 1) return null;
        var sb = new StringBuilder("^");
        if (star >= 0)
        {
            var before = path[..^1];
            if (before.EndsWith('/'))
            {
                Segments(before[..^1], sb, names);
                sb.Append("(?:/(?<splat>.*))?");
            }
            else
            {
                Segments(before, sb, names);
                sb.Append("(?<splat>.*)");
            }
            names.Add("splat");
        }
        else
        {
            var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
            Segments(trimmed, sb, names);
            if (trimmed != "/") sb.Append("/?");
        }
        return sb.Append('$').ToString();
    }

    // The path's segments: a :name one a group of its own, the others as written.
    private static void Segments(string path, StringBuilder sb, ISet<string> names)
    {
        var parts = path.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append('/');
            var part = parts[i];
            if (part.StartsWith(':') && IsName(part[1..]))
            {
                sb.Append("(?<").Append(part[1..]).Append(">[^/]+)");
                names.Add(part[1..]);
            }
            else sb.Append(Escape(part));
        }
    }

    /// <summary>The destination with each :name the rule matched as $name (the routes' way); any other : as it's written.</summary>
    internal static string Destination(string to, IReadOnlySet<string> names) => Placeholders(to, name => names.Contains(name) ? "$" + name : null);

    private static string Placeholders(string text, Func<string, string?> replace)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == ':' && i + 1 < text.Length && (char.IsAsciiLetter(text[i + 1]) || text[i + 1] == '_'))
            {
                var j = i + 1;
                while (j < text.Length && (char.IsAsciiLetterOrDigit(text[j]) || text[j] == '_')) j++;
                if (replace(text[(i + 1)..j]) is { } replaced)
                {
                    sb.Append(replaced);
                    i = j - 1;
                    continue;
                }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    // ---- headers as routes ----

    /// <summary>A path's headers as a route that sets them and goes on: a name given twice joined with commas, as Netlify does.</summary>
    private static JsonObject? HeaderRoute(Block block, List<MoveNote> notes)
    {
        if (!block.For.StartsWith('/'))
        {
            notes.Add(Cant($"The headers for {block.For} ({block.Where}) don't come over: Gitberth sets headers by path (/…)."));
            return null;
        }
        var merged = new List<(string Name, string Value)>();
        foreach (var (name, value) in block.Values)
        {
            if (name.Equals("Basic-Auth", StringComparison.OrdinalIgnoreCase))
            {
                // Never its value: it's the password.
                notes.Add(Cant($"The password protection of {block.For} (Basic-Auth, {block.Where}) doesn't come over: Cloudflare Access can protect the app's domains here."));
                continue;
            }
            var at = merged.FindIndex(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (at >= 0) merged[at] = (merged[at].Name, merged[at].Value + ", " + value);
            else merged.Add((name, value));
        }
        var headers = new JsonObject();
        foreach (var (name, value) in merged)
        {
            if (VercelRouting.HeaderProblem(name, value) is { } problem)
            {
                notes.Add(Cant($"The header {name} for {block.For} ({block.Where}) doesn't come over: {problem}"));
                continue;
            }
            headers[name] = value;
        }
        if (headers.Count == 0) return null;
        return new JsonObject { ["src"] = HeaderPathRegex(block.For), ["headers"] = headers, ["continue"] = true };
    }

    /// <summary>A _headers path as an anchored regex: * anything (/blog/* takes /blog too), :name a segment, a trailing slash either way.</summary>
    internal static string HeaderPathRegex(string path)
    {
        var sb = new StringBuilder("^");
        var p = path;
        var all = p.EndsWith("/*", StringComparison.Ordinal);
        if (all) p = p[..^2];
        else if (!p.EndsWith('*') && p.Length > 1) p = p.TrimEnd('/');
        for (var i = 0; i < p.Length; i++)
        {
            var c = p[i];
            if (c == '*') sb.Append(".*");
            else if (c == ':' && i > 0 && p[i - 1] == '/' && i + 1 < p.Length && (char.IsAsciiLetter(p[i + 1]) || p[i + 1] == '_'))
            {
                while (i + 1 < p.Length && (char.IsAsciiLetterOrDigit(p[i + 1]) || p[i + 1] == '_')) i++;
                sb.Append("[^/]+");
            }
            else sb.Append(Escape(c.ToString()));
        }
        if (all) sb.Append("(?:/.*)?");
        else if (!p.EndsWith('*') && p != "/") sb.Append("/?");
        return sb.Append('$').ToString();
    }

    // ---- checks and words ----

    /// <summary>Why VercelRouting can't apply a route (as the deploy would read it: after the files when it isn't forced), or null when it can.</summary>
    internal static string? Problem(JsonObject route, bool afterFiles)
    {
        var routes = new JsonArray();
        if (afterFiles) routes.Add(new JsonObject { ["handle"] = "filesystem" });
        routes.Add(route.DeepClone());
        var parsed = VercelRouting.Parse(new JsonObject { ["routes"] = routes }.ToJsonString());
        if (parsed.Skipped.Count > 0) return VercelSource.Reason(parsed.Skipped[0]);
        return parsed.Any ? null : "it does nothing Gitberth applies.";
    }

    private static bool IsRedirect(int status) => status is 301 or 302 or 303 or 307 or 308;

    private static bool IsName(string name) =>
        name.Length is > 0 and <= 64 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>Text as a regex that matches just it.</summary>
    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\\' or '^' or '$' or '.' or '|' or '?' or '*' or '+' or '(' or ')' or '[' or ']' or '{' or '}' or '#') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    // "The redirect from /old (_redirects line 3)": what a note is about. Never the destination (a proxy's may carry a key).
    private static string What(Rule rule) =>
        IsRedirect(rule.Status) ? $"The redirect from {rule.From} ({rule.Where})"
        : rule.Status == 200 && IsUrl(rule.To) ? $"The proxy of {rule.From} ({rule.Where})"
        : $"The rewrite of {rule.From} ({rule.Where})";

    private static string Plural(int n, string what) => n == 1 ? what : what + "s";

    private static string Words(IReadOnlyList<string> items)
    {
        var distinct = items.Distinct(StringComparer.Ordinal).ToList();
        return distinct.Count == 1 ? distinct[0] : string.Join(", ", distinct.Take(distinct.Count - 1)) + " and " + distinct[^1];
    }

    private static MoveNote Info(string text) => new(NoteKind.Info, text);
    private static MoveNote Cant(string text) => new(NoteKind.Cant, text);
}
