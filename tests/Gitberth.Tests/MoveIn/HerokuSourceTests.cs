using System.Net;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Files;
using Gitberth.MoveIn.Hosts;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Move in from Heroku: the token's teams and every page of their apps (Heroku pages by Range and Next-Range); one app read
/// whole (an app per process type of its formation, the release command from the current slug, the config vars on every
/// app, Heroku Postgres copied from its URL with TLS, Key-Value Store as a Redis, MySQL kept, custom domains, notes for
/// Scheduler, the other add-ons, buildpacks, Docker, Private Spaces, pipelines and review apps); Heroku's refusals, a token
/// without read-protected, and the token never in a message. Every answer is canned, in Heroku's own field names.
/// </summary>
public sealed class HerokuSourceTests
{
    private const string Token = "test-token-not-real-heroku";
    private const string AcmeTeam = "5e0f1a2b-3c4d-4e5f-8a9b-0c1d2e3f4a01";
    private const string LabTeam = "5e0f1a2b-3c4d-4e5f-8a9b-0c1d2e3f4a02";
    private const string ShopId = "7d2c9e10-1b2a-4c3d-9e8f-0000000a0001";
    private const string Pg = "9a8b7c6d-0000-4000-8000-0000000c0001";
    private const string Redis = "9a8b7c6d-0000-4000-8000-0000000c0002";
    private const string Trail = "9a8b7c6d-0000-4000-8000-0000000c0003";
    private const string Jaws = "9a8b7c6d-0000-4000-8000-0000000c0004";
    private const string Clock = "9a8b7c6d-0000-4000-8000-0000000c0005";
    private static readonly HostAccess Acme = new(HostKind.Heroku, Token, AcmeTeam);

    private static (HerokuSource Source, FakeHost Host, List<TimeSpan> Waits) Make(FakeHost? host = null)
    {
        host ??= new FakeHost();
        var source = new HerokuSource(host.Client(HerokuSource.ApiBase));
        var waits = new List<TimeSpan>();
        source.Api.Wait = (time, _) =>
        {
            waits.Add(time);
            return Task.CompletedTask;
        };
        return (source, host, waits);
    }

    /// <summary>A list answered by the Range asked: each page's items, and the Next-Range Heroku gives (null on the last page).</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> Pages(params (string Range, string Json, string? Next)[] pages) => request =>
    {
        var range = request.Headers.TryGetValues("Range", out var values) ? string.Join(", ", values) : "";
        var page = pages.FirstOrDefault(p => p.Range == range);
        if (page.Json is null) return FakeHost.Json("""{"id":"requested_range_not_satisfiable","message":"Invalid Range header."}""", HttpStatusCode.RequestedRangeNotSatisfiable);
        var answer = FakeHost.Json(page.Json, page.Next is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent);
        if (page.Next is not null) answer.Headers.TryAddWithoutValidation("Next-Range", page.Next);
        return answer;
    };

    // ---- what the page shows of the host ----

    [Fact]
    public void It_says_where_to_make_a_token_and_that_it_needs_the_read_protected_scope()
    {
        var (source, _, _) = Make();
        Assert.Equal(HostKind.Heroku, source.Host);
        Assert.Equal("Heroku", source.Name);
        Assert.Equal("https://dashboard.heroku.com/account/applications", source.TokenPage);
        Assert.Contains("read-protected", source.TokenHelp);
        Assert.Contains("heroku auth:token", source.TokenHelp);
    }

