using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gitberth.Detection;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Files;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Netlify's routing (_redirects, _headers, netlify.toml's [[redirects]] and [[headers]]) as vercel.json's routes, read
/// back the way a deploy reads them (VercelRouting): redirects, rewrites and proxies in Netlify's order, forced ones before
/// the files and the others after them, splats and placeholders, query parameters, cookies and domains as has items,
/// headers joined as Netlify joins them; and a Cant note for each rule that can't come over, never with a password in it.
/// </summary>
public sealed class NetlifyRoutingTests
{
    private const string Redirects = """
        # The blog moved.
        /blog/*            /news/:splat                     301
        /old-page          /new-page
        /docs/:version/*   /documentation/:version/:splat   302
        /api/*             https://api.example.com/v1/:splat  200
        /app/*             /app/index.html                  200
        /secret            /404.html                        404
        /legacy/*          /modern/:splat                   301!   # forced
        /*                 /index.html                      200
        """;

    private static RoutingRules Parsed(NetlifyRouting.Result result) => VercelRouting.Parse(result.Json);

    // Where a rule sends a path: its destination with the path's parts in it; null when it doesn't match.
    private static string? Sends(RouteMatch match, IReadOnlyList<RoutePart> destination, string path)
    {
        var m = Regex.Match(path, match.Regex);
        return m.Success ? string.Concat(destination.Select(p => p.Var is null ? p.Text : m.Groups[p.Var].Value)) : null;
    }

    [Fact]
    public void Redirects_rewrites_and_proxies_keep_netlifys_order_the_forced_ones_before_the_files()
    {
        var result = NetlifyRouting.Convert(null, Redirects, null);

        Assert.Empty(result.Notes.Where(n => n.Kind == NoteKind.Cant));
        Assert.Equal(8, result.Rules);
        var rules = Parsed(result);
        Assert.Empty(rules.Skipped);

        // Only the forced one applies before the files.
        var forced = Assert.Single(rules.Redirects);
        Assert.Equal(301, forced.Status);
        Assert.Equal("/modern/a/b", Sends(forced.Match, forced.Destination, "/legacy/a/b"));

        // The rest apply only where no file is, in Netlify's order: the catch-all last, so the redirects before it still work.
        Assert.Equal(7, rules.Rewrites.Count);
        Assert.Equal([true, true, true, false, false, false, false], rules.Rewrites.Select(r => r.Redirect));
        var (blog, old, docs, api, app, secret, all) = (rules.Rewrites[0], rules.Rewrites[1], rules.Rewrites[2], rules.Rewrites[3], rules.Rewrites[4], rules.Rewrites[5], rules.Rewrites[6]);
        Assert.Equal((301, "/news/2024/hello"), (blog.Status, Sends(blog.Match, blog.Destination, "/blog/2024/hello")));
        Assert.Equal("/news/", Sends(blog.Match, blog.Destination, "/blog"));
        Assert.Equal((301, "/new-page"), (old.Status, Sends(old.Match, old.Destination, "/old-page")));
        // Netlify matches a trailing slash either way.
        Assert.Equal("/new-page", Sends(old.Match, old.Destination, "/old-page/"));
        Assert.Null(Sends(old.Match, old.Destination, "/old-pages"));
        Assert.Equal((302, "/documentation/v2/intro/start"), (docs.Status, Sends(docs.Match, docs.Destination, "/docs/v2/intro/start")));
        Assert.True(api.External);
        Assert.Equal("https://api.example.com/v1/orders/7", Sends(api.Match, api.Destination, "/api/orders/7"));
        Assert.Equal(("/app/index.html", null), (Sends(app.Match, app.Destination, "/app/settings"), app.Status));
        Assert.Equal((404, "/404.html"), (secret.Status, Sends(secret.Match, secret.Destination, "/secret")));
        Assert.Equal("/index.html", Sends(all.Match, all.Destination, "/anything/at/all"));
    }

