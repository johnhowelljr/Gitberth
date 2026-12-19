using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Files;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Render's files: render.yaml (a Blueprint) read into the same model as Render's API (its services by type and runtime,
/// their commands, filters, disk, domains with their www twin, a site's routes and headers as its routing; its databases
/// and Key Value services as new, empty ones; fromDatabase, fromService and fromGroup as the variables that point at them;
/// generated values and the dashboard's own as a new secret and a box; a file Gitberth can't read as a note); and a static
/// site's rules and headers as vercel.json's routes, read back the way a deploy reads them (VercelRouting).
/// </summary>
public sealed class RenderFilesTests
{
    private const string Blueprint = """
        previews:
          generation: automatic
        services:
          - type: web
            name: shop-web
            runtime: node
            repo: https://github.com/acme/shop
            branch: main
            rootDir: apps/web
            plan: standard
            region: oregon
            numInstances: 2
            buildCommand: npm ci && npm run build
            startCommand: npm start
            preDeployCommand: npm run migrate
            healthCheckPath: /healthz
            autoDeployTrigger: checksPass
            buildFilter:
              paths:
                - apps/web/**
              ignoredPaths:
                - "**/*.md"
            domains:
              - example.com
              - shop.example.org
            disk:
              name: uploads
              mountPath: /var/data
              sizeGB: 10
            envVars:
              - key: NODE_VERSION
                value: "22"
              - key: DATABASE_URL
                fromDatabase:
                  name: shop-db
                  property: connectionString
              - key: REDIS_URL
                fromService:
                  type: keyvalue
                  name: shop-cache
                  property: connectionString
              - key: API_HOST
                fromService:
                  type: pserv
                  name: shop-api
                  property: hostport
              - key: SESSION_SECRET
                generateValue: true
              - key: STRIPE_SECRET_KEY
                sync: false
              - fromGroup: shared-config
          - type: pserv
            name: shop-api
            runtime: docker
            repo: https://github.com/acme/shop
            rootDir: apps/api
            dockerfilePath: ./apps/api/Dockerfile
            dockerContext: ./apps/api
            dockerCommand: ./server --workers 2
            envVars:
              - key: PORT
                value: "8080"
              - key: PGHOST
                fromDatabase:
                  name: shop-db
                  property: host
              - key: PGPASSWORD
                fromDatabase:
                  name: shop-db
                  property: password
              - key: WEB_SECRET
                fromService:
                  type: web
                  name: shop-web
                  envVarKey: SESSION_SECRET
          - type: worker
            name: shop-worker
            runtime: python
            repo: https://github.com/acme/shop
            buildCommand: pip install -r requirements.txt
            startCommand: celery -A shop worker
            autoDeployTrigger: "off"
            scaling:
              minInstances: 1
              maxInstances: 4
              targetCPUPercent: 70
            envVars:
              - fromGroup: shared-config
              - key: API_URL
                fromService:
                  type: pserv
                  name: shop-api
                  property: host
              - key: OLD_DB
                fromDatabase:
                  name: legacy-db
                  property: connectionString
          - type: cron
            name: shop-nightly
            runtime: node
            repo: https://github.com/acme/shop
            schedule: "0 3 * * *"
            buildCommand: npm ci
            startCommand: node scripts/nightly.js
          - type: web
            name: shop-docs
            runtime: static
            repo: https://gitlab.com/acme/docs
            rootDir: site
            buildCommand: npm run build
            staticPublishPath: ./site/dist
            routes:
              - type: redirect
                source: /old/*
                destination: /new/*
              - type: rewrite
                source: /*
                destination: /index.html
            headers:
              - path: /*
                name: X-Frame-Options
                value: DENY
            envVars:
              - key: ALGOLIA_APP
                value: public-search-only
          - type: keyvalue
            name: shop-cache
            ipAllowList: []
            maxmemoryPolicy: allkeys-lru
          - type: workflow
            name: jobs
        databases:
          - name: shop-db
            databaseName: shop_prod
            user: shop
            postgresMajorVersion: "16"
            highAvailability:
              enabled: true
        envVarGroups:
          - name: shared-config
            envVars:
              - key: LOG_LEVEL
                value: info
              - key: SIGNING_KEY
                generateValue: true
          - name: nobody
            envVars:
              - key: UNUSED
                value: x
        """;

    [Fact]
    public void A_blueprints_services_come_over_by_type_with_their_commands_filters_disk_and_domains()
    {
        var files = RenderFiles.Read(Blueprint);

        Assert.Equal([("shop-web", ServiceRole.Web), ("shop-api", ServiceRole.Private), ("shop-worker", ServiceRole.Worker), ("shop-nightly", ServiceRole.Cron),
            ("shop-docs", ServiceRole.Static)], files.Services.Select(s => (s.Key, s.Role)));
        Assert.Contains(new MoveNote(NoteKind.Cant, "render.yaml's jobs (workflow) doesn't come over: Gitberth makes web services, private services, workers, cron jobs and static sites."), files.Notes);
        Assert.Contains(new MoveNote(NoteKind.Info, "render.yaml makes preview environments of pull requests: the apps' previews here can take their place."), files.Notes);

        var web = files.Services[0];
        Assert.Equal(new MoveCode("https://github.com/acme/shop", "main", "apps/web"), web.Code);
        Assert.Equal(("npm ci && npm run build", "npm start", "22"), (web.Build.BuildCommand, web.Build.StartCommand, web.Build.NodeVersion));
        Assert.Equal(("npm run migrate", "/healthz", true), (web.ReleaseCommand, web.HealthPath, web.AutoDeploy));
        Assert.Equal(("/apps/web/**", "**/*.md", (int?)2, "oregon"), (web.WatchPaths, web.IgnoredPaths, web.Instances, web.Region));
        Assert.Equal([new MoveVolume("/var/data", 10, "uploads")], web.Volumes);
        Assert.Equal(["shop-web"], web.PrivateHosts);
        Assert.Equal([("example.com", true, null), ("shop.example.org", false, null), ("www.example.com", false, "example.com")],
            web.Domains.Select(d => (d.Hostname, d.Main, d.RedirectTo)));
        Assert.Contains(new MoveNote(NoteKind.Info, "Render ran 2 instances of it on the Standard plan in Oregon: it runs once here."), web.Notes);

        var api = files.Services[1];
        Assert.Equal((new MoveCode("https://github.com/acme/shop", null, "apps/api"), (string?)null, (string?)null), (api.Code, api.Build.DockerfilePath, api.Build.StartCommand));
        Assert.Contains(new MoveNote(NoteKind.Step, "Render started it with `./server --workers 2` in place of its Dockerfile's CMD: set that as the app's Command in its settings here, as the repo's Dockerfile says how it starts."), api.Notes);
        Assert.DoesNotContain(api.Notes, n => n.Text.Contains("build context", StringComparison.Ordinal));

        var worker = files.Services[2];
        Assert.False(worker.AutoDeploy);
        Assert.Contains(new MoveNote(NoteKind.Info, "Render scaled it between 1 and 4 instances: it runs once here."), worker.Notes);

        var cron = files.Services[3];
        Assert.Equal([new MoveSchedule("shop-nightly", "0 3 * * *", "node scripts/nightly.js")], cron.Schedules);
        Assert.Equal(("npm ci", (string?)null), (cron.Build.BuildCommand, cron.Build.StartCommand));
        Assert.Empty(cron.PrivateHosts);

        var docs = files.Services[4];
        Assert.Equal(("npm run build", "dist", "/site"), (docs.Build.BuildCommand, docs.Build.OutputDirectory, docs.WatchPaths));
        Assert.Equal(new MoveCode("https://gitlab.com/acme/docs", null, "site"), docs.Code);
        var routing = VercelRouting.Parse(docs.Build.Routing);
        Assert.Empty(routing.Skipped);
        Assert.Equal((1, 2), (routing.Headers.Count, routing.Rewrites.Count));
        Assert.Contains(new MoveNote(NoteKind.Info, RenderFiles.RoutingNote), docs.Notes);
        Assert.True(Assert.Single(docs.Variables).BuildTime);
    }

    [Fact]
    public void Variables_take_their_databases_services_and_env_groups_and_generated_ones_are_new_secrets()
    {
        var files = RenderFiles.Read(Blueprint);
        var (web, api, worker) = (files.Services[0], files.Services[1], files.Services[2]);

        Assert.Equal([
            ("NODE_VERSION", "22", null, false, false),
            ("DATABASE_URL", null, "shop-db", true, false),
            ("REDIS_URL", null, "shop-cache", true, false),
            ("API_HOST", "shop-api:8080", "shop-api", false, false),
            ("SESSION_SECRET", web.Variables[4].Value, null, true, false),
            ("STRIPE_SECRET_KEY", null, null, true, true),
        ], web.Variables.Select(v => (v.Key, v.Value, v.PointsAt, v.Secret, v.Unreadable)));
        Assert.Matches("^[0-9a-f]{64}$", web.Variables[4].Value!);
        Assert.Equal("render.yaml leaves its value to Render's dashboard (sync: false): type it here.", web.Variables[5].Note);

        // Another service's generated value is copied as it was made; a port the target sets is its port.
        Assert.Equal([
            ("PORT", "8080", null),
            ("PGHOST", null, "shop-db"),
            ("PGPASSWORD", null, "shop-db"),
            ("WEB_SECRET", web.Variables[4].Value, null),
        ], api.Variables.Select(v => (v.Key, v.Value, v.PointsAt)));
        Assert.Equal([("API_URL", "shop-api", "shop-api"), ("OLD_DB", null, null)], worker.Variables.Select(v => (v.Key, v.Value, v.PointsAt)));
        Assert.True(worker.Variables[1].Unreadable);
        Assert.Equal("render.yaml takes it from the database legacy-db (connectionString), which it doesn't describe: type its value here.", worker.Variables[1].Note);

        Assert.Equal(["shop-db", "shop-cache"], files.Datastores.Select(d => d.Key));
        var db = files.Datastores[0];
        Assert.Equal((DatastoreKind.Postgres, "16", DataChoice.Empty, (string?)null), (db.Kind, db.Version, db.Suggested, db.Url));
        Assert.Equal([new DatastoreUse("shop-web", "DATABASE_URL"), new DatastoreUse("shop-api", "PGHOST", DatastorePart.Host),
            new DatastoreUse("shop-api", "PGPASSWORD", DatastorePart.Password)], db.UsedBy);
        var cache = files.Datastores[1];
        Assert.Equal((DatastoreKind.Redis, DataChoice.Empty), (cache.Kind, cache.Suggested));
        Assert.Equal([new DatastoreUse("shop-web", "REDIS_URL")], cache.UsedBy);
        Assert.Contains(new MoveNote(NoteKind.Info, "render.yaml runs the database shop-db with high availability: here it's one database."), files.Notes);

        Assert.Equal([("LOG_LEVEL", "info"), ("SIGNING_KEY", files.Shared[1].Value), ("UNUSED", "x")], files.Shared.Select(v => (v.Key, v.Value)));
        Assert.Equal(["shop-web", "shop-worker"], files.Shared[0].UsedBy);
        Assert.Equal(["shop-web", "shop-worker"], files.Shared[1].UsedBy);
        Assert.True(files.Shared[1].Secret);
        Assert.Equal([true, true, false], files.Shared.Select(v => v.Include));
        Assert.Empty(files.Shared[2].UsedBy);
        Assert.Contains(new MoveNote(NoteKind.Info, "render.yaml's env group nobody isn't taken by any service it describes: its variables are left out unless you tick them."), files.Notes);
    }

    [Fact]
    public void A_projects_environments_and_ungrouped_services_come_once_each()
    {
        var files = RenderFiles.Read("""
            projects:
              - name: shop
                environments:
                  - name: production
                    services:
                      - type: web
                        name: shop-web
                        runtime: node
                        repo: https://github.com/acme/shop
                        envVars:
                          - fromGroup: missing-group
                    databases:
                      - name: shop-db
                  - name: staging
                    services:
                      - type: web
                        name: shop-web
                        runtime: node
                        branch: staging
            ungrouped:
              services:
                - type: worker
                  name: mailer
                  runtime: node
                  image:
                    url: ghcr.io/acme/mailer:1
                    creds:
                      fromRegistryCreds:
                        name: ghcr
            """);

        Assert.Equal(["mailer", "shop-web"], files.Services.Select(s => s.Key));
        Assert.Equal(new MoveCode(null, Image: "ghcr.io/acme/mailer:1"), files.Services[0].Code);
        Assert.Contains(new MoveNote(NoteKind.Step, "render.yaml pulls ghcr.io/acme/mailer:1 with a registry login: add that registry's login in Settings › Registries so Gitberth can pull it too."), files.Services[0].Notes);
        Assert.Null(files.Services[1].Code.Branch);
        Assert.Contains(new MoveNote(NoteKind.Info, "render.yaml has a second service called shop-web (another environment's): only the first comes over."), files.Notes);
        Assert.Contains(new MoveNote(NoteKind.Cant, "render.yaml gives it the env group missing-group, which it doesn't describe: add those variables here."), files.Services[1].Notes);
        Assert.Equal(["shop-db"], files.Datastores.Select(d => d.Name));
    }

    [Fact]
    public void A_preview_value_is_previews_and_the_value_productions()
    {
        var files = RenderFiles.Read("""
            services:
              - type: web
                name: api
                runtime: node
                envVars:
                  - key: API_BASE
                    value: https://api.example.com
                    previewValue: https://staging-api.example.com
                  - key: SAME
                    value: one
                    previewValue: one
            """);

        Assert.Equal([("API_BASE", "https://api.example.com", EnvScope.Production), ("API_BASE", "https://staging-api.example.com", EnvScope.Preview), ("SAME", "one", EnvScope.All)],
            files.Services[0].Variables.Select(v => (v.Key, v.Value, v.Scope)));
    }

    [Theory]
    [InlineData("services: [unclosed")]
    [InlineData("- just\n- a list")]
    [InlineData("a: &a [*a]")]
    public void A_file_gitberth_cant_read_is_a_note(string yaml)
    {
        var files = RenderFiles.Read(yaml);

        Assert.Empty(files.Services);
        Assert.Equal([new MoveNote(NoteKind.Cant, "render.yaml isn't a Blueprint Gitberth can read (YAML with services, databases and envVarGroups), so nothing in it comes over.")], files.Notes);
        Assert.Empty(RenderFiles.Read(null).Notes);
    }

    [Fact]
    public void Build_filters_are_anchored_at_the_repos_root_and_a_root_directory_watches_its_folder()
    {
        Assert.Equal(("/src/**\n/*.md", "/docs/**"), RenderFiles.Filters(["src/**", "./*.md", "src/**"], ["docs/**"], null));
        Assert.Equal(("/apps/web", null), RenderFiles.Filters([], [], "apps/web"));
        Assert.Equal(("**/*.go", null), RenderFiles.Filters(["**/*.go"], [], "apps/web"));
        Assert.Equal(((string?)null, (string?)null), RenderFiles.Filters([], [" "], null));
    }

    // ---- a static site's rules and headers ----

    // Where a rule sends a path: its destination with the path's parts in it; null when it doesn't match.
    private static string? Sends(RouteMatch match, IReadOnlyList<RoutePart> destination, string path)
    {
        var m = Regex.Match(path, match.Regex);
        return m.Success ? string.Concat(destination.Select(p => p.Var is null ? p.Text : m.Groups[p.Var].Value)) : null;
    }

    [Fact]
    public void Rules_apply_in_renders_order_after_the_files_and_headers_on_every_answer()
    {
        var result = RenderRouting.Convert([
            new RenderRouting.Rule("rewrite", "/*", "/index.html", Priority: 9),
            new RenderRouting.Rule("redirect", "/blog/*", "/news/*", Priority: 1),
            new RenderRouting.Rule("redirect", "/docs/:version/guide", "https://docs.example.com/:version", Priority: 2),
            new RenderRouting.Rule("rewrite", "/api/*", "https://api.example.com/v1/*", Priority: 3),
        ], [
            new RenderRouting.Header("/*", "X-Frame-Options", "DENY"),
            new RenderRouting.Header("/assets/*", "Cache-Control", "public, max-age=31536000"),
            new RenderRouting.Header("/*", "X-Robots-Tag", "noindex"),
            new RenderRouting.Header("/*", "x-robots-tag", "nofollow"),
        ]);

        Assert.Empty(result.Notes);
        Assert.Equal(6, result.Rules);
        var rules = VercelRouting.Parse(result.Json);
        Assert.Empty(rules.Skipped);
        Assert.Empty(rules.Redirects);

        // After the files, in priority order: the catch-all last, so the rules before it still work.
        Assert.Equal([true, true, false, false], rules.Rewrites.Select(r => r.Redirect));
        var (blog, docs, api, all) = (rules.Rewrites[0], rules.Rewrites[1], rules.Rewrites[2], rules.Rewrites[3]);
        Assert.Equal((301, "/news/2024/hello"), (blog.Status, Sends(blog.Match, blog.Destination, "/blog/2024/hello")));
        Assert.Equal((301, "https://docs.example.com/v2"), (docs.Status, Sends(docs.Match, docs.Destination, "/docs/v2/guide")));
        Assert.True(api.External);
        Assert.Equal("https://api.example.com/v1/users/7", Sends(api.Match, api.Destination, "/api/users/7"));
        Assert.Equal("/index.html", Sends(all.Match, all.Destination, "/shop/cart"));

        // A path's headers are one rule, a name given twice joined.
        Assert.Equal(2, rules.Headers.Count);
        Assert.Equal(["X-Frame-Options: DENY", "X-Robots-Tag: noindex, nofollow"],
            rules.Headers[0].Headers.Select(h => $"{h.Key}: {string.Concat(h.Value.Select(p => p.Text))}"));
        Assert.Matches(rules.Headers[1].Match.Regex, "/assets/app.js");
    }

    [Fact]
    public void A_rule_or_header_that_cant_come_over_is_a_cant_note_without_its_destination()
    {
        var result = RenderRouting.Convert([
            new RenderRouting.Rule("redirect", "/a/*/b", "/c"),
            new RenderRouting.Rule("rewrite", "old", "/new"),
            new RenderRouting.Rule("rewrite", "/x", "mailto:someone"),
            new RenderRouting.Rule("proxy", "/y", "/z"),
            new RenderRouting.Rule("redirect", "/ok", "/fine"),
        ], [
            new RenderRouting.Header("*.html", "X-Test", "1"),
        ]);

        Assert.Equal([
            "Cant: The headers for *.html don't come over: Gitberth sets headers by path (/…).",
            "Cant: The redirect from /a/*/b doesn't come over: Gitberth takes a * only at the end of a path.",
            "Cant: The rewrite from old doesn't come over: its source isn't a path (/…).",
            "Cant: The rewrite from /x doesn't come over: its destination isn't a path (/…) or an address (https://…).",
            "Cant: Render's rule for /y (proxy) doesn't come over: Gitberth knows redirects and rewrites.",
        ], result.Notes.Select(n => $"{n.Kind}: {n.Text}"));
        Assert.Equal(1, result.Rules);
        Assert.Null(RenderRouting.Convert([], []).Json);
    }
}
