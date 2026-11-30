using System.Text;

namespace Gitberth.Detection;

/// <summary>A site Gitberth's edge serves: a host name, and either a redirect of the whole host or an app with its rules.</summary>
/// <param name="RedirectTo">The host this one answers 308 to, on https with the path and query kept; null for an app.</param>
/// <param name="Upstream">Where the app is, as the edge reaches it: http://name:port.</param>
public sealed record EdgeSite(string Host, string? RedirectTo, string? Upstream = null, RoutingRules? Rules = null);

/// <summary>
/// vercel.json's routing (<see cref="RoutingRules"/>) as nginx configuration: a static site's own default.conf, written into
/// its image at build time, and the configuration of Gitberth's edge, which applies an app's rules on its domains. Every
/// condition is a server-level if/set chain matched against the request's own path (from $request_uri, which an internal
/// redirect never changes, so the chain gives the same answer however often nginx runs it), and every group is named after
/// a variable of its own (no regex location, no $1), so a later match can't change an earlier one's. The order is Vercel's:
/// cleanUrls and trailingSlash redirects, then header values, then redirects (the first match answers), then the files (or,
/// at the edge, the app), then rewrites (the first match).
/// </summary>
public static class NginxRouting
{
    /// <summary>The first line of the routing Gitberth writes into a site's nginx: a custom Dockerfile with it applies vercel.json itself.</summary>
    public const string Marker = "# Routing from vercel.json, written by Gitberth.";

    /// <summary>Where the site's own files are, in the official nginx image.</summary>
    private const string Root = "/usr/share/nginx/html";

    /// <summary>Docker's DNS on a user-defined network: how proxied rewrites and the edge find their hosts, at request time.</summary>
    private const string Resolver = "resolver 127.0.0.11 ipv6=off valid=5s;";

    /// <summary>
    /// How the paths cleanUrls and trailingSlash redirect start, in nginx's quotes (\\ is one \): a / that isn't followed by
    /// another / or a \. To a browser, //evil.example/ and /\evil.example/ are another site, so a redirect to what follows the
    /// first / would send the visitor there. Vercel's own (?:[^/]+/)*[^/]+ never starts with a / either.
    /// </summary>
    private const string PathStart = "^/(?![/\\\\\\\\])";

    /// <summary>A static or single-page site's whole default.conf, with its routing.</summary>
    /// <param name="spaFallback">Addresses that are neither files nor rewritten get index.html (client-side routing), as without routing.</param>
    public static string StaticConfig(RoutingRules rules, bool spaFallback)
    {
        var w = new Writer();
        var body = new StringBuilder();
        const string i = "    ";
        body.Append(i).Append("listen 80;\n");
        body.Append(i).Append("root ").Append(Root).Append(";\n");
        body.Append(i).Append("index index.html;\n");
        Common(body, i);
        w.Rules(body, i, rules, site: 0, edge: false);
        var rewrites = rules.Rewrites.Count > 0;
        var fallback = spaFallback ? "rewrite ^ /index.html last;" : "return 404;";
        if (rules.TrailingSlash == true)
        {
            // /about/ finds about.html too.
            body.Append(i).Append("set $gb_trim $uri;\n");
            body.Append(i).Append("if ($uri ~ \"^(?<gb_t>.+)/$\") { set $gb_trim $gb_t; }\n");
        }
        var tries = new List<string> { "$uri" };
        if (!spaFallback || rules.CleanUrls) tries.Add("$uri.html");
        // A folder's index.html is served at its address as it is, with or without the slash: nginx's own redirect to the
        // slash would loop with trailingSlash false.
        tries.Add("$uri/index.html");
        tries.Add("$uri/");
        if (rules.TrailingSlash == true) tries.Add("${gb_trim}.html");
        tries.Add(rewrites ? "@gb_rw" : spaFallback ? "/index.html" : "=404");
        body.Append(i).Append("location / {\n").Append(i).Append(i).Append("try_files ").Append(string.Join(' ', tries)).Append(";\n").Append(i).Append("}\n");
        if (rewrites)
        {
            // Rewrites come after the files, as on Vercel. A rewritten address that's no file gets the fallback, once.
            body.Append(i).Append("location @gb_rw {\n");
            body.Append(i).Append(i).Append("if ($gb_done) { ").Append(fallback).Append(" }\n");
            body.Append(i).Append(i).Append("set $gb_done \"1\";\n");
            for (var n = 0; n < rules.Rewrites.Count; n++)
            {
                var r = rules.Rewrites[n];
                body.Append(i).Append(i).Append("if ($gb_rw = \"").Append(n + 1).Append("\") { rewrite ^ ")
                    .Append(r.External ? "/.gitberth-proxy" : w.Value(r.Destination)).Append(" last; }\n");
            }
            body.Append(i).Append(i).Append(fallback).Append('\n');
            body.Append(i).Append("}\n");
            if (rules.Rewrites.Any(r => r.External)) ProxyLocation(body, i);
        }
        return w.Http() + "server {\n" + body + "}\n";
    }

