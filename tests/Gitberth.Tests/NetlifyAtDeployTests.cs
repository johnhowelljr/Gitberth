using System.Text.RegularExpressions;
using Gitberth.Apps;
using Gitberth.Deploy;
using Gitberth.Detection;

namespace Gitberth.Tests;

/// <summary>
/// Netlify's files on every deploy, as vercel.json is read: netlify.toml's build command and publish folder (production's
/// over [build]'s) win over the app's build settings and lose to the repo's vercel.json; its base folder is the app's
/// folder when the app has none of its own; and the site's redirects and headers (_redirects and _headers where the
/// published site gets them, netlify.toml's [[redirects]] and [[headers]]) become the same rules as vercel.json's routing:
/// in a site's nginx config, on a server's domains through the edge, with a note for each one that can't come over.
/// </summary>
public sealed class NetlifyAtDeployTests
{
    private static DetectionResult Analyze(TempRepo repo, BuildSettings? build = null, string? appDir = null) =>
        new ProjectAnalyzer().Analyze(repo.Root, new AnalyzeOptions(AppDir: appDir, Build: build));

    private const string VitePackage = """{ "name": "site", "scripts": { "build": "vite build" }, "dependencies": { "react": "^19.0.0" }, "devDependencies": { "vite": "^7.0.0" } }""";

    private const string ExpressPackage = """{ "name": "api", "scripts": { "start": "node server.js" }, "dependencies": { "express": "^5.1.0" } }""";

    // A site's netlify.toml as people write them: [build], production's own command, a redirect with a placeholder and one
    // only for some countries, and headers for a path.
    private const string NetlifyToml = """
        [build]
          command = "npm run build"
          publish = "build-output"

        [context.production]
          command = "npm run build:production"

        [context.deploy-preview]
          command = "npm run build:preview"

        [[redirects]]
          from = "/docs/:version/*"
          to = "/documentation/:version/:splat"
          status = 302

        [[redirects]]
          from = "/store"
          to = "/us-store"
          status = 302
          conditions = {Country = ["US"]}

        [[headers]]
          for = "/assets/*"
          [headers.values]
            Cache-Control = "public, max-age=31536000, immutable"
        """;

    // Where a rule sends a path: its destination with the path's parts in it; null when it doesn't match.
    private static string? Sends(RouteMatch match, IReadOnlyList<RoutePart> destination, string path)
    {
        var m = Regex.Match(path, match.Regex);
        return m.Success ? string.Concat(destination.Select(p => p.Var is null ? p.Text : m.Groups[p.Var].Value)) : null;
    }

    // ---- the build: netlify.toml's [build] between vercel.json and the build settings ----

    [Fact]
    public void Netlify_tomls_production_command_and_publish_folder_build_the_site_over_its_build_settings()
    {
        using var repo = new TempRepo().With("package.json", VitePackage).With("netlify.toml", NetlifyToml);
        var r = Analyze(repo, new BuildSettings { BuildCommand = "npm run other", OutputDirectory = "public/build", InstallCommand = "npm ci --omit=optional" });

        Assert.Equal(ProjectKind.NodeSpa, r.Kind);
        // Production's command over [build]'s; deploy previews' isn't production's.
        Assert.Contains("RUN npm run build:production", r.Dockerfile);
        Assert.DoesNotContain("npm run other", r.Dockerfile);
        Assert.DoesNotContain("build:preview", r.Dockerfile);
        Assert.Contains("COPY --from=build /app/build-output/ /usr/share/nginx/html/", r.Dockerfile);
        // netlify.toml says nothing of installing: the build settings' install command fills that in.
        Assert.Contains("npm ci --omit=optional", r.Dockerfile);
        Assert.Contains("Builds with the build command in its netlify.toml, `npm run build:production`", r.Evidence);
        Assert.Contains("Its output folder, build-output/, is the publish folder in its netlify.toml", r.Evidence);
        Assert.Contains("Installs with the install command in its build settings, `npm ci --omit=optional`", r.Evidence);
        // The deploy log says each of them too.
        Assert.Contains("Builds with the build command in its netlify.toml, `npm run build:production`", r.SettingsUsed);
        Assert.Contains("Its output folder, build-output/, is the publish folder in its netlify.toml", r.SettingsUsed);
    }

    [Fact]
    public void A_field_the_repos_vercel_json_sets_still_wins_over_netlify_toml()
    {
        using var repo = new TempRepo().With("package.json", VitePackage).With("netlify.toml", NetlifyToml)
            .With("vercel.json", """{ "buildCommand": "vite build --mode vercel" }""");
        var r = Analyze(repo);

        Assert.Contains("RUN vite build --mode vercel", r.Dockerfile);
        Assert.DoesNotContain("build:production", r.Dockerfile);
        Assert.Contains("Builds the way its vercel.json says", r.Evidence);
        // What the vercel.json doesn't say, netlify.toml does.
        Assert.Contains("COPY --from=build /app/build-output/ /usr/share/nginx/html/", r.Dockerfile);

        // With neither file, the build settings and detection say, as before.
        using var plain = new TempRepo().With("package.json", VitePackage);
        Assert.Contains("COPY --from=build /app/dist/ /usr/share/nginx/html/", Analyze(plain).Dockerfile);
        Assert.Empty(Analyze(plain).SettingsUsed);
    }