    [Fact]
    public void It_is_registered_as_a_typed_client_with_herokus_api_and_gitberths_user_agent()
    {
        var services = new ServiceCollection();
        MoveSources.AddMoveSource<HerokuSource>(services, HerokuSource.ApiBase);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<HerokuSource>(Assert.Single(provider.GetServices<IMoveSource>()));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(HerokuSource));
        Assert.Equal(new Uri("https://api.heroku.com/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal($"Gitberth/{AppVersion.Number}", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Fact]
    public async Task Every_request_asks_for_version_3_with_the_token_as_bearer()
    {
        string? accept = null, scheme = null;
        var (source, host, _) = Make(new FakeHost().On("/teams", request =>
        {
            accept = request.Headers.Accept.ToString();
            scheme = request.Headers.Authorization?.Scheme;
            return FakeHost.Json("[]");
        }));

        Assert.Empty(await source.TeamsAsync(Acme));

        Assert.Equal("application/vnd.heroku+json; version=3", accept);
        Assert.Equal("Bearer", scheme);
        Assert.Equal([Token], host.Tokens);
    }

    // ---- teams ----

    [Fact]
    public async Task Teams_are_every_page_of_them_after_the_tokens_own_account()
    {
        var (source, host, _) = Make(new FakeHost()
            .On("/teams", Pages(
                ("id ..; max=1000", $$$"""[{"id":"{{{LabTeam}}}","name":"lab","role":"member","type":"team","default":false,"membership_limit":25,"created_at":"2024-01-01T00:00:00Z","updated_at":"2024-01-01T00:00:00Z"}]""",
                    $"id ]{LabTeam}..; max=1000"),
                ($"id ]{LabTeam}..; max=1000", $$$"""[{"id":"{{{AcmeTeam}}}","name":"acme","role":"admin","type":"enterprise","default":true,"created_at":"2024-01-01T00:00:00Z","updated_at":"2024-01-01T00:00:00Z"}]""", null)))
            .On("/account", """{"id":"0f0e0d0c-0000-4000-8000-000000000001","email":"pat@example.com","name":"Pat","verified":true,"two_factor_authentication":true}"""));

        var teams = await source.TeamsAsync(new HostAccess(HostKind.Heroku, Token));

        Assert.Equal([new HostTeam("", "Pat (your own account)"), new HostTeam(AcmeTeam, "acme"), new HostTeam(LabTeam, "lab")], teams);
        Assert.Equal(["GET /teams", "GET /teams", "GET /account"], host.Asked);
    }

    [Fact]
    public async Task An_account_the_token_cant_name_is_still_listed_and_a_token_with_no_team_has_nothing_to_pick()
    {
        var (source, _, _) = Make(new FakeHost()
            .On("/teams", $$$"""[{"id":"{{{AcmeTeam}}}","name":"acme"}]""")
            .On("/account", """{"id":"forbidden","message":"This OAuth authorization doesn't allow access to account information."}""", HttpStatusCode.Forbidden));
        Assert.Equal([new HostTeam("", "Your account (your own account)"), new HostTeam(AcmeTeam, "acme")], await source.TeamsAsync(Acme));

        var (alone, _, _) = Make(new FakeHost().On("/teams", "[]"));
        Assert.Empty(await alone.TeamsAsync(Acme));
    }

    // ---- apps ----

    [Fact]
    public async Task Apps_are_every_page_of_the_team_by_name_with_what_they_run_and_when_they_were_released()
    {
        var (source, host, _) = Make(new FakeHost()
            .On($"/teams/{AcmeTeam}/apps", Pages(
                ("id ..; max=1000", $$$"""
                    [{"id":"{{{ShopId}}}","name":"shop","buildpack_provided_description":"Ruby/Rack","stack":{"id":"s1","name":"heroku-24"},"region":{"id":"r1","name":"us"},
                      "released_at":"2026-12-01T10:00:00Z","updated_at":"2026-12-02T10:00:00Z","git_url":"https://git.heroku.com/shop.git","team":{"id":"{{{AcmeTeam}}}","name":"acme"}},
                     {"id":"7d2c9e10-1b2a-4c3d-9e8f-0000000a0002","name":"Api-Gateway","buildpack_provided_description":null,"stack":{"id":"s2","name":"container"},
                      "released_at":null,"updated_at":"2026-11-30T09:00:00Z"}]
                    """, "id ]7d2c9e10-1b2a-4c3d-9e8f-0000000a0002..; max=1000"),
                ("id ]7d2c9e10-1b2a-4c3d-9e8f-0000000a0002..; max=1000", """[{"id":"7d2c9e10-1b2a-4c3d-9e8f-0000000a0003","name":"blog","stack":{"name":"heroku-22"}}]""", null))));

        var apps = await source.ProjectsAsync(Acme);

        Assert.Equal(
        [
            new RemoteProject("7d2c9e10-1b2a-4c3d-9e8f-0000000a0002", "Api-Gateway", null, "Docker", new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc)),
            new RemoteProject("7d2c9e10-1b2a-4c3d-9e8f-0000000a0003", "blog", null, null, null),
            new RemoteProject(ShopId, "shop", null, "Ruby/Rack", new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)),
        ], apps);
        Assert.Equal(2, host.Asked.Count);
    }

    [Fact]
    public async Task The_tokens_own_apps_are_the_ones_it_owns_or_collaborates_on()
    {
        var (source, host, _) = Make(new FakeHost().On("/users/~/apps", """[{"id":"7d2c9e10-1b2a-4c3d-9e8f-0000000a0009","name":"mine"}]"""));

        Assert.Equal(["mine"], (await source.ProjectsAsync(new HostAccess(HostKind.Heroku, Token, ""))).Select(a => a.Name));
        Assert.Equal(["mine"], (await source.ProjectsAsync(new HostAccess(HostKind.Heroku, Token))).Select(a => a.Name));
        Assert.All(host.Asked, a => Assert.Equal("GET /users/~/apps", a));
    }

    // ---- one app, read whole ----

    private const string ShopApp = $$$"""
        {"id":"{{{ShopId}}}","name":"shop","acm":true,"build_stack":{"id":"s1","name":"heroku-24"},"buildpack_provided_description":"Ruby/Rack",
         "created_at":"2025-01-01T00:00:00Z","generation":{"id":"g1","name":"cedar"},"git_url":"https://git.heroku.com/shop.git","internal_routing":false,
         "maintenance":false,"owner":{"id":"0f0e0d0c-0000-4000-8000-000000000001","email":"pat@example.com"},"region":{"id":"r1","name":"us"},
         "released_at":"2026-12-01T10:00:00Z","space":null,"stack":{"id":"s1","name":"heroku-24"},"team":{"id":"{{{AcmeTeam}}}","name":"acme"},
         "updated_at":"2026-12-02T10:00:00Z","web_url":"https://shop-1a2b3c4d5e6f.herokuapp.com/"}
        """;