    /// <summary>
    /// The edge's whole configuration: each site's server, by host name (the first of two with one name wins), and a
    /// default server that answers 404 to any other host, so the edge never serves anything else.
    /// </summary>
    public static string EdgeConfig(IReadOnlyList<EdgeSite> sites)
    {
        var w = new Writer();
        var servers = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var s = 0;
        foreach (var site in sites.OrderBy(x => x.Host, StringComparer.Ordinal))
        {
            if (!seen.Add(site.Host)) continue;
            s++;
            const string i = "    ";
            servers.Append("server {\n");
            servers.Append(i).Append("listen 80;\n");
            servers.Append(i).Append("server_name ").Append(site.Host).Append(";\n");
            servers.Append(i).Append("access_log off;\n");
            if (site.RedirectTo is { } target)
            {
                servers.Append(i).Append("return 308 ").Append(w.Value([new RoutePart($"https://{target}"), RoutePart.Of("request_uri")])).Append(";\n");
                servers.Append("}\n");
                continue;
            }
            Common(servers, i);
            servers.Append(i).Append("client_max_body_size 0;\n");
            servers.Append(i).Append("proxy_http_version 1.1;\n");
            servers.Append(i).Append("proxy_set_header Host $host;\n");
            servers.Append(i).Append("proxy_set_header Upgrade $http_upgrade;\n");
            servers.Append(i).Append("proxy_set_header Connection $gb_connection;\n");
            servers.Append(i).Append("proxy_buffering off;\n");
            servers.Append(i).Append("proxy_read_timeout 3600s;\n");
            servers.Append(i).Append("proxy_send_timeout 3600s;\n");
            servers.Append(i).Append("proxy_redirect off;\n");
            servers.Append(i).Append("set $gb_up ").Append(w.Literal(site.Upstream ?? "http://127.0.0.1:9")).Append(";\n");
            var rules = site.Rules ?? RoutingRules.None;
            w.Rules(servers, i, rules, s, edge: true);
            var rewrites = rules.Rewrites.Count > 0;
            // A rewrite applies only when the app has nothing at the address (it answers 404), as Vercel checks the app's own
            // files first: the request goes to the app as it is, and on a 404 to the rewrite's destination.
            if (rewrites) servers.Append(i).Append("if ($gb_rw != \"\") { rewrite ^ /.gitberth-try last; }\n");
            // An upload goes on to the app as it comes, as it does without the edge: the app can turn a big one away early,
            // and the edge never keeps it on disk. (A rewrite's try keeps nginx's buffer: on a 404 the body goes on to the
            // rewrite's destination.)
            servers.Append(i).Append("location / {\n").Append(i).Append(i).Append("proxy_request_buffering off;\n")
                .Append(i).Append(i).Append("proxy_pass $gb_up;\n").Append(i).Append("}\n");
            if (rewrites)
            {
                servers.Append(i).Append("location = /.gitberth-try {\n");
                servers.Append(i).Append(i).Append("internal;\n");
                servers.Append(i).Append(i).Append("proxy_pass $gb_up$request_uri;\n");
                servers.Append(i).Append(i).Append("proxy_intercept_errors on;\n");
                servers.Append(i).Append(i).Append("error_page 404 = @gb_rw;\n");
                servers.Append(i).Append("}\n");
                servers.Append(i).Append("location @gb_rw {\n");
                servers.Append(i).Append(i).Append("if ($gb_px != \"\") { rewrite ^ /.gitberth-proxy last; }\n");
                servers.Append(i).Append(i).Append("rewrite ^ /.gitberth-to last;\n");
                servers.Append(i).Append("}\n");
                servers.Append(i).Append("location = /.gitberth-to {\n");
                servers.Append(i).Append(i).Append("internal;\n");
                servers.Append(i).Append(i).Append("proxy_pass $gb_up$gb_to;\n");
                servers.Append(i).Append("}\n");
                if (rules.Rewrites.Any(r => r.External)) ProxyLocation(servers, i);
            }
            servers.Append("}\n");
        }
        var longest = seen.Count == 0 ? 0 : seen.Max(h => h.Length);
        var http = new StringBuilder();
        http.Append("# Gitberth's edge: written by Gitberth, and reloaded on every change. Don't edit it here.\n");
        http.Append(Resolver).Append('\n');
        if (longest > 40) http.Append("server_names_hash_bucket_size ").Append(longest > 200 ? 512 : longest > 100 ? 256 : 128).Append(";\n");
        http.Append("map $http_upgrade $gb_connection {\n    default upgrade;\n    \"\" close;\n}\n");
        http.Append(w.Http());
        http.Append("server {\n    listen 80 default_server;\n    access_log off;\n    return 404;\n}\n");
        return http.ToString() + servers;
    }