    [Fact]
    public void Netlify_tomls_base_folder_is_offered_as_the_app_and_never_moves_an_app_by_itself()
    {
        using var repo = new TempRepo()
            .With("netlify.toml", "[build]\n  base = \"site\"\n  command = \"npm run build\"\n  publish = \"site/dist\"\n")
            .With("site/package.json", VitePackage)
            .With("api/package.json", ExpressPackage).With("api/server.js", "require('express')().listen(process.env.PORT)");

        // New app offers the base folder first, saying why: it's saved as the app's Subfolder.
        var candidates = new ProjectAnalyzer().FindApps(repo.Root);
        Assert.Equal("site", candidates[0].Dir);
        Assert.Contains("the repo's netlify.toml builds here", candidates[0].Detail);
        Assert.Equal("site", NetlifyConfig.BaseFolder(repo.Root));

        // The base folder's app is built as netlify.toml says; the publish folder is from the base, also when it's written
        // from the repo's root as Netlify's UI writes it.
        var r = Analyze(repo, appDir: "site");
        Assert.Equal(ProjectKind.NodeSpa, r.Kind);
        Assert.Contains("/app/site/dist/", r.Dockerfile);

        // An app of the repo's root stays one: no deploy moves it into the base folder (an existing app keeps its build),
        // and the root's netlify.toml, which describes the base folder, says nothing about it.
        var root = Analyze(repo);
        Assert.DoesNotContain(root.Evidence, e => e.Contains("netlify.toml", StringComparison.Ordinal));
        Assert.Null(NetlifyConfig.Find(repo.Root, ""));

        // A root with an app of its own is still offered, after the base folder.
        repo.With("package.json", ExpressPackage).With("server.js", "require('express')().listen(process.env.PORT)");
        var both = new ProjectAnalyzer().FindApps(repo.Root);
        Assert.Equal("site", both[0].Dir);
        Assert.Contains(both, c => c.Dir == "");

        // An app with a Subfolder of its own keeps it; the root's netlify.toml describes another folder, so it says nothing there.
        var api = Analyze(repo, appDir: "api");
        Assert.Equal(ProjectKind.NodeServer, api.Kind);
        Assert.DoesNotContain(api.Evidence, e => e.Contains("netlify.toml", StringComparison.Ordinal));
        Assert.Null(NetlifyConfig.Find(repo.Root, "api"));

        // A base that isn't in the repo, or climbs out of it, is no folder.
        repo.With("netlify.toml", "[build]\n  base = \"gone\"\n");
        Assert.Null(NetlifyConfig.BaseFolder(repo.Root));
        repo.With("netlify.toml", "[build]\n  base = \"../outside\"\n");
        Assert.Null(NetlifyConfig.BaseFolder(repo.Root));
    }

    [Fact]
    public void A_plain_site_is_served_from_its_netlify_tomls_publish_folder()
    {
        using var repo = new TempRepo().With("index.html", "draft").With("web/index.html", "live").With("netlify.toml", "[build]\n  publish = \"web/\"\n");
        var r = Analyze(repo);
        Assert.Equal(ProjectKind.Static, r.Kind);
        Assert.Contains("COPY web/ /usr/share/nginx/html/", r.Dockerfile);

        // The build settings' output folder, when netlify.toml names none; neither: the usual search.
        repo.With("netlify.toml", "[build]\n  command = \"\"\n");
        Assert.Contains("COPY web/ /usr/share/nginx/html/", Analyze(repo, new BuildSettings { OutputDirectory = "web" }).Dockerfile);
        Assert.Contains("COPY ./ /usr/share/nginx/html/", Analyze(repo).Dockerfile);
    }

    // ---- the routing: Netlify's files as vercel.json's rules ----

    [Fact]
    public void A_single_page_apps_redirects_file_goes_into_its_nginx_config_with_the_catch_all_after_the_files()
    {
        using var repo = new TempRepo().With("package.json", VitePackage).With("public/_redirects", """
            # Old blog addresses.
            /blog/*    /news/:splat   301
            /*         /index.html    200
            """);
        var r = Analyze(repo);

        Assert.True(r.AppliesRouting);
        Assert.Equal("Routing from public/_redirects: 1 redirect and 1 rewrite. It's in the site's nginx config, so it applies on the LAN port and on every domain.", r.RoutingSummary);
        Assert.Contains("The routing in public/_redirects (1 redirect and 1 rewrite) goes into the site's nginx config", r.Evidence);
        Assert.Contains(NginxRouting.Marker, r.Dockerfile);
        Assert.Empty(r.RoutingNotes);

        // In Netlify's order, both after the files: an asset is served as it is, the blog redirects, the rest is the app.
        var rules = VercelRouting.Parse(HostRouting.For(repo.Root, "").Json);
        Assert.Empty(rules.Redirects);
        var (blog, all) = (rules.Rewrites[0], rules.Rewrites[1]);
        Assert.Equal((true, 301, "/news/2024/hello"), (blog.Redirect, blog.Status, Sends(blog.Match, blog.Destination, "/blog/2024/hello")));
        Assert.Equal((false, "/index.html"), (all.Redirect, Sends(all.Match, all.Destination, "/settings/profile")));
    }