    [Fact]
    public void The_json_is_vercel_jsons_routes_headers_first_then_the_forced_rules_then_the_files()
    {
        var result = NetlifyRouting.Convert(null, "/old /new 302\n/keep/* /kept/:splat 301!", "/*\n  X-Frame-Options: DENY");

        var expected = JsonNode.Parse("""
            {"routes": [
              {"src": "^(?:/.*)?$", "headers": {"X-Frame-Options": "DENY"}, "continue": true},
              {"src": "^/keep(?:/(?<splat>.*))?$", "status": 301, "headers": {"Location": "/kept/$splat"}},
              {"handle": "filesystem"},
              {"src": "^/old/?$", "status": 302, "headers": {"Location": "/new"}}
            ]}
            """);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(result.Json!)), result.Json);
        Assert.Equal(3, result.Rules);
    }

    [Fact]
    public void Country_language_and_role_rules_dont_come_over_cookies_and_query_parameters_do()
    {
        var result = NetlifyRouting.Convert(null, """
            /                  /fr/                301   Language=fr
            /shop/*            /shop-eu/:splat     302   Country=de,fr
            /admin/*           /admin/:splat       200!  Role=admin
            /beta/*            /beta/index.html    200   Cookie=beta_tester,nf_ab
            /store  id=:id     /blog/:id           301
            /search q=netlify  /docs               302
            """, null);

        var cant = result.Notes.Where(n => n.Kind == NoteKind.Cant).Select(n => n.Text).ToList();
        Assert.Equal([
            "The redirect from / (_redirects line 1) doesn't come over: Gitberth doesn't choose by the visitor's language.",
            "The redirect from /shop/* (_redirects line 2) doesn't come over: Gitberth doesn't choose by the visitor's country.",
            "The rewrite of /admin/* (_redirects line 3) doesn't come over: it's for the roles of Netlify Identity's users, which don't come over.",
        ], cant);
        Assert.Contains(result.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("The rules for /store and /search match on query parameters", StringComparison.Ordinal));

        var rules = Parsed(result);
        Assert.Empty(rules.Skipped);
        // A Cookie condition with two names matches on either: a rule for each.
        var beta = rules.Rewrites.Where(r => r.Match.Source.Contains("beta", StringComparison.Ordinal)).ToList();
        Assert.Equal(["beta_tester", "nf_ab"], beta.Select(r => Assert.Single(r.Match.Has).Key));
        Assert.All(beta, r => Assert.Equal(RouteField.Cookie, r.Match.Has[0].Field));
        // A placeholder in the query: its value goes into the destination.
        var store = rules.Rewrites.Single(r => r.Match.Source.Contains("store", StringComparison.Ordinal));
        var id = Assert.Single(store.Match.Has);
        Assert.Equal((RouteField.Query, "id"), (id.Field, id.Key));
        Assert.Contains(store.Destination, p => p.Var is not null && id.Regex!.Contains(p.Var, StringComparison.Ordinal));
        var search = rules.Rewrites.Single(r => r.Match.Source.Contains("search", StringComparison.Ordinal));
        Assert.Matches("^" + Assert.Single(search.Match.Has).Regex + "$", "netlify");
    }

    [Fact]
    public void A_domains_rule_matches_its_host_and_netlifys_own_address_and_http_to_https_arent_needed()
    {
        var result = NetlifyRouting.Convert(null, """
            https://old.example.com/*      https://example.com/:splat   301!
            http://example.com/*           https://example.com/:splat   301!
            https://shop-1a2b.netlify.app/* https://example.com/:splat  301!
            """, null);

        var rule = Assert.Single(Parsed(result).Redirects);
        var host = Assert.Single(rule.Match.Has);
        Assert.Equal(RouteField.Host, host.Field);
        Assert.Matches("^(?:" + host.Regex + ")$", "old.example.com");
        Assert.DoesNotMatch("^(?:" + host.Regex + ")$", "oldxexample.com");
        Assert.Equal("https://example.com/a", Sends(rule.Match, rule.Destination, "/a"));
        Assert.Equal([
            "The redirect from http://example.com/* (_redirects line 2) sends http to https: Gitberth's domains answer on https already.",
            "The redirect from https://shop-1a2b.netlify.app/* (_redirects line 3) is for shop-1a2b.netlify.app, Netlify's own address, which doesn't come over: it isn't needed here.",
        ], result.Notes.Select(n => n.Text));
        Assert.All(result.Notes, n => Assert.Equal(NoteKind.Info, n.Kind));
    }

    [Fact]
    public void Rules_into_netlify_functions_or_its_image_service_and_rules_it_cant_read_are_cant_notes()
    {
        var result = NetlifyRouting.Convert(null, """
            /api/*        /.netlify/functions/:splat   200
            /img/*        /.netlify/images?url=/:splat 200
            /teapot       /teapot.html                 418
            /moved        /elsewhere                   300
            /a*b          /c
            /lonely
            /odd          /even   301 sometimes
            """, null);

        Assert.Equal([
            "The rewrite of /api/* (_redirects line 1) doesn't come over: it sends to a Netlify Function, which doesn't come over.",
            "The rewrite of /img/* (_redirects line 2) doesn't come over: it sends to Netlify's image service, which doesn't come over.",
            "The rewrite of /moved (_redirects line 4) doesn't come over: Gitberth answers with 200, a redirect (301, 302, 303, 307, 308), or a status from 400 to 559, not 300.",
            "The redirect from /a*b (_redirects line 5) doesn't come over: Netlify takes a * only at the end of a path.",
            "The rule for /lonely (_redirects line 6) doesn't come over: it has no destination starting with /, http:// or https://.",
            "The rule for /odd (_redirects line 7) doesn't come over: Gitberth can't read \"sometimes\" in it (a status, key=value or Condition=value).",
        ], result.Notes.Select(n => n.Text));
        Assert.All(result.Notes, n => Assert.Equal(NoteKind.Cant, n.Kind));
        // A status from 400 to 559 is a rewrite answering with it.
        var teapot = Assert.Single(Parsed(result).Rewrites);
        Assert.Equal((418, "/teapot.html"), (teapot.Status, Sends(teapot.Match, teapot.Destination, "/teapot")));
    }

    [Fact]
    public void Netlify_tomls_redirects_come_after_redirects_file_with_their_force_query_and_conditions()
    {
        const string toml = """
            [[redirects]]
              from = "/shop/*"
              to = "/store/:splat"
              status = 301
              force = true

            [[redirects]]
              from = "/api/*"
              to = "https://backend.example.com/api/:splat"
              status = 200
              signed = "API_SIGNATURE_TOKEN"
              [redirects.headers]
                X-From = "Netlify"

            [[redirects]]
              from = "/en/*"
              to = "/english/:splat"
              conditions = {Language = ["en"]}

            [[redirects]]
              from = "/item"
              to = "/items/:code"
              query = {code = ":code"}

            [[redirects]]
              from = "/nowhere"

            [[redirects]]
              from = "/weird"
              to = "/x"
              status = "often"
            """;

        var result = NetlifyRouting.Convert(toml, "/first /one 302", null);

        Assert.Equal([
            "The proxy of /api/* (netlify.toml's [[redirects]] #2) signed its requests for the site behind it (signed): here they go unsigned.",
            "The proxy of /api/* (netlify.toml's [[redirects]] #2) sent headers of its own with each request ([redirects.headers]): here it doesn't.",
            "The redirect from /en/* (netlify.toml's [[redirects]] #3) doesn't come over: Gitberth doesn't choose by the visitor's language.",
            "netlify.toml's [[redirects]] #5 doesn't come over: it needs a from and a to.",
            "The rule for /weird (netlify.toml's [[redirects]] #6) doesn't come over: its status isn't a number Gitberth can read.",
        ], result.Notes.Where(n => n.Kind == NoteKind.Cant).Select(n => n.Text));
        var rules = Parsed(result);
        Assert.Equal("/store/a", Sends(Assert.Single(rules.Redirects).Match, rules.Redirects[0].Destination, "/shop/a"));
        // _redirects' rule first, then netlify.toml's.
        Assert.Equal(["/one", "https://backend.example.com/api/x", null], rules.Rewrites.Select(r => Sends(r.Match, r.Destination, r.Match.Source switch
        {
            var s when s.Contains("first", StringComparison.Ordinal) => "/first",
            var s when s.Contains("api", StringComparison.Ordinal) => "/api/x",
            _ => "/elsewhere",
        })));
        Assert.Equal((RouteField.Query, "code"), (rules.Rewrites[2].Match.Has[0].Field, rules.Rewrites[2].Match.Has[0].Key));
    }

    [Fact]
    public void Headers_are_set_by_path_a_name_given_twice_joined_and_a_password_never_shown()
    {
        const string headers = """
            /*
              X-Frame-Options: DENY
              X-Content-Type-Options: nosniff
            /assets/*
              Cache-Control: public, max-age=31536000, immutable
            /admin/*
              Basic-Auth: someone:not-a-real-password
              X-Robots-Tag: noindex
              X-Robots-Tag: nofollow
            # a comment between
            /:lang/about
              Content-Language: en
              Date: Tue, 01 Dec 2026 00:00:00 GMT
            stray line without a path
            """;
        const string toml = """
            [[headers]]
              for = "/*.css"
              [headers.values]
                Content-Security-Policy = '''
                  default-src 'self';
                  img-src 'self' https://images.example.com'''
                Link = ["</a.css>; rel=preload", "</b.css>; rel=preload"]
            """;

        var result = NetlifyRouting.Convert(toml, null, headers);

        var rules = Parsed(result);
        Assert.Empty(rules.Skipped);
        Assert.Equal(5, rules.Headers.Count);
        string? Value(HeaderRule rule, string key) => rule.Headers.SingleOrDefault(h => h.Key == key) is { } h ? string.Concat(h.Value.Select(p => p.Text)) : null;
        Assert.Equal(("DENY", "nosniff"), (Value(rules.Headers[0], "X-Frame-Options"), Value(rules.Headers[0], "X-Content-Type-Options")));
        Assert.Matches(rules.Headers[0].Match.Regex, "/");
        Assert.Matches(rules.Headers[1].Match.Regex, "/assets/app.js");
        Assert.Matches(rules.Headers[1].Match.Regex, "/assets");
        Assert.DoesNotMatch(rules.Headers[1].Match.Regex, "/assetsx");
        Assert.Equal("noindex, nofollow", Value(rules.Headers[2], "X-Robots-Tag"));
        Assert.Null(Value(rules.Headers[2], "Basic-Auth"));
        Assert.Matches(rules.Headers[3].Match.Regex, "/de/about/");
        Assert.DoesNotMatch(rules.Headers[3].Match.Regex, "/de/x/about");
        Assert.Equal("default-src 'self'; img-src 'self' https://images.example.com", Value(rules.Headers[4], "Content-Security-Policy"));
        Assert.Equal("</a.css>; rel=preload, </b.css>; rel=preload", Value(rules.Headers[4], "Link"));
        Assert.Matches(rules.Headers[4].Match.Regex, "/styles/site.css");

        Assert.Equal([
            "_headers line 14 doesn't come over: Gitberth reads a path, then \"Name: value\" lines under it.",
            "The password protection of /admin/* (Basic-Auth, _headers line 6) doesn't come over: Cloudflare Access can protect the app's domains here.",
            "The header Date for /:lang/about (_headers line 11) doesn't come over: nginx sets it itself.",
        ], result.Notes.Select(n => n.Text));
        Assert.All(result.Notes, n => Assert.Equal(NoteKind.Cant, n.Kind));
        Assert.DoesNotContain("not-a-real-password", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void Forced_rewrites_say_a_file_wins_here_and_no_files_mean_no_routing()
    {
        var result = NetlifyRouting.Convert(null, "/*  /index.html  200!", null);
        Assert.Equal("On Netlify the rewrite of /* was forced (!), so even a file at the address gave way: here a file there is served first, as for any rewrite.",
            Assert.Single(result.Notes).Text);
        Assert.Single(Parsed(result).Rewrites);

        var none = NetlifyRouting.Convert(null, null, null);
        Assert.Equal((null, 0), (none.Json, none.Rules));
        Assert.Empty(none.Notes);
        var comments = NetlifyRouting.Convert("[build]\ncommand = \"make\"", "# nothing yet\n\n", "  \n");
        Assert.Null(comments.Json);
        Assert.Empty(comments.Notes);
    }

    [Theory]
    [InlineData("/", "/", true)]
    [InlineData("/", "/x", false)]
    [InlineData("/about", "/about/", true)]
    [InlineData("/about/", "/about", true)]
    [InlineData("/*", "/", true)]
    [InlineData("/blog*", "/blogroll", true)]
    [InlineData("/news/:year/:slug", "/news/2026/hello", true)]
    [InlineData("/news/:year/:slug", "/news/2026", false)]
    [InlineData("/a.b(c)+", "/a.b(c)+", true)]
    [InlineData("/a.b(c)+", "/aXb(c)+", false)]
    public void A_path_matches_as_netlify_matches_it(string from, string path, bool matches)
    {
        var regex = NetlifyRouting.PathRegex(from, new HashSet<string>());
        Assert.NotNull(regex);
        Assert.Equal(matches, Regex.IsMatch(path, regex!));
    }
}