    private const string ShopFormation = $$$"""
        [{"app":{"name":"shop","id":"{{{ShopId}}}"},"command":"bundle exec puma -C config/puma.rb","created_at":"2025-01-01T00:00:00Z","id":"f0000000-0000-4000-8000-000000000001",
          "quantity":1,"size":"Standard-1X","type":"web","updated_at":"2026-12-01T10:00:00Z","dyno_size":{"id":"d1","name":"Standard-1X"}},
         {"app":{"name":"shop","id":"{{{ShopId}}}"},"command":"bin/rails console","created_at":"2025-01-01T00:00:00Z","id":"f0000000-0000-4000-8000-000000000003",
          "quantity":0,"size":"Basic","type":"console","updated_at":"2025-01-01T00:00:00Z","dyno_size":{"id":"d3","name":"Basic"}},
         {"app":{"name":"shop","id":"{{{ShopId}}}"},"command":"bundle exec sidekiq -C config/sidekiq.yml","created_at":"2025-01-01T00:00:00Z","id":"f0000000-0000-4000-8000-000000000002",
          "quantity":2,"size":"Standard-2X","type":"worker","updated_at":"2026-12-01T10:00:00Z","dyno_size":{"id":"d2","name":"Standard-2X"}}]
        """;

    private const string ShopConfig = """
        {"DATABASE_URL":"postgres://u1a2b3c4:not-a-real-password@ec2-1-2-3-4.compute-1.amazonaws.com:5432/d5e6f7a8b9",
         "DATABASE_CONNECTION_POOL_URL":"postgres://u1a2b3c4:not-a-real-password@ec2-1-2-3-4.compute-1.amazonaws.com:5433/d5e6f7a8b9",
         "REDIS_URL":"rediss://:not-a-real-password@ec2-5-6-7-8.compute-1.amazonaws.com:6380",
         "JAWSDB_URL":"mysql://app:not-a-real-password@abc.cbetxkdyhwsb.us-east-1.rds.amazonaws.com:3306/shopdb",
         "PAPERTRAIL_API_TOKEN":"not-a-real-papertrail-token",
         "RAILS_ENV":"production","LANG":"en_US.UTF-8","RAILS_SERVE_STATIC_FILES":"enabled","SECRET_KEY_BASE":"not-a-real-secret-key-base",
         "SHOP_NAME":"Shop"}
        """;

    private const string ShopAddOns = $$$"""
        [{"id":"{{{Pg}}}","name":"postgresql-curved-12345","addon_service":{"id":"a1","name":"heroku-postgresql"},"plan":{"id":"p1","name":"heroku-postgresql:essential-0"},
          "app":{"id":"{{{ShopId}}}","name":"shop"},"config_vars":["DATABASE_URL"],"state":"provisioned","web_url":"https://data.heroku.com/datastores/1"},
         {"id":"{{{Redis}}}","name":"redis-shaped-67890","addon_service":{"id":"a2","name":"heroku-redis"},"plan":{"id":"p2","name":"heroku-redis:mini"},
          "app":{"id":"{{{ShopId}}}","name":"shop"},"config_vars":["REDIS_URL"],"state":"provisioned"},
         {"id":"{{{Trail}}}","name":"papertrail-acute-11111","addon_service":{"id":"a3","name":"papertrail"},"plan":{"id":"p3","name":"papertrail:choklad"},
          "app":{"id":"{{{ShopId}}}","name":"shop"},"config_vars":["PAPERTRAIL_API_TOKEN"],"state":"provisioned"},
         {"id":"{{{Jaws}}}","name":"jawsdb-rigid-22222","addon_service":{"id":"a4","name":"jawsdb"},"plan":{"id":"p4","name":"jawsdb:kitefin"},
          "app":{"id":"{{{ShopId}}}","name":"shop"},"config_vars":["JAWSDB_URL"],"state":"provisioned"},
         {"id":"{{{Clock}}}","name":"scheduler-cubic-33333","addon_service":{"id":"a5","name":"scheduler"},"plan":{"id":"p5","name":"scheduler:standard"},
          "app":{"id":"{{{ShopId}}}","name":"shop"},"config_vars":[],"state":"provisioned"},
         {"id":"9a8b7c6d-0000-4000-8000-0000000c0006","name":"mailgun-gone-44444","addon_service":{"id":"a6","name":"mailgun"},"plan":{"id":"p6","name":"mailgun:starter"},
          "app":{"id":"{{{ShopId}}}","name":"shop"},"config_vars":[],"state":"deprovisioned"}]
        """;

    private const string ShopAttachments = $$$"""
        [{"id":"e1","name":"DATABASE","namespace":null,"addon":{"id":"{{{Pg}}}","name":"postgresql-curved-12345","app":{"id":"{{{ShopId}}}","name":"shop"}},"app":{"id":"{{{ShopId}}}","name":"shop"}},
         {"id":"e2","name":"DATABASE_CONNECTION_POOL","namespace":"connection-pooling:default","addon":{"id":"{{{Pg}}}","name":"postgresql-curved-12345","app":{"id":"{{{ShopId}}}","name":"shop"}},"app":{"id":"{{{ShopId}}}","name":"shop"}},
         {"id":"e3","name":"REDIS","namespace":null,"addon":{"id":"{{{Redis}}}","name":"redis-shaped-67890","app":{"id":"{{{ShopId}}}","name":"shop"}},"app":{"id":"{{{ShopId}}}","name":"shop"}},
         {"id":"e4","name":"PAPERTRAIL","namespace":null,"addon":{"id":"{{{Trail}}}","name":"papertrail-acute-11111","app":{"id":"{{{ShopId}}}","name":"shop"}},"app":{"id":"{{{ShopId}}}","name":"shop"}},
         {"id":"e5","name":"JAWSDB","namespace":null,"addon":{"id":"{{{Jaws}}}","name":"jawsdb-rigid-22222","app":{"id":"{{{ShopId}}}","name":"shop"}},"app":{"id":"{{{ShopId}}}","name":"shop"}},
         {"id":"e6","name":"SCHEDULER","namespace":null,"addon":{"id":"{{{Clock}}}","name":"scheduler-cubic-33333","app":{"id":"{{{ShopId}}}","name":"shop"}},"app":{"id":"{{{ShopId}}}","name":"shop"}}]
        """;

