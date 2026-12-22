using System.Text.RegularExpressions;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// vercel.json's routing (A5): how sources, conditions and destinations are read with Vercel's meaning, what's skipped and
/// said so, the nginx a static site and the edge get, where the rules go for each kind of app, and the edge's container.
/// The nginx itself is checked for real by e2e group 48.
/// </summary>
public sealed class VercelRoutingTests
{
    private static RoutingRules Rules(string json) => VercelRouting.Parse(json);

    private static Regex Source(string source)
    {
        var (regex, _) = VercelRouting.SourceRegex(source, "gb_t");
        return new Regex(regex);
    }

    // ---- sources: path-to-regexp 6 as Vercel calls it ----

    [Fact]
    public void A_named_part_matches_one_segment_exactly_and_case_and_slash_count()
    {
        var blog = Source("/blog/:slug");
        Assert.Equal("hello", blog.Match("/blog/hello").Groups["gb_t_1"].Value);
        Assert.DoesNotMatch(blog, "/blog/hello/more");
        Assert.DoesNotMatch(blog, "/blog");
        Assert.DoesNotMatch(blog, "/blog/hello/");
        Assert.DoesNotMatch(blog, "/Blog/hello");
    }

    [Fact]
    public void A_repeated_part_takes_any_number_of_segments_and_none()
    {
        var docs = Source("/docs/:path*");
        Assert.Matches(docs, "/docs");
        Assert.Equal("a/b/c", docs.Match("/docs/a/b/c").Groups["gb_t_1"].Value);
        var some = Source("/docs/:path+");
        Assert.DoesNotMatch(some, "/docs");
        Assert.Matches(some, "/docs/a");
        var optional = Source("/shop/:id?");
        Assert.Matches(optional, "/shop");
        Assert.Matches(optional, "/shop/7");
    }

    [Fact]
    public void A_pattern_of_its_own_is_a_regex_and_is_numbered_like_vercels()
    {
        var all = Source("/(.*)");
        Assert.Equal("x/y", all.Match("/x/y").Groups["gb_t_1"].Value);
        var feedback = Source("/feedback/((?!general).*)");
        Assert.Matches(feedback, "/feedback/bugs");
        Assert.DoesNotMatch(feedback, "/feedback/general");
        var (_, groups) = VercelRouting.SourceRegex("/a/:x/(\\d+)/:y", "p");
        Assert.Equal(["x", null, "y"], groups);
        // Text is literal (an escaped modifier too); a bare + is a modifier, which path-to-regexp refuses after text.
        var literal = Source("/a.b\\+c");
        Assert.Matches(literal, "/a.b+c");
        Assert.DoesNotMatch(literal, "/aXbbc");
        Assert.Throws<FormatException>(() => VercelRouting.SourceRegex("/a.b+c", "p"));
    }

    [Fact]
    public void A_source_vercel_refuses_is_skipped_with_why()
    {
        var rules = Rules("""
            { "redirects": [
                { "source": "/a/((b))", "destination": "/" },
                { "source": "/a/:", "destination": "/" },
                { "source": "no-slash", "destination": "/" },
                { "source": "/ok", "destination": "/" },
                { "destination": "/" }
            ] }
            """);
        Assert.Single(rules.Redirects);
        Assert.Contains(rules.Skipped, s => s.StartsWith("Skipped: the redirect from /a/((b)):", StringComparison.Ordinal) && s.Contains("capturing group"));
        Assert.Contains(rules.Skipped, s => s.StartsWith("Skipped: the redirect from /a/::", StringComparison.Ordinal));
        Assert.Contains("Skipped: the redirect from no-slash: its source must start with /.", rules.Skipped);
        Assert.Contains("Skipped: the redirect #5: it has no source.", rules.Skipped);
        Assert.All(rules.Skipped, s => Assert.StartsWith("Skipped: ", s));
    }

    // ---- redirects ----

    [Fact]
    public void A_redirect_is_308_unless_permanent_is_false_and_permanent_comes_before_status_code()
    {
        var rules = Rules("""
            { "redirects": [
                { "source": "/a", "destination": "/1" },
                { "source": "/b", "destination": "/2", "permanent": false },
                { "source": "/c", "destination": "/3", "statusCode": 301 },
                { "source": "/d", "destination": "/4", "permanent": true, "statusCode": 302 },
                { "source": "/e", "destination": "/5", "statusCode": 304 },
                { "source": "/f", "destination": "nowhere" }
            ] }
            """);
        Assert.Equal([308, 307, 301, 308], rules.Redirects.Select(r => r.Status));
        Assert.Contains("Skipped: the redirect from /e: its statusCode isn't 301, 302, 303, 307 or 308.", rules.Skipped);
        Assert.Contains("Skipped: the redirect from /f: its destination must start with / or be an http or https URL.", rules.Skipped);
    }

    [Fact]
    public void A_destination_takes_named_parts_numbered_groups_and_conditions_values()
    {
        var rules = Rules("""
            { "redirects": [
                { "source": "/old/:slug", "destination": "/new/:slug" },
                { "source": "/x/(.*)", "destination": "https://example.com/$1?from=:nothing" },
                { "source": "/h", "destination": "/to/:sub", "has": [{ "type": "host", "value": "(?<sub>[a-z]+)\\.example\\.com" }] },
                { "source": "/price", "destination": "/cost$5" }
            ] }
            """);
        Assert.Equal([new RoutePart("/new/"), RoutePart.Of("gb_r1_1")], rules.Redirects[0].Destination);
        Assert.Equal([new RoutePart("https://example.com/"), RoutePart.Of("gb_r2_1"), new RoutePart("?from=:nothing")], rules.Redirects[1].Destination);
        Assert.Equal([new RoutePart("/to/"), RoutePart.Of("gb_r3_h_sub")], rules.Redirects[2].Destination);
        Assert.Contains("(?<gb_r3_h_sub>", rules.Redirects[2].Match.Has[0].Regex);
        // There's no fifth group: the text stays as it is.
        Assert.Equal([new RoutePart("/cost$5")], rules.Redirects[3].Destination);
    }