    [Fact]
    public void A_sites_headers_and_netlify_tomls_rules_come_over_and_a_country_condition_is_said_and_left_out()
    {
        using var repo = new TempRepo().With("netlify.toml", "[build]\n  publish = \"site\"\n\n" + NetlifyToml[NetlifyToml.IndexOf("[[redirects]]", StringComparison.Ordinal)..])
            .With("site/index.html", "<h1>Shop</h1>")
            .With("site/_headers", "/*\n  X-Frame-Options: DENY\n  Referrer-Policy: strict-origin-when-cross-origin\n");
        var r = Analyze(repo);

        Assert.Equal(ProjectKind.Static, r.Kind);
        Assert.True(r.AppliesRouting);
        Assert.Equal("Routing from netlify.toml and site/_headers: 1 redirect and 2 header rules. It's in the site's nginx config, so it applies on the LAN port and on every domain.",
            r.RoutingSummary);
        Assert.Contains("add_header X-Frame-Options", r.Dockerfile);
        Assert.Contains("add_header Cache-Control", r.Dockerfile);
        // Said where vercel.json's skipped rules are: the deploy log and New app.
        Assert.Contains("The redirect from /store (netlify.toml's [[redirects]] #2) doesn't come over: Gitberth doesn't choose by the visitor's country.", r.RoutingNotes);

        var rules = VercelRouting.Parse(HostRouting.For(repo.Root, "").Json);
        var docs = Assert.Single(rules.Rewrites);
        Assert.Equal((302, "/documentation/v2/intro"), (docs.Status, Sends(docs.Match, docs.Destination, "/docs/v2/intro")));
        Assert.Contains(rules.Headers, h => h.Headers.Any(x => x.Key == "Cache-Control") && Regex.IsMatch("/assets/app.js", h.Match.Regex));
        Assert.Contains(rules.Headers, h => h.Headers.Select(x => x.Key).SequenceEqual(["X-Frame-Options", "Referrer-Policy"]) && Regex.IsMatch("/cart", h.Match.Regex));
    }

    [Fact]
    public void A_servers_netlify_rules_go_on_its_domains_and_its_log_says_what_was_left_out()
    {
        using var repo = new TempRepo().With("package.json", ExpressPackage).With("server.js", "x")
            .With("netlify.toml", "[[redirects]]\n  from = \"/old\"\n  to = \"/new\"\n\n[[redirects]]\n  from = \"/fr/*\"\n  to = \"/fr/index.html\"\n  status = 200\n  conditions = {Language = [\"fr\"]}\n");
        var path = Path.Combine(repo.Root, "deploy.log");
        string? label;
        using (var log = new DeployLog(path, new LiveLogHub().Open(1), [])) label = DeployPipeline.RoutesLabel(repo.Root, "", log);
        var rules = VercelRouting.Parse(label);
        Assert.Equal((true, 301), (rules.Rewrites.Single().Redirect, rules.Rewrites.Single().Status));
        var text = File.ReadAllText(path);
        Assert.Contains("Routing from netlify.toml: 1 redirect. It applies on the app's domains, through Gitberth's edge.", text);
        Assert.Contains("The rewrite of /fr/* (netlify.toml's [[redirects]] #2) doesn't come over: Gitberth doesn't choose by the visitor's language.", text);
    }

    [Fact]
    public void A_vercel_json_with_routing_wins_and_the_build_settings_routing_comes_last()
    {
        const string settings = """{ "redirects": [{ "source": "/from-settings", "destination": "/" }] }""";
        using var repo = new TempRepo().With("index.html", "x").With("_redirects", "/from-netlify / 301\n");
        Assert.Equal("_redirects", HostRouting.For(repo.Root, "", settings).File);

        repo.With("vercel.json", """{ "redirects": [{ "source": "/from-vercel", "destination": "/" }] }""");
        var found = HostRouting.For(repo.Root, "", settings);
        Assert.Equal("vercel.json", found.File);
        Assert.Empty(found.Notes);
        Assert.Contains("/from-vercel", found.Json);
        Assert.StartsWith("Routing from vercel.json", Analyze(repo).RoutingSummary);

        using var bare = new TempRepo().With("index.html", "x");
        Assert.Equal(VercelRouting.SettingsFile, HostRouting.For(bare.Root, "", settings).File);
        Assert.Null(HostRouting.For(bare.Root, "").Json);
    }
}
