using System.Net;
using System.Text.Json;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Hosts;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Move in from Vercel: the token's teams and every page of their projects; one project read whole (repo, branch, folder,
/// build settings, variables by target, Sensitive ones to type, the Postgres store from its variables, domains and their
/// redirects, the dashboard's routing rules and bulk redirects as routing, the team's shared variables, the Ignored Build
/// Step as build filters, and the notes for what doesn't come over); Vercel's refusals, and the token never in a message.
/// Every answer is canned, in Vercel's own field names.
/// </summary>
public sealed class VercelSourceTests
{
    private const string Token = "test-token-not-real-vercel";
    private static readonly HostAccess Acme = new(HostKind.Vercel, Token, "team_acme");

    private static (VercelSource Source, FakeHost Host, List<TimeSpan> Waits) Make(FakeHost? host = null)
    {
        host ??= new FakeHost();
        var source = new VercelSource(host.Client(VercelSource.ApiBase));
        var waits = new List<TimeSpan>();
        source.Api.Wait = (time, _) =>
        {
            waits.Add(time);
            return Task.CompletedTask;
        };
        return (source, host, waits);
    }

    // ---- what the page shows of the host ----

    [Fact]
    public void It_says_where_to_make_a_token_and_that_none_is_read_only()
    {
        var (source, _, _) = Make();
        Assert.Equal(HostKind.Vercel, source.Host);
        Assert.Equal("Vercel", source.Name);
        Assert.Equal("https://vercel.com/account/tokens", source.TokenPage);
        Assert.Contains("scope", source.TokenHelp);
        Assert.Contains("no read-only tokens", source.TokenHelp);
    }