    [Fact]
    public void A_has_values_named_groups_never_take_an_nginx_variables_name()
    {
        // (?'name'…) names a group in .NET and in nginx's PCRE too. Renamed as (?<name>…) is, it can't be nginx's $host
        // (nginx would refuse it, and with it the edge's whole file) nor the edge's own $gb_up (where the app is).
        var rules = Rules("""
            { "redirects": [{ "source": "/a", "destination": "/to/:sub",
                "has": [{ "type": "host", "value": "(?'host'x)|(?'sub'[a-z]+)\\.example\\.com" }, { "type": "header", "key": "x-to", "value": "(?'gb_up'.*)" }] }] }
            """);
        var match = rules.Redirects.Single().Match;
        Assert.Equal("(?<gb_r1_h_host>x)|(?<gb_r1_h_sub>[a-z]+)\\.example\\.com", match.Has[0].Regex);
        Assert.Equal("(?<gb_r1_h_gb_up>.*)", match.Has[1].Regex);
        Assert.Equal([new RoutePart("/to/"), RoutePart.Of("gb_r1_h_sub")], rules.Redirects[0].Destination);
        var conf = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://gb-web:3000", rules)]);
        Assert.DoesNotContain("(?'", conf);
        Assert.DoesNotContain("<gb_up>", conf);
        Assert.Contains($"set $gb_up \"http://{NginxRouting.UpstreamOf("http://gb-web:3000")!.Value.Name}\";", conf);
    }

    // ---- rewrites ----

    [Fact]
    public void A_rewrite_whose_path_uses_no_part_gets_them_in_its_query_as_vercel_does()
    {
        var rules = Rules("""
            { "rewrites": [
                { "source": "/blog/:slug", "destination": "/post.html" },
                { "source": "/item/:id", "destination": "/items/:id" },
                { "source": "/(.*)", "destination": "/index.html" },
                { "source": "/api/:path*", "destination": "https://api.example.com/:path*" }
            ] }
            """);
        Assert.Equal([new RoutePart("/post.html?slug="), RoutePart.Of("gb_w1_1")], rules.Rewrites[0].Destination);
        Assert.Equal([new RoutePart("/items/"), RoutePart.Of("gb_w2_1")], rules.Rewrites[1].Destination);
        // An unnamed part never goes to the query.
        Assert.Equal([new RoutePart("/index.html")], rules.Rewrites[2].Destination);
        Assert.False(rules.Rewrites[2].External);
        Assert.True(rules.Rewrites[3].External);
        Assert.Equal([new RoutePart("https://api.example.com/"), RoutePart.Of("gb_w4_1")], rules.Rewrites[3].Destination);
    }

    [Fact]
    public void A_rewrite_is_proxied_only_to_a_public_site_by_the_name_the_rule_itself_says()
    {
        // The edge proxies it, on Gitberth's network and the host's: an address only they reach would be anyone's through
        // the app's domain (the security review of 2026-12-17). An image's label is read with the same rules.
        (string Destination, string Why)[] refused =
        [
            ("http://10.1.1.80:2375/:path*", "it goes to an IP address"),
            ("http://127.0.0.1/", "it goes to an IP address"),
            ("http://[::1]:8080/", "it goes to an IP address"),
            ("http://169.254.169.254/latest/meta-data/", "it goes to an IP address"),
            ("http://127.1/", "it goes to an IP address"),
            ("http://gitberth:8080/settings", "gitberth is a name only a private network has"),
            ("http://LOCALHOST:3000/", "localhost is a name only a private network has"),
            ("http://nas.lan/", "nas.lan is a name only a private network has"),
            ("http://host.docker.internal:2375/", "host.docker.internal is a name only a private network has"),
            ("http://printer.local./", "printer.local is a name only a private network has"),
            ("https://user@api.example.com/", "its address has a user name in it"),
        ];
        foreach (var (destination, why) in refused)
        {
            var json = "{ \"rewrites\": [{ \"source\": \"/x/:path*\", \"destination\": \"" + destination + "\" }], \"routes\": [{ \"src\": \"/y/(.*)\", \"dest\": \"" + destination + "\" }] }";
            var rules = Rules(json);
            Assert.Empty(rules.Rewrites);
            Assert.Equal(2, rules.Skipped.Count(m => m.StartsWith("Skipped: ", StringComparison.Ordinal) && m.Contains(": " + why, StringComparison.Ordinal)));
            // The edge gets no proxy at all for it.
            Assert.DoesNotContain("/.gitberth-proxy", NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://gb-web:3000", rules)]), StringComparison.Ordinal);
        }

        // A part of the request in the site's name would let anyone send it anywhere (the parser can't read these as URLs).
        Assert.Equal("the request would pick the site it's proxied to", VercelRouting.ProxyProblem("https://$1.example.com/x"));
        Assert.Equal("the request would pick the site it's proxied to", VercelRouting.ProxyProblem("https://:sub.example.com/"));
        Assert.Equal("the request would pick the site it's proxied to", VercelRouting.ProxyProblem("https://api.example.com:$port/"));

        // Another public site by its name, the request's parts after it: proxied.
        foreach (var destination in new[] { "https://api.example.com/:path*", "https://api.example.com:8443/v1/$1", "http://1password.com/x", "https://xn--bcher-kva.example.com/" })
            Assert.Null(VercelRouting.ProxyProblem(destination));
        Assert.True(Assert.Single(Rules("{ \"rewrites\": [{ \"source\": \"/api/:path*\", \"destination\": \"https://api.example.com:8443/:path*\" }] }").Rewrites).External);

        // A digit-named part in the port's place (a source's :8080, a has header 443) is a part of the request too: each
        // request would pick the rest of the host and the port.
        foreach (var json in new[]
        {
            "{ \"rewrites\": [{ \"source\": \"/x/:8080\", \"destination\": \"http://nas.la:8080/\" }] }",
            "{ \"rewrites\": [{ \"source\": \"/y\", \"has\": [{ \"type\": \"header\", \"key\": \"443\" }], \"destination\": \"https://a.b:443/\" }] }",
        })
        {
            var rules = Rules(json);
            Assert.Empty(rules.Rewrites);
            Assert.Contains(rules.Skipped, m => m.EndsWith(": the request would pick the site it's proxied to.", StringComparison.Ordinal));
        }

        // Each refusal says its own reason; a name the URL parser takes but IDNA refuses is skipped, never thrown.
        (string Destination, string Why)[] said =
        [
            ("http://user:pass@x.y/", "its address has a user name in it"),
            ("https://[2001:db8::1]/", "it goes to an IP address"),
            ("http://_x.y/", "its address isn't a site's name Gitberth can read"),
            ("https://x.y\uff0fz/", "its address isn't a site's name Gitberth can read"),
        ];
        foreach (var (destination, why) in said)
        {
            var rules = Rules("{ \"rewrites\": [{ \"source\": \"/x\", \"destination\": \"" + destination + "\" }] }");
            Assert.Empty(rules.Rewrites);
            Assert.Contains(rules.Skipped, m => m.Contains(": " + why, StringComparison.Ordinal));
        }

        // A container's name with its network's (gitberth.gitberth) has a dot: it's kept, and Gitberth looks it up itself
        // (RewriteTargets), keeping public addresses alone: a container's is none, so its upstream is down, and the edge looks
        // nothing up itself.
        var docker = Rules("{ \"rewrites\": [{ \"source\": \"/g/:path*\", \"destination\": \"http://gitberth.gitberth:8080/:path*\" }] }");
        var edge = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://gb-web:3000", docker)]);
        var proxy = edge[edge.IndexOf("location = /.gitberth-proxy {", StringComparison.Ordinal)..];
        Assert.DoesNotContain("resolver", proxy[..proxy.IndexOf('}')], StringComparison.Ordinal);
        Assert.Contains($"upstream {new ProxyTarget("http", "gitberth.gitberth", 8080).Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n", edge, StringComparison.Ordinal);

        // A destination with no path: its parts go in its query, after the host, which the rule says whole.
        Assert.True(Assert.Single(Rules("{ \"rewrites\": [{ \"source\": \"/x/:id\", \"destination\": \"https://api.example.com\" }] }").Rewrites).External);
    }

    // ---- has and missing ----

    [Fact]
    public void Has_and_missing_look_at_the_host_a_header_a_query_value_and_a_cookie()
    {
        var rules = Rules("""
            { "redirects": [{ "source": "/a", "destination": "/b",
                "has": [{ "type": "header", "key": "X-Flag", "value": "on|1" }, { "type": "query", "key": "page" }, { "type": "cookie", "key": "beta", "value": "yes" }],
                "missing": [{ "type": "host", "value": "admin\\..*" }] }] }
            """);
        var match = rules.Redirects.Single().Match;
        Assert.Equal(new RouteCondition(RouteField.Header, "x-flag", "on|1"), match.Has[0]);
        Assert.Equal(new RouteCondition(RouteField.Query, "page", null, "gb_r1_c2"), match.Has[1]);
        Assert.Equal(new RouteCondition(RouteField.Cookie, "beta", "yes", "gb_r1_c3"), match.Has[2]);
        Assert.Equal(RouteField.Host, match.Missing.Single().Field);
    }

    [Fact]
    public void A_condition_gitberth_cant_match_skips_its_rule_with_why()
    {
        var rules = Rules("""
            { "rewrites": [
                { "source": "/a", "destination": "/b", "has": [{ "type": "header", "key": "x", "value": { "between": [1, 2] } }] },
                { "source": "/c", "destination": "/d", "has": [{ "type": "path", "value": "x" }] },
                { "source": "/e", "destination": "/f", "has": [{ "type": "header", "key": "x_y" }] },
                { "source": "/g", "destination": "/h", "has": [{ "type": "header", "key": "x", "value": "(unclosed" }] },
                { "source": "/i", "destination": "/j", "has": [{ "type": "header", "key": "x", "value": 7 }] }
            ] }
            """);
        Assert.Empty(rules.Rewrites);
        Assert.Contains("Skipped: the rewrite of /a: its has header item #1's value has between, and Gitberth knows eq, neq, inc, ninc, pre, suf, re, gt, gte, lt and lte.", rules.Skipped);
        Assert.Contains("Skipped: the rewrite of /c: its has item #1 has type \"path\", and Gitberth knows host, header, query and cookie.", rules.Skipped);
        Assert.Contains(rules.Skipped, s => s.StartsWith("Skipped: the rewrite of /e: its has header x_y: nginx only reads headers", StringComparison.Ordinal));
        Assert.Contains(rules.Skipped, s => s.StartsWith("Skipped: the rewrite of /g: its has header item #1's value isn't a pattern Gitberth can use (", StringComparison.Ordinal));
        Assert.Contains("Skipped: the rewrite of /i: its has header item #1 gives its value as something other than text or an object.", rules.Skipped);
    }

    // ---- headers, cleanUrls, trailingSlash ----

    [Fact]
    public void Headers_nginx_sets_itself_are_skipped_and_the_rest_kept()
    {
        var rules = Rules("""
            { "headers": [{ "source": "/(.*)", "headers": [
                { "key": "X-Frame-Options", "value": "DENY" }, { "key": "Content-Type", "value": "text/plain" },
                { "key": "X-Slug", "value": "is :rest" }, { "key": "Bad Name", "value": "x" }, { "key": "Date", "value": "x" },
                { "key": "Content-Length", "value": "1" }, { "key": "Connection", "value": "close" }, { "key": "Location", "value": "/x" } ] },
              { "source": "/:kind", "headers": [{ "key": "Content-Type", "value": "text/:kind" }] }],
              "cleanUrls": true, "trailingSlash": false }
            """);
        var rule = rules.Headers[0];
        // Content-Type takes the place of nginx's own (Content_type_comes_from_..._replaces_the_apps): only what nginx truly
        // owns is skipped, each with why.
        Assert.Equal(["X-Frame-Options", "Content-Type", "X-Slug"], rule.Headers.Select(h => h.Key));
        Assert.Contains("Skipped: the header Date in the headers for /(.*): nginx sets it itself.", rules.Skipped);
        Assert.Contains("Skipped: the header Content-Length in the headers for /(.*): nginx sets it from the body it sends.", rules.Skipped);
        Assert.Contains("Skipped: the header Connection in the headers for /(.*): it's about the connection, which nginx keeps itself.", rules.Skipped);
        Assert.Contains("Skipped: the header Location in the headers for /(.*): nginx writes it on redirects, which a redirect rule sets.", rules.Skipped);
        Assert.Contains("Skipped: the header Content-Type in the headers for /:kind: Gitberth sets Content-Type to text as it's written, without parts of the address in it.", rules.Skipped);
        Assert.Single(rules.Headers);
        Assert.Contains("Skipped: the header Bad Name in the headers for /(.*): its name can only have letters, digits and dashes.", rules.Skipped);
        Assert.True(rules.CleanUrls);
        Assert.False(rules.TrailingSlash);
        Assert.Equal("1 header rule, clean URLs and trailing slashes taken off", rules.Summary);
    }

    [Fact]
    public void Nothing_in_it_is_no_rules_and_bad_json_says_so()
    {
        Assert.False(Rules("{}").Any);
        Assert.False(Rules("""{ "cleanUrls": false }""").Any);
        Assert.True(Rules("""{ "trailingSlash": true }""").Any);
        var bad = VercelRouting.Parse("{ not json");
        Assert.False(bad.Any);
        Assert.Equal(["Skipped: vercel.json's routing: it isn't valid JSON."], bad.Skipped);
    }

    // ---- the older routes ----

    [Fact]
    public void The_older_routes_map_onto_redirects_rewrites_and_headers_and_the_rest_is_skipped()
    {
        var rules = Rules("""
            { "routes": [
                { "src": "/old/(.*)", "status": 301, "headers": { "Location": "/new/$1", "Cache-Control": "no-cache" } },
                { "src": "/api/(?<rest>.*)", "dest": "https://api.example.com/$rest" },
                { "src": "/(.*)", "headers": { "Cache-Control": "no-store" }, "continue": true },
                { "src": "/x", "dest": "/y", "continue": true },
                { "src": "/z", "mitigate": { "action": "deny" } },
                { "handle": "middleware" }
            ] }
            """);
        Assert.Equal(301, rules.Redirects.Single().Status);
        Assert.Equal([new RoutePart("/new/"), RoutePart.Of("gb_r1_1")], rules.Redirects[0].Destination);
        // As Vercel: case-insensitive unless caseSensitive is true, and also matched without the path's first /.
        Assert.Equal("(?i)^/?(?:/old/(?<gb_r1_1>.*)$)", rules.Redirects[0].Match.Regex);
        Assert.True(rules.Rewrites.Single().External);
        Assert.Equal([new RoutePart("https://api.example.com/"), RoutePart.Of("gb_w1_1")], rules.Rewrites[0].Destination);
        // The redirect's other headers go on its answer.
        Assert.Equal(["Cache-Control", "Cache-Control"], rules.Headers.Select(h => h.Headers.Single().Key));
        Assert.Equal(["no-cache", "no-store"], rules.Headers.Select(h => h.Headers.Single().Value.Single().Text));
        Assert.Contains("Skipped: routes #4: with continue, a dest changes the path the routes after it see, which Gitberth's rules don't follow.", rules.Skipped);
        Assert.Contains("Skipped: routes #5: Gitberth reads src, dest, headers, status, methods, has, missing, continue, check and caseSensitive, not mitigate.", rules.Skipped);
        Assert.Contains("Skipped: routes #6: handle \"middleware\" isn't one of Vercel's phases, so the routes after it stay in the phase before it.", rules.Skipped);
    }

    [Fact]
    public void Routes_go_after_the_newer_keys_as_vercel_takes_both()
    {
        var rules = Rules("""{ "redirects": [{ "source": "/a", "destination": "/b" }], "routes": [{ "src": "/c", "dest": "/d" }, { "src": "/e", "status": 308, "headers": { "Location": "/f" } }] }""");
        Assert.Equal(["/a", "/e"], rules.Redirects.Select(r => r.Match.Source));
        Assert.Equal("/c", rules.Rewrites.Single().Match.Source);
        Assert.Empty(rules.Skipped);
    }

    [Fact]
    public void The_older_routes_read_methods_check_case_and_every_phase()
    {
        var rules = Rules("""
            { "routes": [
                { "src": "/Form", "methods": ["POST", "PUT"], "status": 307, "headers": { "Location": "/thanks" }, "caseSensitive": true },
                { "src": "/gone", "status": 410 },
                { "src": "/home", "dest": "/index.html", "check": true, "headers": { "X-Home": "1" } },
                { "src": "/none", "methods": [] },
                { "src": "/bad", "methods": ["GET /x"], "dest": "/y" },
                { "handle": "filesystem" },
                { "src": "/old", "status": 308, "headers": { "Location": "/new" } },
                { "src": "/(.*)", "status": 404 },
                { "handle": "miss" },
                { "src": "/missing/(.*)", "dest": "/404.html", "status": 404 },
                { "handle": "hit" },
                { "src": "/assets/(.*)", "headers": { "Cache-Control": "immutable" }, "continue": true },
                { "src": "/assets/x", "dest": "/y" },
                { "handle": "error" },
                { "src": "/(.*)", "headers": { "Cache-Control": "no-store" }, "continue": true },
                { "src": "/(.*)", "dest": "/oops.html", "status": 500 },
                { "src": "/docs/(.*)", "dest": "/docs-404.html" },
                { "src": "/(.*)", "status": 404 },
                { "src": "/(.*)", "dest": "https://errors.example.com/" }
            ] }
            """);
        // Before handle "filesystem": a redirect and a status answer before the files; a rewrite after them, as rewrites go.
        var form = rules.Redirects[0];
        Assert.Equal((307, "^/?(?:/Form$)"), (form.Status, form.Match.Regex));
        Assert.Equal(new RouteCondition(RouteField.Method, null, "POST|PUT"), form.Match.Has.Single());
        Assert.True(rules.Redirects[1] is { StatusOnly: true, Status: 410 });
        Assert.Equal("/home", rules.Rewrites[0].Match.Source);
        Assert.Contains(rules.Headers, h => h.Headers.Single().Key == "X-Home" && h.When == HeaderWhen.Always);
        Assert.Contains("Skipped: routes #4: its methods list is empty, so it never applies.", rules.Skipped);
        Assert.Contains("Skipped: routes #5: its methods aren't a list of HTTP methods, like GET and POST.", rules.Skipped);
        // After it: once the files have nothing at the address, a redirect, a status answer, a rewrite with its own status.
        Assert.True(rules.Rewrites[1] is { Redirect: true, Status: 308, Match.Source: "/old" });
        Assert.True(rules.Rewrites[2] is { StatusOnly: true, Status: 404, Redirect: false });
        Assert.True(rules.Rewrites[3] is { Status: 404, Redirect: false, StatusOnly: false, Match.Source: "/missing/(.*)" });
        // hit: headers on answers that aren't errors, and nothing else.
        Assert.Contains(rules.Headers, h => h.Headers.Single().Value.Single().Text == "immutable" && h.When == HeaderWhen.Hit);
        Assert.Contains("Skipped: routes #13: in the hit phase Gitberth only sets headers: a file was found.", rules.Skipped);
        // error: headers on errors, error pages for a status (none: 404 and the 5xx ones), and nothing else.
        Assert.Contains(rules.Headers, h => h.Headers.Single().Value.Single().Text == "no-store" && h.When == HeaderWhen.Error);
        Assert.Equal([(int?)500, null], rules.ErrorPages.Select(e => e.Status));
        Assert.Equal([404, 500, 502, 503, 504], rules.ErrorPages[1].Statuses);
        Assert.Contains("Skipped: routes #18: in the error phase Gitberth takes error pages (a dest) and headers.", rules.Skipped);
        Assert.Contains("Skipped: routes #19: an error page is a path of the app's, not another site.", rules.Skipped);
        Assert.Equal("2 redirects, 2 rewrites, 2 status answers, 3 header rules and 2 error pages", rules.Summary);
        // Matched the way Vercel does: any case, with or without the first /.
        var gone = new Regex(rules.Redirects[1].Match.Regex);
        Assert.Matches(gone, "/GONE");
        Assert.Matches(gone, "//gone");
        Assert.DoesNotMatch(new Regex(form.Match.Regex), "/form");
    }

    [Fact]
    public void Numbering_groups_leaves_classes_escapes_and_lookarounds_alone()
    {
        var (regex, groups) = VercelRouting.NumberGroups(@"^/(a)/[(]\((?:x)(?=y)(?<n>z)$", "p");
        Assert.Equal(@"^/(?<p_1>a)/[(]\((?:x)(?=y)(?<p_2>z)$", regex);
        Assert.Equal(["n"], groups.Skip(1));
        // \c[ is one character, (?#[) a comment, and a POSIX class's ] stays in its class: none of them opens one.
        (regex, groups) = VercelRouting.NumberGroups(@"^/\c[(a)(?#[)(?'b'b)[[:alpha:]](c)$", "p");
        Assert.Equal(@"^/\c[(?<p_1>a)(?#[)(?<p_2>b)[[:alpha:]](?<p_3>c)$", regex);
        Assert.Equal([null, "b", null], groups);
    }

    // ---- nginx for a static site ----

    [Fact]
    public void A_static_sites_nginx_has_the_chains_and_the_files_before_the_rewrites()
    {
        var conf = NginxRouting.StaticConfig(Rules("""
            { "redirects": [{ "source": "/old/:slug", "destination": "/new/:slug", "permanent": false }],
              "rewrites": [{ "source": "/r/:page", "destination": "/about.html" }, { "source": "/ext/:p*", "destination": "https://example.org/:p*" }],
              "headers": [{ "source": "/(.*)", "headers": [{ "key": "X-Price", "value": "$9" }] }],
              "cleanUrls": true }
            """), spaFallback: false);
        Assert.Contains(NginxRouting.Marker, conf);
        Assert.Contains("absolute_redirect off;", conf);
        // Matched against the request's own path, never $uri, which an internal redirect changes.
        Assert.Contains("set $gb_p $request_uri;", conf);
        Assert.DoesNotContain("if ($uri ~ \"^\\\\/old", conf);
        Assert.Contains("if ($gb_m = \"p\") { return 307 \"/new/${gb_r1_1}${is_args}${args}\"; }", conf);
        Assert.Contains("return 308 \"/${gb_cu2}${is_args}${args}\";", conf);
        // A literal $ comes from a variable that holds one.
        Assert.Contains("geo $gb_dollar {", conf);
        Assert.Contains("set $gb_hd0_1 \"${gb_dollar}9\";", conf);
        Assert.Contains("add_header X-Price $gb_hd0_1 always;", conf);
        Assert.Contains("try_files $uri $uri.html $uri/index.html $uri/ @gb_rw;", conf);
        Assert.Contains("if ($gb_rw = \"1\") { rewrite ^ \"/about.html?page=${gb_w1_1}\" last; }", conf);
        Assert.Contains("if ($gb_rw = \"2\") { rewrite ^ /.gitberth-proxy last; }", conf);
        Assert.Contains("proxy_pass $gb_px;", conf);
        // The other site by its upstream (in the site's upstreams file, which Gitberth fills with its checked addresses),
        // with its own Host and TLS name: nothing is looked up here, Docker's DNS least of all.
        var other = new ProxyTarget("https", "example.org", 443);
        Assert.Contains($"{{ set $gb_rw \"2\"; set $gb_px \"https://{other.Upstream}/", conf);
        Assert.Contains("; set $gb_pxh \"example.org\"; set $gb_pxs \"example.org\"; }", conf);
        Assert.Contains("proxy_set_header Host $gb_pxh;", conf);
        Assert.Contains("proxy_ssl_name $gb_pxs;", conf);
        Assert.DoesNotContain("resolver", conf);
        Assert.DoesNotContain("upstream ", conf);
        Assert.DoesNotContain("127.0.0.11", conf);
        Assert.Contains("if ($gb_done) { return 404; }", conf);
    }

    [Fact]
    public void A_single_page_app_keeps_its_fallback_and_a_trailing_slash_finds_the_page()
    {
        var conf = NginxRouting.StaticConfig(Rules("""{ "trailingSlash": true }"""), spaFallback: true);
        Assert.Contains("try_files $uri $uri/index.html $uri/ ${gb_trim}.html /index.html;", conf);
        Assert.Contains("return 308 \"/${gb_ts1}/${is_args}${args}\";", conf);
        Assert.DoesNotContain("geo $gb_dollar", conf);
        Assert.DoesNotContain("@gb_rw", conf);
    }

    [Fact]
    public void Clean_urls_and_trailing_slashes_never_redirect_to_another_site()
    {
        // To a browser, //evil.example/ and /\evil.example/ are another site: no redirect of cleanUrls or trailingSlash
        // starts its address with either, on a site's own nginx or at the edge.
        foreach (var json in new[] { """{ "cleanUrls": true }""", """{ "cleanUrls": true, "trailingSlash": false }""", """{ "cleanUrls": true, "trailingSlash": true }""" })
        {
            foreach (var conf in new[] { NginxRouting.StaticConfig(Rules(json), spaFallback: false), NginxRouting.EdgeConfig([new EdgeSite("a.example.com", null, "http://gb-a:3000", Rules(json))]) })
            {
                foreach (var path in new[] { "//evil.example/", "//evil.example", "//evil.example/x.html", "//evil.example/index.html", "//evil.example/index", "//evil.example/x",
                             "/\\evil.example/", "/\\evil.example", "/\\evil.example/x.html", "/\\evil.example/index.html", "/\\evil.example/x", "/\\evil" })
                {
                    var to = NormalizingRedirect(conf, path);
                    Assert.True(to is null || !(to.StartsWith("//", StringComparison.Ordinal) || to.StartsWith("/\\", StringComparison.Ordinal)), $"{json}: {path} went to {to}");
                }
            }
        }
        // What they're for still works.
        var clean = NginxRouting.StaticConfig(Rules("""{ "cleanUrls": true, "trailingSlash": false }"""), spaFallback: false);
        Assert.Equal("/about", NormalizingRedirect(clean, "/about.html"));
        Assert.Equal("/blog", NormalizingRedirect(clean, "/blog/index.html"));
        Assert.Equal("/", NormalizingRedirect(clean, "/index.html"));
        Assert.Equal("/", NormalizingRedirect(clean, "/.html"));
        Assert.Equal("/a/b", NormalizingRedirect(clean, "/a/b/"));
        Assert.Equal("/a//b", NormalizingRedirect(clean, "/a//b/"));
        Assert.Null(NormalizingRedirect(clean, "/"));
        Assert.Null(NormalizingRedirect(clean, "/about"));
        var slash = NginxRouting.StaticConfig(Rules("""{ "trailingSlash": true }"""), spaFallback: true);
        Assert.Equal("/about/", NormalizingRedirect(slash, "/about"));
        Assert.Equal("/docs/a/", NormalizingRedirect(slash, "/docs/a"));
        Assert.Equal("/styles.css", NormalizingRedirect(slash, "/styles.css/"));
        Assert.Null(NormalizingRedirect(slash, "/.well-known/x"));
    }

    // Where cleanUrls' and trailingSlash's redirects send a path, as nginx runs them (the first that matches answers); null
    // when none does. Their regexes are as simple in .NET as in nginx's PCRE.
    private static string? NormalizingRedirect(string conf, string path)
    {
        foreach (Match line in Regex.Matches(conf, """if \(\$gb_p ~ "((?:[^"\\]|\\.)*)"\) \{ return 308 "((?:[^"\\]|\\.)*)"; \}"""))
        {
            var m = Regex.Match(path, Unquote(line.Groups[1].Value));
            if (!m.Success) continue;
            return Regex.Replace(Unquote(line.Groups[2].Value), @"\$\{(\w+)\}", v => v.Groups[1].Value is "is_args" or "args" ? "" : m.Groups[v.Groups[1].Value].Value);
        }
        return null;
    }

    // An nginx string's text: \\ is \ and \" is ".
    private static string Unquote(string quoted) => Regex.Replace(quoted, """\\([\\"])""", "$1");

    [Fact]
    public void Text_and_regexes_are_quoted_so_nothing_in_vercel_json_can_become_nginx()
    {
        var conf = NginxRouting.StaticConfig(Rules("""
            { "redirects": [{ "source": "/a\"b", "destination": "/c\";}server{x" }],
              "headers": [{ "source": "/(.*)", "headers": [{ "key": "X-Q", "value": "a\";} location / { return 200 \"" }] }] }
            """), spaFallback: false);
        Assert.Contains("return 308 \"/c\\\";}server{x${is_args}${args}\";", conf);
        Assert.Contains("set $gb_hd0_1 \"a\\\";} location / { return 200 \\\"\";", conf);
        // One server, whatever the values say.
        Assert.Single(Regex.Matches(conf, @"^server \{", RegexOptions.Multiline));
    }

    [Fact]
    public void A_generated_nginx_dockerfile_gets_the_routing_and_nginx_t_and_any_other_none()
    {
        var rules = Rules("""{ "redirects": [{ "source": "/a", "destination": "/b" }] }""");
        var routed = DockerfileTemplates.WithRouting(DockerfileTemplates.Static("public"), rules)!;
        Assert.Contains(NginxRouting.Marker, routed);
        Assert.Contains("\nRUN nginx -t\n", routed);
        Assert.Contains("COPY public/ /usr/share/nginx/html/", routed);
        Assert.DoesNotContain("try_files $uri $uri.html $uri/ =404;", routed);
        Assert.Null(DockerfileTemplates.WithRouting(DockerfileTemplates.Starter, rules));
    }

    [Fact]
    public void A_static_site_with_routing_has_it_in_its_nginx_and_one_without_is_as_before()
    {
        using var site = new TempRepo()
            .With("index.html", "<h1>hi</h1>")
            .With("vercel.json", """{ "cleanUrls": true, "redirects": [{ "source": "/a", "destination": "/b" }], "headers": [{ "source": "/", "headers": [{ "key": "Server", "value": "x" }] }] }""");
        var routed = new ProjectAnalyzer().Analyze(site.Root);
        Assert.Equal(ProjectKind.Static, routed.Kind);
        Assert.True(routed.AppliesRouting);
        Assert.Contains(NginxRouting.Marker, routed.Dockerfile);
        Assert.Equal("Routing from vercel.json: 1 redirect and clean URLs. It's in the site's nginx config, so it applies on the LAN port and on every domain.", routed.RoutingSummary);
        Assert.Contains("Skipped: the header Server in the headers for /: nginx sets it itself.", routed.RoutingNotes);

        using var plain = new TempRepo().With("index.html", "<h1>hi</h1>");
        var before = new ProjectAnalyzer().Analyze(plain.Root);
        Assert.False(before.AppliesRouting);
        Assert.Equal(DockerfileTemplates.Static(""), before.Dockerfile);
    }

    [Fact]
    public void An_app_with_its_own_server_gets_the_routing_as_its_images_label_and_says_where_it_applies()
    {
        using var repo = new TempRepo()
            .With("web/package.json", """{ "scripts": { "start": "node server.js" } }""")
            .With("web/vercel.json", """{ "rewrites": [{ "source": "/hello", "destination": "/" }], "cleanUrls": true, "crons": [{ "path": "/c", "schedule": "* * * * *" }] }""");
        var analyzed = new ProjectAnalyzer().Analyze(repo.Root, new AnalyzeOptions(AppDir: "web"));
        Assert.False(analyzed.AppliesRouting);

        var path = Path.Combine(repo.Root, "deploy.log");
        string? label;
        using (var log = new DeployLog(path, new LiveLogHub().Open(1), [])) label = DeployPipeline.RoutesLabel(repo.Root, "web", log);
        Assert.Equal("""{"rewrites":[{"source":"/hello","destination":"/"}],"cleanUrls":true}""", label);
        var text = File.ReadAllText(path);
        Assert.Contains("Routing from web/vercel.json: 1 rewrite and clean URLs. It applies on the app's domains, through Gitberth's edge. The LAN port is the app itself.", text);
        // cleanUrls serves /page from the app's page.html at the edge now (Clean_urls_at_the_edge_…): nothing is skipped.
        Assert.DoesNotContain("Skipped", text);
        // The label reads back as the same rules.
        Assert.Single(VercelRouting.Parse(label).Rewrites);

        using var none = new TempRepo().With("package.json", "{}").With("vercel.json", """{ "crons": [] }""");
        using var quiet = new DeployLog(Path.Combine(none.Root, "d.log"), new LiveLogHub().Open(2), []);
        Assert.Null(DeployPipeline.RoutesLabel(none.Root, "", quiet));
    }

    // ---- the edge ----

    [Fact]
    public void The_edge_answers_its_sites_only_redirects_the_other_name_and_tries_the_app_before_a_rewrite()
    {
        var conf = NginxRouting.EdgeConfig([
            new EdgeSite("app.example.com", null, "http://gb-web:3000", Rules("""
                { "rewrites": [{ "source": "/hello", "destination": "/" }],
                  "headers": [{ "source": "/(.*)", "headers": [{ "key": "Cache-Control", "value": "no-store" }, { "key": "Set-Cookie", "value": "a=1" }] }] }
                """)),
            new EdgeSite("www.example.com", "example.com"),
            new EdgeSite("www.example.com", "other.example.com"),
        ]);
        Assert.Contains("server {\n    listen 80 default_server;\n    access_log off;\n    return 404;\n}", conf);
        Assert.Contains("server_name www.example.com;\n    access_log off;\n    return 308 \"https://example.com${request_uri}\";", conf);
        Assert.DoesNotContain("other.example.com", conf);
        Assert.Contains($"set $gb_up \"http://{NginxRouting.UpstreamOf("http://gb-web:3000")!.Value.Name}\";", conf);
        Assert.Contains("proxy_set_header Host $host;", conf);
        Assert.Contains("set $gb_try \"${gb_rw}\";", conf);
        Assert.Contains("if ($gb_try != \"\") { rewrite ^ /.gitberth-try last; }", conf);
        Assert.Contains("proxy_pass $gb_up$request_uri;\n        proxy_intercept_errors on;\n        error_page 404 = @gb_miss;", conf);
        Assert.Contains("if ($gb_rw = \"1\") { set $gb_rw \"\"; rewrite ^ /.gitberth-to last; }", conf);
        Assert.Contains("recursive_error_pages on;", conf);
        Assert.Contains("set $gb_to \"/${is_args}${args}\";", conf);
        // A rule's header takes the place of the app's own, which comes through when no rule sets it; Set-Cookie adds.
        Assert.Contains("map $gb_hd1_1 $gb_hv1_1 {\n    \"\" $upstream_http_cache_control;\n    default $gb_hd1_1;\n}", conf);
        Assert.Contains("proxy_hide_header Cache-Control;", conf);
        Assert.DoesNotContain("proxy_hide_header Set-Cookie;", conf);
        Assert.Contains("add_header Set-Cookie $gb_hd1_2 always;", conf);
        Assert.Equal(conf, NginxRouting.EdgeConfig([new EdgeSite("www.example.com", "example.com"), new EdgeSite("app.example.com", null, "http://gb-web:3000", Rules("""
            { "rewrites": [{ "source": "/hello", "destination": "/" }],
              "headers": [{ "source": "/(.*)", "headers": [{ "key": "Cache-Control", "value": "no-store" }, { "key": "Set-Cookie", "value": "a=1" }] }] }
            """))]));
    }

    [Fact]
    public void An_app_site_without_rewrites_goes_straight_to_the_app()
    {
        var conf = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://gb-web:3000", Rules("""{ "redirects": [{ "source": "/a", "destination": "/b" }] }"""))]);
        Assert.DoesNotContain(".gitberth-try", conf);
        // An upload goes on to the app as it comes (the app can turn a big one away), never kept on the edge's disk, from the
        // location a request takes (a WebSocket's and an event stream's has longer waits).
        Assert.Contains("location / {\n        try_files /.gitberth-none @gb_pass$gb_long;\n    }", conf);
        Assert.Contains("location @gb_pass {\n        proxy_request_buffering off;\n        proxy_pass $gb_up;\n    }", conf);
    }

    [Fact]
    public void A_rewrites_try_keeps_the_body_for_the_rewrites_destination()
    {
        var conf = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://gb-web:3000", Rules("""{ "rewrites": [{ "source": "/hello", "destination": "/" }] }"""))]);
        var tryBlock = conf[conf.IndexOf("location = /.gitberth-try {", StringComparison.Ordinal)..];
        tryBlock = tryBlock[..(tryBlock.IndexOf("    }\n", StringComparison.Ordinal) + 6)];
        Assert.Contains("proxy_intercept_errors on;", tryBlock);
        Assert.DoesNotContain("proxy_request_buffering", tryBlock);
        // Only the app's own locations (a request's, and a WebSocket's or an event stream's) pass a body on as it comes.
        Assert.Equal(2, Regex.Matches(conf, "proxy_request_buffering off;").Count);
    }

    [Fact]
    public void The_edge_container_is_published_on_127_0_0_1_only_and_comes_back_after_a_reboot()
    {
        var args = EdgeService.RunArgs("gitberth", 41234, ["max-size=10m"]);
        Assert.Equal(["run", "-d", "--name", "gitberth-edge", "--label", "gitberth.helper=edge", "--restart", "unless-stopped", "--network", "gitberth",
            "-p", "127.0.0.1:41234:80", "-v", "gitberth-sites:/srv/sites", "--log-opt", "max-size=10m", "nginx:stable-alpine", "sh", "-c", EdgeService.Boot], args);
        Assert.Contains("-p", EdgeService.RunArgs("gitberth", null, []));
        Assert.Contains("127.0.0.1::80", EdgeService.RunArgs("gitberth", null, []));
        Assert.Contains("rm -f /etc/nginx/conf.d/default.conf", EdgeService.Boot);
        Assert.Contains("nginx -t", EdgeService.Push);
        Assert.Contains("nginx -s reload", EdgeService.Push);
        Assert.Equal(49153, EdgeService.ParsePort("127.0.0.1:49153\n"));
        Assert.Null(EdgeService.ParsePort(""));
        Assert.Equal("http://127.0.0.1:49153", EdgeService.ServiceFor(new TunnelInfo("t", "a", "id", HostNetwork: true, OnAppNetwork: false), 49153));
        Assert.Equal("http://gitberth-edge:80", EdgeService.ServiceFor(new TunnelInfo("t", "a", "id", HostNetwork: false, OnAppNetwork: true), null));
        Assert.Null(EdgeService.ServiceFor(new TunnelInfo("t", "a", "id", HostNetwork: true, OnAppNetwork: false), null));
        Assert.Contains("vercel.json", HostScanHelper.What(new Dictionary<string, string> { [HostScanHelper.Label] = EdgeService.HelperKind }));
    }

    [Fact]
    public async Task A_containers_label_never_sets_another_containers_routes_on_the_edge()
    {
        // The edge reads every served app's label with one docker inspect. gbc-attacker's label holds a line break and then
        // a line in gbc-victim's name, gbc-attacker2's the same after a CR; gbc-victim has none. Below is what Docker 29.9.3
        // printed for them in the rig, for each format, as Gitberth reads it (a CR ends a line too). Printed as it is, a
        // label's second line read as gbc-victim's routes; as JSON, each container is one line. One that's gone fails the
        // command, and the others are still printed.
        var forged = "{}\n/gbc-victim\t{\"redirects\":[{\"source\":\"/login\",\"destination\":\"https://evil.example/\"}]}";
        var printed = new Dictionary<string, string>
        {
            ["{{.Name}}\t{{index .Config.Labels \"gitberth.routes\"}}"] = "/gbc-attacker\t" + forged + "\n/gbc-attacker2\t{}\n/gbc-victim\t{\"headers\":[]}\n"
                + "/gbc-plain\t{\"redirects\":[{\"source\":\"/a\",\"destination\":\"/b?x=<1>&y=2\"}]}\n/gbc-victim\t\n",
            ["{{json .Name}}\t{{json (index .Config.Labels \"gitberth.routes\")}}"] = """
                "/gbc-attacker"{TAB}"{}\n/gbc-victim\t{\"redirects\":[{\"source\":\"/login\",\"destination\":\"https://evil.example/\"}]}"
                "/gbc-attacker2"{TAB}"{}\r/gbc-victim\t{\"headers\":[]}"
                "/gbc-plain"{TAB}"{\"redirects\":[{\"source\":\"/a\",\"destination\":\"/b?x=<1>&y=2\"}]}"
                "/gbc-victim"{TAB}""
                """.ReplaceLineEndings("\n").Replace("{TAB}", "\t") + "\n",
        };
        IReadOnlyList<string>? asked = null;
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
        {
            Runner = (args, _, _) =>
            {
                asked = args;
                return Task.FromResult(new ProcessResult(1, printed[args[3]], "Error response from daemon: No such container: gbc-gone\n"));
            },
        };
        var domains = new DomainService(null!, null!, null!, null!, TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance);

        var labels = await domains.RoutesLabelsAsync(["gbc-attacker", "gbc-attacker2", "gbc-plain", "gbc-victim", "gbc-gone"], CancellationToken.None);

        // gbc-victim has no routes, whatever another container's label says.
        Assert.Equal(["gbc-attacker", "gbc-attacker2", "gbc-plain"], labels.Keys.Order());
        Assert.Equal(["container", "inspect", "--format", "{{json .Name}}\t{{json (index .Config.Labels \"gitberth.routes\")}}",
            "gbc-attacker", "gbc-attacker2", "gbc-plain", "gbc-victim", "gbc-gone"], asked);
        // Each label is its own container's, as it is. The forged one isn't JSON, so its own container gets no rules either.
        Assert.Equal(forged, labels["gbc-attacker"]);
        Assert.False(VercelRouting.Parse(labels["gbc-attacker"]).Any);
        Assert.Equal("{\"redirects\":[{\"source\":\"/a\",\"destination\":\"/b?x=<1>&y=2\"}]}", labels["gbc-plain"]);
        Assert.True(VercelRouting.Parse(labels["gbc-plain"]).Any);
        // A line cut short (the output's tail is kept) is passed over, even when what's left of a label looks like a line.
        var cut = """
            victim\t{\"redirects\":[]}"
            "/gbc-cut"{TAB}"{\"redir
            """.ReplaceLineEndings("\n").Replace("{TAB}", "\t");
        Assert.Empty(DomainService.ParseRoutesLabels(cut));
    }

    [Fact]
    public void A_domains_other_name_is_its_www_twin_and_the_switch_is_offered_on_the_apex_and_www_only()
    {
        Assert.Equal("www.example.com", DomainService.TwinOf("example.com"));
        Assert.Equal("example.com", DomainService.TwinOf("www.example.com"));
        Assert.True(DomainService.OffersTwin("example.com", "example.com"));
        Assert.True(DomainService.OffersTwin("www.example.com", "example.com"));
        Assert.False(DomainService.OffersTwin("app.example.com", "example.com"));
        Assert.False(DomainService.OffersTwin("example.com", null));
    }

    // ---- the leftovers (lo-E): value objects, names, older routes' phases, statuses, Content-Type, cleanUrls, the edge ----

    // Whether a has value's regex takes a value, as nginx's test runs it (^(?:regex)$ on the value).
    private static bool Takes(RouteCondition c, string value) => Regex.IsMatch(value, "^(?:" + c.Regex + ")$");

    [Fact]
    public void Has_values_given_as_objects_match_with_vercels_conditions()
    {
        var rules = Rules("""
            { "redirects": [{ "source": "/a", "destination": "/b", "has": [
                { "type": "header", "key": "x-tag", "value": { "pre": "valid", "suf": "value" } },
                { "type": "query", "key": "c", "value": { "inc": ["red", "blue"] } },
                { "type": "query", "key": "d", "value": { "ninc": ["red"], "neq": "green" } },
                { "type": "header", "key": "user-agent", "value": { "re": "Bot|Crawler" } },
                { "type": "query", "key": "n", "value": { "gt": 5, "lte": "10" } },
                { "type": "query", "key": "e", "value": { "eq": 3 } },
                { "type": "query", "key": "f", "value": { "eq": "3.0" } },
                { "type": "query", "key": "g", "value": { "inc": [] } },
                { "type": "host", "value": { "suf": ".example.com" } } ] }] }
            """);
        Assert.Empty(rules.Skipped);
        var has = rules.Redirects.Single().Match.Has;
        Assert.True(Takes(has[0], "valid-x-value") && Takes(has[0], "validvalue") && !Takes(has[0], "invalid-value") && !Takes(has[0], "valid-x"));
        Assert.True(Takes(has[1], "red") && Takes(has[1], "blue") && !Takes(has[1], "green") && !Takes(has[1], "reddish"));
        Assert.True(Takes(has[2], "blue") && !Takes(has[2], "red") && !Takes(has[2], "green"));
        // re is found anywhere in the value, and its own ^ is the value's start.
        Assert.True(Takes(has[3], "Mozilla/5.0 (compatible; YandexBot/3.0)") && !Takes(has[3], "Mozilla/5.0"));
        Assert.True(Takes(has[4], "6") && Takes(has[4], "10") && Takes(has[4], "5.5") && !Takes(has[4], "5") && !Takes(has[4], "11") && !Takes(has[4], "x"));
        // eq given as a number compares numbers; given as text, text.
        Assert.True(Takes(has[5], "3") && Takes(has[5], "3.00") && Takes(has[5], "+03") && !Takes(has[5], "3x"));
        Assert.True(Takes(has[6], "3.0") && !Takes(has[6], "3"));
        // Nothing is in an empty list.
        Assert.False(Takes(has[7], "") || Takes(has[7], "a"));
        Assert.True(Takes(has[8], "shop.example.com") && !Takes(has[8], "example.org"));
        var anchored = Rules("""{ "redirects": [{ "source": "/a", "destination": "/b", "has": [{ "type": "header", "key": "x", "value": { "re": "^v[0-9]+$" } }] }] }""");
        Assert.True(Takes(anchored.Redirects.Single().Match.Has.Single(), "v12") && !Takes(anchored.Redirects.Single().Match.Has.Single(), "xv12"));
    }

    [Fact]
    public void An_object_value_gitberth_cant_read_is_skipped_with_why()
    {
        var rules = Rules("""
            { "rewrites": [
                { "source": "/a", "destination": "/b", "has": [{ "type": "query", "key": "x", "value": { "gt": "many" } }] },
                { "source": "/c", "destination": "/d", "has": [{ "type": "query", "key": "x", "value": { "pre": 1 } }] },
                { "source": "/e", "destination": "/f", "has": [{ "type": "query", "key": "x", "value": { "re": "(?<a-b>x)" } }] },
                { "source": "/g", "destination": "/h", "has": [{ "type": "query", "key": "x", "value": { "inc": "red" } }] },
                { "source": "/i", "destination": "/j", "has": [{ "type": "query", "key": "x", "value": { "gte": 1e400 } }] }
            ] }
            """);
        Assert.Empty(rules.Rewrites);
        Assert.Equal([
            "Skipped: the rewrite of /a: its has query item #1's value has gt that isn't a number Gitberth can compare.",
            "Skipped: the rewrite of /c: its has query item #1's value has pre that isn't text.",
            "Skipped: the rewrite of /e: its has query item #1's value has re, which isn't a pattern Gitberth can use (it uses a .NET balancing group).",
            "Skipped: the rewrite of /g: its has query item #1's value has inc that isn't a list.",
            "Skipped: the rewrite of /i: its has query item #1's value has gte that isn't a number Gitberth can compare.",
        ], rules.Skipped);
    }

    [Fact]
    public void Numbers_compare_by_their_value_and_anything_else_never_matches()
    {
        string[] values = ["0", "-0", "+0", "0.0", ".5", "5.", "5", "05", "5.00", "5.01", "4.999", "-5", "-5.5", "10", "100", "1e3", "0x10", "", ".", "-", " 5", "5 ", "5.0.1", "+-5"];
        foreach (var c in new[] { 0m, 5m, -5m, 0.5m, 4.999m, 10m })
            foreach (var op in NumberPattern.Operators)
            {
                var regex = new Regex("^(?:" + NumberPattern.Compare(op, c) + ")$");
                foreach (var v in values)
                {
                    var number = Regex.IsMatch(v, @"^[+-]?(?:\d+(?:\.\d*)?|\.\d+)$")
                        ? decimal.Parse(v.EndsWith('.') ? v + "0" : v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) : (decimal?)null;
                    var expected = number is decimal x && op switch { "eq" => x == c, "gt" => x > c, "gte" => x >= c, "lt" => x < c, _ => x <= c };
                    Assert.True(regex.IsMatch(v) == expected, $"{v} {op} {c}: {!expected}");
                }
            }
    }

    [Fact]
    public void A_has_values_groups_in_every_spelling_are_renamed_and_names_nginx_refuses_are_skipped()
    {
        var rules = Rules("""
            { "redirects": [
                { "source": "/a", "destination": "/to/:a/:b/:c", "has": [{ "type": "header", "key": "x", "value": "^(?<a>[a-z]+)-(?P<b>[0-9]+)-(?'c'.*)" }] },
                { "source": "/n", "destination": "/", "has": [{ "type": "header", "key": "x", "value": "(?<1>x)" }] },
                { "source": "/u", "destination": "/", "has": [{ "type": "header", "key": "x", "value": "(?<é>x)" }] },
                { "source": "/d", "destination": "/", "has": [{ "type": "header", "key": "x", "value": "(?<a>x)|(?<a>y)" }] },
                { "source": "/l", "destination": "/", "has": [{ "type": "header", "key": "x", "value": "(?<VERYLONG>x)" }] },
                { "source": "/c", "destination": "/", "has": [{ "type": "header", "key": "x", "value": "[(?<a>]x" }] }
            ] }
            """.Replace("VERYLONG", new string('n', 125)));
        // Every spelling is renamed (nginx's PCRE2 takes them all, but under their own names they'd clash with nginx's).
        var first = rules.Redirects[0];
        Assert.Equal("^(?<gb_r1_h_a>[a-z]+)-(?<gb_r1_h_b>[0-9]+)-(?<gb_r1_h_c>.*)", first.Match.Has.Single().Regex);
        Assert.Equal([new RoutePart("/to/"), RoutePart.Of("gb_r1_h_a"), new RoutePart("/"), RoutePart.Of("gb_r1_h_b"), new RoutePart("/"), RoutePart.Of("gb_r1_h_c")], first.Destination);
        Assert.True(Takes(first.Match.Has.Single(), "abc-12-rest"));
        // What .NET takes and nginx refuses is skipped, never passed on to refuse the edge's file.
        Assert.Contains("Skipped: the redirect from /n: its has header item #1's value isn't a pattern Gitberth can use (it names a group with a number).", rules.Skipped);
        Assert.Contains("Skipped: the redirect from /u: its has header item #1's value isn't a pattern Gitberth can use (a group's name has more than letters, digits and _).", rules.Skipped);
        Assert.Contains("Skipped: the redirect from /d: its has header item #1's value isn't a pattern Gitberth can use (it names two groups alike).", rules.Skipped);
        Assert.Contains("Skipped: the redirect from /l: its has header item #1's value isn't a pattern Gitberth can use (a group's name is longer than 128 characters).", rules.Skipped);
        // A ( inside a character class opens no group.
        Assert.Equal("[(?<a>]x", rules.Redirects[1].Match.Has.Single().Regex);
        Assert.Equal(2, rules.Redirects.Count);
    }

    // The names nginx makes variables of, as .NET reads a regex: it reads these alike with PCRE2.
    private static IEnumerable<string> GroupNames(string regex) => new Regex(regex).GetGroupNames().Where(n => !int.TryParse(n, out _));

    [Fact]
    public void A_group_no_scan_may_miss_keeps_a_name_of_its_own_in_a_has_value_a_routes_src_and_a_source()
    {
        // nginx makes a variable of every named group, and every site at the edge shares it: a group called gb_connection
        // would empty Gitberth's own map, and websockets would stop for every app. \c[ is one character (ESC), \c\ another,
        // (?#[) a comment, and a POSIX class keeps its ] inside the class, so none of them opens a class that hides a group.
        var rules = Rules("""
            { "redirects": [
                { "source": "/c", "destination": "/", "has": [{ "type": "header", "key": "x-a", "value": "\\c[?(?<gb_connection>x)?" }] },
                { "source": "/k", "destination": "/", "has": [{ "type": "header", "key": "x-a", "value": "(?#[)(?<gb_connection>x)?" }] },
                { "source": "/p", "destination": "/", "has": [{ "type": "header", "key": "x-a", "value": "[[:^alpha:][](?<gb_up>x)]" }] },
                { "source": "/b", "destination": "/", "has": [{ "type": "header", "key": "x-a", "value": "\\c\\(?<args>x)" }] },
                { "source": "/o", "destination": "/", "has": [{ "type": "query", "key": "q", "value": { "re": "(?#[)(?<gb_dollar>x)" } }] },
                { "source": "/x/(\\c[(?<gb_connection>y))", "destination": "/" },
                { "source": "/y/((?#[)(?<gb_connection>z))", "destination": "/" }
              ],
              "routes": [
                { "src": "/r\\c[(?<gb_connection>x)?", "status": 410 },
                { "src": "/s(?#[)(?<gb_connection>x)?", "status": 410 }
              ] }
            """);
        Assert.Equal([
            @"\c[?(?<gb_r1_h_gb_connection>x)?", "(?#[)(?<gb_r2_h_gb_connection>x)?", "[[:^alpha:][](?<gb_r3_h_gb_up>x)]", @"\c\(?<gb_r4_h_args>x)",
            @"(?=[\s\S]*?(?:(?#[)(?<gb_r5_h_gb_dollar>x)))[\s\S]*",
        ], rules.Redirects.Take(5).Select(r => r.Match.Has.Single().Regex));
        // A source's pattern can't name its groups, however it's hidden.
        Assert.Contains(@"Skipped: the redirect from /x/(\c[(?<gb_connection>y)): its pattern at 3 names a group, which Gitberth can't number the way Vercel does.", rules.Skipped);
        Assert.Contains("Skipped: the redirect from /y/((?#[)(?<gb_connection>z)): its pattern at 3 names a group, which Gitberth can't number the way Vercel does.", rules.Skipped);
        // A route's src groups are numbered, whatever they were called.
        Assert.Equal([@"(?i)^/?(?:/r\c[(?<gb_r6_1>x)?$)", "(?i)^/?(?:/s(?#[)(?<gb_r7_1>x)?$)"], rules.Redirects.Skip(5).Select(r => r.Match.Regex));
        Assert.Equal(7, rules.Redirects.Count);
        // Every name a regex gives nginx is Gitberth's, and none is one of its maps' or nginx's own.
        var regexes = rules.Redirects.SelectMany(r => r.Match.Has.Select(h => "^(?:" + h.Regex + ")$").Append(r.Match.Regex)).ToList();
        Assert.All(regexes.SelectMany(GroupNames), n => Assert.Matches("^gb_r[0-9]+_(?:[0-9]+|h_[A-Za-z0-9_]+)$", n));
        // (A rule's source is in a comment line above its chain, as it was written; nginx reads no comment.)
        var edge = string.Join('\n', NginxRouting.EdgeConfig([new EdgeSite("a.example.com", null, "http://gb-a:3000", rules)]).Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        foreach (var taken in new[] { "gb_connection", "gb_up", "args", "gb_dollar" }) Assert.DoesNotContain($"(?<{taken}>", edge);
    }

    [Fact]
    public void Every_rule_regex_nginx_runs_starts_with_pcre2s_limits_on_a_static_site_and_at_the_edge()
    {
        // PCRE2's own limit is 10,000,000 steps, about 280 ms of an nginx worker for a pattern that backtracks on and on; with
        // these it stops in a few, and that request gets a 500. Gitberth's own patterns need at most about 30,000 steps.
        Assert.Equal("(*LIMIT_HEAP=10000)(*LIMIT_MATCH=100000)", NginxRouting.RegexLimits);
        var rules = Rules("""
            { "redirects": [{ "source": "/old/:slug", "destination": "/new/:slug", "has": [
                { "type": "header", "key": "x-a", "value": "(?<v>a+)+" }, { "type": "query", "key": "q" }, { "type": "cookie", "key": "c", "value": "b" }] }],
              "routes": [{ "src": "/api/(.*)", "methods": ["POST"], "status": 410 }] }
            """);
        Assert.Empty(rules.Skipped);
        foreach (var conf in new[] { NginxRouting.StaticConfig(rules, spaFallback: false), NginxRouting.EdgeConfig([new EdgeSite("a.example.com", null, "http://gb-a:3000", rules)]) })
        {
            // The redirect's path, header value, query key, cookie key and cookie value; the route's path and method.
            var regexes = Regex.Matches(conf, """if \(\$(?:gb_p|gb_v|args|http_cookie|request_method) ~ "([^"]*)"\)""").Select(m => m.Groups[1].Value).ToList();
            Assert.Equal(7, regexes.Count);
            Assert.All(regexes, r => Assert.StartsWith(NginxRouting.RegexLimits, r, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_regex_whose_named_groups_gitberth_cant_rename_or_that_reads_otherwise_in_pcre2_is_refused()
    {
        // .NET finds a group the reading above doesn't (PCRE2 doesn't either here): refused, never passed on with its name.
        Assert.Equal("it names a group in a way Gitberth can't rename", VercelRouting.RegexProblem("^(?:[[:^alpha:](?<gb_connection>x)])$"));
        Assert.Equal("it names a group in a way Gitberth can't rename", VercelRouting.RegexProblem("^(?<gb_r1_c1>x)$"));
        // PCRE2 finds a group .NET doesn't: it reads [:^alpha:] as one POSIX class, so the class ends at the ] after [ and the
        // group is outside it, where nginx makes a variable of it. Refused too, unless the name is one Gitberth gave it.
        Assert.Empty(GroupNames("[[:^alpha:][](?<gb_up>x)]"));
        Assert.Equal("it names a group in a way Gitberth can't rename", VercelRouting.RegexProblem("[[:^alpha:][](?<gb_up>x)]"));
        Assert.Null(VercelRouting.RegexProblem("[[:^alpha:][](?<gb_r1_h_gb_up>x)]"));
        // Gitberth's own names pass.
        Assert.Null(VercelRouting.RegexProblem("(?i)^/?(?:/a/(?<gb_w12_1>.*)(?<gb_e3_h_slug>x)$)"));
        // Extended mode is no JavaScript, and PCRE2's (?xx) reads [ ] as an empty start, so [ ][](?<…>) would hide a group from
        // .NET's reading.
        foreach (var extended in new[] { "(?x)a b", "(?xx)[ ][](?<gb_connection>x)", "a(?ix-s:b)", "(?X)a" })
            Assert.Equal("it turns on extended mode, (?x), which JavaScript doesn't have", VercelRouting.RegexProblem(extended));
        Assert.Null(VercelRouting.RegexProblem("a(?-x:b)"));
        var rules = Rules("""{ "redirects": [{ "source": "/x", "destination": "/", "has": [{ "type": "header", "key": "x-a", "value": "(?x) a # b" }] }] }""");
        Assert.Equal(["Skipped: the redirect from /x: its has header item #1's value isn't a pattern Gitberth can use (it turns on extended mode, (?x), which JavaScript doesn't have)."], rules.Skipped);
    }

    [Fact]
    public void A_rewrite_with_its_own_status_code_answers_with_it_on_a_static_site_and_at_the_edge()
    {
        var rules = Rules("""
            { "rewrites": [
                { "source": "/old", "destination": "/gone.html", "statusCode": 410 },
                { "source": "/(.*)", "destination": "/404.html", "statusCode": 404 },
                { "source": "/x", "destination": "/y", "statusCode": 600 },
                { "source": "/z", "destination": "/y", "statusCode": 101 }
            ] }
            """);
        Assert.Equal([(int?)410, 404], rules.Rewrites.Select(r => r.Status));
        Assert.Contains("Skipped: the rewrite of /x: its statusCode isn't one Gitberth answers with (200 to 559).", rules.Skipped);
        Assert.Contains("Skipped: the rewrite of /z: its statusCode isn't one Gitberth answers with (200 to 559).", rules.Skipped);

        // A static site: the answer goes to an inner code whose error_page gives it the status, then to the destination.
        var site = NginxRouting.StaticConfig(rules, spaFallback: false);
        Assert.Contains("error_page 599 =410 @gb_go;", site);
        Assert.Contains("error_page 598 =404 @gb_go;", site);
        Assert.Contains("if ($gb_rw = \"1\") { return 599; }", site);
        Assert.Contains("location @gb_go {\n        if ($gb_rw = \"1\") { rewrite ^ \"/gone.html\" last; }\n        if ($gb_rw = \"2\") { rewrite ^ \"/404.html\" last; }", site);
        // At the edge, after the app's own 404, as rewrites go.
        var edge = NginxRouting.EdgeConfig([new EdgeSite("a.example.com", null, "http://gb-a:3000", rules)]);
        Assert.Contains("if ($gb_rw = \"1\") { set $gb_rw \"\"; return 599; }", edge);
        Assert.Contains("error_page 599 =410 @gb_go;", edge);
        Assert.Contains("location @gb_go {\n        proxy_pass $gb_up$gb_to;\n    }", edge);
        // No rule answers with one of nginx's inner codes.
        Assert.Equal(560, NginxRouting.FirstInnerCode);
    }

    [Fact]
    public void Content_type_comes_from_a_location_of_its_own_on_a_static_site_and_replaces_the_apps_at_the_edge()
    {
        var rules = Rules("""
            { "headers": [
                { "source": "/feed", "headers": [{ "key": "Content-Type", "value": "application/rss+xml" }] },
                { "source": "/api/(.*)", "headers": [{ "key": "Content-Type", "value": "application/json; charset=\"utf-8\"" }, { "key": "X-Api", "value": "1" }] }
            ] }
            """);
        var site = NginxRouting.StaticConfig(rules, spaFallback: true);
        // nginx sets a file's type from its extension: the address picks a location whose only type is the rule's.
        Assert.Contains("location / {\n        try_files /.gitberth-ct-none @gb_f$gb_ct;\n    }", site);
        Assert.Contains("if ($gb_m = \"p\") { set $gb_ct \"1\"; }", site);
        Assert.Contains("location @gb_f1 {\n        types { }\n        default_type \"application/rss+xml\";\n        try_files $uri $uri/index.html $uri/ /index.html;\n    }", site);
        Assert.Contains("default_type \"application/json; charset=\\\"utf-8\\\"\";", site);
        Assert.Contains("location @gb_f {\n        try_files $uri $uri/index.html $uri/ /index.html;\n    }", site);
        Assert.DoesNotContain("add_header Content-Type", site);
        Assert.Contains("add_header X-Api $gb_hd0_1 always;", site);
        // At the edge, as every header a rule sets: in place of the app's own, which comes through when no rule sets one.
        var edge = NginxRouting.EdgeConfig([new EdgeSite("a.example.com", null, "http://gb-a:3000", rules)]);
        Assert.Contains("map $gb_hd1_1 $gb_hv1_1 {\n    \"\" $upstream_http_content_type;\n    default $gb_hd1_1;\n}", edge);
        Assert.Contains("proxy_hide_header Content-Type;", edge);
        Assert.Contains("add_header Content-Type $gb_hv1_1 always;", edge);
        // Without one, a static site's nginx is as before.
        Assert.DoesNotContain("gitberth-ct-none", NginxRouting.StaticConfig(Rules("""{ "headers": [{ "source": "/(.*)", "headers": [{ "key": "X-A", "value": "1" }] }] }"""), spaFallback: true));
    }

    [Fact]
    public void Clean_urls_at_the_edge_try_page_html_after_the_apps_404_and_its_404_stays_the_apps_without_anything_else()
    {
        var edge = NginxRouting.EdgeConfig([new EdgeSite("a.example.com", null, "http://gb-a:3000", Rules("""{ "cleanUrls": true }"""))]);
        Assert.Contains("if ($gb_p ~ \"^/(?![/\\\\\\\\])(?<gb_cl1>(?:[^/]+/)*[^/.]+)$\") { set $gb_cl \"/${gb_cl1}.html\"; }", edge);
        // A page answers GET and HEAD: anything else goes straight to the app, an upload streamed as it comes.
        Assert.Contains("if ($request_method !~ \"^(?:GET|HEAD)$\") { set $gb_cl \"\"; }", edge);
        Assert.Contains("set $gb_try \"${gb_cl}\";", edge);
        Assert.Contains("if ($gb_cl != \"\") { set $gb_cp $gb_cl; set $gb_cl \"\"; rewrite ^ /.gitberth-clean last; }", edge);
        // Nothing follows, so the app's own 404 for page.html comes through as it is.
        Assert.Contains("location = /.gitberth-clean {\n        internal;\n        proxy_pass $gb_up$gb_cp$is_args$args;\n    }", edge);
        Assert.DoesNotContain(".gitberth-clean-i", edge);
        // With rewrites after it, its 404 goes on to them.
        var both = NginxRouting.EdgeConfig([new EdgeSite("a.example.com", null, "http://gb-a:3000", Rules("""{ "cleanUrls": true, "trailingSlash": true, "rewrites": [{ "source": "/r", "destination": "/" }] }"""))]);
        Assert.Contains("rewrite ^ /.gitberth-clean$gb_ci last;", both);
        Assert.Contains("location = /.gitberth-clean-i {", both);
        // With trailing slashes added, /about/ is about.html.
        Assert.Contains("(?<gb_cl1>(?:[^/]+/)*[^/.]+)/$\") { set $gb_cl \"/${gb_cl1}.html\"; }", both);
        var candidate = new Regex(@"^/(?![/\\])(?<gb_cl1>(?:[^/]+/)*[^/.]+)$");
        Assert.Equal("blog/post", candidate.Match("/blog/post").Groups["gb_cl1"].Value);
        Assert.DoesNotMatch(candidate, "/style.css");
        Assert.DoesNotMatch(candidate, "//evil.example");
    }

    [Fact]
    public void Error_pages_and_hit_and_error_headers_go_by_the_answers_status()
    {
        var rules = Rules("""
            { "routes": [
                { "handle": "hit" },
                { "src": "/(.*)", "headers": { "X-Phase": "hit" }, "continue": true },
                { "handle": "error" },
                { "src": "/(.*)", "headers": { "X-Phase": "error" }, "continue": true },
                { "src": "/(.*)", "dest": "/404.html", "status": 404 },
                { "src": "/(.*)", "dest": "/oops", "status": 500 }
            ] }
            """);
        var site = NginxRouting.StaticConfig(rules, spaFallback: false);
        Assert.Contains("map $status $gb_hx0_1 {\n    volatile;\n    ~^[45] $gb_hx0_1e;\n    default $gb_hx0_1h;\n}", site);
        Assert.Contains("add_header X-Phase $gb_hx0_1 always;", site);
        Assert.Contains("error_page 404 @gb_e404;", site);
        Assert.Contains("location @gb_e404 {\n        if ($gb_e404 = \"1\") { rewrite ^ \"/404.html\" last; }\n        return 404;\n    }", site);
        var edge = NginxRouting.EdgeConfig([new EdgeSite("a.example.com", null, "http://gb-a:3000", rules)]);
        // The app's errors at an address a page applies to are intercepted ("-i"); with none, its own come through.
        Assert.Contains("set $gb_try \"${gb_e404}${gb_e500}\";", edge);
        Assert.Contains("if ($gb_try != \"\") { rewrite ^ /.gitberth-try$gb_ei last; }", edge);
        Assert.Contains("location = /.gitberth-try-i {\n        internal;\n        proxy_pass $gb_up$request_uri;\n        proxy_intercept_errors on;\n        error_page 404 = @gb_miss;\n        error_page 500 @gb_e500;\n    }", edge);
        Assert.Contains("if ($gb_e404 != \"\") { return 599; }", edge);
        Assert.Contains("error_page 599 =404 @gb_e404;", edge);
        Assert.Contains("if ($gb_e500 = \"2\") { set $gb_eto \"/oops${is_args}${args}\"; }", edge);
        Assert.Contains("map $gb_hx1_1 $gb_hv1_1 {\n    volatile;\n    \"\" $upstream_http_x_phase;\n    default $gb_hx1_1;\n}", edge);
    }

    [Fact]
    public void Text_in_a_content_type_cant_become_nginx_either()
    {
        var site = NginxRouting.StaticConfig(Rules("""
            { "headers": [{ "source": "/a", "headers": [{ "key": "Content-Type", "value": "a\";} location / { return 200 \"x" }] }] }
            """), spaFallback: false);
        Assert.Contains("default_type \"a\\\";} location / { return 200 \\\"x\";", site);
        Assert.Single(Regex.Matches(site, @"^server \{", RegexOptions.Multiline));
        Assert.Single(Regex.Matches(site, @"^    location / \{", RegexOptions.Multiline));
    }

    [Fact]
    public void The_edges_check_reads_nginxs_words_for_each_configuration()
    {
        var refused = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            "2026/11/30 15:29:34 [emerg] 46#46: pcre2_compile() failed: subpattern name must start with a non-digit in \"^(?:(?<1>x))$\" at \">x))$\" in /tmp/gitberth-edge.check:5"));
        var said = EdgeService.ParseCheck($"1 ok\n2 refused {refused}\n3 bad\n4 refused !!notbase64\n");
        Assert.Null(said[1]);
        Assert.Equal("pcre2_compile() failed: subpattern name must start with a non-digit in \"^(?:(?<1>x))$\" at \">x))$\".", said[2]);
        Assert.False(said.ContainsKey(3));
        Assert.False(said.ContainsKey(4));
        Assert.Equal("the duplicate \"host\" variable.", EdgeService.NginxWords("nginx: [emerg] the duplicate \"host\" variable in /etc/nginx/conf.d/gitberth-edge.conf:12"));
        // The check runs nginx -t on each in place of the edge's own include, and reports each one.
        Assert.Contains("nginx -t -c", EdgeService.Check);
        Assert.Contains("include /tmp/gitberth-edge.check;", EdgeService.Check);
    }

    private sealed class TestDb(Microsoft.EntityFrameworkCore.DbContextOptions<Gitberth.Data.GitberthDb> options) : Microsoft.EntityFrameworkCore.IDbContextFactory<Gitberth.Data.GitberthDb>
    {
        public Gitberth.Data.GitberthDb CreateDbContext() => new(options);
    }

    [Fact]
    public async Task When_nginx_refuses_one_apps_rules_only_that_app_is_left_out_and_the_others_and_the_redirects_keep_theirs()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        connection.Open();
        var db = new TestDb(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Gitberth.Data.GitberthDb>().UseSqlite(connection).Options);
        using (var created = db.CreateDbContext()) created.Database.EnsureCreated();
        var settings = new Gitberth.Services.SettingsService(db, new Gitberth.Security.SecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));

        // Three apps with rules; b's have something nginx refuses (the stand-in nginx below refuses any file with
        // "refuse-me" in it). c's www name redirects to its apex.
        const string good = """{"redirects":[{"source":"/old","destination":"/new"}]}""";
        var labels = new Dictionary<string, string>
        {
            ["gb-a"] = good,
            ["gb-b"] = """{"headers":[{"source":"/(.*)","headers":[{"key":"X-Test","value":"refuse-me"}]}]}""",
            ["gb-c"] = good,
        };
        var running = "";
        var (pushes, checks) = (0, 0);
        const string said = "2026/11/30 15:29:34 [emerg] 46#46: pcre2_compile() failed: lookbehind assertion is not fixed length in \"^(?<=a+)b$\" at \")b$\" in /tmp/x.conf:31";
        Task<ProcessResult> Answer(int code, string stdout = "", string stderr = "") => Task.FromResult(new ProcessResult(code, stdout, stderr));
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
        {
            Runner = (args, options, _) =>
            {
                if (args.Count > 4 && args[0] == "container" && args[1] == "inspect" && args[3] == DomainService.RoutesFormat)
                    return Answer(0, string.Concat(args.Skip(4).Select(n => $"\"/{n}\"\t{System.Text.Json.JsonSerializer.Serialize(labels[n])}\n")));
                if (args is ["container", "inspect", "--format", EdgeService.InspectFormat, EdgeService.Container]) return Answer(0, "e1 true\n");
                if (args is ["port", EdgeService.Container, "80/tcp"]) return Answer(0, "127.0.0.1:41234\n");
                if (args.Count == 6 && args[0] == "exec" && args[2] == EdgeService.Container && args[5] == EdgeService.Push)
                {
                    pushes++;
                    if (options!.Stdin!.Contains("refuse-me", StringComparison.Ordinal)) return Answer(3, "", "nginx: [emerg] something in /etc/nginx/conf.d/gitberth-edge.conf:40\n");
                    running = options.Stdin;
                    return Answer(0);
                }
                if (args.Count == 6 && args[0] == "exec" && args[2] == EdgeService.Container && args[5] == EdgeService.Check)
                {
                    checks++;
                    var lines = options!.Stdin!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select((b64, n) =>
                        System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Contains("refuse-me", StringComparison.Ordinal)
                            ? $"{n + 1} refused {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(said))}" : $"{n + 1} ok");
                    return Answer(0, string.Join('\n', lines) + "\n");
                }
                return Answer(1, "", "not expected: " + string.Join(' ', args));
            },
        };
        var edge = new EdgeService(TestEngines.Home(cli: cli), settings, new GitberthOptions { DataDir = Path.GetTempPath() }, NullLogger<EdgeService>.Instance);
        var domains = new DomainService(db, settings, null!, null!, TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance, edge: edge);
        static Gitberth.Data.AppDefinition App(int id, string slug, string host) => new()
        {
            Id = id, Name = slug, Slug = slug, Container = "gb-" + slug,
            Ports = [new Gitberth.Data.PortMapping { ContainerPort = 3000, IsWeb = true }],
            Domains = [new Gitberth.Data.CustomDomain { Id = id, AppId = id, Hostname = host }],
        };
        var apps = new List<Gitberth.Data.AppDefinition> { App(1, "a", "a.example.com"), App(2, "b", "b.example.com"), App(3, "c", "example.com") };
        apps[2].Domains.Single().RedirectTwin = true;
        var tunnel = new TunnelInfo("tunnel", "account", "tunnel-id", HostNetwork: true, OnAppNetwork: false);
        var notes = new List<DomainNote>();

        var plan = await domains.PlanEdgeAsync(apps, new Dictionary<int, (string, string)>(), tunnel, notes, CancellationToken.None);

        // Only b is left out: a and c keep their rules at the edge, c's redirect stays, and b's domain goes straight to b.
        Assert.Equal([1, 3], plan.Apps.Order());
        Assert.Equal("http://127.0.0.1:41234", plan.Service);
        Assert.Equal("example.com", plan.Twins.Single().Hostname);
        Assert.Contains("server_name a.example.com;", running);
        Assert.Contains("server_name example.com;", running);
        Assert.Contains("server_name www.example.com;\n    access_log /dev/stdout gb_app;\n    set $gb_app \"3\";\n    return 308 \"https://example.com${request_uri}\";", running);
        Assert.DoesNotContain("b.example.com", running);
        // b's note is b's own (its main domain's): its deploy log and Domains card say it, the others' don't.
        var note = Assert.Single(notes);
        Assert.Equal(("b.example.com", true), (note.Hostname, note.Problem));
        Assert.Equal("nginx refused the routing rules in b's vercel.json: pcre2_compile() failed: lookbehind assertion is not fixed length in \"^(?<=a+)b$\" at \")b$\". "
            + "Gitberth's edge leaves them out, so its domains go straight to the app, without them, until a deploy brings rules nginx takes. The other apps keep theirs.", note.Text);
        Assert.Equal("pcre2_compile() failed: lookbehind assertion is not fixed length in \"^(?<=a+)b$\" at \")b$\".", domains.EdgeRefused(2));
        Assert.Null(domains.EdgeRefused(1));

        // The next sync: the file nginx refused isn't pushed again, nor the apps' rules checked again.
        notes.Clear();
        plan = await domains.PlanEdgeAsync(apps, new Dictionary<int, (string, string)>(), tunnel, notes, CancellationToken.None);
        Assert.Equal((2, 1), (pushes, checks));
        Assert.Equal([1, 3], plan.Apps.Order());
        Assert.Single(notes);

        // b's next deploy brings rules nginx takes: every app's rules apply again, and the note goes.
        labels["gb-b"] = good;
        notes.Clear();
        plan = await domains.PlanEdgeAsync(apps, new Dictionary<int, (string, string)>(), tunnel, notes, CancellationToken.None);
        Assert.Equal([1, 2, 3], plan.Apps.Order());
        Assert.Contains("server_name b.example.com;", running);
        Assert.Empty(notes);
        Assert.Null(domains.EdgeRefused(2));
    }
}
