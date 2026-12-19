using System.Net;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Files;
using Gitberth.MoveIn.Hosts;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Move in from Netlify: the token's teams (accounts) and every page of their sites (Netlify pages by page and per_page,
/// its Link header naming the next); one site read whole (its repo, branch and base folder, its build settings, its
/// variables by deploy context, the secret ones to type, the team's shared ones, Netlify DB as a Postgres copied from its
/// direct URL, MongoDB kept, its custom domain, aliases and www twin, notes for functions, scheduled and edge functions,
/// forms, split tests, Identity, Large Media, password protection and plugins); Netlify's refusals, and the token never in
/// a message. Every answer is canned, in Netlify's own field names.
/// </summary>
public sealed class NetlifySourceTests
{
    private const string Token = "test-token-not-real-netlify";
    private const string ShopId = "3d5c6a2e-0000-4000-8000-00000000a001";
    private const string DocsId = "3d5c6a2e-0000-4000-8000-00000000a002";
    private const string DropId = "3d5c6a2e-0000-4000-8000-00000000a003";
    private const string Api = "/api/v1";
    private static readonly HostAccess Acme = new(HostKind.Netlify, Token, "acme");

    private const string PooledUrl = "postgresql://neondb_owner:not-a-real-password@ep-cool-name-123456-pooler.us-east-2.aws.neon.tech/neondb?sslmode=require";
    private const string DirectUrl = "postgresql://neondb_owner:not-a-real-password@ep-cool-name-123456.us-east-2.aws.neon.tech/neondb?sslmode=require";
    private const string MongoUrl = "mongodb+srv://app:not-a-real-password@cluster0.example.mongodb.net/shop";