    // What every server with rules has: redirects stay relative (the visitor's https://), and the chains' variables may be empty.
    private static void Common(StringBuilder sb, string i)
    {
        sb.Append(i).Append(Marker).Append('\n');
        sb.Append(i).Append("absolute_redirect off;\n");
        sb.Append(i).Append("uninitialized_variable_warn off;\n");
    }

    private static void ProxyLocation(StringBuilder sb, string i)
    {
        // A rewrite to another site: the request goes there with that site's own Host and TLS name.
        sb.Append(i).Append("location = /.gitberth-proxy {\n");
        sb.Append(i).Append(i).Append("internal;\n");
        sb.Append(i).Append(i).Append(Resolver).Append('\n');
        sb.Append(i).Append(i).Append("proxy_pass $gb_px;\n");
        sb.Append(i).Append(i).Append("proxy_http_version 1.1;\n");
        sb.Append(i).Append(i).Append("proxy_set_header Host $proxy_host;\n");
        sb.Append(i).Append(i).Append("proxy_ssl_server_name on;\n");
        sb.Append(i).Append("}\n");
    }

    /// <summary>Headers an app sends more than once: Gitberth's are added to the app's, not put in their place.</summary>
    private static readonly HashSet<string> Additive = new(StringComparer.OrdinalIgnoreCase) { "Set-Cookie", "Link", "Vary" };

    /// <summary>The http-level pieces a configuration needs (maps), and its quoting: literal text, regexes and values.</summary>
    private sealed class Writer
    {
        private readonly StringBuilder _maps = new();
        private bool _dollar;
        private bool _andArgs;

        public string Http()
        {
            var sb = new StringBuilder();
            // A literal $ in a value: nginx has no escape for it, so a variable holds one.
            if (_dollar) sb.Append("geo $gb_dollar {\n    default \"$\";\n}\n");
            if (_andArgs) sb.Append("map $args $gb_and_args {\n    \"\" \"\";\n    default \"&$args\";\n}\n");
            sb.Append(_maps);
            return sb.ToString();
        }

