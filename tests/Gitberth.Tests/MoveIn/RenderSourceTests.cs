using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Files;
using Gitberth.MoveIn.Hosts;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Move in from Render: the key's workspaces (Render's owners) and what can move in from one (a project environment's
/// services together, a Blueprint's, any other service alone; every page, by Render's cursors); a project environment read
/// whole (a web service, a private Docker service, a worker, a cron job: their repos, folders, commands, health check,
/// build filters, disk, instances, custom domains; their variables, which point at the Render Postgres and Key Value they
/// name and at the private service by its internal host; the env group as shared variables for the services that linked
/// it; the Postgres copied from its external address, the Key Value a new, empty Redis); a static site alone (its routing);
/// a Blueprint of an image with a closed Postgres; Render's refusals, its rate limit, and the key never in a message.
/// Every answer is canned, in Render's own field names.
/// </summary>
public sealed class RenderSourceTests
{
    private const string Token = "test-token-not-real-render";
    private const string Api = "/v1";
    private static readonly HostAccess Acme = new(HostKind.Render, Token, "tea-acme");

    private const string Password = "not-a-real-password";
    private const string InternalUrl = $"postgresql://shop:{Password}@dpg-shopdb-a/shop_prod";
    private const string ExternalUrl = $"postgresql://shop:{Password}@dpg-shopdb-a.oregon-postgres.render.com/shop_prod";

    private static (RenderSource Source, FakeHost Host, List<TimeSpan> Waits) Make(FakeHost? host = null)
    {
        host ??= new FakeHost();
        var source = new RenderSource(host.Client(RenderSource.ApiBase));
        var waits = new List<TimeSpan>();
        source.Api.Wait = (time, _) =>
        {
            waits.Add(time);
            return Task.CompletedTask;
        };
        return (source, host, waits);
    }

    // A list as Render answers one: each item in its kind, with a cursor.
    private static string Page(string wrapper, params string[] items) =>
        "[" + string.Join(",", items.Select((item, n) => $$"""{"{{wrapper}}": {{item}}, "cursor": "cur-{{wrapper}}-{{n + 1}}"}""")) + "]";

    // A route as JSON a person reads (regexes' < > + as they are).
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Env(params (string Key, string Value)[] vars) =>
        Page("envVar", vars.Select(v => JsonSerializer.Serialize(new { key = v.Key, value = v.Value })).ToArray());

    private const string Web = """
        {"id": "srv-web1", "name": "shop-web", "slug": "shop-web", "type": "web_service", "ownerId": "tea-acme", "environmentId": "evm-shop1",
         "repo": "https://github.com/acme/shop", "branch": "main", "rootDir": "apps/web", "autoDeploy": "yes", "autoDeployTrigger": "checksPass",
         "buildFilter": {"paths": ["apps/web/**", "packages/ui/**"], "ignoredPaths": ["**/*.md"]}, "imagePath": "",
         "suspended": "not_suspended", "suspenders": [], "createdAt": "2025-01-01T00:00:00Z", "updatedAt": "2026-12-01T10:00:00Z",
         "dashboardUrl": "https://dashboard.render.com/web/srv-web1", "notifyOnFail": "default",
         "serviceDetails": {"runtime": "node", "env": "node", "plan": "standard", "region": "oregon", "numInstances": 2, "healthCheckPath": "/healthz",
           "url": "https://shop-web.onrender.com", "openPorts": [{"port": 10000, "protocol": "TCP"}],
           "envSpecificDetails": {"buildCommand": "npm ci && npm run build", "startCommand": "npm start", "preDeployCommand": "npm run migrate"},
           "disk": {"id": "dsk-web1", "name": "uploads", "sizeGB": 10, "mountPath": "/var/data"},
           "previews": {"generation": "automatic"}, "pullRequestPreviewsEnabled": "yes", "maintenanceMode": {"enabled": false, "uri": ""},
           "autoscaling": null, "sshAddress": "srv-web1@ssh.oregon.render.com"}}
        """;

    private const string PrivateApi = """
        {"id": "srv-api1", "name": "shop-api", "slug": "shop-api", "type": "private_service", "ownerId": "tea-acme", "environmentId": "evm-shop1",
         "repo": "https://github.com/acme/shop", "branch": "main", "rootDir": "apps/api", "autoDeployTrigger": "commit", "suspended": "not_suspended",
         "updatedAt": "2026-11-20T10:00:00Z",
         "serviceDetails": {"runtime": "docker", "plan": "starter", "region": "oregon", "numInstances": 1, "openPorts": [{"port": 8080, "protocol": "TCP"}],
           "envSpecificDetails": {"dockerCommand": "./server --workers 2", "dockerContext": ".", "dockerfilePath": "./apps/api/docker/prod.Dockerfile",
             "preDeployCommand": "./server migrate", "registryCredential": null}}}
        """;

    private const string Worker = """
        {"id": "srv-worker1", "name": "shop-worker", "slug": "shop-worker", "type": "background_worker", "ownerId": "tea-acme", "environmentId": "evm-shop1",
         "repo": "https://github.com/acme/shop", "branch": "main", "rootDir": "", "autoDeployTrigger": "off", "suspended": "not_suspended",
         "updatedAt": "2026-11-21T10:00:00Z",
         "serviceDetails": {"runtime": "python", "plan": "standard", "region": "oregon", "numInstances": 1,
           "autoscaling": {"enabled": true, "min": 1, "max": 4, "criteria": {"cpu": {"enabled": true, "percentage": 70}, "memory": {"enabled": false, "percentage": 0}}},
           "envSpecificDetails": {"buildCommand": "pip install -r requirements.txt", "startCommand": "celery -A shop worker", "preDeployCommand": null}}}
        """;

    private const string Cron = """
        {"id": "crn-nightly1", "name": "shop-nightly", "slug": "shop-nightly", "type": "cron_job", "ownerId": "tea-acme", "environmentId": "evm-shop1",
         "repo": "https://github.com/acme/shop.git", "branch": "main", "autoDeployTrigger": "commit", "suspended": "not_suspended", "updatedAt": "2026-11-22T10:00:00Z",
         "serviceDetails": {"runtime": "node", "plan": "starter", "region": "oregon", "schedule": "0 3 * * *", "lastSuccessfulRunAt": "2026-12-15T03:00:05Z",
           "envSpecificDetails": {"buildCommand": "npm ci", "startCommand": "node scripts/nightly.js"}}}
        """;

    private const string Docs = """
        {"id": "srv-docs1", "name": "shop-docs", "slug": "shop-docs", "type": "static_site", "ownerId": "tea-acme",
         "repo": "https://gitlab.com/acme/docs", "branch": "trunk", "rootDir": "site", "autoDeployTrigger": "commit", "suspended": "not_suspended",
         "updatedAt": "2026-10-01T10:00:00Z",
         "serviceDetails": {"buildCommand": "npm run build", "publishPath": "site/dist", "url": "https://shop-docs.onrender.com",
           "previews": {"generation": "off"}, "pullRequestPreviewsEnabled": "no", "buildPlan": "starter"}}
        """;

    private const string Blog = """
        {"id": "srv-blog1", "name": "blog", "slug": "blog", "type": "web_service", "ownerId": "tea-acme", "imagePath": "ghcr.io/acme/blog:latest",
         "registryCredential": {"id": "rgc-1", "name": "ghcr"}, "autoDeployTrigger": "commit", "suspended": "suspended", "updatedAt": "2026-09-01T10:00:00Z",
         "serviceDetails": {"runtime": "image", "plan": "starter", "region": "frankfurt", "numInstances": 1, "openPorts": [], "envSpecificDetails": {}}}
        """;

    private const string ShopDb = """
        {"id": "dpg-shopdb", "name": "shop-db", "databaseName": "shop_prod", "databaseUser": "shop", "version": "16", "plan": "basic_1gb", "region": "oregon",
         "status": "available", "ipAllowList": [{"cidrBlock": "0.0.0.0/0", "description": "everywhere"}], "highAvailabilityEnabled": true, "readReplicas": [{"id": "dpg-replica1", "name": "shop-db-replica"}],
         "diskSizeGB": 15, "environmentId": "evm-shop1", "createdAt": "2025-01-01T00:00:00Z"}
        """;

    private const string OtherDb = """
        {"id": "dpg-otherdb", "name": "other-db", "databaseName": "other", "databaseUser": "other", "version": "15", "ipAllowList": [{"cidrBlock": "0.0.0.0/0", "description": "everywhere"}]}
        """;

    private const string BlogDb = """
        {"id": "dpg-blogdb", "name": "blog-db", "databaseName": "blog", "databaseUser": "blog", "version": "17", "ipAllowList": [], "expiresAt": "2027-01-10T00:00:00Z"}
        """;

    // A project environment: a web service, a private one, a worker and a cron job, their Postgres, Key Value and env group.
    private static FakeHost Shop(FakeHost? host = null) => (host ?? new FakeHost())
        .On($"{Api}/environments/evm-shop1", """
            {"id": "evm-shop1", "name": "production", "projectId": "prj-shop1", "databasesIds": ["dpg-shopdb"], "redisIds": ["red-shopkv"],
             "serviceIds": ["srv-web1", "srv-api1", "srv-worker1", "crn-nightly1"], "envGroupIds": ["evg-shared"], "protectedStatus": "unprotected", "networkIsolationEnabled": false}
            """)
        .On($"{Api}/projects/prj-shop1", """{"id": "prj-shop1", "name": "shop", "owner": {"id": "tea-acme", "name": "Acme"}, "environmentIds": ["evm-shop1"]}""")
        .On($"{Api}/services", Page("service", Web, PrivateApi, Worker, Cron))
        .On($"{Api}/services/srv-web1/env-vars", Env(("NODE_VERSION", "22.11.0"), ("DATABASE_URL", InternalUrl), ("REDIS_URL", "redis://red-shopkv:6379"),
            ("API_URL", "http://shop-api:10000"), ("STRIPE_SECRET_KEY", "test-value-not-real"), ("NEXT_PUBLIC_SITE", "Shop"), ("LOG_LEVEL", "debug")))
        .On($"{Api}/services/srv-api1/env-vars", Env(("DATABASE_URL", ExternalUrl), ("RUST_LOG", "info")))
        .On($"{Api}/services/srv-worker1/env-vars", Env(("PGHOST", "dpg-shopdb-a"), ("PGPORT", "5432"), ("PGUSER", "shop"), ("PGPASSWORD", Password),
            ("PGDATABASE", "shop_prod"), ("QUEUE_URL", "redis://red-shopkv:6379")))
        .On($"{Api}/services/crn-nightly1/env-vars", Env(("DATABASE_URL", InternalUrl)))
        .On($"{Api}/services/srv-web1/secret-files", Page("secretFile", """{"name": ".env.production", "content": "SESSION_KEY=not-a-real-file-value"}"""))
        .On($"{Api}/services/srv-web1/custom-domains", Page("customDomain",
            """{"id": "cdm-1", "name": "example.com", "domainType": "apex", "publicSuffix": "example.com", "redirectForName": "", "verificationStatus": "verified", "createdAt": "2025-01-02T00:00:00Z", "server": {"id": "srv-web1", "name": "shop-web"}}""",
            """{"id": "cdm-2", "name": "www.example.com", "domainType": "subdomain", "publicSuffix": "example.com", "redirectForName": "example.com", "verificationStatus": "verified", "createdAt": "2025-01-02T00:00:01Z", "server": {"id": "srv-web1", "name": "shop-web"}}""",
            """{"id": "cdm-3", "name": "Shop.Example.org", "domainType": "subdomain", "publicSuffix": "example.org", "redirectForName": "", "verificationStatus": "unverified", "createdAt": "2025-03-01T00:00:00Z", "server": {"id": "srv-web1", "name": "shop-web"}}""",
            """{"id": "cdm-4", "name": "*.example.net", "domainType": "subdomain", "publicSuffix": "example.net", "redirectForName": "", "verificationStatus": "verified", "createdAt": "2025-04-01T00:00:00Z", "server": {"id": "srv-web1", "name": "shop-web"}}"""))
        .On($"{Api}/env-groups", Page("envGroup",
            """{"id": "evg-shared", "name": "shared-config", "ownerId": "tea-acme", "environmentId": "evm-shop1", "serviceLinks": [{"id": "srv-web1", "name": "shop-web", "type": "web_service"}, {"id": "srv-worker1", "name": "shop-worker", "type": "background_worker"}, {"id": "srv-elsewhere", "name": "other", "type": "web_service"}]}""",
            """{"id": "evg-unrelated", "name": "unrelated", "ownerId": "tea-acme", "serviceLinks": [{"id": "srv-elsewhere", "name": "other", "type": "web_service"}]}"""))
        .On($"{Api}/env-groups/evg-shared", """
            {"id": "evg-shared", "name": "shared-config", "ownerId": "tea-acme", "environmentId": "evm-shop1",
             "serviceLinks": [{"id": "srv-web1", "name": "shop-web", "type": "web_service"}, {"id": "srv-worker1", "name": "shop-worker", "type": "background_worker"}],
             "envVars": [{"key": "LOG_LEVEL", "value": "info"}, {"key": "SENTRY_DSN", "value": "https://public@sentry.example.com/1"}, {"key": "CACHE_URL", "value": "redis://red-shopkv:6379/1"}],
             "secretFiles": [{"name": "gcp.json", "content": "not-a-real-file-content"}]}
            """)
        .On($"{Api}/postgres", Page("postgres", OtherDb, ShopDb))
        .On($"{Api}/postgres/dpg-shopdb/connection-info", $$"""
            {"password": "{{Password}}", "internalConnectionString": "{{InternalUrl}}", "externalConnectionString": "{{ExternalUrl}}",
             "psqlCommand": "PGPASSWORD={{Password}} psql -h dpg-shopdb-a.oregon-postgres.render.com -U shop shop_prod"}
            """)
        .On($"{Api}/key-value", Page("keyValue", """
            {"id": "red-shopkv", "name": "shop-cache", "plan": "starter", "region": "oregon", "status": "available", "version": "8.1.4", "ipAllowList": [], "environmentId": "evm-shop1",
             "options": {"maxmemoryPolicy": "allkeys-lru"}}
            """));

    private static async Task<MoveProject> ReadShop() => await Make(Shop()).Source.ReadAsync(Acme, "evm-shop1");

    // ---- what the page shows of the host ----

    [Fact]
    public void It_says_where_to_make_a_key_that_its_read_only_and_one_workspaces()
    {
        var (source, _, _) = Make();
        Assert.Equal((HostKind.Render, "Render"), (source.Host, source.Name));
        Assert.Equal("https://dashboard.render.com/u/settings?add-api-key", source.TokenPage);
        Assert.Contains("Read only preset", source.TokenHelp);
        Assert.Contains("a key reads one workspace", source.TokenHelp);
        Assert.Contains("uses it once and forgets it", source.TokenHelp);
    }

    [Fact]
    public void It_is_registered_as_a_typed_client_with_renders_api_and_gitberths_user_agent()
    {
        var services = new ServiceCollection();
        MoveSources.AddMoveSource<RenderSource>(services, RenderSource.ApiBase);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<RenderSource>(Assert.Single(provider.GetServices<IMoveSource>()));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(RenderSource));
        Assert.Equal(new Uri("https://api.render.com/v1/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal($"Gitberth/{AppVersion.Number}", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    // ---- workspaces and what can move in ----

    [Fact]
    public async Task Workspaces_are_renders_owners_and_one_is_nothing_to_pick()
    {
        string? scheme = null;
        var (source, host, _) = Make(new FakeHost().On($"{Api}/owners", request =>
        {
            scheme = request.Headers.Authorization?.Scheme;
            return FakeHost.Json(Page("owner",
                """{"id": "tea-acme", "name": "Acme", "email": "ops@example.com", "type": "team", "twoFactorAuthEnabled": true, "ipAllowList": []}""",
                """{"id": "usr-pat", "name": "Pat", "email": "pat@example.com", "type": "user"}"""));
        }));

        Assert.Equal([new HostTeam("tea-acme", "Acme"), new HostTeam("usr-pat", "Pat (your own workspace)")], await source.TeamsAsync(Acme));
        Assert.Equal(("Bearer", Token), (scheme, host.Tokens.Single()));
        Assert.Equal([$"GET {Api}/owners?limit=100"], host.Asked);

        var (alone, _, _) = Make(new FakeHost().On($"{Api}/owners", Page("owner", """{"id": "tea-acme", "name": "Acme", "type": "team"}""")));
        Assert.Empty(await alone.TeamsAsync(Acme));
    }

    [Fact]
    public async Task An_environments_services_and_a_blueprints_are_one_row_each_and_any_other_service_its_own()
    {
        var (source, host, _) = Make(new FakeHost()
            .On($"{Api}/services", Page("service", Web, PrivateApi, Worker, Cron, Docs, Blog))
            .On($"{Api}/projects", Page("project", """{"id": "prj-shop1", "name": "shop", "environmentIds": ["evm-shop1"]}"""))
            .On($"{Api}/environments", Page("environment", """{"id": "evm-shop1", "name": "production", "projectId": "prj-shop1", "serviceIds": ["srv-web1", "srv-api1"]}"""))
            .On($"{Api}/blueprints", Page("blueprint", """{"id": "exs-blog1", "name": "blog-stack", "status": "created", "autoSync": true, "repo": "https://github.com/acme/blog", "branch": "main", "path": "render.yaml"}"""))
            .On($"{Api}/blueprints/exs-blog1", """
                {"id": "exs-blog1", "name": "blog-stack", "repo": "https://github.com/acme/blog", "branch": "main",
                 "resources": [{"id": "srv-blog1", "name": "blog", "type": "web_service"}, {"id": "dpg-blogdb", "name": "blog-db", "type": "postgres"}]}
                """));

        var rows = await source.ProjectsAsync(Acme);

        Assert.Equal([
            new RemoteProject("exs-blog1", "blog-stack", "https://github.com/acme/blog", "Web service (an image)", new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc)),
            new RemoteProject("evm-shop1", "shop", "https://github.com/acme/shop", "1 web service, 1 private service, 1 background worker and 1 cron job",
                new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)),
            new RemoteProject("srv-docs1", "shop-docs", "https://gitlab.com/acme/docs", "Static site", new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc)),
        ], rows);
        Assert.Equal([
            $"GET {Api}/services?includePreviews=false&ownerId=tea-acme&limit=100",
            $"GET {Api}/projects?ownerId=tea-acme&limit=100",
            $"GET {Api}/environments?projectId=prj-shop1&limit=100",
            $"GET {Api}/blueprints?ownerId=tea-acme&limit=100",
            $"GET {Api}/blueprints/exs-blog1",
        ], host.Asked);
        Assert.Equal("Web service (Node)", RenderSource.Detail([JsonDocument.Parse(Web).RootElement]));
    }

    [Fact]
    public async Task Every_page_comes_by_the_last_items_cursor_and_a_short_page_is_the_last()
    {
        var first = Enumerable.Range(1, 100).Select(n => $$$"""{"id": "srv-{{{n:000}}}", "name": "svc-{{{n:000}}}", "type": "background_worker", "serviceDetails": {}}""").ToArray();
        var (source, host, _) = Make(new FakeHost()
            .On($"{Api}/services?includePreviews=false&limit=100", Page("service", first))
            .On($"{Api}/services?includePreviews=false&limit=100&cursor=cur-service-100", Page("service", """{"id": "srv-101", "name": "svc-101", "type": "web_service", "serviceDetails": {}}""")));

        var rows = await source.ProjectsAsync(Acme with { Team = null });

        Assert.Equal(101, rows.Count);
        Assert.Equal("svc-001", rows[0].Name);
        Assert.Equal([
            $"GET {Api}/services?includePreviews=false&limit=100",
            $"GET {Api}/services?includePreviews=false&limit=100&cursor=cur-service-100",
            $"GET {Api}/projects?limit=100",
            $"GET {Api}/blueprints?limit=100",
        ], host.Asked);
    }

    // ---- a project environment ----

    [Fact]
    public async Task An_environment_comes_over_as_its_services_with_their_code_builds_and_commands()
    {
        var (source, host, _) = Make(Shop());

        var project = await source.ReadAsync(Acme, "evm-shop1");

        Assert.Equal((HostKind.Render, "evm-shop1", "shop"), (project.Host, project.Id, project.Name));
        Assert.Equal([("srv-web1", "shop-web", ServiceRole.Web), ("srv-api1", "shop-api", ServiceRole.Private), ("srv-worker1", "shop-worker", ServiceRole.Worker),
            ("crn-nightly1", "shop-nightly", ServiceRole.Cron)], project.Services.Select(s => (s.Key, s.Name, s.Role)));

        var web = project.Services[0];
        Assert.Equal(new MoveCode("https://github.com/acme/shop", "main", "apps/web"), web.Code);
        Assert.Equal(("npm ci && npm run build", "npm start", "22"), (web.Build.BuildCommand, web.Build.StartCommand, web.Build.NodeVersion));
        Assert.Equal(("npm run migrate", "/healthz", (int?)10000, true), (web.ReleaseCommand, web.HealthPath, web.Port, web.AutoDeploy));
        Assert.Equal(("/apps/web/**\n/packages/ui/**", "**/*.md"), (web.WatchPaths, web.IgnoredPaths));
        Assert.Equal(((int?)2, "oregon"), (web.Instances, web.Region));
        Assert.Equal([new MoveVolume("/var/data", 10, "uploads")], web.Volumes);
        Assert.Equal(["shop-web"], web.PrivateHosts);

        var api = project.Services[1];
        Assert.Equal(new MoveCode("https://github.com/acme/shop", "main", "apps/api"), api.Code);
        Assert.Equal(("docker/prod.Dockerfile", (string?)null, "./server migrate", (int?)8080), (api.Build.DockerfilePath, api.Build.StartCommand, api.ReleaseCommand, api.Port));
        Assert.Contains(new MoveNote(NoteKind.Step, "Render started it with `./server --workers 2` in place of its Dockerfile's CMD: set that as the app's Command in its settings here, as the repo's Dockerfile says how it starts."), api.Notes);
        Assert.Empty(api.Domains);

        var worker = project.Services[2];
        Assert.Equal((new MoveCode("https://github.com/acme/shop", "main"), "celery -A shop worker", false, (int?)null), (worker.Code, worker.Build.StartCommand, worker.AutoDeploy, worker.Port));
        Assert.Contains(new MoveNote(NoteKind.Info, "Render scaled it between 1 and 4 instances on the Standard plan in Oregon: it runs once here."), worker.Notes);
        Assert.Contains(new MoveNote(NoteKind.Info, "Render's automatic deploys were off, so new commits didn't deploy by themselves: the app's automatic deploys are off here too."), worker.Notes);

        var cron = project.Services[3];
        Assert.Equal([new MoveSchedule("shop-nightly", "0 3 * * *", "node scripts/nightly.js")], cron.Schedules);
        Assert.Equal(("npm ci", (string?)null, "https://github.com/acme/shop"), (cron.Build.BuildCommand, cron.Build.StartCommand, cron.Code.RepoUrl));
        Assert.Empty(cron.PrivateHosts);

        Assert.Equal([
            $"GET {Api}/environments/evm-shop1",
            $"GET {Api}/projects/prj-shop1",
            $"GET {Api}/services?environmentId=evm-shop1&includePreviews=false&limit=100",
            $"GET {Api}/services/srv-web1/env-vars?limit=100",
            $"GET {Api}/services/srv-web1/secret-files?limit=100",
            $"GET {Api}/services/srv-web1/custom-domains?limit=100",
            $"GET {Api}/services/srv-api1/env-vars?limit=100",
            $"GET {Api}/services/srv-api1/secret-files?limit=100",
            $"GET {Api}/services/srv-worker1/env-vars?limit=100",
            $"GET {Api}/services/srv-worker1/secret-files?limit=100",
            $"GET {Api}/services/crn-nightly1/env-vars?limit=100",
            $"GET {Api}/services/crn-nightly1/secret-files?limit=100",
            $"GET {Api}/env-groups?ownerId=tea-acme&limit=100",
            $"GET {Api}/env-groups/evg-shared",
            $"GET {Api}/postgres?ownerId=tea-acme&limit=100",
            $"GET {Api}/postgres/dpg-shopdb/connection-info",
            $"GET {Api}/key-value?ownerId=tea-acme&limit=100",
        ], host.Asked);
        Assert.All(host.Tokens, t => Assert.Equal(Token, t));
    }

    [Fact]
    public async Task An_environment_takes_only_its_own_services_whatever_the_list_says()
    {
        var (source, _, _) = Make(Shop(new FakeHost().On($"{Api}/services", Page("service", Web, PrivateApi, Worker, Cron, Docs))));

        var project = await source.ReadAsync(Acme, "evm-shop1");

        Assert.Equal(["srv-web1", "srv-api1", "srv-worker1", "crn-nightly1"], project.Services.Select(s => s.Key));
    }

    [Fact]
    public async Task Variables_point_at_the_databases_and_the_private_service_they_name()
    {
        var project = await ReadShop();

        var web = project.Services[0];
        Assert.Equal([
            ("NODE_VERSION", "22.11.0", null, false),
            ("DATABASE_URL", InternalUrl, "dpg-shopdb", true),
            ("REDIS_URL", "redis://red-shopkv:6379", "red-shopkv", true),
            ("API_URL", "http://shop-api:10000", "srv-api1", false),
            ("STRIPE_SECRET_KEY", "test-value-not-real", null, true),
            ("NEXT_PUBLIC_SITE", "Shop", null, false),
            ("LOG_LEVEL", "debug", null, false),
        ], web.Variables.Select(v => (v.Key, v.Value, v.PointsAt, v.Secret)));
        Assert.All(web.Variables, v => Assert.Equal(EnvScope.All, v.Scope));
        Assert.True(web.Variables.Single(v => v.Key == "NEXT_PUBLIC_SITE").BuildTime);
        Assert.Equal(["shop-api"], project.Services[1].PrivateHosts);

        var worker = project.Services[2];
        Assert.Equal(["dpg-shopdb", "dpg-shopdb", "dpg-shopdb", "dpg-shopdb", "dpg-shopdb", "red-shopkv"], worker.Variables.Select(v => v.PointsAt));

        var pg = project.Datastores.Single(d => d.Key == "dpg-shopdb");
        Assert.Equal((DatastoreKind.Postgres, "shop-db", "16", ExternalUrl + "?sslmode=require", DataChoice.Copy, (string?)null),
            (pg.Kind, pg.Name, pg.Version, pg.Url, pg.Suggested, pg.Unreachable));
        Assert.Equal([
            new DatastoreUse("srv-web1", "DATABASE_URL"),
            new DatastoreUse("srv-api1", "DATABASE_URL"),
            new DatastoreUse("srv-worker1", "PGHOST", DatastorePart.Host),
            new DatastoreUse("srv-worker1", "PGPASSWORD", DatastorePart.Password),
            new DatastoreUse("srv-worker1", "PGPORT", DatastorePart.Port),
            new DatastoreUse("srv-worker1", "PGUSER", DatastorePart.User),
            new DatastoreUse("srv-worker1", "PGDATABASE", DatastorePart.Database),
            new DatastoreUse("crn-nightly1", "DATABASE_URL"),
        ], pg.UsedBy);
        Assert.Contains(new MoveNote(NoteKind.Info, "Render ran shop-db with high availability and 1 read replica: here it's one database."), project.Notes);

        var kv = project.Datastores.Single(d => d.Key == "red-shopkv");
        Assert.Equal((DatastoreKind.Redis, "shop-cache", (string?)null, DataChoice.Empty), (kv.Kind, kv.Name, kv.Url, kv.Suggested));
        Assert.StartsWith("Render's Key Value shop-cache takes no connections from outside", kv.Unreachable);
        Assert.Equal([new DatastoreUse("srv-web1", "REDIS_URL"), new DatastoreUse("srv-worker1", "QUEUE_URL"), new DatastoreUse("srv-web1", "CACHE_URL"),
            new DatastoreUse("srv-worker1", "CACHE_URL")], kv.UsedBy);

        // A database nothing here names isn't brought.
        Assert.Equal(["dpg-shopdb", "red-shopkv"], project.Datastores.Select(d => d.Key));
    }

    [Fact]
    public async Task The_env_group_comes_as_shared_variables_for_the_services_that_linked_it_and_secret_files_are_notes()
    {
        var project = await ReadShop();

        Assert.Equal([
            ("LOG_LEVEL", "info", (string?)null, "From Render's env group shared-config, which shop-web and shop-worker linked. shop-web's own variable of this name wins over it, as on Render."),
            ("SENTRY_DSN", "https://public@sentry.example.com/1", null, "From Render's env group shared-config, which shop-web and shop-worker linked."),
            ("CACHE_URL", "redis://red-shopkv:6379/1", "red-shopkv", "From Render's env group shared-config, which shop-web and shop-worker linked."),
        ], project.Shared.Select(v => (v.Key, v.Value, v.PointsAt, v.Note)));
        Assert.All(project.Shared, v => Assert.Equal(["srv-web1", "srv-worker1"], v.UsedBy));
        Assert.Contains(new MoveNote(NoteKind.Info, "Render's env group shared-config comes over as Gitberth's shared variables, for the apps that linked it."), project.Notes);
        Assert.Contains(new MoveNote(NoteKind.Cant, "The secret file gcp.json of the env group shared-config doesn't come over: Gitberth's variables aren't files. Put its contents in variables, or in a file the app reads from a volume."), project.Notes);
        Assert.Contains(new MoveNote(NoteKind.Cant, "The secret file .env.production doesn't come over: Gitberth's variables aren't files. Put its contents in variables, or in a file the app reads from a volume."), project.Services[0].Notes);
        var json = JsonSerializer.Serialize(project);
        Assert.DoesNotContain("not-a-real-file-content", json);
        Assert.DoesNotContain("not-a-real-file-value", json);
        Assert.DoesNotContain("unrelated", json);
    }

    [Fact]
    public void An_env_group_no_service_here_linked_is_left_out_unless_ticked()
    {
        var project = new MoveProject { Host = HostKind.Render, Id = "evm-x", Name = "x" };
        var web = new MoveService { Key = "srv-a", Name = "a", Code = new MoveCode("https://github.com/acme/a") };

        RenderSource.Variables([new RenderSource.ServiceRead(web, [])], [new RenderSource.EnvGroup("evg-x", "spare", [new("FLAG", "on")], [], [])], [], project);

        var flag = Assert.Single(project.Shared);
        Assert.Equal((false, "From Render's env group spare, which no service here linked. It's left out unless you tick it."), (flag.Include, flag.Note));
        Assert.Empty(flag.UsedBy);
    }

    [Fact]
    public async Task Custom_domains_come_with_the_www_redirect_and_renders_own_address_stays()
    {
        var web = (await ReadShop()).Services[0];

        Assert.Equal([("example.com", true, null, null), ("www.example.com", false, "example.com", null), ("shop.example.org", false, null, "Not verified on Render yet.")],
            web.Domains.Select(d => (d.Hostname, d.Main, d.RedirectTo, d.Note)));
        var notes = web.Notes.Select(n => $"{n.Kind}: {n.Text}").ToList();
        Assert.Contains("Cant: *.example.net doesn't come over: a domain here is one name, so add each name it served to the app.", notes);
        Assert.Contains("Info: shop-web.onrender.com is Render's own address: it stays there.", notes);
        Assert.Contains("Info: Render deployed a new commit once the repo's checks passed: here a push deploys it at once.", notes);
        Assert.Contains("Info: Render ran 2 instances of it on the Standard plan in Oregon: it runs once here.", notes);
        Assert.Contains("Info: Render made previews of its pull requests: the app's previews here can take their place.", notes);
        Assert.Contains(notes, n => n.StartsWith("Step: Render's disk uploads at /var/data (10 GB) comes over as an empty volume", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_static_site_alone_comes_with_its_rules_and_headers_as_its_routing()
    {
        var (source, host, _) = Make(new FakeHost()
            .On($"{Api}/services/srv-docs1", Docs)
            .On($"{Api}/services/srv-docs1/env-vars", Env(("ALGOLIA_APP", "public-search-only")))
            .On($"{Api}/services/srv-docs1/custom-domains", Page("customDomain",
                """{"id": "cdm-9", "name": "docs.example.com", "domainType": "subdomain", "redirectForName": "", "verificationStatus": "verified", "createdAt": "2025-01-01T00:00:00Z"}"""))
            .On($"{Api}/services/srv-docs1/routes", Page("route",
                """{"id": "rdr-1", "type": "redirect", "source": "/old/*", "destination": "/new/*", "priority": 1}""",
                """{"id": "rdr-2", "type": "rewrite", "source": "/*", "destination": "/index.html", "priority": 2}""",
                """{"id": "rdr-3", "type": "rewrite", "source": "/api/:path", "destination": "https://api.example.com/v1/:path", "priority": 0}""",
                """{"id": "rdr-4", "type": "rewrite", "source": "/a/*/b", "destination": "/c", "priority": 3}"""))
            .On($"{Api}/services/srv-docs1/headers", Page("header",
                """{"id": "hdr-1", "path": "/*", "name": "X-Frame-Options", "value": "DENY"}""",
                """{"id": "hdr-2", "path": "/assets/*", "name": "Cache-Control", "value": "public, max-age=31536000, immutable"}""")));

        var project = await source.ReadAsync(Acme, "srv-docs1");

        Assert.Equal(("srv-docs1", "shop-docs"), (project.Id, project.Name));
        var site = Assert.Single(project.Services);
        Assert.Equal((ServiceRole.Static, "npm run build", "dist", (string?)null), (site.Role, site.Build.BuildCommand, site.Build.OutputDirectory, site.Build.StartCommand));
        Assert.Equal(new MoveCode("https://gitlab.com/acme/docs", "trunk", "site"), site.Code);
        Assert.Equal("/site", site.WatchPaths);
        Assert.True(Assert.Single(site.Variables).BuildTime);
        Assert.Equal([("docs.example.com", true)], site.Domains.Select(d => (d.Hostname, d.Main)));
        Assert.Empty(site.PrivateHosts);
        Assert.Null(site.Port);

        var routes = JsonNode.Parse(site.Build.Routing!)!["routes"]!.AsArray().Select(r => r!.ToJsonString(Relaxed)).ToList();
        Assert.Equal([
            """{"src":"^(?:/.*)?$","headers":{"X-Frame-Options":"DENY"},"continue":true}""",
            """{"src":"^/assets(?:/.*)?$","headers":{"Cache-Control":"public, max-age=31536000, immutable"},"continue":true}""",
            """{"handle":"filesystem"}""",
            """{"src":"^/api/(?<path>[^/]+)/?$","dest":"https://api.example.com/v1/$path"}""",
            """{"src":"^/old(?:/(?<splat>.*))?$","status":301,"headers":{"Location":"/new/$splat"}}""",
            """{"src":"^(?:/(?<splat>.*))?$","dest":"/index.html"}""",
        ], routes);
        Assert.Contains(new MoveNote(NoteKind.Cant, "The rewrite from /a/*/b doesn't come over: Gitberth takes a * only at the end of a path."), site.Notes);
        Assert.Contains(new MoveNote(NoteKind.Info, RenderFiles.RoutingNote), site.Notes);
        Assert.Contains($"GET {Api}/services/srv-docs1/routes?limit=100", host.Asked);
        Assert.Empty(project.Datastores);
        Assert.Empty(project.Shared);
    }

    [Fact]
    public async Task A_blueprint_of_an_image_with_a_closed_postgres_keeps_it_and_says_how_to_bring_it()
    {
        var (source, _, _) = Make(new FakeHost()
            .On($"{Api}/blueprints/exs-blog1", """
                {"id": "exs-blog1", "name": "blog-stack", "status": "created", "repo": "https://github.com/acme/blog", "branch": "main", "path": "render.yaml",
                 "resources": [{"id": "srv-blog1", "name": "blog", "type": "web_service"}, {"id": "dpg-blogdb", "name": "blog-db", "type": "postgres"},
                               {"id": "srv-gone1", "name": "old-worker", "type": "background_worker"}]}
                """)
            .On($"{Api}/services/srv-blog1", Blog)
            .On($"{Api}/services/srv-blog1/env-vars", Env(("DATABASE_URL", $"postgresql://blog:{Password}@dpg-blogdb-a/blog")))
            .On($"{Api}/postgres", Page("postgres", BlogDb))
            .On($"{Api}/postgres/dpg-blogdb/connection-info", $$"""
                {"password": "{{Password}}", "internalConnectionString": "postgresql://blog:{{Password}}@dpg-blogdb-a/blog",
                 "externalConnectionString": "postgresql://blog:{{Password}}@dpg-blogdb-a.frankfurt-postgres.render.com/blog"}
                """));

        var project = await source.ReadAsync(Acme, "exs-blog1");

        Assert.Equal(("exs-blog1", "blog-stack"), (project.Id, project.Name));
        var blog = Assert.Single(project.Services);
        Assert.Equal(new MoveCode(null, Image: "ghcr.io/acme/blog:latest"), blog.Code);
        Assert.False(blog.Code.NeedsRepo);
        Assert.False(blog.Include);
        Assert.Contains(new MoveNote(NoteKind.Step, "Render pulled ghcr.io/acme/blog:latest with a registry login (ghcr): add that registry's login in Settings › Registries so Gitberth can pull it too."), blog.Notes);
        Assert.Contains(new MoveNote(NoteKind.Info, "It was suspended on Render: it's left out unless you tick it."), blog.Notes);
        var db = Assert.Single(project.Datastores);
        Assert.Equal(((string?)null, DataChoice.Keep, "17"), (db.Url, db.Suggested, db.Version));
        Assert.StartsWith("Render's Postgres blog-db takes no connections from outside (its access control list is empty)", db.Unreachable);
        Assert.Equal([new DatastoreUse("srv-blog1", "DATABASE_URL")], db.UsedBy);
        Assert.Contains(new MoveNote(NoteKind.Info, "The Blueprint's old-worker is gone from Render: it isn't brought over."), project.Notes);
        Assert.Contains(project.Notes, n => n.Text.StartsWith("Render made these from the repo's render.yaml (a Blueprint)", StringComparison.Ordinal));
        Assert.Contains(new MoveNote(NoteKind.Info, "Render's free Postgres blog-db expires on 10 January 2027: move it in before then."), project.Notes);
    }

    [Fact]
    public async Task A_postgres_that_lets_in_only_some_addresses_is_a_step_and_one_without_its_details_is_kept()
    {
        var notes = new List<MoveNote>();
        var limited = RenderSource.Postgres(JsonDocument.Parse("""{"id": "dpg-x", "name": "x-db", "ipAllowList": [{"cidrBlock": "203.0.113.0/24", "description": "office"}]}""").RootElement,
            JsonDocument.Parse($$"""{"externalConnectionString": "postgresql://x:{{Password}}@dpg-x-a.ohio-postgres.render.com/x?sslmode=verify-full"}""").RootElement, notes);
        Assert.Equal(($"postgresql://x:{Password}@dpg-x-a.ohio-postgres.render.com/x?sslmode=verify-full", DataChoice.Copy), (limited.Store.Url, limited.Store.Suggested));
        Assert.Contains(new MoveNote(NoteKind.Step, "Render's Postgres x-db lets in only the addresses on its access control list: add Gitberth's public address there (its Info › Networking on Render) before the move, or copying the data is refused."), notes);

        var hidden = RenderSource.Postgres(JsonDocument.Parse("""{"id": "dpg-y", "name": "y-db"}""").RootElement, null, notes);
        Assert.Equal(((string?)null, DataChoice.Keep), (hidden.Store.Url, hidden.Store.Suggested));
        Assert.Equal("Render didn't give y-db's connection details to this key: type its external connection string here to copy the data, or keep it where it is.", hidden.Store.Unreachable);
        // Its internal host still names it.
        Assert.Equal(DatastorePart.Host, RenderSource.PartOf(hidden, "DB_HOST", "dpg-y-a"));
        Assert.Equal(DatastorePart.Url, RenderSource.PartOf(hidden, "DATABASE_URL", $"postgres://y:{Password}@dpg-y-a/y"));
        Assert.Null(RenderSource.PartOf(hidden, "OTHER_URL", $"postgres://y:{Password}@db.example.com/y"));
        Assert.Null(RenderSource.PartOf(hidden, "REDIS_URL", "redis://dpg-y-a:6379"));
        // A user, database or port only by its name, when asked for the weak parts.
        var shop = RenderSource.Postgres(JsonDocument.Parse(ShopDb).RootElement, null, []);
        Assert.Null(RenderSource.PartOf(shop, "PGUSER", "shop"));
        Assert.Equal(DatastorePart.User, RenderSource.PartOf(shop, "PGUSER", "shop", weak: true));
        Assert.Null(RenderSource.PartOf(shop, "APP_NAME", "shop", weak: true));
    }

    // ---- Render's refusals; the key is never in a message ----

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, "didn't accept the token")]
    [InlineData(HttpStatusCode.Forbidden, true, "refused the token")]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, "had a problem (503)")]
    [InlineData(HttpStatusCode.BadRequest, false, "refused the request (400")]
    public async Task A_refusal_is_a_message_for_the_owner(HttpStatusCode status, bool tokenProblem, string says)
    {
        var (source, _, _) = Make(new FakeHost().Always(_ => FakeHost.Json($$$"""{"id": "refused", "message": "bad key {{{Token}}}"}""", status)));

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.TeamsAsync(Acme));

        Assert.Equal(tokenProblem, e.TokenProblem);
        Assert.Contains(says, e.Message);
        Assert.StartsWith("Render", e.Message);
        Assert.DoesNotContain(Token, e.ToString());
    }

    [Theory]
    [InlineData("srv-gone1", "The service is gone from Render: it was deleted, or the key can't see it any more.")]
    [InlineData("evm-gone1", "The project's environment is gone from Render: it was deleted, or the key can't see it any more.")]
    [InlineData("exs-gone1", "The Blueprint is gone from Render: it was deleted, or the key can't see it any more.")]
    public async Task What_is_gone_says_so(string id, string message)
    {
        var (source, _, _) = Make(new FakeHost());

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.ReadAsync(Acme, id));

        Assert.Equal(message, e.Message);
        Assert.False(e.TokenProblem);
    }

    [Fact]
    public async Task Too_many_requests_waits_as_renders_ratelimit_reset_says_and_tries_once_more()
    {
        var calls = 0;
        var (source, _, waits) = Make(new FakeHost().On($"{Api}/owners", _ =>
        {
            if (++calls > 1) return FakeHost.Json("[]");
            var answer = FakeHost.Json("""{"id": "rate_limited", "message": "rate limit exceeded"}""", HttpStatusCode.TooManyRequests);
            answer.Headers.TryAddWithoutValidation("Ratelimit-Limit", "400");
            answer.Headers.TryAddWithoutValidation("Ratelimit-Remaining", "0");
            answer.Headers.TryAddWithoutValidation("Ratelimit-Reset", "4");
            return answer;
        }));

        Assert.Empty(await source.TeamsAsync(Acme));
        Assert.Equal([TimeSpan.FromSeconds(4)], waits);
    }

    [Fact]
    public async Task The_key_and_the_secret_files_are_in_no_message_note_or_value_of_a_whole_read()
    {
        var project = await ReadShop();

        var json = JsonSerializer.Serialize(project);
        Assert.DoesNotContain(Token, json);
        Assert.DoesNotContain("SESSION_KEY", json);
        Assert.DoesNotContain(Token, Acme.ToString());
    }

    [Fact]
    public void A_values_host_is_read_from_a_url_a_host_and_port_or_a_bare_name()
    {
        Assert.Equal("shop-api", MoveVariables.HostIn("http://shop-api:10000/v1"));
        Assert.Equal("shop-api", MoveVariables.HostIn("Shop-API:10000"));
        Assert.Equal("api.railway.internal", MoveVariables.HostIn("api.railway.internal"));
        Assert.Equal("dpg-x-a", MoveVariables.HostIn($"postgres://u:{Password}@dpg-x-a/db"));
        Assert.Null(MoveVariables.HostIn("10000"));
        Assert.Null(MoveVariables.HostIn("hello world"));
        Assert.Null(MoveVariables.HostIn("/var/data"));
        Assert.Null(MoveVariables.HostIn("shop-api:"));
        Assert.Null(MoveVariables.HostIn(""));
    }
}