    [Fact]
    public void It_is_registered_as_a_typed_client_with_vercels_api_and_gitberths_user_agent()
    {
        var services = new ServiceCollection();
        MoveSources.AddMoveSource<VercelSource>(services, VercelSource.ApiBase);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<VercelSource>(Assert.Single(provider.GetServices<IMoveSource>()));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(VercelSource));
        Assert.Equal(new Uri("https://api.vercel.com/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal($"Gitberth/{AppVersion.Number}", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    // ---- teams ----

    [Fact]
    public async Task Teams_are_every_page_of_them_with_the_tokens_own_account_first()
    {
        var (source, host, _) = Make(new FakeHost()
            .On("/v2/teams?limit=100", """{"teams":[{"id":"team_acme","slug":"acme","name":"Acme","limited":false}],"pagination":{"count":1,"next":1700000000000,"prev":null}}""")
            .On("/v2/teams?limit=100&until=1700000000000", """{"teams":[{"id":"team_lab","slug":"lab","name":"Lab","limited":true,"limitedBy":["scope"]}],"pagination":{"count":1,"next":null,"prev":1}}""")
            .On("/v2/user", """{"user":{"id":"usr_1","username":"pat","name":"Pat","email":"pat@example.com","defaultTeamId":null}}"""));

        var teams = await source.TeamsAsync(new HostAccess(HostKind.Vercel, Token));

        Assert.Equal(
        [
            new HostTeam("", "pat (your own account)"),
            new HostTeam("team_acme", "Acme"),
            new HostTeam("team_lab", "Lab (the token can't read all of it)"),
        ], teams);
        Assert.All(host.Tokens, t => Assert.Equal(Token, t));
    }

    [Fact]
    public async Task A_hobby_accounts_own_team_is_its_account_and_a_token_without_teams_has_nothing_to_pick()
    {
        var (source, _, _) = Make(new FakeHost()
            .On("/v2/teams", """{"teams":[{"id":"team_pat","slug":"pat-projects","name":"Pat's projects"}],"pagination":{"count":1,"next":null,"prev":null}}""")
            .On("/v2/user", """{"user":{"id":"usr_1","username":"pat","defaultTeamId":"team_pat"}}"""));
        Assert.Equal([new HostTeam("team_pat", "Pat's projects")], await source.TeamsAsync(Acme));

        var (alone, _, _) = Make(new FakeHost().On("/v2/teams", """{"teams":[],"pagination":{"count":0,"next":null,"prev":null}}"""));
        Assert.Empty(await alone.TeamsAsync(Acme));
    }

    [Fact]
    public async Task A_token_scoped_to_one_team_that_cant_read_its_user_still_lists_the_team()
    {
        var (source, _, _) = Make(new FakeHost()
            .On("/v2/teams", """{"teams":[{"id":"team_acme","slug":"acme","name":"Acme"}],"pagination":{"count":1,"next":null,"prev":null}}""")
            .On("/v2/user", """{"error":{"code":"forbidden","message":"Not authorized"}}""", HttpStatusCode.Forbidden));
        Assert.Equal([new HostTeam("team_acme", "Acme")], await source.TeamsAsync(Acme));
    }

    // ---- projects ----

    [Fact]
    public async Task Projects_are_every_page_of_the_team_with_their_repo_what_they_run_and_when_they_changed()
    {
        var (source, host, _) = Make(new FakeHost()
            .On("/v10/projects?limit=100&teamId=team_acme", """
                {"projects":[
                  {"id":"prj_shop","name":"shop","accountId":"team_acme","framework":"nextjs","nodeVersion":"22.x","updatedAt":1765900000000,
                   "link":{"type":"github","org":"acme","repo":"shop","repoId":1,"productionBranch":"main","gitCredentialId":"c","deployHooks":[]}},
                  {"id":"prj_docs","name":"docs","accountId":"team_acme","framework":"vite","nodeVersion":"20.x","updatedAt":1765800000000,
                   "link":{"type":"gitlab","projectId":"7","projectName":"Docs","projectNamespace":"acme","projectNameWithNamespace":"Acme / Docs",
                           "projectUrl":"https://gitlab.com/acme/docs","productionBranch":"main","gitCredentialId":"c","deployHooks":[]}}
                ],"pagination":{"count":2,"next":"MZXW6YTBOI","prev":null}}
                """)
            .On("/v10/projects?limit=100&teamId=team_acme&from=MZXW6YTBOI", """
                {"projects":[{"id":"prj_cli","name":"landing","accountId":"team_acme","framework":null,"nodeVersion":"22.x","updatedAt":1765700000000}],
                 "pagination":{"count":1,"next":null}}
                """));

        var projects = await source.ProjectsAsync(Acme);

        Assert.Equal(
        [
            new RemoteProject("prj_shop", "shop", "https://github.com/acme/shop", "Next.js", DateTimeOffset.FromUnixTimeMilliseconds(1765900000000).UtcDateTime),
            new RemoteProject("prj_docs", "docs", "https://gitlab.com/acme/docs", "Vite", DateTimeOffset.FromUnixTimeMilliseconds(1765800000000).UtcDateTime),
            new RemoteProject("prj_cli", "landing", null, "Other", DateTimeOffset.FromUnixTimeMilliseconds(1765700000000).UtcDateTime),
        ], projects);
        Assert.Equal(2, host.Asked.Count);
    }

    [Fact]
    public async Task The_tokens_own_account_lists_without_a_team_and_pages_by_time()
    {
        var (source, host, _) = Make(new FakeHost()
            .On("/v10/projects?limit=100", """{"projects":[{"id":"prj_a","name":"a"}],"pagination":{"count":1,"next":1699999999999,"prev":null}}""")
            .On("/v10/projects?limit=100&until=1699999999999", """{"projects":[{"id":"prj_b","name":"b"}],"pagination":{"count":1,"next":null,"prev":null}}"""));

        var projects = await source.ProjectsAsync(new HostAccess(HostKind.Vercel, Token, ""));

        Assert.Equal(["prj_a", "prj_b"], projects.Select(p => p.Id));
        Assert.DoesNotContain(host.Asked, a => a.Contains("teamId"));
    }

    // ---- one project, read whole ----

    private const string ShopProject = """
        {"id":"prj_shop","name":"shop","accountId":"team_acme","framework":"nextjs","nodeVersion":"22.x",
         "installCommand":"pnpm install --frozen-lockfile","buildCommand":"pnpm build","outputDirectory":null,"devCommand":"pnpm dev",
         "rootDirectory":"apps/web","commandForIgnoringBuildStep":"git diff --quiet HEAD^ HEAD ./ ../../packages/ui",
         "link":{"type":"github","org":"acme","repo":"shop","repoId":1,"productionBranch":"main","gitCredentialId":"cred_1",
                 "deployHooks":[{"id":"hook_1","name":"cms","ref":"main","url":"https://api.vercel.com/v1/integrations/deploy/prj_shop/not-real","createdAt":1}]},
         "crons":{"enabledAt":1,"disabledAt":null,"updatedAt":1,"deploymentId":"dpl_1","definitions":[
           {"host":"shop.vercel.app","path":"/api/cleanup","schedule":"0 3 * * *"},
           {"host":"shop.vercel.app","path":"/api/report","schedule":"0 8 * * 1","source":"api"}]},
         "resourceConfig":{"functionDefaultRegions":["iad1"],"functionDefaultMemoryType":"standard"},
         "passwordProtection":{"deploymentType":"preview"},
         "security":{"firewallEnabled":true,"firewallConfigVersion":3},
         "services":[{"serviceName":"web","serviceType":"web"},{"serviceName":"mailer","serviceType":"worker","runtime":"node"}],
         "updatedAt":1765900000000}
        """;

    private const string ShopEnv = """
        {"envs":[
          {"id":"env_1","key":"NEXT_PUBLIC_SITE_NAME","value":"Shop","type":"plain","target":["production","preview"]},
          {"id":"env_2","key":"STRIPE_SECRET_KEY","value":"","type":"sensitive","target":["production"]},
          {"id":"env_3","key":"API_BASE","value":"https://api.example.com","type":"encrypted","decrypted":true,"target":["production"]},
          {"id":"env_4","key":"API_BASE","value":"not-decrypted-blob","type":"encrypted","decrypted":false,"target":["preview"]},
          {"id":"env_5","key":"DEBUG","value":"1","type":"plain","target":["development"]},
          {"id":"env_6","key":"FEATURE_X","value":"on","type":"plain","target":["preview"],"gitBranch":"feature-x"},
          {"id":"env_7","key":"VERCEL_URL","value":"","type":"system","target":["production","preview"]},
          {"id":"env_8","key":"DATABASE_URL","value":"postgres://app:not-a-real-password@ep-quiet-lake-123456-pooler.us-east-2.aws.neon.tech/shopdb?sslmode=require",
           "type":"encrypted","decrypted":true,"target":["production","preview","development"],"contentHint":{"type":"postgres-url","storeId":"store_db1"}},
          {"id":"env_9","key":"DATABASE_URL_UNPOOLED","value":"postgres://app:not-a-real-password@ep-quiet-lake-123456.us-east-2.aws.neon.tech/shopdb?sslmode=require",
           "type":"encrypted","decrypted":true,"target":["production","preview"],"contentHint":{"type":"postgres-url-non-pooling","storeId":"store_db1"}},
          {"id":"env_10","key":"POSTGRES_PRISMA_URL","value":"postgres://app:not-a-real-password@ep-quiet-lake-123456-pooler.us-east-2.aws.neon.tech/shopdb?pgbouncer=true",
           "type":"encrypted","decrypted":true,"target":["production","preview"],"contentHint":{"type":"postgres-prisma-url","storeId":"store_db1"}},
          {"id":"env_11","key":"PGHOST","value":"ep-quiet-lake-123456-pooler.us-east-2.aws.neon.tech","type":"encrypted","decrypted":true,
           "target":["production","preview"],"contentHint":{"type":"postgres-host","storeId":"store_db1"}},
          {"id":"env_12","key":"PGPASSWORD","value":"not-a-real-password","type":"encrypted","decrypted":true,"target":["production","preview"],
           "contentHint":{"type":"postgres-password","storeId":"store_db1"}},
          {"id":"env_13","key":"KV_REST_API_URL","value":"https://fine-owl-12345.upstash.io","type":"encrypted","decrypted":true,
           "target":["production","preview"],"contentHint":{"type":"redis-rest-api-url","storeId":"store_kv1"}},
          {"id":"env_14","key":"BLOB_STORE_ID","value":"store_blob1","type":"plain","target":["production","preview"],
           "contentHint":{"type":"blob-store-id","storeId":"store_blob1"}},
          {"id":"env_15","key":"EDGE_CONFIG","value":"https://edge-config.vercel.com/ecfg_1?token=not-a-real-token","type":"encrypted","decrypted":true,
           "target":["production","preview"],"edgeConfigId":"ecfg_1"},
          {"id":"env_16","key":"SESSION_SECRET","value":"not-a-real-session-secret","type":"encrypted","decrypted":true,"target":["production","preview"]}
        ]}
        """;

    // The shop project's answers, after start's own (the first route for a path answers).
    private static FakeHost Shop(FakeHost? start = null) => (start ?? new FakeHost())
        .On("/v9/projects/prj_shop?teamId=team_acme", ShopProject)
        .On("/v10/projects/prj_shop/env?decrypt=true&teamId=team_acme", ShopEnv)
        .On("/v1/projects/prj_shop/env/env_4?teamId=team_acme",
            """{"id":"env_4","key":"API_BASE","value":"https://staging-api.example.com","type":"encrypted","decrypted":true,"target":["preview"]}""")
        .On("/v9/projects/prj_shop/domains?limit=100&teamId=team_acme", """
            {"domains":[
              {"name":"shop.vercel.app","apexName":"vercel.app","projectId":"prj_shop","verified":true,"createdAt":1},
              {"name":"www.example.com","apexName":"example.com","projectId":"prj_shop","redirect":"example.com","redirectStatusCode":308,"verified":true,"createdAt":3},
              {"name":"example.com","apexName":"example.com","projectId":"prj_shop","verified":true,"createdAt":4},
              {"name":"staging.example.com","apexName":"example.com","projectId":"prj_shop","gitBranch":"staging","verified":true,"createdAt":5}
            ],"pagination":{"count":4,"next":2,"prev":null}}
            """)
        .On("/v9/projects/prj_shop/domains?limit=100&teamId=team_acme&until=2", """
            {"domains":[{"name":"shop.example.org","apexName":"example.org","projectId":"prj_shop","verified":false,"createdAt":2}],
             "pagination":{"count":1,"next":null,"prev":4}}
            """)
        .On("/v1/projects/prj_shop/routes?teamId=team_acme", """
            {"routes":[
              {"id":"rt_1","name":"Old blog","enabled":true,"routeType":"redirect","srcSyntax":"path-to-regexp","rawSrc":"/blog/:slug","rawDest":"/news/:slug",
               "route":{"src":"^/blog/([^/]+?)$","headers":{"Location":"/news/$1"},"status":308}},
              {"id":"rt_2","name":"Strip header","enabled":true,"routeType":"transform",
               "route":{"src":"^/(.*)$","transforms":[{"type":"response.headers","op":"delete","target":{"key":"x-powered-by"}}]}},
              {"id":"rt_3","name":"Paused","enabled":false,"route":{"src":"^/paused$","status":404}},
              {"id":"rt_4","name":"Draft","enabled":true,"staged":true,"route":{"src":"^/draft$","status":404}},
              {"id":"rt_5","name":"Security headers","enabled":true,"routeType":"transform","route":{"src":"^/(.*)$","headers":{"X-Frame-Options":"DENY"},"continue":true}}
            ],"version":{"id":"rv_1","s3Key":"k","lastModified":1,"createdBy":"usr_1","isLive":true}}
            """)
        .On("/v1/bulk-redirects?projectId=prj_shop&page=1&per_page=100&teamId=team_acme", """
            {"redirects":[
              {"source":"/old-pricing","destination":"/pricing","permanent":true},
              {"source":"/promo?ref=mail","destination":"/sale","statusCode":302,"query":true},
              {"source":"/docs(v1)","destination":"/docs","permanent":false}
            ],"pagination":{"page":1,"per_page":100,"numPages":1},"version":{"id":"bv_1","key":"k","lastModified":1,"createdBy":"usr_1","isLive":true}}
            """)
        .On("/v1/env?projectId=prj_shop&teamId=team_acme", """
            {"data":[
              {"id":"senv_1","key":"SENTRY_ENVIRONMENT_NAME","value":"shared-prod","type":"plain","target":["production","preview"],"projectId":["prj_shop","prj_blog"],"decrypted":false,"created":"2026-01-01"},
              {"id":"senv_2","key":"ANALYTICS_TOKEN","value":"","type":"sensitive","target":["production"],"projectId":["prj_shop"],"decrypted":false,"created":"2026-01-01"},
              {"id":"senv_3","key":"LOG_LEVEL","value":"enc","type":"encrypted","target":["production","preview"],"projectId":["prj_shop"],"decrypted":false,"created":"2026-01-01"},
              {"id":"senv_4","key":"LOCAL_ONLY","value":"x","type":"plain","target":["development"],"projectId":["prj_shop"],"decrypted":false,"created":"2026-01-01"}
            ],"pagination":{"count":4,"next":null,"prev":null}}
            """)
        .On("/v1/env/senv_3?teamId=team_acme", """{"id":"senv_3","key":"LOG_LEVEL","value":"info","type":"encrypted","decrypted":true,"target":["production","preview"]}""");

    [Fact]
    public async Task Custom_environments_come_over_as_environments_with_their_branch_and_own_values()
    {
        // Its variables and custom environments answered first, then the shop's other answers.
        var host = Shop(new FakeHost().On("/v10/projects/prj_shop/env?decrypt=true&teamId=team_acme", """
                {"envs":[
                  {"id":"env_1","key":"API_BASE","value":"https://api.example.com","type":"plain","target":["production","preview"]},
                  {"id":"env_2","key":"API_BASE","value":"https://staging-api.example.com","type":"plain","target":[],"customEnvironmentIds":["env_staging"]},
                  {"id":"env_3","key":"FLAG","value":"preview-and-qa","type":"plain","target":["preview"],"customEnvironmentIds":["env_qa"]},
                  {"id":"env_4","key":"ORPHAN","value":"x","type":"plain","target":[],"customEnvironmentIds":["env_gone"]}
                ]}
                """)
            .On("/v9/projects/prj_shop/custom-environments?teamId=team_acme", """
                {"environments":[
                  {"id":"env_staging","slug":"staging","type":"preview","branchMatcher":{"type":"equals","pattern":"staging"}},
                  {"id":"env_qa","slug":"QA","type":"preview","branchMatcher":{"type":"startsWith","pattern":"qa/"}},
                  {"id":"env_bad","slug":"production","type":"preview","branchMatcher":{"type":"equals","pattern":"prod"}}
                ]}
                """));
        var (source, _, _) = Make(host);

        var app = Assert.Single((await source.ReadAsync(Acme, "prj_shop")).Services);

        Assert.Equal([new MoveEnvironment("qa", "qa/*"), new MoveEnvironment("staging", "staging")], app.Environments.OrderBy(e => e.Name));
        var vars = app.Variables.Select(v => (v.Key, v.Scope, v.Environment, v.Value)).OrderBy(v => v.Key).ThenBy(v => v.Scope).ToList();
        Assert.Contains(("API_BASE", EnvScope.All, "", "https://api.example.com"), vars);
        Assert.Contains(("API_BASE", EnvScope.Environment, "staging", "https://staging-api.example.com"), vars);
        // For previews and a custom environment: a value for each.
        Assert.Contains(("FLAG", EnvScope.Preview, "", "preview-and-qa"), vars);
        Assert.Contains(("FLAG", EnvScope.Environment, "qa", "preview-and-qa"), vars);
        Assert.DoesNotContain(vars, v => v.Key == "ORPHAN");
        Assert.Contains(app.Notes, n => n.Text.Contains("The custom environment production isn't brought over", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_project_comes_over_with_its_repo_branch_folder_and_build_settings()
    {
        var (source, host, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, "prj_shop");

        Assert.Equal(HostKind.Vercel, project.Host);
        Assert.Equal(("prj_shop", "shop"), (project.Id, project.Name));
        var app = Assert.Single(project.Services);
        Assert.Equal(("prj_shop", "shop", ServiceRole.Web), (app.Key, app.Name, app.Role));
        Assert.Equal(new MoveCode("https://github.com/acme/shop", "main", "apps/web"), app.Code);
        Assert.False(app.Code.NeedsRepo);
        Assert.Equal("pnpm install --frozen-lockfile", app.Build.InstallCommand);
        Assert.Equal("pnpm build", app.Build.BuildCommand);
        Assert.Null(app.Build.OutputDirectory);
        Assert.Equal("nextjs", app.Build.Framework);
        Assert.Equal("22", app.Build.NodeVersion);
        Assert.Equal("iad1", app.Region);
        // The Ignored Build Step's paths are the root directory's: here they're the repo's.
        Assert.Equal("/apps/web\n/packages/ui", app.WatchPaths);
        Assert.Null(app.IgnoredPaths);
        Assert.True(app.AutoDeploy);
        Assert.All(host.Tokens, t => Assert.Equal(Token, t));
        // Only reads: Move in never builds, runs or changes anything on Vercel (the owner: "You shouldn't be trying to
        // rebuild anything on Vercel to copy a project out").
        Assert.Empty(host.Asked.Where(a => !a.StartsWith("GET ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Variables_come_over_by_target_with_sensitive_ones_left_to_paste_or_type_and_the_others_noted()
    {
        var (source, _, _) = Make(Shop());

        var app = Assert.Single((await source.ReadAsync(Acme, "prj_shop")).Services);
        MoveVariable Var(string key, EnvScope scope) => Assert.Single(app.Variables, v => v.Key == key && v.Scope == scope);

        var name = Var("NEXT_PUBLIC_SITE_NAME", EnvScope.All);
        Assert.Equal("Shop", name.Value);
        Assert.True(name.BuildTime);
        Assert.False(name.Secret);

        // Sensitive: Vercel never gives it out, to anyone, so it's pasted or typed on the review.
        var stripe = Var("STRIPE_SECRET_KEY", EnvScope.Production);
        Assert.Null(stripe.Value);
        Assert.True(stripe.Unreadable);
        Assert.True(stripe.Secret);
        Assert.Equal("Vercel never shows this value again (it's Sensitive): type it here, or leave it out.", stripe.Note);

        // A production value and a preview one: the preview's was decrypted on its own.
        Assert.Equal("https://api.example.com", Var("API_BASE", EnvScope.Production).Value);
        Assert.Equal("https://staging-api.example.com", Var("API_BASE", EnvScope.Preview).Value);
        Assert.True(Var("SESSION_SECRET", EnvScope.All).Secret);
        Assert.False(Var("SESSION_SECRET", EnvScope.All).Unreadable);

        // Development-only and a branch's stay behind, each noted; Vercel's own aren't copied, as Gitberth sets them on every deploy.
        Assert.DoesNotContain(app.Variables, v => v.Key is "DEBUG" or "FEATURE_X" || v.Key.StartsWith("VERCEL", StringComparison.Ordinal));
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("DEBUG is only for development"));
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("FEATURE_X is set only for previews of the branch feature-x"));
    }

    [Fact]
    public async Task Vercels_own_variables_arent_copied_but_a_project_variable_of_one_of_their_names_is_the_owners()
    {
        var project = await ReadWithEnv("""
            {"envs":[{"id":"e1","key":"VERCEL_URL","value":"","type":"system","target":["production","preview"]},
                     {"id":"e2","key":"NEXT_PUBLIC_VERCEL_URL","value":"shop.example.net","type":"plain","target":["production"]}]}
            """);

        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Info
            && n.Text == "Vercel's own variables (VERCEL_ENV, VERCEL_URL, VERCEL_GIT_…) aren't copied: Gitberth makes its own on every deploy, from the app's domain and commit, without asking Vercel.");
        var app = Assert.Single(project.Services);
        Assert.Equal(("NEXT_PUBLIC_VERCEL_URL", "shop.example.net"), (Assert.Single(app.Variables).Key, app.Variables[0].Value));
    }

    [Fact]
    public async Task The_neon_store_is_one_postgres_database_copied_from_its_direct_url()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, "prj_shop");

        var db = Assert.Single(project.Datastores, d => d.Kind == DatastoreKind.Postgres);
        Assert.Equal(("postgres", DatastoreKind.Postgres, "shopdb"), (db.Key, db.Kind, db.Name));
        Assert.Equal("postgres://app:not-a-real-password@ep-quiet-lake-123456.us-east-2.aws.neon.tech/shopdb?sslmode=require", db.Url);
        Assert.Null(db.Unreachable);
        Assert.Equal(DataChoice.Copy, db.Suggested);
        Assert.Equal(
        [
            new DatastoreUse("prj_shop", "DATABASE_URL"),
            new DatastoreUse("prj_shop", "DATABASE_URL_UNPOOLED"),
            new DatastoreUse("prj_shop", "POSTGRES_PRISMA_URL"),
            new DatastoreUse("prj_shop", "PGHOST", DatastorePart.Host),
            new DatastoreUse("prj_shop", "PGPASSWORD", DatastorePart.Password),
        ], db.UsedBy);
        var app = Assert.Single(project.Services);
        Assert.All(app.Variables.Where(v => v.Key.StartsWith("DATABASE_URL") || v.Key.StartsWith("PG") || v.Key == "POSTGRES_PRISMA_URL"),
            v => Assert.Equal("postgres", v.PointsAt));
        Assert.True(Assert.Single(app.Variables, v => v.Key == "DATABASE_URL").Secret);
        // Upstash's variable is its own Redis's (the kv store), never the Postgres's.
        Assert.Equal("kv", Assert.Single(app.Variables, v => v.Key == "KV_REST_API_URL").PointsAt);
    }

    [Fact]
    public async Task Upstash_blob_and_edge_config_are_notes_and_their_variables_come_over_as_they_are()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, "prj_shop");

        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("Upstash Redis (Vercel KV: KV_REST_API_URL): leave it at Upstash"));
        // Upstash is a Redis the review can leave there or start empty here, where the KV stand-in answers its REST API.
        var kv = Assert.Single(project.Datastores, d => d.Key == "kv");
        Assert.Equal((DatastoreKind.Redis, DataChoice.Keep, "Upstash Redis"), (kv.Kind, kv.Suggested, kv.Name));
        Assert.Equal(["KV_REST_API_URL"], kv.UsedBy.Select(u => u.Variable));
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("Vercel Blob connects through Vercel's OIDC token"));
        // Vercel Blob is a file store the review can leave on Vercel or start empty here as file storage (its files don't come).
        var blob = Assert.Single(project.Datastores, d => d.Key == "blob");
        Assert.Equal((DatastoreKind.Storage, DataChoice.Keep, "Vercel Blob"), (blob.Kind, blob.Suggested, blob.Name));
        Assert.Equal(["BLOB_STORE_ID"], blob.UsedBy.Select(u => u.Variable));
        Assert.Equal("blob", Assert.Single(project.Services).Variables.Single(v => v.Key == "BLOB_STORE_ID").PointsAt);
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("Edge Config (EDGE_CONFIG) keeps working"));
        var app = Assert.Single(project.Services);
        Assert.Contains(app.Variables, v => v.Key == "BLOB_STORE_ID" && v.Value == "store_blob1");
        Assert.True(Assert.Single(app.Variables, v => v.Key == "EDGE_CONFIG").Secret);
    }

    [Fact]
    public void Vercel_kvs_redis_urls_come_first_and_its_rest_variables_are_never_the_one_gitberth_sets_from_the_new_redis()
    {
        VercelSource.VercelVariable V(string key, string? hint = null) => new(key, "v", EnvScope.All, true, false, null, hint, null, false);
        var store = VercelSource.KvStore([V("KV_REST_API_TOKEN", "redis-rest-api-token"), V("KV_REST_API_URL"), V("KV_URL", "redis-url"), V("REDIS_URL", "redis-url"), V("OTHER")], "shop")!;
        Assert.Equal(["REDIS_URL", "KV_URL", "KV_REST_API_TOKEN", "KV_REST_API_URL"], store.UsedBy.Select(u => u.Variable));
        Assert.True(MoveInService.SetFromRedis(store, "KV_REST_API_TOKEN"));
        Assert.False(MoveInService.SetFromRedis(store, "KV_URL"));
        Assert.Null(VercelSource.KvStore([V("OTHER"), V("DATABASE_URL", "postgres-url")], "shop"));
    }

    [Fact]
    public async Task Domains_come_over_with_the_main_one_its_redirect_twin_and_the_ones_that_stay_noted()
    {
        var (source, _, _) = Make(Shop());

        var app = Assert.Single((await source.ReadAsync(Acme, "prj_shop")).Services);

        Assert.Equal(["www.example.com", "example.com", "shop.example.org"], app.Domains.Select(d => d.Hostname));
        var apex = Assert.Single(app.Domains, d => d.Main);
        Assert.Equal("example.com", apex.Hostname);
        Assert.Equal("example.com", Assert.Single(app.Domains, d => d.Hostname == "www.example.com").RedirectTo);
        Assert.Equal("Not verified on Vercel yet.", Assert.Single(app.Domains, d => d.Hostname == "shop.example.org").Note);
        Assert.Contains(app.Notes, n => n.Text == "shop.vercel.app is Vercel's own address: it stays there.");
        Assert.Contains(app.Notes, n => n.Text.StartsWith("staging.example.com shows the branch staging's previews"));
    }

    [Fact]
    public async Task Dashboard_routing_rules_and_bulk_redirects_become_the_apps_routing()
    {
        var (source, _, _) = Make(Shop());

        var app = Assert.Single((await source.ReadAsync(Acme, "prj_shop")).Services);

        using var routing = JsonDocument.Parse(app.Build.Routing!);
        var redirects = routing.RootElement.GetProperty("redirects");
        Assert.Equal("""{"source":"/old-pricing","destination":"/pricing","permanent":true}""", redirects[0].GetRawText());
        Assert.Equal("""{"source":"/promo","destination":"/sale","statusCode":302,"has":[{"type":"query","key":"ref","value":{"eq":"mail"}}]}""", redirects[1].GetRawText());
        Assert.Equal("/docs\\(v1\\)", redirects[2].GetProperty("source").GetString());
        // Live, enabled rules only, as Vercel's own route objects; the one with a transform is a note instead.
        var routes = routing.RootElement.GetProperty("routes");
        Assert.Equal(2, routes.GetArrayLength());
        Assert.Equal("^/blog/([^/]+?)$", routes[0].GetProperty("src").GetString());
        Assert.Equal("DENY", routes[1].GetProperty("headers").GetProperty("X-Frame-Options").GetString());
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("The routing rule \"Strip header\" doesn't come over: Gitberth reads src"));
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("Vercel's dashboard routing comes over as the app's routing"));

        // Gitberth applies every rule that came over.
        var rules = VercelRouting.Parse(app.Build.Routing);
        Assert.Empty(rules.Skipped);
        Assert.Equal(4, rules.Redirects.Count);
        Assert.Single(rules.Headers);
    }

    [Fact]
    public async Task The_teams_shared_variables_come_over_as_shared_ones()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, "prj_shop");

        Assert.Equal(["SENTRY_ENVIRONMENT_NAME", "ANALYTICS_TOKEN", "LOG_LEVEL"], project.Shared.Select(v => v.Key));
        var sentry = project.Shared[0];
        Assert.Equal(("shared-prod", EnvScope.All), (sentry.Value, sentry.Scope));
        Assert.Equal("Vercel shares it with 1 other project.", sentry.Note);
        Assert.True(project.Shared[1].Unreadable);
        Assert.Equal(EnvScope.Production, project.Shared[1].Scope);
        Assert.Equal("info", project.Shared[2].Value);
        Assert.Contains(project.Notes, n => n.Text == "The shared variable LOCAL_ONLY is only for development: it isn't brought over.");
        Assert.Contains(project.Notes, n => n.Text.StartsWith("3 shared variables of the Vercel team's come over"));
    }

    [Fact]
    public async Task What_doesnt_come_over_is_noted_with_why_and_the_steps()
    {
        var (source, _, _) = Make(Shop());

        var app = Assert.Single((await source.ReadAsync(Acme, "prj_shop")).Services);

        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("Vercel had 1 deploy hook"));
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("1 cron job comes from the repo's vercel.json"));
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("The cron job /api/report at \"0 8 * * 1\" was made through Vercel's API"));
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("Vercel ran mailer (worker) next to the site"));
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("Vercel's Password Protection doesn't come over"));
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("Vercel's Firewall rules don't come over"));
        Assert.DoesNotContain(app.Notes, n => n.Text.Contains(Token));
    }

    [Fact]
    public async Task Optional_parts_a_plan_doesnt_have_leave_the_rest_of_the_read_alone()
    {
        var host = new FakeHost()
            .On("/v9/projects/prj_min", """{"id":"prj_min","name":"min","framework":"vite","nodeVersion":"20.x","link":{"type":"bitbucket","owner":"acme","slug":"min-site","name":"Min site","productionBranch":"trunk","uuid":"u","workspaceUuid":"w","gitCredentialId":"c","deployHooks":[]}}""")
            .On("/v10/projects/prj_min/env", """{"envs":[],"hiddenProductionEnvCount":2}""")
            .On("/v9/projects/prj_min/domains", """{"domains":[],"pagination":{"count":0,"next":null,"prev":null}}""")
            .On("/v1/projects/prj_min/routes", """{"error":{"code":"forbidden","message":"Not available on this plan"}}""", HttpStatusCode.Forbidden)
            .On("/v1/bulk-redirects", """{"error":{"code":"not_found","message":"Not Found"}}""", HttpStatusCode.NotFound)
            .On("/v1/env", """{"error":{"code":"bad_request","message":"Only for teams"}}""", HttpStatusCode.BadRequest);
        var (source, _, _) = Make(host);

        var project = await source.ReadAsync(new HostAccess(HostKind.Vercel, Token), "prj_min");

        var app = Assert.Single(project.Services);
        Assert.Equal(ServiceRole.Static, app.Role);
        Assert.Equal(new MoveCode("https://bitbucket.org/acme/min-site", "trunk"), app.Code);
        Assert.Equal("20", app.Build.NodeVersion);
        Assert.Null(app.Build.Routing);
        Assert.Empty(project.Shared);
        Assert.Empty(project.Datastores);
        Assert.Contains(app.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("Vercel hid 2 production variables from this token"));
    }

    // ---- where the code is ----

    [Theory]
    [InlineData("""{"type":"github","org":"acme","repo":"shop"}""", "https://github.com/acme/shop", null)]
    [InlineData("""{"type":"github-limited","org":"acme","repo":"shop.git"}""", "https://github.com/acme/shop", null)]
    [InlineData("""{"type":"github-custom-host","host":"git.acme.example","org":"web","repo":"shop"}""", "https://git.acme.example/web/shop", "GitHub Enterprise server")]
    [InlineData("""{"type":"gitlab","projectUrl":"https://gitlab.com/acme/sub/shop","projectNamespace":"acme/sub","projectName":"Shop"}""", "https://gitlab.com/acme/sub/shop", null)]
    [InlineData("""{"type":"gitlab","projectNamespace":"acme","projectName":"shop"}""", "https://gitlab.com/acme/shop", null)]
    [InlineData("""{"type":"bitbucket","owner":"acme","slug":"shop","name":"Shop"}""", "https://bitbucket.org/acme/shop", null)]
    [InlineData("""{"type":"vercel","org":"acme","repo":"shop","repoId":"r"}""", null, "Vercel's own Git")]
    [InlineData("""{"type":"v0","org":"acme","repo":"shop","repoId":"r"}""", null, "v0's Git")]
    [InlineData("""{"type":"cursor-origin","owner":"acme","repo":"shop"}""", null, "linked through cursor-origin")]
    [InlineData(null, null, "deployed from the command line")]
    public async Task The_repo_is_a_plain_https_url_or_the_review_asks_for_it(string? link, string? repo, string? note)
    {
        var project = "{\"id\":\"prj_x\",\"name\":\"x\",\"framework\":\"nextjs\",\"nodeVersion\":\"22.x\"" + (link is null ? "" : ",\"link\":" + link) + "}";
        var (source, _, _) = Make(new FakeHost()
            .On("/v9/projects/prj_x", project)
            .On("/v10/projects/prj_x/env", """{"envs":[]}""")
            .On("/v9/projects/prj_x/domains", """{"domains":[],"pagination":{"count":0,"next":null,"prev":null}}"""));

        var app = Assert.Single((await source.ReadAsync(Acme, "prj_x")).Services);

        Assert.Equal(repo, app.Code.RepoUrl);
        Assert.Equal(repo is null, app.Code.NeedsRepo);
        if (note is not null) Assert.Contains(app.Notes, n => n.Text.Contains(note) && n.Kind == (repo is null ? NoteKind.Step : NoteKind.Info));
    }

    // ---- the Ignored Build Step ----

    [Theory]
    [InlineData("git diff --quiet HEAD^ HEAD ./", "apps/web", "/apps/web", null, true, false)]
    [InlineData("git diff HEAD^ HEAD --quiet -- . ':!docs' ':(exclude)*.md'", null, null, null, true, true)]
    [InlineData("git diff HEAD^ HEAD --quiet -- . ':!docs'", null, null, "/docs", true, false)]
    [InlineData("git diff --quiet HEAD~1 HEAD -- ../../packages/ui ./", "apps/web", "/packages/ui\n/apps/web", null, true, false)]
    [InlineData("git diff --quiet $VERCEL_GIT_PREVIOUS_SHA HEAD -- src package.json", null, "/src\n/package.json", null, true, false)]
    [InlineData("git diff --exit-code HEAD^ -- \"site\"", null, "/site", null, true, false)]
    [InlineData("exit 0", null, null, null, false, false)]
    [InlineData("exit 1", null, null, null, true, false)]
    [InlineData("", null, null, null, true, false)]
    [InlineData("npx turbo-ignore", "apps/web", null, null, true, true)]
    [InlineData("git diff --quiet origin/main HEAD -- .", null, null, null, true, true)]
    [InlineData("git diff --quiet HEAD^ HEAD ../../..", "apps/web", null, null, true, true)]
    [InlineData("git diff HEAD^ HEAD -- src", null, null, null, true, true)]
    [InlineData("bash scripts/ignore.sh", null, null, null, true, true)]
    public void The_ignored_build_step_becomes_build_filters_when_its_a_plain_git_diff_and_the_apps_own_step_otherwise(string command, string? folder, string? watch,
        string? ignored, bool autoDeploy, bool brought)
    {
        var notes = new List<MoveNote>();

        var filters = VercelSource.IgnoreStep(command, folder, notes);

        Assert.Equal(watch, filters.WatchPaths);
        Assert.Equal(ignored, filters.IgnoredPaths);
        Assert.Equal(autoDeploy, filters.AutoDeploy);
        // Any other command runs as it did on Vercel: the app's Ignored build step.
        Assert.Equal(brought ? command : null, filters.Command);
        Assert.Equal(brought, notes.Any(n => n.Kind == NoteKind.Info && n.Text.Contains(command) && n.Text.Contains("comes over as the app's Ignored build step")));
        Assert.DoesNotContain(notes, n => n.Kind == NoteKind.Cant);
        // Every pattern is one the app's build filters take.
        foreach (var pattern in (watch + "\n" + ignored).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Assert.Null(Gitberth.Deploy.PathPattern.Problem(pattern));
    }

    [Fact]
    public void An_ignored_build_step_on_several_lines_doesnt_come_over_and_says_why()
    {
        var notes = new List<MoveNote>();

        var filters = VercelSource.IgnoreStep("echo checking\nexit 0", null, notes);

        Assert.Null(filters.Command);
        Assert.True(filters.AutoDeploy);
        var note = Assert.Single(notes);
        Assert.Equal(NoteKind.Cant, note.Kind);
        Assert.Contains("must be one line", note.Text);
    }

    [Fact]
    public async Task A_projects_own_ignored_build_step_lands_in_its_build_settings()
    {
        var (source, _, _) = Make(new FakeHost()
            .On("/v9/projects/prj_t", """{"id":"prj_t","name":"turbo","framework":"nextjs","rootDirectory":"apps/web","commandForIgnoringBuildStep":"npx turbo-ignore","link":{"type":"github","org":"acme","repo":"turbo","productionBranch":"main"}}""")
            .On("/v10/projects/prj_t/env", """{"envs":[]}""")
            .On("/v9/projects/prj_t/domains", """{"domains":[],"pagination":{"count":0,"next":null,"prev":null}}"""));

        var app = Assert.Single((await source.ReadAsync(Acme, "prj_t")).Services);

        Assert.Equal("npx turbo-ignore", app.Build.IgnoreCommand);
        Assert.Null(app.WatchPaths);
        Assert.True(app.AutoDeploy);
    }

    // ---- databases from the variables ----

    private static async Task<MoveProject> ReadWithEnv(string envs)
    {
        var (source, _, _) = Make(new FakeHost()
            .On("/v9/projects/prj_db", """{"id":"prj_db","name":"db","framework":"nextjs","nodeVersion":"22.x","link":{"type":"github","org":"acme","repo":"db","productionBranch":"main"}}""")
            .On("/v10/projects/prj_db/env", envs)
            .On("/v9/projects/prj_db/domains", """{"domains":[],"pagination":{"count":0,"next":null,"prev":null}}"""));
        return await source.ReadAsync(Acme, "prj_db");
    }

    [Fact]
    public async Task A_pooled_neon_url_alone_is_made_direct_for_the_copy()
    {
        var project = await ReadWithEnv("""
            {"envs":[{"id":"e1","key":"DATABASE_URL","type":"encrypted","decrypted":true,"target":["production","preview"],
              "value":"postgresql://owner:not-a-real-password@ep-calm-sea-654321-pooler.eu-central-1.aws.neon.tech/app?sslmode=require"}]}
            """);

        var db = Assert.Single(project.Datastores);
        Assert.Equal("postgresql://owner:not-a-real-password@ep-calm-sea-654321.eu-central-1.aws.neon.tech/app?sslmode=require", db.Url);
        Assert.Equal([new DatastoreUse("prj_db", "DATABASE_URL")], db.UsedBy);
        Assert.Equal("postgres", Assert.Single(project.Services[0].Variables).PointsAt);
    }

    [Fact]
    public async Task A_database_whose_urls_are_sensitive_says_why_it_cant_be_copied_and_stays_where_it_is()
    {
        var project = await ReadWithEnv("""
            {"envs":[
              {"id":"e1","key":"POSTGRES_URL","type":"sensitive","value":"","target":["production"]},
              {"id":"e2","key":"POSTGRES_URL_NON_POOLING","type":"sensitive","value":"","target":["production"]},
              {"id":"e3","key":"POSTGRES_URL","type":"plain","value":"postgres://dev:dev@localhost/dev","target":["preview"]}
            ]}
            """);

        var db = Assert.Single(project.Datastores);
        Assert.Null(db.Url);
        Assert.Equal(DataChoice.Keep, db.Suggested);
        Assert.Equal("Vercel never shows POSTGRES_URL or POSTGRES_URL_NON_POOLING: type the connection string here to copy the data, or keep the database where it is.", db.Unreachable);
        // The previews' own database isn't the store's: it stays a plain variable.
        Assert.Null(Assert.Single(project.Services[0].Variables, v => v.Scope == EnvScope.Preview).PointsAt);
        Assert.Equal("postgres", Assert.Single(project.Services[0].Variables, v => v.Key == "POSTGRES_URL" && v.Scope == EnvScope.Production).PointsAt);
    }

    [Fact]
    public async Task A_mysql_and_a_mongodb_are_copied_from_their_addresses()
    {
        var project = await ReadWithEnv("""
            {"envs":[
              {"id":"e1","key":"DATABASE_URL","type":"encrypted","decrypted":true,"value":"mysql://app:not-a-real-password@aws.connect.psdb.cloud/shop?sslaccept=strict","target":["production","preview"]},
              {"id":"e2","key":"MONGODB_URI","type":"encrypted","decrypted":true,"value":"mongodb+srv://app:not-a-real-password@cluster0.abcde.mongodb.net/shop","target":["production","preview"]}
            ]}
            """);

        Assert.Equal([DatastoreKind.MySql, DatastoreKind.Mongo], project.Datastores.Select(d => d.Kind));
        var mysql = project.Datastores[0];
        Assert.Equal((DataChoice.Copy, (string?)null, "mysql://app:not-a-real-password@aws.connect.psdb.cloud/shop?sslaccept=strict"), (mysql.Suggested, mysql.Unreachable, mysql.Url));
        Assert.Equal((DataChoice.Copy, (string?)null, "mongodb+srv://app:not-a-real-password@cluster0.abcde.mongodb.net/shop"),
            (project.Datastores[1].Suggested, project.Datastores[1].Unreachable, project.Datastores[1].Url));
        Assert.Equal("mysql", Assert.Single(project.Services[0].Variables, v => v.Key == "DATABASE_URL").PointsAt);
        Assert.Equal("mongo", Assert.Single(project.Services[0].Variables, v => v.Key == "MONGODB_URI").PointsAt);
        Assert.DoesNotContain(project.Notes, n => n.Text.Contains("MongoDB", StringComparison.Ordinal));
    }

    // ---- Vercel's refusals; the token is never in a message ----

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, "didn't accept the token")]
    [InlineData(HttpStatusCode.Forbidden, true, "refused the token")]
    [InlineData(HttpStatusCode.InternalServerError, false, "had a problem (500)")]
    [InlineData(HttpStatusCode.BadRequest, false, "refused the request (400")]
    public async Task A_refusal_is_a_message_for_the_owner(HttpStatusCode status, bool tokenProblem, string says)
    {
        var (source, _, _) = Make(new FakeHost().Always(_ => FakeHost.Json($$$"""{"error":{"code":"x","message":"token {{{Token}}} is bad"}}""", status)));

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.TeamsAsync(Acme));

        Assert.Equal(tokenProblem, e.TokenProblem);
        Assert.Contains(says, e.Message);
        Assert.StartsWith("Vercel", e.Message);
        Assert.DoesNotContain(Token, e.ToString());
    }

    [Fact]
    public async Task A_project_thats_gone_says_so()
    {
        var (source, _, _) = Make(new FakeHost());

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.ReadAsync(Acme, "prj_gone"));

        Assert.Equal("The project is gone from Vercel: it was deleted, or the token can't see it any more.", e.Message);
        Assert.False(e.TokenProblem);
    }

    [Fact]
    public async Task Too_many_requests_waits_as_vercel_asks_at_most_ten_seconds_and_tries_once_more()
    {
        var calls = 0;
        var (source, _, waits) = Make(new FakeHost().On("/v2/teams", _ =>
        {
            var answer = ++calls == 1
                ? FakeHost.Json("""{"error":{"code":"rate_limited","message":"Rate limit exceeded"}}""", HttpStatusCode.TooManyRequests)
                : FakeHost.Json("""{"teams":[],"pagination":{"count":0,"next":null,"prev":null}}""");
            if (calls == 1) answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return answer;
        }));

        Assert.Empty(await source.TeamsAsync(Acme));
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);

        var (slow, _, slowWaits) = Make(new FakeHost().Always(_ =>
        {
            var answer = FakeHost.Json("""{"error":{"code":"rate_limited","message":"Rate limit exceeded"}}""", HttpStatusCode.TooManyRequests);
            answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
            return answer;
        }));
        var e = await Assert.ThrowsAsync<HostRefusedException>(() => slow.TeamsAsync(Acme));
        Assert.Equal([TimeSpan.FromSeconds(10)], slowWaits);
        Assert.Equal("Vercel says there have been too many requests: wait a minute, then try again.", e.Message);
        Assert.False(e.TokenProblem);
    }

    [Fact]
    public void A_rate_limits_reset_time_says_how_long_to_wait_when_retry_after_doesnt()
    {
        var api = new HostApi(new HttpClient(), "Vercel") { Now = () => DateTimeOffset.FromUnixTimeSeconds(1_800_000_000) };
        using var reset = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        reset.Headers.Add("X-RateLimit-Reset", "1800000004");
        Assert.Equal(TimeSpan.FromSeconds(4), api.WaitFor(reset));
        using var none = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.Equal(HostApi.DefaultWait, api.WaitFor(none));
        using var past = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        past.Headers.Add("X-RateLimit-Reset", "1700000000");
        Assert.Equal(TimeSpan.Zero, api.WaitFor(past));
    }

    [Fact]
    public async Task A_host_that_cant_be_reached_or_doesnt_answer_is_a_plain_message_without_the_token()
    {
        var (down, _, _) = Make(new FakeHost().Always(_ => throw new HttpRequestException($"Connection refused (api.vercel.com:443) Bearer {Token}")));
        var e = await Assert.ThrowsAsync<HostRefusedException>(() => down.ProjectsAsync(Acme));
        Assert.Equal("Vercel couldn't be reached: check that Gitberth can reach the internet, then try again.", e.Message);
        Assert.DoesNotContain(Token, e.ToString());

        var (silent, _, _) = Make(new FakeHost().Always(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout")));
        var slow = await Assert.ThrowsAsync<HostRefusedException>(() => silent.ReadAsync(Acme, "prj_shop"));
        Assert.StartsWith("Vercel didn't answer in", slow.Message);

        var (garbled, _, _) = Make(new FakeHost().Always(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>maintenance</html>") }));
        var bad = await Assert.ThrowsAsync<HostRefusedException>(() => garbled.TeamsAsync(Acme));
        Assert.Equal("Vercel answered with something that isn't JSON: try again in a minute.", bad.Message);
    }

    [Fact]
    public async Task The_token_is_in_no_message_note_or_value_of_a_whole_read()
    {
        var (source, _, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, "prj_shop");

        var everything = JsonSerializer.Serialize(project);
        Assert.DoesNotContain(Token, everything);
        Assert.DoesNotContain(Token, Acme.ToString());
    }
}