        /// <summary>The server-level chains of one site: the normalizing redirects, the header values, the redirects and the rewrites' choice.</summary>
        public void Rules(StringBuilder sb, string i, RoutingRules rules, int site, bool edge)
        {
            // The request's own path, as it came: raw, without the query.
            sb.Append(i).Append("set $gb_p $request_uri;\n");
            sb.Append(i).Append("if ($request_uri ~ \"^(?<gb_path>[^?]*)\\\\?\") { set $gb_p $gb_path; }\n");
            var slash = rules.TrailingSlash == true ? "/" : "";
            if (rules.CleanUrls)
            {
                sb.Append(i).Append("if ($gb_p ~ \"^/index(?:\\\\.html)?/?$\") { return 308 \"/${is_args}${args}\"; }\n");
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?<gb_cu1>.+)/index(?:\\\\.html)?/?$\") { return 308 \"/${gb_cu1}").Append(slash).Append("${is_args}${args}\"; }\n");
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?<gb_cu2>.*)\\\\.html/?$\") { return 308 \"/${gb_cu2}").Append(slash).Append("${is_args}${args}\"; }\n");
            }
            if (rules.TrailingSlash == true)
            {
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?!\\\\.well-known(?:/|$))(?<gb_ts1>(?:[^/]+/)*[^/.]+)$\") { return 308 \"/${gb_ts1}/${is_args}${args}\"; }\n");
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?!\\\\.well-known(?:/|$))(?<gb_ts2>(?:[^/]+/)*[^/]+\\\\.\\\\w+)/$\") { return 308 \"/${gb_ts2}${is_args}${args}\"; }\n");
            }
            else if (rules.TrailingSlash == false)
            {
                sb.Append(i).Append("if ($gb_p ~ \"").Append(PathStart).Append("(?<gb_ts3>.*)/$\") { return 308 \"/${gb_ts3}${is_args}${args}\"; }\n");
            }

            // Every header any rule sets has a variable; the last rule that matches and sets it wins, as on Vercel.
            var keys = rules.Headers.SelectMany(h => h.Headers).Select(h => h.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // gb_hd (not gb_h, which a header rule's groups start with: gb_h1_1).
            string Var(string key) => $"gb_hd{site}_{keys.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) + 1}";
            foreach (var key in keys) sb.Append(i).Append("set $").Append(Var(key)).Append(" \"\";\n");
            foreach (var rule in rules.Headers)
            {
                var expected = Match(sb, i, rule.Match);
                sb.Append(i).Append("if ($gb_m = \"").Append(expected).Append("\") {");
                foreach (var h in rule.Headers) sb.Append(" set $").Append(Var(h.Key)).Append(' ').Append(Value(h.Value)).Append(';');
                sb.Append(" }\n");
            }

            foreach (var rule in rules.Redirects)
            {
                var expected = Match(sb, i, rule.Match);
                sb.Append(i).Append("if ($gb_m = \"").Append(expected).Append("\") { return ").Append(rule.Status).Append(' ').Append(WithArgs(rule.Destination)).Append("; }\n");
            }

            if (rules.Rewrites.Count > 0)
            {
                sb.Append(i).Append("set $gb_rw \"\";\n");
                sb.Append(i).Append("set $gb_px \"\";\n");
                if (edge) sb.Append(i).Append("set $gb_to \"\";\n");
                for (var n = 0; n < rules.Rewrites.Count; n++)
                {
                    var rule = rules.Rewrites[n];
                    var expected = Match(sb, i, rule.Match);
                    // Only the first rewrite that matches.
                    sb.Append(i).Append("set $gb_m \"${gb_m}${gb_rw}\";\n");
                    sb.Append(i).Append("if ($gb_m = \"").Append(expected).Append("\") { set $gb_rw \"").Append(n + 1).Append("\";");
                    if (rule.External) sb.Append(" set $gb_px ").Append(WithArgs(rule.Destination)).Append(';');
                    else if (edge) sb.Append(" set $gb_to ").Append(WithArgs(rule.Destination)).Append(';');
                    sb.Append(" }\n");
                }
            }

            foreach (var key in keys)
            {
                if (!edge)
                {
                    sb.Append(i).Append("add_header ").Append(key).Append(" $").Append(Var(key)).Append(" always;\n");
                    continue;
                }
                // At the edge, a rule's header takes the place of the app's own, which comes through when no rule sets it.
                if (Additive.Contains(key))
                {
                    sb.Append(i).Append("add_header ").Append(key).Append(" $").Append(Var(key)).Append(" always;\n");
                    continue;
                }
                var shown = Var(key).Replace("gb_hd", "gb_hv", StringComparison.Ordinal);
                _maps.Append("map $").Append(Var(key)).Append(" $").Append(shown).Append(" {\n    \"\" $upstream_http_")
                    .Append(key.ToLowerInvariant().Replace('-', '_')).Append(";\n    default $").Append(Var(key)).Append(";\n}\n");
                sb.Append(i).Append("proxy_hide_header ").Append(key).Append(";\n");
                sb.Append(i).Append("add_header ").Append(key).Append(" $").Append(shown).Append(" always;\n");
            }
        }

        /// <summary>
        /// A rule's chain: $gb_m gets "p" when the path matches, a letter for each has item that's there, and an "x" for each
        /// missing item that's there. Returns what $gb_m is when the rule applies.
        /// </summary>
        private string Match(StringBuilder sb, string i, RouteMatch match)
        {
            sb.Append(i).Append("# ").Append(Comment(match.Source)).Append('\n');
            sb.Append(i).Append("set $gb_m \"\";\n");
            sb.Append(i).Append("if ($gb_p ~ ").Append(Regex(match.Regex)).Append(") { set $gb_m \"p\"; }\n");
            var expected = new StringBuilder("p");
            var letter = 'a';
            foreach (var c in match.Has)
            {
                Condition(sb, i, c, letter.ToString());
                expected.Append(letter++);
            }
            foreach (var c in match.Missing) Condition(sb, i, c, "x");
            return expected.ToString();
        }

        // $gb_v is "=" and the value when it's there, and empty when it isn't; then the item's test adds its mark.
        private void Condition(StringBuilder sb, string i, RouteCondition c, string mark)
        {
            switch (c.Field)
            {
                case RouteField.Host:
                    sb.Append(i).Append("set $gb_v \"=$host\";\n");
                    break;
                case RouteField.Header:
                    var header = "$http_" + c.Key!.Replace('-', '_');
                    sb.Append(i).Append("set $gb_v \"\";\n");
                    sb.Append(i).Append("if (").Append(header).Append(" != \"\") { set $gb_v \"=").Append(header).Append("\"; }\n");
                    break;
                case RouteField.Query:
                    sb.Append(i).Append("set $gb_v \"\";\n");
                    sb.Append(i).Append("if ($args ~ ").Append(Regex($"(?:^|&){VercelRouting.EscapeString(c.Key!)}(?:=(?<{c.Capture}>[^&]*))?(?:&|$)"))
                        .Append(") { set $gb_v \"=${").Append(c.Capture).Append("}\"; }\n");
                    break;
                case RouteField.Cookie:
                    sb.Append(i).Append("set $gb_v \"\";\n");
                    sb.Append(i).Append("if ($http_cookie ~ ").Append(Regex($"(?:^|;\\s*){VercelRouting.EscapeString(c.Key!)}=(?<{c.Capture}>[^;]*)"))
                        .Append(") { set $gb_v \"=${").Append(c.Capture).Append("}\"; }\n");
                    break;
            }
            var test = c.Regex is null ? "$gb_v != \"\"" : "$gb_v ~ " + Regex("^=(?:" + c.Regex + ")$");
            sb.Append(i).Append("if (").Append(test).Append(") { set $gb_m \"${gb_m}").Append(mark).Append("\"; }\n");
        }

        /// <summary>A destination with the request's query kept: after the destination's own, before its fragment.</summary>
        private string WithArgs(IReadOnlyList<RoutePart> parts)
        {
            var before = new List<RoutePart>();
            var after = new List<RoutePart>();
            foreach (var part in parts)
            {
                if (after.Count > 0 || (part.Var is null && part.Text.Contains('#')))
                {
                    if (after.Count == 0)
                    {
                        var at = part.Text.IndexOf('#');
                        before.Add(new RoutePart(part.Text[..at]));
                        after.Add(new RoutePart(part.Text[at..]));
                    }
                    else after.Add(part);
                    continue;
                }
                before.Add(part);
            }
            var hasQuery = before.Any(p => p.Var is null && p.Text.Contains('?'));
            if (hasQuery) _andArgs = true;
            var value = Value(before);
            return value[..^1] + (hasQuery ? "${gb_and_args}" : "${is_args}${args}") + Value(after)[1..];
        }

        /// <summary>A complex value in quotes: text as it is, variables as ${name}.</summary>
        public string Value(IEnumerable<RoutePart> parts)
        {
            var sb = new StringBuilder("\"");
            foreach (var part in parts)
            {
                if (part.Var is { } v) sb.Append("${").Append(v).Append('}');
                else sb.Append(Text(part.Text));
            }
            return sb.Append('"').ToString();
        }

        /// <summary>Plain text as a quoted complex value.</summary>
        public string Literal(string text) => "\"" + Text(text) + "\"";

        private string Text(string text)
        {
            var sb = new StringBuilder();
            foreach (var c in text)
            {
                if (c == '$')
                {
                    _dollar = true;
                    sb.Append("${gb_dollar}");
                }
                else if (c is '\\' or '"') sb.Append('\\').Append(c);
                else sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>A regex in quotes, for nginx's parser to give back exactly.</summary>
        private static string Regex(string regex) => "\"" + regex.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        // A source in a comment line: one line, printable.
        private static string Comment(string source)
        {
            var clean = new string(source.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
            return clean.Length > 120 ? clean[..120] + "…" : clean;
        }
    }
}
