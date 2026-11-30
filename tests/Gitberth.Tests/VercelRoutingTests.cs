using System.Text.RegularExpressions;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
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
        Assert.Contains("set $gb_up \"http://gb-web:3000\";", conf);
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
                { "source": "/a", "destination": "/b", "has": [{ "type": "header", "key": "x", "value": { "eq": "1" } }] },
                { "source": "/c", "destination": "/d", "has": [{ "type": "path", "value": "x" }] },
                { "source": "/e", "destination": "/f", "has": [{ "type": "header", "key": "x_y" }] },
                { "source": "/g", "destination": "/h", "has": [{ "type": "header", "key": "x", "value": "(unclosed" }] }
            ] }
            """);
        Assert.Empty(rules.Rewrites);
        Assert.Contains("Skipped: the rewrite of /a: its has header item #1 gives its value as an object, which Gitberth can't match yet.", rules.Skipped);
        Assert.Contains("Skipped: the rewrite of /c: its has item #1 has type \"path\", and Gitberth knows host, header, query and cookie.", rules.Skipped);
        Assert.Contains(rules.Skipped, s => s.StartsWith("Skipped: the rewrite of /e: its has header x_y: nginx only reads headers", StringComparison.Ordinal));
        Assert.Contains("Skipped: the rewrite of /g: its has header item #1's value isn't a pattern Gitberth can use.", rules.Skipped);
    }

    // ---- headers, cleanUrls, trailingSlash ----

    [Fact]
    public void Headers_nginx_sets_itself_are_skipped_and_the_rest_kept()
    {
        var rules = Rules("""
            { "headers": [{ "source": "/(.*)", "headers": [
                { "key": "X-Frame-Options", "value": "DENY" }, { "key": "Content-Type", "value": "text/plain" },
                { "key": "X-Slug", "value": "is :rest" }, { "key": "Bad Name", "value": "x" } ] }],
              "cleanUrls": true, "trailingSlash": false }
            """);
        var rule = rules.Headers.Single();
        Assert.Equal(["X-Frame-Options", "X-Slug"], rule.Headers.Select(h => h.Key));
        Assert.Contains("Skipped: the header Content-Type in the headers for /(.*): nginx sets it itself.", rules.Skipped);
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
                { "handle": "filesystem" },
                { "src": "/old/(.*)", "status": 301, "headers": { "Location": "/new/$1" } },
                { "src": "/api/(?<rest>.*)", "dest": "https://api.example.com/$rest" },
                { "src": "/(.*)", "headers": { "Cache-Control": "no-store" }, "continue": true },
                { "src": "/x", "dest": "/y", "methods": ["POST"] },
                { "handle": "miss" }
            ] }
            """);
        Assert.Equal(301, rules.Redirects.Single().Status);
        Assert.Equal([new RoutePart("/new/"), RoutePart.Of("gb_r1_1")], rules.Redirects[0].Destination);
        Assert.Equal("^/old/(?<gb_r1_1>.*)$", rules.Redirects[0].Match.Regex);
        Assert.True(rules.Rewrites.Single().External);
        Assert.Equal([new RoutePart("https://api.example.com/"), RoutePart.Of("gb_w1_1")], rules.Rewrites[0].Destination);
        Assert.Equal("Cache-Control", rules.Headers.Single().Headers.Single().Key);
        Assert.Contains("Skipped: routes #5: Gitberth reads src, dest, headers, status and continue, not methods.", rules.Skipped);
        Assert.Contains("Skipped: routes #6: handle \"miss\" is Vercel's own step, which Gitberth doesn't have.", rules.Skipped);
    }

    [Fact]
    public void Routes_next_to_the_newer_keys_are_skipped_as_vercel_refuses_them()
    {
        var rules = Rules("""{ "redirects": [{ "source": "/a", "destination": "/b" }], "routes": [{ "src": "/c", "dest": "/d" }] }""");
        Assert.Single(rules.Redirects);
        Assert.Empty(rules.Rewrites);
        Assert.Contains(rules.Skipped, s => s.StartsWith("Skipped: routes: Vercel refuses it next to redirects", StringComparison.Ordinal));
    }

    [Fact]
    public void Numbering_groups_leaves_classes_escapes_and_lookarounds_alone()
    {
        var (regex, groups) = VercelRouting.NumberGroups(@"^/(a)/[(]\((?:x)(?=y)(?<n>z)$", "p");
        Assert.Equal(@"^/(?<p_1>a)/[(]\((?:x)(?=y)(?<p_2>z)$", regex);
        Assert.Equal(["n"], groups.Skip(1));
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
        Assert.Contains("resolver 127.0.0.11", conf);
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
            .With("vercel.json", """{ "cleanUrls": true, "redirects": [{ "source": "/a", "destination": "/b" }], "headers": [{ "source": "/", "headers": [{ "key": "Content-Type", "value": "x" }] }] }""");
        var routed = new ProjectAnalyzer().Analyze(site.Root);
        Assert.Equal(ProjectKind.Static, routed.Kind);
        Assert.True(routed.AppliesRouting);
        Assert.Contains(NginxRouting.Marker, routed.Dockerfile);
        Assert.Equal("Routing from vercel.json: 1 redirect and clean URLs. It's in the site's nginx config, so it applies on the LAN port and on every domain.", routed.RoutingSummary);
        Assert.Contains("Skipped: the header Content-Type in the headers for /: nginx sets it itself.", routed.RoutingNotes);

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
        Assert.Contains("Skipped: cleanUrls serving /page from page.html: the app's own server answers its addresses.", text);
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
        Assert.Contains("set $gb_up \"http://gb-web:3000\";", conf);
        Assert.Contains("proxy_set_header Host $host;", conf);
        Assert.Contains("if ($gb_rw != \"\") { rewrite ^ /.gitberth-try last; }", conf);
        Assert.Contains("proxy_pass $gb_up$request_uri;\n        proxy_intercept_errors on;\n        error_page 404 = @gb_rw;", conf);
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
        // An upload goes on to the app as it comes (the app can turn a big one away), never kept on the edge's disk.
        Assert.Contains("location / {\n        proxy_request_buffering off;\n        proxy_pass $gb_up;\n    }", conf);
    }

    [Fact]
    public void A_rewrites_try_keeps_the_body_for_the_rewrites_destination()
    {
        var conf = NginxRouting.EdgeConfig([new EdgeSite("app.example.com", null, "http://gb-web:3000", Rules("""{ "rewrites": [{ "source": "/hello", "destination": "/" }] }"""))]);
        var tryBlock = conf[conf.IndexOf("location = /.gitberth-try {", StringComparison.Ordinal)..];
        tryBlock = tryBlock[..(tryBlock.IndexOf("    }\n", StringComparison.Ordinal) + 6)];
        Assert.Contains("proxy_intercept_errors on;", tryBlock);
        Assert.DoesNotContain("proxy_request_buffering", tryBlock);
        Assert.Single(Regex.Matches(conf, "proxy_request_buffering off;"));
    }

    [Fact]
    public void The_edge_container_is_published_on_127_0_0_1_only_and_comes_back_after_a_reboot()
    {
        var args = EdgeService.RunArgs("gitberth", 41234, ["max-size=10m"]);
        Assert.Equal(["run", "-d", "--name", "gitberth-edge", "--label", "gitberth.helper=edge", "--restart", "unless-stopped", "--network", "gitberth",
            "-p", "127.0.0.1:41234:80", "--log-opt", "max-size=10m", "nginx:stable-alpine", "sh", "-c", EdgeService.Boot], args);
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
        var domains = new DomainService(null!, null!, null!, null!, cli, NullLogger<DomainService>.Instance);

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
}