    private const string ShopDomains = $$$"""
        [{"id":"h1","hostname":"shop-1a2b3c4d5e6f.herokuapp.com","kind":"heroku","cname":null,"status":"none","acm_status":null,"created_at":"2025-01-01T00:00:00Z",
          "app":{"id":"{{{ShopId}}}","name":"shop"}},
         {"id":"h2","hostname":"example.com","kind":"custom","cname":"cubic-sea-12345.herokudns.com","status":"succeeded","acm_status":"cert issued","created_at":"2025-02-01T00:00:00Z"},
         {"id":"h3","hostname":"www.example.com","kind":"custom","cname":"cubic-sea-67890.herokudns.com","status":"succeeded","acm_status":"cert issued","created_at":"2025-01-15T00:00:00Z"},
         {"id":"h4","hostname":"*.example.org","kind":"custom","cname":"wild-sea-1.herokudns.com","status":"succeeded","acm_status":null,"created_at":"2025-03-01T00:00:00Z"}]
        """;

    private static FakeHost Shop(HttpStatusCode configVars = HttpStatusCode.OK) => new FakeHost()
        .On($"/apps/{ShopId}", ShopApp)
        .On($"/apps/{ShopId}/formation", ShopFormation)
        .On($"/apps/{ShopId}/config-vars", configVars == HttpStatusCode.OK ? ShopConfig
            : """{"id":"forbidden","message":"This OAuth authorization doesn't allow access to config vars."}""", configVars)
        .On($"/apps/{ShopId}/domains", ShopDomains)
        .On($"/apps/{ShopId}/addons", ShopAddOns)
        .On($"/apps/{ShopId}/addon-attachments", ShopAttachments)
        .On($"/apps/{ShopId}/buildpack-installations", """
            [{"ordinal":0,"buildpack":{"url":"heroku-community/apt","name":"heroku-community/apt"}},
             {"ordinal":1,"buildpack":{"url":"heroku/nodejs","name":"heroku/nodejs"}},
             {"ordinal":2,"buildpack":{"url":"https://github.com/heroku/heroku-buildpack-ruby","name":"https://github.com/heroku/heroku-buildpack-ruby"}}]
            """)
        .On($"/apps/{ShopId}/releases", Pages(("version ..; order=desc, max=10", $$$"""
            [{"id":"r42","version":42,"current":true,"status":"succeeded","description":"Deploy 60883d9","slug":{"id":"5100000-0000-4000-8000-000000000042"},
              "app":{"id":"{{{ShopId}}}","name":"shop"},"addon_plan_names":["heroku-postgresql:essential-0"]},
             {"id":"r41","version":41,"current":false,"status":"succeeded","description":"Set SHOP_NAME config vars","slug":{"id":"5100000-0000-4000-8000-000000000041"}}]
            """, null)))
        .On($"/apps/{ShopId}/slugs/5100000-0000-4000-8000-000000000042", """
            {"id":"5100000-0000-4000-8000-000000000042","buildpack_provided_description":"Ruby/Rack","checksum":"SHA256:0000",
             "commit":"60883d9e8947a57e04dc9124f25df004866a2051","commit_description":"Checkout shows the total",
             "process_types":{"web":"bundle exec puma -C config/puma.rb","worker":"bundle exec sidekiq -C config/sidekiq.yml","console":"bin/rails console",
                              "rake":"bundle exec rake","release":"bin/rails db:migrate"},
             "size":52428800,"stack":{"id":"s1","name":"heroku-24"},"blob":{"method":"get","url":"https://slugs.example.com/not-a-real-blob"}}
            """)
        .On($"/apps/{ShopId}/pipeline-couplings", $$$"""
            {"id":"c1","stage":"production","app":{"id":"{{{ShopId}}}"},"pipeline":{"id":"8e000000-0000-4000-8000-000000000001","name":"shop-pipeline"},"created_at":"2025-01-01T00:00:00Z"}
            """)
        .On("/pipelines/8e000000-0000-4000-8000-000000000001/review-app-config", """
            {"pipeline_id":"8e000000-0000-4000-8000-000000000001","automatic_review_apps":true,"destroy_stale_apps":true,"stale_days":5,"wait_for_ci":false,
             "repo":{"id":"7a000000-0000-4000-8000-000000000001"},"base_name":"shop"}
            """);