    private static (NetlifySource Source, FakeHost Host, List<TimeSpan> Waits) Make(FakeHost? host = null)
    {
        host ??= new FakeHost();
        var source = new NetlifySource(host.Client(NetlifySource.ApiBase));
        var waits = new List<TimeSpan>();
        source.Api.Wait = (time, _) =>
        {
            waits.Add(time);
            return Task.CompletedTask;
        };
        return (source, host, waits);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> WithLink(string json, string? link) => _ =>
    {
        var answer = FakeHost.Json(json);
        if (link is not null) answer.Headers.TryAddWithoutValidation("Link", link);
        return answer;
    };

    private const string ShopSite = $$$"""
        {
          "id": "{{{ShopId}}}", "site_id": "{{{ShopId}}}", "name": "shop", "state": "current", "plan": "nf_team_pro",
          "url": "http://shop-acme.netlify.app", "ssl_url": "https://shop-acme.netlify.app", "admin_url": "https://app.netlify.com/sites/shop-acme",
          "custom_domain": "example.com", "domain_aliases": ["shop.example.org", "*.example.net", "shop-acme.netlify.app"],
          "branch_deploy_custom_domain": "branches.example.com", "deploy_preview_custom_domain": null,
          "managed_dns": true, "force_ssl": true, "password": null, "notification_email": null,
          "account_id": "5f1a2b3c4d5e6f7a8b9c0d01", "account_slug": "acme", "account_name": "Acme",
          "identity_instance_id": "5f9b0c1d2e3f4a5b6c7d8e9f", "use_lm": false, "sso_login": false,
          "plugins": [{"package": "@netlify/plugin-nextjs", "pinned_version": "5"}, {"package": "netlify-plugin-image-optim", "inputs": {}}],
          "created_at": "2024-03-01T10:00:00.000Z", "updated_at": "2026-12-01T10:00:00.000Z", "git_provider": "github", "build_image": "noble",
          "processing_settings": {"html": {"pretty_urls": true}},
          "build_settings": {
            "id": 4242, "provider": "github", "deploy_key_id": "5f9b0c1d2e3f4a5b6c7d0001", "repo_path": "acme/shop", "repo_branch": "main",
            "repo_url": "https://github.com/acme/shop", "dir": "apps/web/.next", "cmd": "npm run build", "functions_dir": "netlify/functions",
            "allowed_branches": ["main", "staging"], "public_repo": false, "private_logs": false, "installation_id": 77, "stop_builds": false,
            "base": "apps/web", "env": {}
          },
          "published_deploy": {
            "id": "6570a1b2c3d4e5f6a7b8c9d0", "site_id": "{{{ShopId}}}", "state": "ready", "branch": "main", "commit_ref": "60883d9e8947a57e04dc9124f25df004866a2051",
            "context": "production", "framework": "next", "functions_region": "us-east-2", "edge_functions_present": true,
            "function_schedules": [{"name": "nightly-report", "cron": "0 3 * * *"}],
            "available_functions": [{"n": "contact", "d": "0a1b2c", "id": "fn1", "r": "js"}, {"n": "nightly-report", "d": "3d4e5f", "id": "fn2", "r": "js"}]
          }
        }
        """;

    private const string ShopEnv = $$$"""
        [
          {"key": "NODE_VERSION", "scopes": ["builds", "functions", "runtime", "post-processing"], "values": [{"id": "v1", "value": "20.11.0", "context": "all"}], "is_secret": false,
           "updated_at": "2026-11-01T10:00:00Z", "updated_by": {"id": "u1", "full_name": "Pat", "email": "pat@example.com"}},
          {"key": "NEXT_PUBLIC_SITE_NAME", "scopes": ["builds", "functions", "runtime", "post-processing"], "values": [{"id": "v2", "value": "Shop", "context": "all"}], "is_secret": false},
          {"key": "STRIPE_SECRET_KEY", "scopes": ["functions", "runtime"], "is_secret": true,
           "values": [{"id": "v3", "context": "production"}, {"id": "v4", "context": "deploy-preview"}, {"id": "v5", "value": "test-value-not-real", "context": "dev"}]},
          {"key": "API_URL", "scopes": ["builds"], "is_secret": false,
           "values": [{"id": "v6", "value": "https://api.example.com", "context": "production"}, {"id": "v7", "value": "https://staging.example.com", "context": "deploy-preview"},
                      {"id": "v8", "value": "https://feature.example.com", "context": "branch", "context_parameter": "feature-x"}]},
          {"key": "LOG_LEVEL", "scopes": ["runtime"], "values": [{"id": "v9", "value": "debug", "context": "dev"}], "is_secret": false},
          {"key": "NETLIFY_DATABASE_URL", "scopes": ["builds", "functions", "runtime"], "values": [{"id": "v10", "value": "{{{PooledUrl}}}", "context": "all"}], "is_secret": false},
          {"key": "NETLIFY_DATABASE_URL_UNPOOLED", "scopes": ["builds", "functions", "runtime"], "values": [{"id": "v11", "value": "{{{DirectUrl}}}", "context": "all"}], "is_secret": false},
          {"key": "MONGO_URL", "scopes": ["functions", "runtime"], "values": [{"id": "v12", "value": "{{{MongoUrl}}}", "context": "production"}], "is_secret": false},
          {"key": "UPSTASH_REDIS_URL", "scopes": ["functions", "runtime"], "values": [{"id": "v13", "value": "rediss://default:not-a-real-password@eu1-cool-123.upstash.io:6379", "context": "all"}], "is_secret": false}
        ]
        """;

    private const string TeamEnv = """
        [
          {"key": "SENTRY_DSN", "scopes": ["builds", "functions", "runtime", "post-processing"], "values": [{"id": "t1", "value": "https://public@sentry.example.com/1", "context": "all"}], "is_secret": false},
          {"key": "API_URL", "scopes": ["builds"], "values": [{"id": "t2", "value": "https://team-api.example.com", "context": "all"}], "is_secret": false},
          {"key": "TEAM_SIGNING_KEY", "scopes": ["runtime"], "values": [{"id": "t3", "context": "all"}], "is_secret": true}
        ]
        """;

    private static FakeHost Shop(FakeHost? host = null) => (host ?? new FakeHost())
        .On($"{Api}/sites/{ShopId}", ShopSite)
        .On($"{Api}/accounts/acme/env?site_id={ShopId}", ShopEnv)
        .On($"{Api}/accounts/acme/env", TeamEnv)
        .On($"{Api}/sites/{ShopId}/forms", $$$"""
            [{"id": "f1", "site_id": "{{{ShopId}}}", "name": "contact", "paths": ["/contact"], "submission_count": 42, "fields": [{"name": "email", "type": "email"}], "created_at": "2025-01-01T00:00:00Z"},
             {"id": "f2", "site_id": "{{{ShopId}}}", "name": "newsletter", "paths": ["/"], "submission_count": 0, "fields": [], "created_at": "2025-01-01T00:00:00Z"}]
            """)
        .On($"{Api}/sites/{ShopId}/traffic_splits", $$$"""
            [{"id": "s1", "site_id": "{{{ShopId}}}", "name": "checkout", "path": "/", "branches": [{"branch": "main", "percentage": 50}, {"branch": "new-checkout", "percentage": 50}], "active": true},
             {"id": "s2", "site_id": "{{{ShopId}}}", "name": "old-test", "path": "/", "branches": [], "active": false}]
            """)
        .On($"{Api}/sites/{ShopId}/build_hooks", $$$"""[{"id": "h1", "title": "CMS", "branch": "main", "url": "https://api.netlify.com/build_hooks/h1", "site_id": "{{{ShopId}}}", "created_at": "2025-01-01T00:00:00Z"}]""");

    // ---- what the page shows of the host ----

    [Fact]
    public void It_says_where_to_make_a_token_and_that_netlifys_tokens_have_full_access()
    {
        var (source, _, _) = Make();
        Assert.Equal(HostKind.Netlify, source.Host);
        Assert.Equal("Netlify", source.Name);
        Assert.Equal("https://app.netlify.com/user/applications#personal-access-tokens", source.TokenPage);
        Assert.Contains("personal access token", source.TokenHelp);
        Assert.Contains("no read-only ones", source.TokenHelp);
        Assert.Contains("uses it once and forgets it", source.TokenHelp);
    }

    [Fact]
    public void It_is_registered_as_a_typed_client_with_netlifys_api_and_gitberths_user_agent()
    {
        var services = new ServiceCollection();
        MoveSources.AddMoveSource<NetlifySource>(services, NetlifySource.ApiBase);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<NetlifySource>(Assert.Single(provider.GetServices<IMoveSource>()));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(NetlifySource));
        Assert.Equal(new Uri("https://api.netlify.com/api/v1/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal($"Gitberth/{AppVersion.Number}", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    // ---- teams and sites ----

    [Fact]
    public async Task Teams_are_netlifys_accounts_by_slug_and_one_is_nothing_to_pick()
    {
        string? scheme = null;
        var (source, host, _) = Make(new FakeHost().On($"{Api}/accounts", request =>
        {
            scheme = request.Headers.Authorization?.Scheme;
            return FakeHost.Json("""
                [{"id": "5f1a2b3c4d5e6f7a8b9c0d01", "name": "Acme", "slug": "acme", "type_name": "Pro", "billing_name": "Acme", "created_at": "2024-01-01T00:00:00.000Z"},
                 {"id": "5f1a2b3c4d5e6f7a8b9c0d02", "name": "Pat's team", "slug": "pat", "type_name": "Starter"}]
                """);
        }));

        Assert.Equal([new HostTeam("acme", "Acme"), new HostTeam("pat", "Pat's team")], await source.TeamsAsync(Acme));
        Assert.Equal(("Bearer", Token), (scheme, host.Tokens.Single()));

        var (alone, _, _) = Make(new FakeHost().On($"{Api}/accounts", """[{"id": "5f1a2b3c4d5e6f7a8b9c0d02", "name": "Pat's team", "slug": "pat"}]"""));
        Assert.Empty(await alone.TeamsAsync(Acme));
    }

    [Fact]
    public async Task Sites_are_every_page_of_the_team_by_name_with_their_repo_framework_and_last_change()
    {
        var (source, host, _) = Make(new FakeHost()
            .On($"{Api}/acme/sites?page=1&per_page=100", WithLink($$$"""
                [{"id": "{{{ShopId}}}", "name": "shop", "updated_at": "2026-12-01T10:00:00.000Z",
                  "build_settings": {"provider": "github", "repo_path": "acme/shop", "repo_url": "https://github.com/acme/shop", "repo_branch": "main"},
                  "published_deploy": {"framework": "next"}}]
                """, $"<https://api.netlify.com{Api}/acme/sites?page=2&per_page=100>; rel=\"next\", <https://api.netlify.com{Api}/acme/sites?page=2&per_page=100>; rel=\"last\""))
            .On($"{Api}/acme/sites?page=2&per_page=100", WithLink($$$"""
                [{"id": "{{{DocsId}}}", "name": "Docs", "updated_at": "2026-11-01T10:00:00Z", "build_settings": {"provider": "gitlab", "repo_path": "acme/docs", "repo_url": "https://gitlab.com/acme/docs"},
                  "published_deploy": {"framework": "unknown"}},
                 {"id": "{{{DropId}}}", "name": "drop-zone", "build_settings": {}, "published_deploy": null}]
                """, $"<https://api.netlify.com{Api}/acme/sites?page=1&per_page=100>; rel=\"prev\", <https://api.netlify.com{Api}/acme/sites?page=1&per_page=100>; rel=\"first\"")));

        var sites = await source.ProjectsAsync(Acme);

        Assert.Equal([
            new RemoteProject(DocsId, "Docs", "https://gitlab.com/acme/docs", null, new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc)),
            new RemoteProject(DropId, "drop-zone"),
            new RemoteProject(ShopId, "shop", "https://github.com/acme/shop", "Next.js", new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)),
        ], sites);
        Assert.Equal([$"GET {Api}/acme/sites?page=1&per_page=100", $"GET {Api}/acme/sites?page=2&per_page=100"], host.Asked);
    }

    [Fact]
    public async Task Without_a_team_every_site_the_token_sees_is_listed_and_a_short_page_is_the_last()
    {
        var (source, host, _) = Make(new FakeHost().On($"{Api}/sites?filter=all&page=1&per_page=100", $$$"""[{"id": "{{{ShopId}}}", "name": "shop"}]"""));

        Assert.Equal([new RemoteProject(ShopId, "shop")], await source.ProjectsAsync(Acme with { Team = null }));
        Assert.Equal([$"GET {Api}/sites?filter=all&page=1&per_page=100"], host.Asked);
    }

    // ---- one site ----

    [Fact]
    public async Task A_site_comes_over_with_its_repo_base_folder_and_build_settings()
    {
        var (source, host, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.Equal((HostKind.Netlify, ShopId, "shop"), (project.Host, project.Id, project.Name));
        var site = Assert.Single(project.Services);
        Assert.Equal((ShopId, "shop", ServiceRole.Web, true), (site.Key, site.Name, site.Role, site.AutoDeploy));
        Assert.Equal(new MoveCode("https://github.com/acme/shop", "main", "apps/web"), site.Code);
        Assert.Equal(("npm run build", ".next", "nextjs", "20"), (site.Build.BuildCommand, site.Build.OutputDirectory, site.Build.Framework, site.Build.NodeVersion));
        Assert.Null(site.Build.Routing);
        Assert.Null(site.Build.StartCommand);
        Assert.DoesNotContain(site.Notes, n => n.Text.Contains("base directory", StringComparison.Ordinal));
        Assert.Contains(new MoveNote(NoteKind.Info, NetlifyFiles.RoutingNote), site.Notes);
        Assert.Contains(new MoveNote(NoteKind.Info, "Netlify also deployed the branch staging (branch deploys): here previews come from pull requests."), site.Notes);
        Assert.Equal([
            $"GET {Api}/sites/{ShopId}",
            $"GET {Api}/accounts/acme/env?site_id={ShopId}",
            $"GET {Api}/sites/{ShopId}/database?role=netlifydb_readonly",
            $"GET {Api}/accounts/acme/env",
            $"GET {Api}/sites/{ShopId}/forms",
            $"GET {Api}/sites/{ShopId}/traffic_splits",
            $"GET {Api}/sites/{ShopId}/build_hooks",
        ], host.Asked);
        Assert.All(host.Tokens, t => Assert.Equal(Token, t));
    }

    [Fact]
    public async Task Variables_come_by_deploy_context_and_the_secret_ones_are_boxes_to_type()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        var site = project.Services[0];
        Assert.Equal([
            ("NODE_VERSION", "20.11.0", EnvScope.All, false, false, false),
            ("NEXT_PUBLIC_SITE_NAME", "Shop", EnvScope.All, false, false, true),
            ("STRIPE_SECRET_KEY", null, EnvScope.Production, true, true, false),
            ("STRIPE_SECRET_KEY", null, EnvScope.Preview, true, true, false),
            ("API_URL", "https://api.example.com", EnvScope.Production, false, false, true),
            ("API_URL", "https://staging.example.com", EnvScope.Preview, false, false, true),
            ("NETLIFY_DATABASE_URL", PooledUrl, EnvScope.All, true, false, false),
            ("NETLIFY_DATABASE_URL_UNPOOLED", DirectUrl, EnvScope.All, true, false, false),
            ("MONGO_URL", MongoUrl, EnvScope.Production, true, false, false),
            ("UPSTASH_REDIS_URL", "rediss://default:not-a-real-password@eu1-cool-123.upstash.io:6379", EnvScope.All, true, false, false),
        ], site.Variables.Select(v => (v.Key, v.Value, v.Scope, v.Secret, v.Unreadable, v.BuildTime)));
        Assert.All(site.Variables.Where(v => v.Key == "STRIPE_SECRET_KEY"), v => Assert.Equal(NetlifySource.SecretNote, v.Note));
        // Never the local development value Netlify does show of a secret one.
        Assert.DoesNotContain("test-value-not-real", JsonSerializer.Serialize(project));
        Assert.Contains(new MoveNote(NoteKind.Info, "API_URL has a value for the branch feature-x only: it isn't brought over."), site.Notes);
        Assert.Contains(new MoveNote(NoteKind.Info, "LOG_LEVEL is only for local development (netlify dev): it isn't brought over."), site.Notes);
    }

    [Fact]
    public async Task Netlify_db_is_a_postgres_copied_from_its_direct_url_and_mongodb_stays_where_it_is()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.Equal(["postgres", "mongo"], project.Datastores.Select(d => d.Key));
        var pg = project.Datastores[0];
        Assert.Equal((DatastoreKind.Postgres, "neondb", DirectUrl, DataChoice.Copy, null), (pg.Kind, pg.Name, pg.Url, pg.Suggested, pg.Unreachable));
        Assert.Equal([new DatastoreUse(ShopId, "NETLIFY_DATABASE_URL"), new DatastoreUse(ShopId, "NETLIFY_DATABASE_URL_UNPOOLED")], pg.UsedBy);
        var mongo = project.Datastores[1];
        Assert.Equal((DatastoreKind.Mongo, DataChoice.Keep, null), (mongo.Kind, mongo.Suggested, mongo.Url));
        Assert.Equal([new DatastoreUse(ShopId, "MONGO_URL")], mongo.UsedBy);
        var site = project.Services[0];
        Assert.Equal(["postgres", "postgres", "mongo"], site.Variables.Where(v => v.PointsAt is not null).Select(v => v.PointsAt));
        Assert.Contains(project.Notes, n => n.Text == "The MongoDB database stays where it is: Gitberth doesn't make MongoDB databases yet.");
        Assert.Contains(project.Notes, n => n.Text.StartsWith("The Redis in UPSTASH_REDIS_URL (Upstash, Redis Cloud…) keeps working from here", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_teams_shared_variables_come_as_shared_ones_and_a_token_that_cant_see_them_is_told()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.Equal([
            ("SENTRY_DSN", "https://public@sentry.example.com/1", false, "Every site of the Netlify team had it."),
            ("API_URL", "https://team-api.example.com", false, "The site's own variable of this name wins over it, as on Netlify."),
            ("TEAM_SIGNING_KEY", null, true, NetlifySource.SecretNote + " Every site of the Netlify team had it."),
        ], project.Shared.Select(v => (v.Key, v.Value, v.Unreadable, v.Note)));
        Assert.Contains(new MoveNote(NoteKind.Info, "3 shared variables of the Netlify team's come over as Gitberth's shared variables, for this app to use."), project.Notes);

        var (refused, _, _) = Make(Shop(new FakeHost().On($"{Api}/accounts/acme/env",
            """{"code": 403, "message": "You don't have permission to access this resource"}""", HttpStatusCode.Forbidden)));
        var without = await refused.ReadAsync(Acme, ShopId);
        Assert.Empty(without.Shared);
        Assert.Contains(new MoveNote(NoteKind.Info, "Netlify didn't show the team's shared variables to this token (only the team's Owners see them): if the site used any, add them here."), without.Notes);
    }

    [Fact]
    public async Task The_custom_domain_is_the_main_one_with_its_aliases_and_its_www_twin_and_netlify_dns_is_a_step()
    {
        var (source, _, _) = Make(Shop());

        var site = (await source.ReadAsync(Acme, ShopId)).Services[0];

        Assert.Equal([("example.com", true, null), ("shop.example.org", false, null), ("www.example.com", false, "example.com")],
            site.Domains.Select(d => (d.Hostname, d.Main, d.RedirectTo)));
        Assert.Equal("Netlify sent it to example.com by itself.", site.Domains[2].Note);
        Assert.Contains(new MoveNote(NoteKind.Cant, "*.example.net doesn't come over: a domain here is one name, so add each name it served to the app."), site.Notes);
        Assert.Single(site.Notes, n => n.Text == "shop-acme.netlify.app is Netlify's own address: it stays there.");
        Assert.Contains(new MoveNote(NoteKind.Info, "Netlify showed the site's branch deploys under branches.example.com: it isn't brought over (previews here get addresses of their own)."), site.Notes);
        Assert.Contains(site.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("The domains' DNS is with Netlify (Netlify DNS)", StringComparison.Ordinal));

        Assert.Equal("www.example.com", NetlifySource.Twin("example.com"));
        Assert.Equal("example.com", NetlifySource.Twin("www.example.com"));
        Assert.Null(NetlifySource.Twin("shop.example.com"));
        Assert.Null(NetlifySource.Twin("www.com"));
    }

    [Fact]
    public async Task Functions_forms_split_tests_identity_and_plugins_are_notes()
    {
        var (source, _, _) = Make(Shop());

        var site = (await source.ReadAsync(Acme, ShopId)).Services[0];

        string[] expected =
        [
            "Cant: The Netlify Function contact doesn't run here yet: the site comes over, but what calls /.netlify/functions/ gets nothing.",
            "Cant: The scheduled function nightly-report (0 3 * * *) doesn't run here: Netlify Functions don't run here yet. To keep its job, make a scheduled command of an app that does the same.",
            "Cant: The site's Netlify Edge Functions don't run here: they only run on Netlify.",
            "Info: Netlify ran Next.js through its plugin @netlify/plugin-nextjs: Gitberth runs Next.js itself, so it isn't needed here.",
            "Cant: The build plugin netlify-plugin-image-optim doesn't run here: Gitberth's build runs the build command alone. If the site needs what it did, add it to the build command.",
            "Cant: Netlify Forms (contact and newsletter: 42 submissions) don't come over: here a form's posts need a service of their own. The submissions stay on Netlify: download them from the site's Forms page.",
            "Cant: Netlify's split test checkout (main 50%, new-checkout 50%) doesn't come over: the app here runs its production branch only.",
            "Info: Netlify had 1 build hook: the app gets a deploy hook URL of its own here (its Settings), for whatever called Netlify's.",
            "Cant: Netlify Identity doesn't come over: its users and their logins stay on Netlify, so the site's sign-in (netlify-identity-widget, GoTrue) won't work here.",
        ];
        var notes = site.Notes.Select(n => $"{n.Kind}: {n.Text}").ToList();
        Assert.Equal(expected, notes.Where(expected.Contains));
        Assert.DoesNotContain(notes, n => n.Contains("old-test", StringComparison.Ordinal));
        Assert.DoesNotContain(notes, n => n.Contains("build_hooks/h1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_site_deployed_by_hand_asks_for_its_repo_and_stopped_builds_and_protection_are_notes()
    {
        var (source, _, _) = Make(new FakeHost()
            .On($"{Api}/sites/{DropId}", $$$"""
                {"id": "{{{DropId}}}", "name": "drop-zone", "account_slug": "acme", "custom_domain": null, "domain_aliases": [], "ssl_url": "https://drop-zone.netlify.app",
                 "password": "drop-pw-1", "sso_login": true, "use_lm": true,
                 "build_settings": {"stop_builds": true, "env": {}}, "published_deploy": {"framework": null}}
                """)
            .On($"{Api}/accounts/acme/env?site_id={DropId}", "[]")
            .On($"{Api}/accounts/acme/env", "[]"));

        var project = await source.ReadAsync(Acme, DropId);

        var site = Assert.Single(project.Services);
        Assert.True(site.Code.NeedsRepo);
        Assert.Equal((ServiceRole.Static, false), (site.Role, site.AutoDeploy));
        Assert.Empty(site.Domains);
        var notes = site.Notes.Select(n => $"{n.Kind}: {n.Text}").ToList();
        Assert.Contains("Step: Netlify doesn't know this site's repo (it was deployed by hand: drag and drop, or the command line): give the repo it's built from. Bringing its deployed files over without a repo comes later.", notes);
        Assert.Contains("Info: Builds were stopped on Netlify, so new commits didn't deploy: the app's automatic deploys are off here too.", notes);
        Assert.Contains("Cant: Netlify's password protection doesn't come over: Cloudflare Access can protect the app's domains here.", notes);
        Assert.Contains("Cant: Netlify's team login protection doesn't come over: Cloudflare Access can protect the app's domains here.", notes);
        Assert.Contains(notes, n => n.StartsWith("Cant: Netlify Large Media doesn't come over", StringComparison.Ordinal));
        // No repo: nothing of the repo's (its routing, its base folder) to say.
        Assert.DoesNotContain(new MoveNote(NoteKind.Info, NetlifyFiles.RoutingNote), site.Notes);
        Assert.DoesNotContain(notes, n => n.Contains("base directory", StringComparison.Ordinal));
        Assert.DoesNotContain("drop-pw-1", JsonSerializer.Serialize(project));
        Assert.Empty(project.Datastores);
        Assert.Empty(project.Shared);
    }

    [Fact]
    public void The_repo_is_a_plain_https_url_from_the_build_settings()
    {
        static (string?, bool) Repo(string json) => NetlifySource.Repo(JsonDocument.Parse(json).RootElement.Clone());

        Assert.Equal(("https://github.com/acme/shop", false), Repo("""{"provider": "github", "repo_path": "acme/shop", "repo_url": "https://github.com/acme/shop"}"""));
        Assert.Equal(("https://gitlab.com/acme/web/site", false), Repo("""{"provider": "gitlab", "repo_path": "acme/web/site", "repo_url": "https://gitlab.com/acme/web/site.git"}"""));
        Assert.Equal(("https://bitbucket.org/acme/site", false), Repo("""{"provider": "bitbucket", "repo_path": "acme/site"}"""));
        // A self-managed GitLab: as it is, never guessed onto gitlab.com.
        Assert.Equal(("https://gitlab.acme.dev/web/site", true), Repo("""{"provider": "gitlab", "repo_path": "web/site", "repo_url": "https://gitlab.acme.dev/web/site.git"}"""));
        Assert.Equal((null, false), Repo("""{"provider": "github"}"""));
        Assert.Equal((null, false), Repo("{}"));
    }

    [Fact]
    public async Task A_base_folder_netlifys_api_doesnt_give_is_a_note_and_a_custom_git_server_is_named()
    {
        var (source, _, _) = Make(new FakeHost()
            .On($"{Api}/sites/{DocsId}", $$$"""
                {"id": "{{{DocsId}}}", "name": "docs", "account_slug": "acme", "custom_domain": "www.example.org", "domain_aliases": [],
                 "build_settings": {"provider": "gitlab", "repo_path": "web/docs", "repo_url": "https://gitlab.acme.dev/web/docs", "repo_branch": "trunk", "cmd": "hugo", "dir": "public"},
                 "published_deploy": {"framework": "hugo"}}
                """)
            .On($"{Api}/accounts/acme/env?site_id={DocsId}", """
                [{"key": "HUGO_VERSION", "scopes": ["builds"], "values": [{"value": "0.139.0", "context": "all"}]},
                 {"key": "ALGOLIA_KEY", "scopes": ["builds", "runtime"], "values": [{"value": "public-search-only", "context": "all"}]}]
                """)
            .On($"{Api}/accounts/acme/env", "[]"));

        var project = await source.ReadAsync(Acme, DocsId);

        var site = Assert.Single(project.Services);
        Assert.Equal((ServiceRole.Static, "hugo", "public"), (site.Role, site.Build.Framework, site.Build.OutputDirectory));
        Assert.Equal(new MoveCode("https://gitlab.acme.dev/web/docs", "trunk"), site.Code);
        // A site's variables go to its build: that's where a site of files uses them.
        Assert.All(site.Variables, v => Assert.True(v.BuildTime));
        Assert.Equal([("www.example.org", true, null), ("example.org", false, "www.example.org")], site.Domains.Select(d => (d.Hostname, d.Main, d.RedirectTo)));
        Assert.Contains(new MoveNote(NoteKind.Info, "The repo is on a Git server of its own (https://gitlab.acme.dev/web/docs): Gitberth reaches it as a Git host of its own (Settings › Git hosts)."), site.Notes);
        Assert.Contains(new MoveNote(NoteKind.Info, "Netlify's API doesn't say the site's base directory: if it's built from a folder of the repo (netlify.toml's [build] base, or Base directory in Netlify's build settings), give that folder here."), site.Notes);
    }

    [Fact]
    public void A_secret_database_url_takes_netlifys_database_api_and_without_it_the_database_stays()
    {
        NetlifySource.NetlifyVariable Var(string key, string? value, EnvScope scope = EnvScope.All, bool unreadable = false) => new(key, value, scope, unreadable, false, null);
        var notes = new List<MoveNote>();

        // The variable is secret, Netlify's database API gives the URL (Neon takes only TLS).
        var hidden = NetlifySource.Datastores([Var("NETLIFY_DATABASE_URL", null, unreadable: true)], "site", "postgresql://reader:not-a-real-password@ep-calm-1.eu-central-1.aws.neon.tech/neondb", notes);
        var pg = Assert.Single(hidden);
        Assert.Equal(("postgresql://reader:not-a-real-password@ep-calm-1.eu-central-1.aws.neon.tech/neondb?sslmode=require", DataChoice.Copy), (pg.Url, pg.Suggested));
        Assert.Equal([new DatastoreUse("site", "NETLIFY_DATABASE_URL")], pg.UsedBy);

        // Without it: kept, the owner may type it.
        var kept = Assert.Single(NetlifySource.Datastores([Var("NETLIFY_DATABASE_URL", null, unreadable: true)], "site", null, notes));
        Assert.Equal((null, DataChoice.Keep), (kept.Url, kept.Suggested));
        Assert.Equal("Netlify never shows NETLIFY_DATABASE_URL: type the connection string here to copy the data, or keep the database where it is.", kept.Unreachable);

        // A database no variable names: Netlify DB's own variable.
        var own = Assert.Single(NetlifySource.Datastores([], "site", "postgresql://reader:not-a-real-password@db.example.com/app", notes));
        Assert.Equal([new DatastoreUse("site", "NETLIFY_DATABASE_URL")], own.UsedBy);
        Assert.Equal("postgresql://reader:not-a-real-password@db.example.com/app", own.Url);
        Assert.Contains(notes, n => n.Text.StartsWith("Netlify gave the site its database's address itself", StringComparison.Ordinal));

        // Two databases: Netlify DB's first; a host variable goes with the database on that host; previews' URLs aren't one.
        var two = NetlifySource.Datastores([
            Var("DATABASE_URL", "postgres://app:not-a-real-password@db.example.com:5432/legacy"),
            Var("NETLIFY_DATABASE_URL", PooledUrl),
            Var("DATABASE_URL", "postgres://app:not-a-real-password@preview.example.com/p", EnvScope.Preview),
            Var("PGHOST", "db.example.com", EnvScope.Production),
            Var("PGPASSWORD", null, EnvScope.Production, unreadable: true),
        ], "site", null, []);
        Assert.Equal([("postgres", DirectUrl), ("postgres-2", "postgres://app:not-a-real-password@db.example.com:5432/legacy")], two.Select(d => (d.Key, d.Url)));
        Assert.Equal([("NETLIFY_DATABASE_URL", DatastorePart.Url), ("PGPASSWORD", DatastorePart.Password)], two[0].UsedBy.Select(u => (u.Variable, u.Part)));
        Assert.Equal([("DATABASE_URL", DatastorePart.Url), ("PGHOST", DatastorePart.Host)], two[1].UsedBy.Select(u => (u.Variable, u.Part)));
    }

    // ---- Netlify's refusals; the token is never in a message ----

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, "didn't accept the token")]
    [InlineData(HttpStatusCode.Forbidden, true, "refused the token")]
    [InlineData(HttpStatusCode.BadGateway, false, "had a problem (502)")]
    [InlineData(HttpStatusCode.UnprocessableEntity, false, "refused the request (422")]
    public async Task A_refusal_is_a_message_for_the_owner(HttpStatusCode status, bool tokenProblem, string says)
    {
        var (source, _, _) = Make(new FakeHost().Always(_ => FakeHost.Json($$$"""{"code": {{{(int)status}}}, "message": "Access Denied: bad token {{{Token}}}"}""", status)));

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.TeamsAsync(Acme));

        Assert.Equal(tokenProblem, e.TokenProblem);
        Assert.Contains(says, e.Message);
        Assert.StartsWith("Netlify", e.Message);
        Assert.DoesNotContain(Token, e.ToString());
    }

    [Fact]
    public async Task A_site_thats_gone_says_so()
    {
        var (source, _, _) = Make(new FakeHost());

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.ReadAsync(Acme, "site-gone"));

        Assert.Equal("The site is gone from Netlify: it was deleted, or the token can't see it any more.", e.Message);
        Assert.False(e.TokenProblem);
    }

    [Fact]
    public async Task Too_many_requests_waits_until_netlifys_reset_and_tries_once_more()
    {
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var calls = 0;
        var (source, _, waits) = Make(new FakeHost().On($"{Api}/accounts", _ =>
        {
            if (++calls > 1) return FakeHost.Json("[]");
            var answer = FakeHost.Json("""{"code": 429, "message": "Rate limit exceeded"}""", HttpStatusCode.TooManyRequests);
            answer.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "500");
            answer.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            answer.Headers.TryAddWithoutValidation("X-RateLimit-Reset", now.AddSeconds(3).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            return answer;
        }));
        source.Api.Now = () => now;

        Assert.Empty(await source.TeamsAsync(Acme));
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task The_token_is_in_no_message_note_or_value_of_a_whole_read()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.DoesNotContain(Token, JsonSerializer.Serialize(project));
        Assert.DoesNotContain(Token, Acme.ToString());
    }

    [Fact]
    public void A_link_header_says_when_theres_a_next_page()
    {
        Assert.True(NetlifySource.HasNext("<https://api.netlify.com/api/v1/sites?page=2&per_page=100>; rel=\"next\", <https://api.netlify.com/api/v1/sites?page=9&per_page=100>; rel=\"last\""));
        Assert.True(NetlifySource.HasNext("<https://api.netlify.com/api/v1/sites?page=2>; rel=next"));
        Assert.False(NetlifySource.HasNext("<https://api.netlify.com/api/v1/sites?page=1&per_page=100>; rel=\"prev\", <https://api.netlify.com/api/v1/sites?page=1&per_page=100>; rel=\"first\""));
        Assert.False(NetlifySource.HasNext(""));
    }
}