    [Fact]
    public async Task An_app_comes_over_as_an_app_per_process_type_each_running_its_procfile_line()
    {
        var (source, host, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.Equal(HostKind.Heroku, project.Host);
        Assert.Equal((ShopId, "shop"), (project.Id, project.Name));
        Assert.Equal(["web", "console", "worker"], project.Services.Select(s => s.Key));
        var (web, console, worker) = (project.Services[0], project.Services[1], project.Services[2]);
        Assert.Equal(("shop", ServiceRole.Web, "web", 1, "us"), (web.Name, web.Role, web.Build.Process, web.Instances, web.Region));
        Assert.Equal(("shop-worker", ServiceRole.Worker, "worker", 2), (worker.Name, worker.Role, worker.Build.Process, worker.Instances));
        Assert.Null(web.Build.StartCommand);
        // The release phase's command, from the current release's slug, runs before each new version of the web app.
        Assert.Equal("bin/rails db:migrate", web.ReleaseCommand);
        Assert.Null(worker.ReleaseCommand);
        // A process type Heroku ran no dynos of is left out unless ticked; one it never listed (rake) isn't there at all.
        Assert.False(console.Include);
        Assert.True(web.Include && worker.Include);
        Assert.Contains(console.Notes, n => n.Text.StartsWith("Heroku ran no dynos of it (0)"));
        Assert.Contains(worker.Notes, n => n.Kind == NoteKind.Info && n.Text == "Heroku ran 2 Standard-2X dynos: it runs once here.");
        Assert.Contains(web.Notes, n => n.Text == "Heroku ran 1 Standard-1X dyno.");
        Assert.Contains(web.Notes, n => n.Text.StartsWith("Heroku started it with `bundle exec puma -C config/puma.rb`. Here the Procfile's web line starts it"));
        Assert.All(host.Tokens, t => Assert.Equal(Token, t));
        Assert.All(host.Asked, a => Assert.StartsWith("GET ", a));
    }

    [Fact]
    public async Task Heroku_never_says_the_repo_so_every_app_asks_for_it_with_the_commit_heroku_runs()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.All(project.Services, s => Assert.True(s.Code.NeedsRepo));
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Info && n.Text ==
            "Heroku's API doesn't say which repo the code is in: give each app the repo it's pushed from (GitHub, GitLab or Bitbucket); Heroku runs its " +
            "commit 60883d9. Copying the code from Heroku's own Git (https://git.heroku.com/shop.git) comes later.");
    }

    [Fact]
    public async Task Config_vars_come_over_whole_on_every_app_the_add_ons_ones_secret()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        foreach (var app in project.Services)
        {
            Assert.Equal(10, app.Variables.Count);
            Assert.All(app.Variables, v => Assert.Equal(EnvScope.All, v.Scope));
            Assert.All(app.Variables, v => Assert.False(v.Unreadable));
            MoveVariable Var(string key) => Assert.Single(app.Variables, v => v.Key == key);
            Assert.Equal(("production", false), (Var("RAILS_ENV").Value, Var("RAILS_ENV").Secret));
            Assert.Equal(("Shop", false), (Var("SHOP_NAME").Value, Var("SHOP_NAME").Secret));
            Assert.True(Var("SECRET_KEY_BASE").Secret);
            // An add-on's config vars are its credentials, whatever they're called.
            Assert.True(Var("PAPERTRAIL_API_TOKEN").Secret);
            Assert.True(Var("REDIS_URL").Secret && Var("DATABASE_URL").Secret);
        }
    }

    [Fact]
    public async Task Heroku_postgres_is_copied_from_its_url_with_tls_and_key_value_store_is_a_redis()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.Equal(["postgresql-curved-12345", "redis-shaped-67890", "mysql"], project.Datastores.Select(d => d.Key));
        var pg = project.Datastores[0];
        Assert.Equal((DatastoreKind.Postgres, "postgresql-curved-12345", DataChoice.Copy), (pg.Kind, pg.Name, pg.Suggested));
        Assert.Equal("postgres://u1a2b3c4:not-a-real-password@ec2-1-2-3-4.compute-1.amazonaws.com:5432/d5e6f7a8b9?sslmode=require", pg.Url);
        Assert.Null(pg.Unreachable);
        // Every app uses it, through the default credential's URL and the connection pooler's.
        Assert.Equal(
            ["web DATABASE_URL", "web DATABASE_CONNECTION_POOL_URL", "console DATABASE_URL", "console DATABASE_CONNECTION_POOL_URL", "worker DATABASE_URL", "worker DATABASE_CONNECTION_POOL_URL"],
            pg.UsedBy.Select(u => $"{u.ServiceKey} {u.Variable}"));
        Assert.All(pg.UsedBy, u => Assert.Equal(DatastorePart.Url, u.Part));

        var redis = project.Datastores[1];
        Assert.Equal((DatastoreKind.Redis, DataChoice.Copy), (redis.Kind, redis.Suggested));
        Assert.Equal("rediss://:not-a-real-password@ec2-5-6-7-8.compute-1.amazonaws.com:6380", redis.Url);
        Assert.Equal(["REDIS_URL"], redis.UsedBy.Select(u => u.Variable).Distinct());

        var mysql = project.Datastores[2];
        Assert.Equal((DatastoreKind.MySql, DataChoice.Keep), (mysql.Kind, mysql.Suggested));
        Assert.StartsWith("Gitberth doesn't make MySQL databases yet", mysql.Unreachable);

        foreach (var app in project.Services)
        {
            Assert.Equal("postgresql-curved-12345", Assert.Single(app.Variables, v => v.Key == "DATABASE_URL").PointsAt);
            Assert.Equal("postgresql-curved-12345", Assert.Single(app.Variables, v => v.Key == "DATABASE_CONNECTION_POOL_URL").PointsAt);
            Assert.Equal("redis-shaped-67890", Assert.Single(app.Variables, v => v.Key == "REDIS_URL").PointsAt);
            Assert.Equal("mysql", Assert.Single(app.Variables, v => v.Key == "JAWSDB_URL").PointsAt);
            Assert.Null(Assert.Single(app.Variables, v => v.Key == "PAPERTRAIL_API_TOKEN").PointsAt);
        }
    }

    [Fact]
    public async Task Scheduler_is_a_step_and_other_add_ons_stay_with_the_heroku_app()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("Heroku Scheduler's jobs aren't in Heroku's API or the repo"));
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Cant && n.Text ==
            "The add-on papertrail:choklad doesn't come over: it belongs to the Heroku app and goes when that app is deleted. Its config vars " +
            "(PAPERTRAIL_API_TOKEN) come over as they are, so it keeps working until then: to keep it for good, sign up with its provider and change them here.");
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("The add-on jawsdb:kitefin doesn't come over"));
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Info && n.Text == "The MySQL database stays where it is: Gitberth doesn't make MySQL databases yet.");
        // One that's being removed isn't there any more.
        Assert.DoesNotContain(project.Notes, n => n.Text.Contains("mailgun"));
    }

    [Fact]
    public async Task Custom_domains_go_on_the_web_app_the_oldest_the_main_one()
    {
        var (source, _, _) = Make(Shop());

        var web = (await source.ReadAsync(Acme, ShopId)).Services[0];

        Assert.Equal(["www.example.com", "example.com"], web.Domains.Select(d => d.Hostname));
        Assert.True(web.Domains[0].Main);
        Assert.False(web.Domains[1].Main);
        Assert.All(web.Domains, d => Assert.Null(d.RedirectTo));
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Info && n.Text == "shop-1a2b3c4d5e6f.herokuapp.com is Heroku's own address: it stays there.");
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("*.example.org doesn't come over: a domain here is one name"));
    }

    [Fact]
    public async Task Buildpacks_pipelines_and_review_apps_are_notes()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Info && n.Text ==
            "Heroku built it with heroku/nodejs and https://github.com/heroku/heroku-buildpack-ruby: Gitberth finds the language itself, so they aren't needed here.");
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("The buildpack heroku-community/apt added what Gitberth's build doesn't"));
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("On Heroku it's the production app of the pipeline shop-pipeline"));
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("The pipeline made review apps of pull requests"));
        Assert.DoesNotContain(project.Notes, n => n.Text == HerokuFiles.DockerNote);
    }

    // ---- other kinds of app ----

    private static FakeHost Minimal(string app, string formation = "[]", string config = "{}", string addons = "[]", string? attachments = "[]", string domains = "[]") =>
        new FakeHost()
            .On("/apps/app-x", app)
            .On("/apps/app-x/formation", formation)
            .On("/apps/app-x/config-vars", config)
            .On("/apps/app-x/domains", domains)
            .On("/apps/app-x/addons", addons)
            .On("/apps/app-x/addon-attachments", attachments ?? """{"id":"forbidden","message":"Not allowed"}""", attachments is null ? HttpStatusCode.Forbidden : HttpStatusCode.OK);

    [Fact]
    public async Task A_private_space_postgres_cant_be_copied_from_here_and_an_internal_web_app_is_private()
    {
        var (source, _, _) = Make(Minimal(
            """{"id":"app-x","name":"vault","internal_routing":true,"region":{"name":"virginia"},"space":{"id":"sp1","name":"secure-space","shield":true},"stack":{"name":"heroku-24"}}""",
            formation: """[{"type":"web","command":"node server.js","quantity":3,"size":"Shield-M","dyno_size":{"name":"Shield-M"}}]""",
            config: """{"DATABASE_URL":"postgres://u:not-a-real-password@ec2-9-9-9-9.compute-1.amazonaws.com:5432/dvault"}""",
            addons: """[{"id":"pg-x","name":"postgresql-shielded-555","addon_service":{"name":"heroku-postgresql"},"plan":{"name":"heroku-postgresql:shield-0"},"app":{"id":"app-x","name":"vault"},"config_vars":["DATABASE_URL"],"state":"provisioned"}]""",
            attachments: """[{"name":"DATABASE","namespace":null,"addon":{"id":"pg-x","name":"postgresql-shielded-555","app":{"id":"app-x","name":"vault"}}}]"""));

        var project = await source.ReadAsync(Acme, "app-x");

        var web = Assert.Single(project.Services);
        Assert.Equal((ServiceRole.Private, "virginia", 3), (web.Role, web.Region, web.Instances));
        var db = Assert.Single(project.Datastores);
        Assert.Null(db.Url);
        Assert.Equal(DataChoice.Keep, db.Suggested);
        Assert.StartsWith("Heroku Postgres on the shield-0 plan takes connections only from inside its Private Space", db.Unreachable);
        Assert.Equal("postgresql-shielded-555", Assert.Single(web.Variables).PointsAt);
        Assert.Contains(project.Notes, n => n.Text.StartsWith("Heroku ran it in the Private Space secure-space (Shield)"));
    }

    [Fact]
    public async Task A_database_shared_from_another_app_is_found_by_its_attachment_and_a_postgres_outside_heroku_is_copied_too()
    {
        var (source, _, _) = Make(Minimal(
            """{"id":"app-x","name":"reports","stack":{"name":"heroku-24"}}""",
            formation: """[{"type":"worker","command":"python report.py","quantity":1,"size":"Basic"}]""",
            config: """
                {"SHARED_DATABASE_URL":"postgres://u:not-a-real-password@ec2-3-3-3-3.compute-1.amazonaws.com:5432/dshop",
                 "DATABASE_URL":"postgresql://app:not-a-real-password@db.example.net:5432/reports?sslmode=verify-full",
                 "ANALYTICS_URL":"postgresql://app:not-a-real-password@db.example.net:5432/reports?sslmode=verify-full"}
                """,
            addons: $$$"""[{"id":"{{{Pg}}}","name":"postgresql-curved-12345","addon_service":{"name":"heroku-postgresql"},"plan":{"name":"heroku-postgresql:standard-0"},"app":{"id":"{{{ShopId}}}","name":"shop"},"config_vars":["DATABASE_URL"],"state":"provisioned"}]""",
            attachments: $$$"""[{"name":"SHARED_DATABASE","namespace":null,"addon":{"id":"{{{Pg}}}","name":"postgresql-curved-12345","app":{"id":"{{{ShopId}}}","name":"shop"}},"app":{"id":"app-x","name":"reports"}}]"""));

        var project = await source.ReadAsync(Acme, "app-x");

        // No web process: the one worker, and the app's domains (none) nowhere.
        var worker = Assert.Single(project.Services);
        Assert.Equal(("reports-worker", ServiceRole.Worker), (worker.Name, worker.Role));
        Assert.Equal(["postgresql-curved-12345", "postgres-database-url"], project.Datastores.Select(d => d.Key));
        Assert.Equal([new DatastoreUse("worker", "SHARED_DATABASE_URL")], project.Datastores[0].UsedBy);
        Assert.Contains(project.Notes, n => n.Text.StartsWith("The database postgresql-curved-12345 belongs to the Heroku app shop, which shares it with this one"));
        // The same outside database under two names is one, copied from its URL as it is.
        var outside = project.Datastores[1];
        Assert.Equal(("reports", DataChoice.Copy), (outside.Name, outside.Suggested));
        Assert.Equal("postgresql://app:not-a-real-password@db.example.net:5432/reports?sslmode=verify-full", outside.Url);
        Assert.Equal(["DATABASE_URL", "ANALYTICS_URL"], outside.UsedBy.Select(u => u.Variable));
    }

    [Fact]
    public async Task Without_the_attachments_an_add_ons_own_list_says_its_config_vars()
    {
        var (source, _, _) = Make(Minimal(
            """{"id":"app-x","name":"cache","stack":{"name":"heroku-24"}}""",
            formation: """[{"type":"web","command":"npm start","quantity":1,"size":"Eco"}]""",
            config: """{"REDIS_URL":"rediss://:not-a-real-password@ec2-4-4-4-4.compute-1.amazonaws.com:7070","REDIS_TLS_URL":"rediss://:not-a-real-password@ec2-4-4-4-4.compute-1.amazonaws.com:7070"}""",
            addons: """[{"id":"kv-x","name":"redis-round-777","addon_service":{"name":"heroku-redis"},"plan":{"name":"heroku-redis:premium-0"},"app":{"id":"app-x","name":"cache"},"config_vars":["REDIS_URL","REDIS_TLS_URL"],"state":"provisioned"}]""",
            attachments: null));

        var project = await source.ReadAsync(Acme, "app-x");

        var redis = Assert.Single(project.Datastores);
        Assert.Equal(["REDIS_URL", "REDIS_TLS_URL"], redis.UsedBy.Select(u => u.Variable));
        Assert.All(project.Services[0].Variables, v => Assert.Equal("redis-round-777", v.PointsAt));

        // An add-on whose URL isn't among the config vars (yet) can't be copied: typed on the review, or kept.
        var (unseen, _, _) = Make(Minimal(
            """{"id":"app-x","name":"cache","stack":{"name":"heroku-24"}}""",
            formation: """[{"type":"web","command":"npm start","quantity":1,"size":"Eco"}]""",
            addons: """[{"id":"pg-y","name":"postgresql-new-888","addon_service":{"name":"heroku-postgresql"},"plan":{"name":"heroku-postgresql:essential-1"},"app":{"id":"app-x","name":"cache"},"config_vars":["HEROKU_POSTGRESQL_RED_URL"],"state":"provisioning"}]""",
            attachments: null));
        var db = Assert.Single((await unseen.ReadAsync(Acme, "app-x")).Datastores);
        Assert.Equal((null, DataChoice.Keep), (db.Url, db.Suggested));
        Assert.Equal("Heroku didn't give postgresql-new-888's URL (Heroku Postgres) in the config vars: type it here to copy the data, or keep it where it is.", db.Unreachable);
        Assert.Empty(db.UsedBy);
    }

    [Fact]
    public async Task An_apps_own_list_starts_at_herokus_default_page_and_follows_next_range()
    {
        var (source, _, _) = Make(new FakeHost()
            .On("/apps/app-x", """{"id":"app-x","name":"many","stack":{"name":"heroku-24"}}""")
            .On("/apps/app-x/formation", """[{"type":"web","command":"npm start","quantity":1,"size":"Basic"}]""")
            .On("/apps/app-x/config-vars", "{}")
            .On("/apps/app-x/domains", Pages(
                ("", """[{"id":"h1","hostname":"a.example.com","kind":"custom","created_at":"2025-01-01T00:00:00Z"}]""", "id ]h1..; max=200"),
                ("id ]h1..; max=200", """[{"id":"h2","hostname":"B.example.com","kind":"custom","created_at":"2025-01-02T00:00:00Z"}]""", null))));

        var web = Assert.Single((await source.ReadAsync(Acme, "app-x")).Services);

        Assert.Equal(["a.example.com", "b.example.com"], web.Domains.Select(d => d.Hostname));
    }

    [Fact]
    public async Task A_docker_app_never_deployed_comes_over_as_one_web_app_with_the_formations_release_line()
    {
        var (source, _, _) = Make(Minimal(
            """{"id":"app-x","name":"fresh","stack":{"name":"container"},"git_url":"https://git.heroku.com/fresh.git"}""")
            .On("/apps/app-x/releases", "[]"));

        var project = await source.ReadAsync(Acme, "app-x");

        var web = Assert.Single(project.Services);
        Assert.Equal(("web", "fresh", ServiceRole.Web), (web.Key, web.Name, web.Role));
        Assert.Null(web.Build.Process);
        Assert.Contains(project.Notes, n => n.Text.StartsWith("Heroku lists no processes for the app (it may never have been deployed)"));
        Assert.Contains(project.Notes, n => n.Text.StartsWith("Heroku built it with Docker (heroku.yml)"));
        Assert.Contains(project.Notes, n => n.Text.EndsWith("Copying the code from Heroku's own Git (https://git.heroku.com/fresh.git) comes later."));

        var (withRelease, _, _) = Make(Minimal(
            """{"id":"app-x","name":"fresh","stack":{"name":"container"}}""",
            formation: """[{"type":"release","command":"npm run migrate","quantity":0},{"type":"web","command":"npm start","quantity":1,"size":"Basic"}]"""));
        var app = Assert.Single((await withRelease.ReadAsync(Acme, "app-x")).Services);
        Assert.Equal(("web", "npm run migrate"), (app.Key, app.ReleaseCommand));
    }

    // ---- Heroku's refusals; the token is never in a message ----

    [Fact]
    public async Task A_token_without_the_read_protected_scope_is_told_so()
    {
        var (source, _, _) = Make(Shop(configVars: HttpStatusCode.Forbidden));

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.ReadAsync(Acme, ShopId));

        Assert.True(e.TokenProblem);
        Assert.StartsWith("Heroku didn't show the app's config vars to this token: it needs the read-protected scope.", e.Message);
        Assert.DoesNotContain(Token, e.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, "didn't accept the token")]
    [InlineData(HttpStatusCode.Forbidden, true, "refused the token")]
    [InlineData(HttpStatusCode.InternalServerError, false, "had a problem (500)")]
    [InlineData(HttpStatusCode.NotAcceptable, false, "refused the request (406")]
    public async Task A_refusal_is_a_message_for_the_owner(HttpStatusCode status, bool tokenProblem, string says)
    {
        var (source, _, _) = Make(new FakeHost().Always(_ => FakeHost.Json($$$"""{"id":"unauthorized","message":"Invalid credentials provided: {{{Token}}}"}""", status)));

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.TeamsAsync(Acme));

        Assert.Equal(tokenProblem, e.TokenProblem);
        Assert.Contains(says, e.Message);
        Assert.StartsWith("Heroku", e.Message);
        Assert.DoesNotContain(Token, e.ToString());
    }

    [Fact]
    public async Task An_app_thats_gone_says_so()
    {
        var (source, _, _) = Make(new FakeHost());

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.ReadAsync(Acme, "app-gone"));

        Assert.Equal("The app is gone from Heroku: it was deleted, or the token can't see it any more.", e.Message);
        Assert.False(e.TokenProblem);
    }

    [Fact]
    public async Task Too_many_requests_waits_and_tries_once_more()
    {
        var calls = 0;
        var (source, _, waits) = Make(new FakeHost().On("/teams", _ => ++calls == 1
            ? FakeHost.Json("""{"id":"rate_limit","message":"Your account reached the API rate limit\nPlease wait a few minutes before making new requests"}""", HttpStatusCode.TooManyRequests)
            : FakeHost.Json("[]")));

        Assert.Empty(await source.TeamsAsync(Acme));
        // Heroku says nothing of how long: the usual wait.
        Assert.Equal([HostApi.DefaultWait], waits);
    }

    [Fact]
    public async Task The_token_is_in_no_message_note_or_value_of_a_whole_read()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, ShopId);

        Assert.DoesNotContain(Token, JsonSerializer.Serialize(project));
        Assert.DoesNotContain(Token, Acme.ToString());
    }
}
