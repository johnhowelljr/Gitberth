using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Hosts;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Move in from Railway: the token's workspaces and every page of a workspace's projects (each row with its repo and its
/// services); a project's production environment read whole through its config (a web service with domains, replicas,
/// limits and a volume, a private Docker service the web one reaches by its private name, a Nixpacks worker, a cron job;
/// their variables as Railway resolves them, references to the Postgres, its parts, the Redis and the MySQL pointing at
/// them, the private name at the service, a sealed one a box; the shared variables for the services that reference them;
/// the Postgres copied through its public address, the Redis a new, empty one, the MySQL kept and reached by its public
/// address); a Website, an image, a command-line deploy, a ClickHouse and a Postgres with Public Access off; Railway's
/// refusals (as statuses and as errors in a 200), its rate limit, and the token never in a message. Every answer is
/// canned, in Railway's own GraphQL shapes.
/// </summary>
public sealed class RailwaySourceTests
{
    private const string Token = "test-token-not-real-railway";
    private const string Graph = "/graphql/v2";
    private static readonly HostAccess Acme = new(HostKind.Railway, Token, "ws-acme");

    private static (RailwaySource Source, FakeHost Host, List<TimeSpan> Waits) Make(FakeHost? host = null)
    {
        host ??= new FakeHost();
        var source = new RailwaySource(host.Client(RailwaySource.ApiBase));
        var waits = new List<TimeSpan>();
        source.Api.Wait = (time, _) =>
        {
            waits.Add(time);
            return Task.CompletedTask;
        };
        return (source, host, waits);
    }

    /// <summary>
    /// Railway's GraphQL API, canned: each operation's whole answer by its name (query Projects…), made from the request's
    /// variables. An operation not set up is Railway's answer to a field it doesn't have (400, with errors).
    /// </summary>
    private sealed class Railway
    {
        private readonly Dictionary<string, Func<JsonElement, string>> _answers = new(StringComparer.Ordinal);

        /// <summary>The operations asked, in order.</summary>
        public List<string> Operations { get; } = [];

        /// <summary>Each request's variables, in order.</summary>
        public List<JsonElement> Variables { get; } = [];

        /// <summary>Each request's Authorization scheme and content type, in order.</summary>
        public List<(string? Scheme, string? ContentType)> Headers { get; } = [];

        public Railway On(string operation, Func<JsonElement, string> answer)
        {
            _answers[operation] = answer;
            return this;
        }

        public Railway On(string operation, string json) => On(operation, _ => json);

        public FakeHost Host() => new FakeHost().On(Graph, Answer, "POST");

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            Headers.Add((request.Headers.Authorization?.Scheme, request.Content?.Headers.ContentType?.MediaType));
            using var doc = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
            var query = doc.RootElement.GetProperty("query").GetString()!.TrimStart();
            var name = new string(query["query".Length..].TrimStart().TakeWhile(char.IsLetter).ToArray());
            Operations.Add(name);
            var variables = doc.RootElement.TryGetProperty("variables", out var v) ? v.Clone() : default;
            Variables.Add(variables);
            return _answers.TryGetValue(name, out var answer)
                ? FakeHost.Json(answer(variables))
                : FakeHost.Json($$"""{"errors": [{"message": "Cannot query field \"{{name}}\" on type \"Query\"."}]}""", HttpStatusCode.BadRequest);
        }
    }

    // The Variables answer: each service's ($s0…) variables resolved (s0) and as written (r0), and the shared ones.
    private static Func<JsonElement, string> VariablesFrom(Dictionary<string, Dictionary<string, string>> rendered, Dictionary<string, Dictionary<string, string>> raw) =>
        variables =>
        {
            static JsonObject MapOf(Dictionary<string, Dictionary<string, string>> maps, string id)
            {
                var map = new JsonObject();
                if (maps.TryGetValue(id, out var m))
                    foreach (var (key, value) in m) map[key] = value;
                return map;
            }
            var data = new JsonObject { ["shared"] = MapOf(rendered, "shared"), ["sharedRaw"] = MapOf(raw, "shared") };
            foreach (var p in variables.EnumerateObject())
                if (p.Name.Length > 1 && p.Name[0] == 's' && char.IsAsciiDigit(p.Name[1]))
                {
                    data[p.Name] = MapOf(rendered, p.Value.GetString()!);
                    data["r" + p.Name[1..]] = MapOf(raw, p.Value.GetString()!);
                }
            return new JsonObject { ["data"] = data }.ToJsonString();
        };

    // What each service's variables are as written: the config's values (a sealed one has none), and the shared ones.
    private static Dictionary<string, Dictionary<string, string>> RawFrom(string config)
    {
        using var doc = JsonDocument.Parse(config);
        var raw = new Dictionary<string, Dictionary<string, string>>();
        void Take(string id, JsonElement vars)
        {
            var map = raw[id] = [];
            foreach (var v in vars.EnumerateObject())
                if (v.Value.ValueKind == JsonValueKind.Object && v.Value.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String) map[v.Name] = value.GetString()!;
        }
        foreach (var s in doc.RootElement.GetProperty("services").EnumerateObject())
            if (s.Value.TryGetProperty("variables", out var vars)) Take(s.Name, vars);
        if (doc.RootElement.TryGetProperty("sharedVariables", out var shared)) Take("shared", shared);
        return raw;
    }

    private static string EnvironmentAnswer(string id, string name, string config) =>
        $$"""{"data": {"environment": {"id": "{{id}}", "name": "{{name}}", "config": """ + config + "}}}";

    // ---- the shop project: a web service, a private one, a worker, a cron job, Postgres, Redis and MySQL ----

    private const string ShopProject = """
        {"data": {"project": {"id": "prj-shop", "name": "shop", "workspaceId": "ws-acme", "baseEnvironmentId": "env-prod", "updatedAt": "2026-12-01T10:00:00.000Z",
          "services": {"edges": [
            {"node": {"id": "svc-web", "name": "web"}}, {"node": {"id": "svc-api", "name": "api"}}, {"node": {"id": "svc-worker", "name": "worker"}},
            {"node": {"id": "svc-nightly", "name": "nightly"}}, {"node": {"id": "svc-pg", "name": "Postgres"}}, {"node": {"id": "svc-redis", "name": "Redis"}},
            {"node": {"id": "svc-mysql", "name": "MySQL"}}, {"node": {"id": "svc-old", "name": "old-admin"}}]},
          "environments": {"edges": [
            {"node": {"id": "env-staging", "name": "staging", "isEphemeral": false}}, {"node": {"id": "env-prod", "name": "production", "isEphemeral": false}},
            {"node": {"id": "env-pr12", "name": "shop-pr-12", "isEphemeral": true}}]},
          "volumes": {"edges": [{"node": {"id": "vol-uploads", "name": "uploads"}}, {"node": {"id": "vol-pg", "name": "postgres-volume"}}]}}}}
        """;

    private const string ShopConfig = """
        {"services": {
          "svc-web": {
            "source": {"repo": "acme/shop", "branch": "main", "rootDirectory": "/apps/web", "checkSuites": true},
            "build": {"builder": "RAILPACK", "buildCommand": "npm run build", "watchPatterns": ["/apps/web/**", "/packages/ui/**", "!**/*.md"]},
            "deploy": {"startCommand": "npm start", "preDeployCommand": ["npm run migrate"], "healthcheckPath": "/healthz", "restartPolicyType": "ON_FAILURE",
              "multiRegionConfig": {"us-west2": {"numReplicas": 2}}, "limitOverride": {"containers": {"cpu": 2, "memoryBytes": 2147483648}}, "sleepApplication": false},
            "networking": {"serviceDomains": {"web-production.up.railway.app": {"port": 8080}},
              "customDomains": {"www.shop.example.com": {"port": 8080}, "shop.example.com": {"port": 8080}}, "privateNetworkEndpoint": "web"},
            "volumeMounts": {"vol-uploads": {"mountPath": "/data"}},
            "variables": {
              "DATABASE_URL": {"value": "${{Postgres.DATABASE_URL}}"},
              "REDIS_URL": {"value": "${{Redis.REDIS_URL}}"},
              "API_URL": {"value": "http://${{api.RAILWAY_PRIVATE_DOMAIN}}:${{api.PORT}}"},
              "NEXT_PUBLIC_SITE_URL": {"value": "https://${{RAILWAY_PUBLIC_DOMAIN}}"},
              "STRIPE_SECRET_KEY": {"isSealed": true},
              "SENTRY_DSN": {"value": "${{shared.SENTRY_DSN}}"},
              "MYSQL_URL": {"value": "${{MySQL.MYSQL_URL}}"},
              "NODE_VERSION": {"value": "22.11.0"},
              "LOG_LEVEL": {"value": "info"}}},
          "svc-api": {
            "source": {"repo": "acme/shop", "branch": "main", "rootDirectory": "apps/api"},
            "build": {"builder": "DOCKERFILE", "dockerfilePath": "apps/api/Dockerfile.prod"},
            "deploy": {"startCommand": "./server --port 3000", "preDeployCommand": "./server migrate"},
            "networking": {"privateNetworkEndpoint": "api", "tcpProxies": {"3000": {}}},
            "variables": {
              "PORT": {"value": "3000"},
              "PGHOST": {"value": "${{Postgres.PGHOST}}"}, "PGPORT": {"value": "${{Postgres.PGPORT}}"}, "PGUSER": {"value": "${{Postgres.PGUSER}}"},
              "PGPASSWORD": {"value": "${{Postgres.PGPASSWORD}}"}, "PGDATABASE": {"value": "${{Postgres.PGDATABASE}}"},
              "API_KEY": {"value": "test-value-not-real"},
              "SENTRY_DSN": {"value": "${{shared.SENTRY_DSN}}"}}},
          "svc-worker": {
            "source": {"repo": "acme/shop", "branch": "main"},
            "build": {"builder": "NIXPACKS", "nixpacksPlan": {"phases": {"setup": {"nixPkgs": ["ffmpeg"]}}}},
            "deploy": {"startCommand": "celery -A shop worker", "sleepApplication": true},
            "networking": {"privateNetworkEndpoint": "worker"},
            "variables": {
              "QUEUE_URL": {"value": "${{Redis.REDIS_URL}}"},
              "ERROR_DSN": {"value": "${{shared.SENTRY_DSN}}"},
              "API_KEY": {"value": "${{api.API_KEY}}"}}},
          "svc-nightly": {
            "source": {"repo": "acme/shop", "branch": "main"},
            "deploy": {"startCommand": "node scripts/nightly.js", "cronSchedule": "0 3 * * *"},
            "variables": {"DATABASE_URL": {"value": "${{Postgres.DATABASE_URL}}"}}},
          "svc-pg": {
            "source": {"image": "ghcr.io/railwayapp-templates/postgres-ssl:17"},
            "databaseSpec": {"protocol": "postgres", "credentials": {"user": "postgres", "password": "not-a-real-password", "database": "railway"}},
            "networking": {"privateNetworkEndpoint": "postgres", "tcpProxies": {"5432": {}}},
            "volumeMounts": {"vol-pg": {"mountPath": "/var/lib/postgresql/data"}}},
          "svc-redis": {"source": {"image": "redis:8.2.1"}, "networking": {"privateNetworkEndpoint": "redis"}},
          "svc-mysql": {"source": {"image": "mysql:9.4"}, "networking": {"privateNetworkEndpoint": "mysql", "tcpProxies": {"3306": {}}}},
          "svc-gone": {"isDeleted": true}},
         "sharedVariables": {"SENTRY_DSN": {"value": "https://public@sentry.example.com/1"}, "UNUSED_FLAG": {"value": "on"}},
         "volumes": {"vol-uploads": {"sizeMB": 5000, "region": "us-west2"}, "vol-pg": {"sizeMB": 5000}},
         "buckets": {"bkt-1": {"region": "us-west2"}}}
        """;

    private const string PgPrivate = "postgresql://postgres:not-a-real-password@postgres.railway.internal:5432/railway";
    private const string PgPublic = "postgresql://postgres:not-a-real-password@roundhouse.proxy.rlwy.net:41234/railway";
    private const string RedisPrivate = "redis://default:not-a-real-password@redis.railway.internal:6379";
    private const string MySqlPrivate = "mysql://root:not-a-real-password@mysql.railway.internal:3306/railway";
    private const string MySqlPublic = "mysql://root:not-a-real-password@shinkansen.proxy.rlwy.net:52345/railway";
    private const string Dsn = "https://public@sentry.example.com/1";

    private static readonly Dictionary<string, Dictionary<string, string>> ShopRendered = new()
    {
        ["svc-web"] = new()
        {
            ["DATABASE_URL"] = PgPrivate, ["REDIS_URL"] = RedisPrivate, ["API_URL"] = "http://api.railway.internal:3000",
            ["NEXT_PUBLIC_SITE_URL"] = "https://web-production.up.railway.app", ["SENTRY_DSN"] = Dsn, ["MYSQL_URL"] = MySqlPrivate,
            ["NODE_VERSION"] = "22.11.0", ["LOG_LEVEL"] = "info", ["PORT"] = "8080",
            ["RAILWAY_PUBLIC_DOMAIN"] = "web-production.up.railway.app", ["RAILWAY_PRIVATE_DOMAIN"] = "web.railway.internal",
            ["RAILWAY_ENVIRONMENT_NAME"] = "production", ["RAILWAY_PROJECT_NAME"] = "shop", ["RAILWAY_SERVICE_NAME"] = "web",
        },
        ["svc-api"] = new()
        {
            ["PORT"] = "3000", ["PGHOST"] = "postgres.railway.internal", ["PGPORT"] = "5432", ["PGUSER"] = "postgres", ["PGPASSWORD"] = "not-a-real-password",
            ["PGDATABASE"] = "railway", ["API_KEY"] = "test-value-not-real", ["SENTRY_DSN"] = Dsn, ["RAILWAY_PRIVATE_DOMAIN"] = "api.railway.internal",
        },
        ["svc-worker"] = new()
        {
            ["QUEUE_URL"] = RedisPrivate, ["ERROR_DSN"] = Dsn, ["API_KEY"] = "test-value-not-real", ["RAILWAY_PRIVATE_DOMAIN"] = "worker.railway.internal",
        },
        ["svc-nightly"] = new() { ["DATABASE_URL"] = PgPrivate, ["RAILWAY_PRIVATE_DOMAIN"] = "nightly.railway.internal" },
        ["svc-pg"] = new()
        {
            ["DATABASE_URL"] = PgPrivate, ["DATABASE_PUBLIC_URL"] = PgPublic, ["PGHOST"] = "postgres.railway.internal", ["PGPORT"] = "5432",
            ["PGUSER"] = "postgres", ["PGPASSWORD"] = "not-a-real-password", ["PGDATABASE"] = "railway", ["POSTGRES_PASSWORD"] = "not-a-real-password",
            ["RAILWAY_TCP_PROXY_DOMAIN"] = "roundhouse.proxy.rlwy.net", ["RAILWAY_TCP_PROXY_PORT"] = "41234", ["RAILWAY_PRIVATE_DOMAIN"] = "postgres.railway.internal",
        },
        ["svc-redis"] = new()
        {
            ["REDIS_URL"] = RedisPrivate, ["REDIS_PUBLIC_URL"] = "redis://default:not-a-real-password@:", ["REDISHOST"] = "redis.railway.internal",
        },
        ["svc-mysql"] = new()
        {
            ["MYSQL_URL"] = MySqlPrivate, ["MYSQL_PUBLIC_URL"] = MySqlPublic, ["MYSQLHOST"] = "mysql.railway.internal",
            ["RAILWAY_TCP_PROXY_DOMAIN"] = "shinkansen.proxy.rlwy.net", ["RAILWAY_TCP_PROXY_PORT"] = "52345",
        },
        ["shared"] = new() { ["SENTRY_DSN"] = Dsn, ["UNUSED_FLAG"] = "on" },
    };

    private static Railway Shop() => new Railway()
        .On("Project", ShopProject)
        .On("Environment", EnvironmentAnswer("env-prod", "production", ShopConfig))
        .On("Variables", VariablesFrom(ShopRendered, RawFrom(ShopConfig)));

    private static async Task<MoveProject> ReadShop() => await Make(Shop().Host()).Source.ReadAsync(Acme, "prj-shop");

    private static MoveService ServiceOf(MoveProject project, string key) => project.Services.Single(s => s.Key == key);

    private static MoveVariable VariableOf(MoveService service, string key) => service.Variables.Single(v => v.Key == key);

    // ---- what the page shows of the host ----

    [Fact]
    public void It_says_where_to_make_a_token_and_that_railways_have_full_access()
    {
        var (source, _, _) = Make();
        Assert.Equal((HostKind.Railway, "Railway"), (source.Host, source.Name));
        Assert.Equal("https://railway.com/account/tokens", source.TokenPage);
        Assert.Contains("account token", source.TokenHelp);
        Assert.Contains("workspace token", source.TokenHelp);
        Assert.Contains("full access", source.TokenHelp);
        Assert.Contains("uses it once and forgets it", source.TokenHelp);
    }

    [Fact]
    public void It_is_registered_as_a_typed_client_with_railways_api_and_gitberths_user_agent()
    {
        var services = new ServiceCollection();
        MoveSources.AddMoveSource<RailwaySource>(services, RailwaySource.ApiBase);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<RailwaySource>(Assert.Single(provider.GetServices<IMoveSource>()));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(RailwaySource));
        Assert.Equal(new Uri("https://backboard.railway.com/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal($"Gitberth/{AppVersion.Number}", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    // ---- workspaces and projects ----

    [Fact]
    public async Task Workspaces_are_the_ones_the_token_reaches_and_one_is_nothing_to_pick()
    {
        var railway = new Railway().On("Workspaces", """{"data": {"apiToken": {"workspaces": [{"id": "ws-acme", "name": "Acme"}, {"id": "ws-pat", "name": "Pat's Projects"}]}}}""");
        var (source, host, _) = Make(railway.Host());

        Assert.Equal([new HostTeam("ws-acme", "Acme"), new HostTeam("ws-pat", "Pat's Projects")], await source.TeamsAsync(Acme));
        Assert.Equal([$"POST {Graph}"], host.Asked);
        Assert.Equal([Token], host.Tokens);
        Assert.Equal([("Bearer", "application/json")], railway.Headers);

        var (alone, _, _) = Make(new Railway().On("Workspaces", """{"data": {"apiToken": {"workspaces": [{"id": "ws-acme", "name": "Acme"}]}}}""").Host());
        Assert.Empty(await alone.TeamsAsync(Acme));
    }

    [Fact]
    public async Task An_api_without_apitoken_lists_the_accounts_own_workspaces()
    {
        var railway = new Railway().On("Me", """{"data": {"me": {"workspaces": [{"id": "ws-acme", "name": "Acme"}, {"id": "ws-lab", "name": "Lab"}]}}}""");
        var (source, _, _) = Make(railway.Host());

        Assert.Equal([new HostTeam("ws-acme", "Acme"), new HostTeam("ws-lab", "Lab")], await source.TeamsAsync(Acme));
        Assert.Equal(["Workspaces", "Me"], railway.Operations);
    }

    private const string ProjectsPage1 = """
        {"data": {"projects": {"edges": [{"node": {"id": "prj-shop", "name": "shop", "updatedAt": "2026-12-01T10:00:00.000Z",
          "services": {"edges": [{"node": {"id": "svc-web", "name": "web"}}, {"node": {"id": "svc-api", "name": "api"}}, {"node": {"id": "svc-pg", "name": "Postgres"}}]},
          "environments": {"edges": [
            {"node": {"id": "env-pr1", "name": "shop-pr-1", "isEphemeral": true, "serviceInstances": {"edges": [{"node": {"serviceId": "svc-web", "source": {"repo": "acme/fork", "image": null}}}]}}},
            {"node": {"id": "env-prod", "name": "production", "isEphemeral": false, "serviceInstances": {"edges": [
              {"node": {"serviceId": "svc-pg", "source": {"repo": null, "image": "ghcr.io/railwayapp-templates/postgres-ssl:17"}}},
              {"node": {"serviceId": "svc-web", "source": {"repo": "acme/shop", "image": null}}}]}}}]}}}],
          "pageInfo": {"hasNextPage": true, "endCursor": "cur-1"}}}}
        """;

    private const string ProjectsPage2 = """
        {"data": {"projects": {"edges": [{"node": {"id": "prj-blog", "name": "blog", "updatedAt": "2026-11-01T09:30:00.000Z",
          "services": {"edges": [{"node": {"id": "s1", "name": "a"}}, {"node": {"id": "s2", "name": "b"}}, {"node": {"id": "s3", "name": "c"}}, {"node": {"id": "s4", "name": "d"}},
            {"node": {"id": "s5", "name": "e"}}]},
          "environments": {"edges": [{"node": {"id": "env-b", "name": "production", "isEphemeral": false, "serviceInstances": {"edges": [
            {"node": {"serviceId": "s1", "source": {"repo": null, "image": "ghost:5"}}}]}}}]}}}],
          "pageInfo": {"hasNextPage": false, "endCursor": "cur-2"}}}}
        """;

    [Fact]
    public async Task Every_page_of_a_workspaces_projects_comes_with_their_repo_and_services()
    {
        var railway = new Railway().On("Projects", v => v.GetProperty("after").ValueKind == JsonValueKind.Null ? ProjectsPage1 : ProjectsPage2);
        var (source, _, _) = Make(railway.Host());

        var rows = await source.ProjectsAsync(Acme);

        Assert.Equal([
            new RemoteProject("prj-blog", "blog", null, "5 services", new DateTime(2026, 11, 1, 9, 30, 0, DateTimeKind.Utc)),
            new RemoteProject("prj-shop", "shop", "https://github.com/acme/shop", "web, api and Postgres", new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc)),
        ], rows);
        Assert.Equal(["Projects", "Projects"], railway.Operations);
        Assert.Equal(("ws-acme", null, "cur-1"), (railway.Variables[0].GetProperty("workspaceId").GetString(), railway.Variables[0].GetProperty("after").GetString(),
            railway.Variables[1].GetProperty("after").GetString()));
    }

    [Fact]
    public async Task With_no_workspace_picked_the_tokens_one_is_read()
    {
        var railway = new Railway()
            .On("Workspaces", """{"data": {"apiToken": {"workspaces": [{"id": "ws-solo", "name": "Solo"}]}}}""")
            .On("Projects", """{"data": {"projects": {"edges": [], "pageInfo": {"hasNextPage": false, "endCursor": null}}}}""");
        var (source, _, _) = Make(railway.Host());

        Assert.Empty(await source.ProjectsAsync(Acme with { Team = null }));
        Assert.Equal(["Workspaces", "Projects"], railway.Operations);
        Assert.Equal("ws-solo", railway.Variables[1].GetProperty("workspaceId").GetString());
    }

    // ---- a project's production environment ----

    [Fact]
    public async Task The_production_environment_comes_over_as_its_services_with_their_code_builds_and_commands()
    {
        var railway = Shop();
        var (source, _, _) = Make(railway.Host());

        var project = await source.ReadAsync(Acme, "prj-shop");

        Assert.Equal((HostKind.Railway, "prj-shop", "shop"), (project.Host, project.Id, project.Name));
        Assert.Equal(["Project", "Environment", "Variables"], railway.Operations);
        Assert.Equal(("env-prod", "prj-shop"), (railway.Variables[1].GetProperty("id").GetString(), railway.Variables[1].GetProperty("projectId").GetString()));
        // Every service's variables in one request, the databases' too (their public address is one of them).
        Assert.Equal(["svc-web", "svc-api", "svc-worker", "svc-nightly", "svc-pg", "svc-redis", "svc-mysql"],
            Enumerable.Range(0, 7).Select(i => railway.Variables[2].GetProperty($"s{i}").GetString()));
        Assert.False(railway.Variables[2].TryGetProperty("s7", out _));
        Assert.Equal([("svc-web", "web", ServiceRole.Web), ("svc-api", "api", ServiceRole.Private), ("svc-worker", "worker", ServiceRole.Worker),
            ("svc-nightly", "nightly", ServiceRole.Cron)], project.Services.Select(s => (s.Key, s.Name, s.Role)));

        var web = ServiceOf(project, "svc-web");
        Assert.Equal(new MoveCode("https://github.com/acme/shop", "main", "apps/web"), web.Code);
        Assert.Equal(new BuildSettings { BuildCommand = "npm run build", StartCommand = "npm start", NodeVersion = "22" }, web.Build);
        Assert.Equal((8080, "/healthz", "npm run migrate", true), (web.Port, web.HealthPath, web.ReleaseCommand, web.AutoDeploy));
        Assert.Equal(("/apps/web/**\n/packages/ui/**", "**/*.md"), (web.WatchPaths, web.IgnoredPaths));
        Assert.Equal((2048, 2.0, 2, "us-west2"), (web.MemoryMb, web.Cpus, web.Instances, web.Region));
        Assert.Equal([new MoveVolume("/data", 5, "uploads")], web.Volumes);
        Assert.Equal(["web.railway.internal"], web.PrivateHosts);
        Assert.Equal([
            new MoveNote(NoteKind.Step, "NEXT_PUBLIC_SITE_URL is made from its address on Railway (web-production.up.railway.app), which stays there: once it runs here, give NEXT_PUBLIC_SITE_URL its address here."),
            new MoveNote(NoteKind.Info, "Railway ran 2 replicas of it (2 in us-west2): here it runs once."),
            new MoveNote(NoteKind.Info, "Railway waited for the repo's GitHub checks to pass before it deployed a commit: here a push deploys it at once."),
            new MoveNote(NoteKind.Info, "web-production.up.railway.app is Railway's own address: it stays there."),
            new MoveNote(NoteKind.Step, "Railway's volume uploads at /data (5 GB) comes over as an empty volume: its files don't. Copy them by hand (from the service on Railway, then into the app's volume here) before the app needs them."),
        ], web.Notes);

        var api = ServiceOf(project, "svc-api");
        Assert.Equal(new MoveCode("https://github.com/acme/shop", "main", "apps/api"), api.Code);
        Assert.Equal(new BuildSettings { DockerfilePath = "Dockerfile.prod" }, api.Build);
        Assert.Equal((3000, null, "./server migrate"), (api.Port, api.HealthPath, api.ReleaseCommand));
        Assert.Equal(["api.railway.internal"], api.PrivateHosts);
        Assert.Empty(api.Domains);
        Assert.Equal([
            new MoveNote(NoteKind.Step, "Railway started it with `./server --port 3000` in place of its Dockerfile's CMD: set that as the app's Command in its settings here, as the repo's Dockerfile says how it starts."),
            new MoveNote(NoteKind.Cant, "Railway's TCP proxy to its port 3000 doesn't come over: here an app is reached through its domains and on the LAN."),
        ], api.Notes);

        var worker = ServiceOf(project, "svc-worker");
        Assert.Equal(new MoveCode("https://github.com/acme/shop", "main"), worker.Code);
        Assert.Equal(new BuildSettings { StartCommand = "celery -A shop worker" }, worker.Build);
        Assert.Null(worker.Port);
        Assert.Equal([NoteKind.Info, NoteKind.Cant, NoteKind.Info], worker.Notes.Select(n => n.Kind));
        Assert.Contains("Nixpacks plan", worker.Notes[1].Text);
        Assert.Equal("Railway let it sleep when no one used it: here it runs all the time.", worker.Notes[2].Text);

        var nightly = ServiceOf(project, "svc-nightly");
        Assert.Equal(new BuildSettings(), nightly.Build);
        Assert.Equal([new MoveSchedule("nightly", "0 3 * * *", "node scripts/nightly.js")], nightly.Schedules);
        Assert.Empty(nightly.PrivateHosts);
    }

    [Fact]
    public async Task Variables_come_resolved_and_their_references_point_at_the_databases_and_the_private_service()
    {
        var project = await ReadShop();
        var web = ServiceOf(project, "svc-web");

        // The shared variable the service takes as it is comes from Gitberth's shared variables, not as its own.
        Assert.Equal(["DATABASE_URL", "REDIS_URL", "API_URL", "NEXT_PUBLIC_SITE_URL", "STRIPE_SECRET_KEY", "MYSQL_URL", "NODE_VERSION", "LOG_LEVEL"], web.Variables.Select(v => v.Key));
        var database = VariableOf(web, "DATABASE_URL");
        Assert.Equal((PgPrivate, "svc-pg", true, false), (database.Value, database.PointsAt, database.Secret, database.Unreadable));
        Assert.Equal("svc-redis", VariableOf(web, "REDIS_URL").PointsAt);
        var api = VariableOf(web, "API_URL");
        Assert.Equal(("http://api.railway.internal:3000", "svc-api", false), (api.Value, api.PointsAt, api.Secret));
        var site = VariableOf(web, "NEXT_PUBLIC_SITE_URL");
        Assert.Equal(("https://web-production.up.railway.app", null, true), (site.Value, site.PointsAt, site.BuildTime));
        var stripe = VariableOf(web, "STRIPE_SECRET_KEY");
        Assert.Equal((null, true, true), (stripe.Value, stripe.Unreadable, stripe.Secret));
        Assert.Equal("Railway sealed it, so its value is never shown again: type it here, or leave it out.", stripe.Note);
        // A MySQL that stays on Railway is reached by its public address: the private one doesn't reach it from here.
        var mysql = VariableOf(web, "MYSQL_URL");
        Assert.Equal((MySqlPublic, "svc-mysql", true), (mysql.Value, mysql.PointsAt, mysql.Secret));
        Assert.Equal("Railway's private address for MySQL doesn't reach it from here: this is its public one (Public Access is on).", mysql.Note);
        Assert.Equal(("22.11.0", null), (VariableOf(web, "NODE_VERSION").Value, VariableOf(web, "NODE_VERSION").PointsAt));
        Assert.All(web.Variables, v => Assert.Equal(EnvScope.All, v.Scope));

        // The parts of the Postgres, by their references.
        var apiService = ServiceOf(project, "svc-api");
        Assert.Equal(["PORT", "PGHOST", "PGPORT", "PGUSER", "PGPASSWORD", "PGDATABASE", "API_KEY"], apiService.Variables.Select(v => v.Key));
        Assert.All(apiService.Variables.Where(v => v.Key.StartsWith("PG", StringComparison.Ordinal)), v => Assert.Equal("svc-pg", v.PointsAt));
        Assert.Equal(("postgres.railway.internal", true), (VariableOf(apiService, "PGHOST").Value, VariableOf(apiService, "PGPASSWORD").Secret));

        // Copied from a shared variable under another name, or from another service's variable: its value, with where it's from.
        var worker = ServiceOf(project, "svc-worker");
        Assert.Equal("svc-redis", VariableOf(worker, "QUEUE_URL").PointsAt);
        Assert.Equal((Dsn, "From Railway's shared variable SENTRY_DSN."), (VariableOf(worker, "ERROR_DSN").Value, VariableOf(worker, "ERROR_DSN").Note));
        Assert.Equal(("test-value-not-real", null, "From api's API_KEY on Railway."),
            (VariableOf(worker, "API_KEY").Value, VariableOf(worker, "API_KEY").PointsAt, VariableOf(worker, "API_KEY").Note));
        Assert.True(VariableOf(worker, "API_KEY").Secret);

        Assert.Equal("svc-pg", VariableOf(ServiceOf(project, "svc-nightly"), "DATABASE_URL").PointsAt);
        // Railway's own variables, and the PORT it set, aren't any app's.
        Assert.DoesNotContain(project.Services.SelectMany(s => s.Variables), v => v.Key.StartsWith("RAILWAY_", StringComparison.Ordinal));
        Assert.DoesNotContain(web.Variables, v => v.Key == "PORT");
    }

    [Fact]
    public async Task The_postgres_is_copied_through_its_public_address_redis_starts_empty_and_mysql_stays()
    {
        var project = await ReadShop();

        Assert.Equal(["svc-pg", "svc-redis", "svc-mysql"], project.Datastores.Select(d => d.Key));
        var pg = project.Datastores[0];
        Assert.Equal((DatastoreKind.Postgres, "Postgres", "17", DataChoice.Copy, null), (pg.Kind, pg.Name, pg.Version, pg.Suggested, pg.Unreachable));
        Assert.Equal(PgPublic + "?sslmode=require", pg.Url);
        Assert.Equal([
            new DatastoreUse("svc-web", "DATABASE_URL"),
            new DatastoreUse("svc-api", "PGHOST", DatastorePart.Host), new DatastoreUse("svc-api", "PGPORT", DatastorePart.Port),
            new DatastoreUse("svc-api", "PGUSER", DatastorePart.User), new DatastoreUse("svc-api", "PGPASSWORD", DatastorePart.Password),
            new DatastoreUse("svc-api", "PGDATABASE", DatastorePart.Database),
            new DatastoreUse("svc-nightly", "DATABASE_URL"),
        ], pg.UsedBy);

        var redis = project.Datastores[1];
        Assert.Equal((DatastoreKind.Redis, "8", DataChoice.Empty, null, null), (redis.Kind, redis.Version, redis.Suggested, redis.Url, redis.Unreachable));
        Assert.Equal([new DatastoreUse("svc-web", "REDIS_URL"), new DatastoreUse("svc-worker", "QUEUE_URL")], redis.UsedBy);

        var mysql = project.Datastores[2];
        Assert.Equal((DatastoreKind.MySql, "9", DataChoice.Keep, null), (mysql.Kind, mysql.Version, mysql.Suggested, mysql.Url));
        Assert.Equal("Gitberth doesn't make MySQL databases yet: MySQL stays on Railway.", mysql.Unreachable);
        Assert.Equal([new DatastoreUse("svc-web", "MYSQL_URL")], mysql.UsedBy);
    }

    [Fact]
    public async Task Shared_variables_are_for_the_services_that_reference_them_and_one_none_does_is_left_out()
    {
        var project = await ReadShop();

        Assert.Equal(["SENTRY_DSN", "UNUSED_FLAG"], project.Shared.Select(v => v.Key));
        var dsn = project.Shared[0];
        Assert.Equal((Dsn, true, "From Railway's shared variables, which web and api reference."), (dsn.Value, dsn.Include, dsn.Note));
        Assert.Equal(["svc-web", "svc-api"], dsn.UsedBy);
        var unused = project.Shared[1];
        Assert.Equal(("on", false), (unused.Value, unused.Include));
        Assert.Empty(unused.UsedBy);
        Assert.Equal("From Railway's shared variables: no service here references it, so it's left out unless you tick it.", unused.Note);
    }

    [Fact]
    public async Task Custom_domains_come_over_and_what_doesnt_is_a_note()
    {
        var project = await ReadShop();

        var web = ServiceOf(project, "svc-web");
        Assert.Equal([("www.shop.example.com", false), ("shop.example.com", true)], web.Domains.Select(d => (d.Hostname, d.Main)));
        Assert.All(web.Domains, d => Assert.Null(d.RedirectTo));
        Assert.Equal([
            new MoveNote(NoteKind.Info, "Railway's staging environment doesn't come over: only production's services, variables and domains do. A preview of a branch here can take its place."),
            new MoveNote(NoteKind.Info, "Railway made an environment for each pull request: the apps' previews here can take their place."),
            new MoveNote(NoteKind.Info, "old-admin isn't in Railway's production environment: it doesn't come over."),
            new MoveNote(NoteKind.Info, "Redis comes over as a new, empty Redis: its data stays on Railway."),
            new MoveNote(NoteKind.Info, "MySQL stays on Railway: Gitberth doesn't make MySQL databases yet."),
            new MoveNote(NoteKind.Info, "Railway's shared variables come over as Gitberth's shared variables, for the apps that referenced them."),
            new MoveNote(NoteKind.Info, "Railway's own variables (RAILWAY_ENVIRONMENT_NAME, RAILWAY_PRIVATE_DOMAIN, RAILWAY_PROJECT_NAME, RAILWAY_PUBLIC_DOMAIN…) don't come over: " +
                "Gitberth doesn't set them. If an app reads one, add it here with the value it should have now."),
            new MoveNote(NoteKind.Cant, "The project's storage bucket doesn't come over: Gitberth has no buckets. Copy its files to S3-compatible storage the apps reach from here, and give them its address."),
        ], project.Notes);
    }

    // ---- a Website, an image, a command-line deploy, a ClickHouse and a Postgres with Public Access off ----

    private const string LabProject = """
        {"data": {"project": {"id": "prj-lab", "name": "lab", "baseEnvironmentId": "env-main",
          "services": {"edges": [{"node": {"id": "svc-docs", "name": "docs"}}, {"node": {"id": "svc-admin", "name": "admin"}}, {"node": {"id": "svc-bot", "name": "bot"}},
            {"node": {"id": "svc-search", "name": "search"}}, {"node": {"id": "svc-db", "name": "db"}}, {"node": {"id": "svc-clicks", "name": "clicks"}}]},
          "environments": {"edges": [{"node": {"id": "env-main", "name": "main", "isEphemeral": false}}]},
          "volumes": {"edges": []}}}}
        """;

    private const string LabConfig = """
        {"services": {
          "svc-docs": {
            "source": {"repo": "https://github.com/acme/docs.git", "branch": "trunk", "rootDirectory": "site"},
            "build": {"buildCommand": "npm run build"},
            "website": {"static": "dist", "fallback": "index.html"},
            "networking": {"customDomains": {"docs.example.com": {}}},
            "variables": {"SEARCH_URL": {"value": "https://search.example.com"}}},
          "svc-admin": {
            "source": {"image": "ghcr.io/acme/admin:2.1"},
            "deploy": {"registryCredentials": {"username": "acme", "password": "not-a-real-password"}, "healthcheckType": "TCP"},
            "networking": {"serviceDomains": {"admin-production.up.railway.app": {"port": 9000}}}},
          "svc-bot": {
            "deploy": {"startCommand": "python bot.py"},
            "variables": {"DATABASE_URL": {"value": "${{db.DATABASE_URL}}"}, "CLICKHOUSE_URL": {"value": "${{clicks.CLICKHOUSE_URL}}"},
              "SEARCH_HOST": {"value": "${{shared.SEARCH_HOST}}"}}},
          "svc-search": {"source": {"repo": "acme/search"}, "deploy": {"startCommand": "./search"}, "networking": {"privateNetworkEndpoint": "search"}},
          "svc-db": {"source": {"image": "postgres:16"}, "networking": {"privateNetworkEndpoint": "db"}},
          "svc-clicks": {"source": {"image": "clickhouse/clickhouse-server:24"}, "databaseSpec": {"protocol": "clickhouse", "credentials": {"password": "not-a-real-password"}}}},
         "sharedVariables": {"SEARCH_HOST": {"value": "http://${{search.RAILWAY_PRIVATE_DOMAIN}}:7700"}}}
        """;

    private static readonly Dictionary<string, Dictionary<string, string>> LabRendered = new()
    {
        ["svc-bot"] = new()
        {
            ["DATABASE_URL"] = "postgresql://postgres:not-a-real-password@db.railway.internal:5432/railway",
            ["CLICKHOUSE_URL"] = "http://default:not-a-real-password@clicks.railway.internal:8123",
            ["SEARCH_HOST"] = "http://search.railway.internal:7700",
        },
        ["shared"] = new() { ["SEARCH_HOST"] = "http://search.railway.internal:7700" },
        ["svc-db"] = new()
        {
            ["DATABASE_URL"] = "postgresql://postgres:not-a-real-password@db.railway.internal:5432/railway",
            ["DATABASE_PUBLIC_URL"] = "postgresql://postgres:not-a-real-password@:/railway",
        },
    };

    private static Railway Lab() => new Railway()
        .On("Project", LabProject)
        .On("Environment", EnvironmentAnswer("env-main", "main", LabConfig))
        .On("Variables", VariablesFrom(LabRendered, RawFrom(LabConfig)));

    [Fact]
    public async Task A_website_an_image_and_a_command_line_deploy_come_over_as_railway_ran_them()
    {
        var project = await Make(Lab().Host()).Source.ReadAsync(Acme, "prj-lab");

        // search has no domain, and only a shared variable the bot takes reaches it by its private name: a private app.
        Assert.Equal([("svc-docs", ServiceRole.Static), ("svc-admin", ServiceRole.Web), ("svc-bot", ServiceRole.Worker), ("svc-search", ServiceRole.Private)],
            project.Services.Select(s => (s.Key, s.Role)));
        var searchHost = Assert.Single(project.Shared);
        Assert.Equal(("SEARCH_HOST", "svc-search", true), (searchHost.Key, searchHost.PointsAt, searchHost.Include));
        Assert.Equal(["svc-bot"], searchHost.UsedBy);
        Assert.DoesNotContain(ServiceOf(project, "svc-bot").Variables, v => v.Key == "SEARCH_HOST");
        var docs = ServiceOf(project, "svc-docs");
        Assert.Equal(new MoveCode("https://github.com/acme/docs", "trunk", "site"), docs.Code);
        Assert.Equal(("npm run build", null, "dist"), (docs.Build.BuildCommand, docs.Build.StartCommand, docs.Build.OutputDirectory));
        var routing = VercelRouting.Parse(docs.Build.Routing);
        Assert.Equal((1, 0), (routing.Rewrites.Count, routing.Skipped.Count));
        Assert.Equal([("docs.example.com", true)], docs.Domains.Select(d => (d.Hostname, d.Main)));
        Assert.Null(docs.Port);
        // A Website's variables are its build's: it has no runtime.
        Assert.Equal(("https://search.example.com", true), (VariableOf(docs, "SEARCH_URL").Value, VariableOf(docs, "SEARCH_URL").BuildTime));
        Assert.False(VariableOf(ServiceOf(project, "svc-bot"), "DATABASE_URL").BuildTime);

        var admin = ServiceOf(project, "svc-admin");
        Assert.Equal(new MoveCode(null, Image: "ghcr.io/acme/admin:2.1"), admin.Code);
        Assert.False(admin.Code.NeedsRepo);
        Assert.Equal(9000, admin.Port);
        Assert.Contains(new MoveNote(NoteKind.Step, "Railway pulled ghcr.io/acme/admin:2.1 with a registry login: add that registry's login in Settings › Registries so Gitberth can pull it too."), admin.Notes);
        Assert.Contains(new MoveNote(NoteKind.Info, "Railway checked its health by connecting to its port: give it a health path here if it answers on one."), admin.Notes);

        var bot = ServiceOf(project, "svc-bot");
        Assert.True(bot.Code.NeedsRepo);
        Assert.Equal("python bot.py", bot.Build.StartCommand);
        Assert.Contains(new MoveNote(NoteKind.Step, "Railway deployed it from the command line (railway up), so it doesn't say which repo it's built from: give the repo here."), bot.Notes);
        Assert.Equal(("svc-db", "svc-clicks"), (VariableOf(bot, "DATABASE_URL").PointsAt, VariableOf(bot, "CLICKHOUSE_URL").PointsAt));

        // The registry login and the database's own password never get into a note.
        Assert.DoesNotContain(project.Services.SelectMany(s => s.Notes).Concat(project.Notes), n => n.Text.Contains("not-a-real-password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_postgres_with_public_access_off_is_kept_with_a_step_to_turn_it_on_and_a_clickhouse_stays()
    {
        var project = await Make(Lab().Host()).Source.ReadAsync(Acme, "prj-lab");

        var db = project.Datastores.Single(d => d.Key == "svc-db");
        Assert.Equal((DatastoreKind.Postgres, "16", null, DataChoice.Keep), (db.Kind, db.Version, db.Url, db.Suggested));
        Assert.Equal("db has Public Access off on Railway, so Gitberth can't reach it to copy the data (and the apps here couldn't reach it either).", db.Unreachable);
        Assert.Equal([new DatastoreUse("svc-bot", "DATABASE_URL")], db.UsedBy);
        Assert.Contains(new MoveNote(NoteKind.Step, "Turn on Public Access for db on Railway (its Settings › Networking › TCP Proxy), then read the project again: Gitberth copies the data through that address. " +
            "Or make an empty database here and restore a backup into it by hand."), project.Notes);

        var clicks = project.Datastores.Single(d => d.Key == "svc-clicks");
        Assert.Equal((DatastoreKind.Other, DataChoice.Keep, "Gitberth doesn't make ClickHouse databases yet: clicks stays on Railway."), (clicks.Kind, clicks.Suggested, clicks.Unreachable));
        Assert.Contains(new MoveNote(NoteKind.Info, "clicks (ClickHouse) stays on Railway: Gitberth doesn't make ClickHouse databases yet."), project.Notes);
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("The apps reached clicks on Railway's private network", StringComparison.Ordinal));
        // Only production-like "main" here: no environment notes.
        Assert.DoesNotContain(project.Notes, n => n.Text.Contains("environment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_services_variables_railway_didnt_give_are_boxes_and_the_rest_comes_over()
    {
        var railway = Lab().On("Variables", _ => """
            {"data": {"shared": {}, "sharedRaw": {}, "s0": {}, "r0": {}, "s1": {}, "r1": {}, "s2": null, "r2": null, "s3": {}, "r3": {}, "s4": {}, "r4": {}},
             "errors": [{"message": "Problem processing request", "path": ["s2"]}, {"message": "Problem processing request", "path": ["r2"]}]}
            """);
        var project = await Make(railway.Host()).Source.ReadAsync(Acme, "prj-lab");

        var bot = ServiceOf(project, "svc-bot");
        Assert.Equal(new MoveNote(NoteKind.Info, "Railway didn't give its variables' values: those made from references are left for you to type."), bot.Notes[0]);
        var database = VariableOf(bot, "DATABASE_URL");
        Assert.Equal((null, true, "svc-db"), (database.Value, database.Unreadable, database.PointsAt));
        Assert.Equal("Railway didn't give its value: type it here, or leave it out.", database.Note);
    }

    // ---- Railway's refusals; the token is never in a message ----

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, "didn't accept the token")]
    [InlineData(HttpStatusCode.Forbidden, true, "refused the token")]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, "had a problem (503)")]
    [InlineData(HttpStatusCode.BadRequest, false, "refused the request (400")]
    public async Task A_refusal_is_a_message_for_the_owner(HttpStatusCode status, bool tokenProblem, string says)
    {
        var (source, _, _) = Make(new FakeHost().Always(_ => FakeHost.Json($$$"""{"errors": [{"message": "bad token {{{Token}}}"}], "data": null}""", status)));

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.TeamsAsync(Acme));

        Assert.Equal(tokenProblem, e.TokenProblem);
        Assert.Contains(says, e.Message);
        Assert.StartsWith("Railway", e.Message);
        Assert.DoesNotContain(Token, e.ToString());
    }

    [Fact]
    public async Task Errors_in_an_answer_are_the_tokens_a_gone_project_or_a_plain_message_never_railways_words()
    {
        var (refused, _, _) = Make(new FakeHost().Always(_ => FakeHost.Json(
            $$$"""{"errors": [{"message": "Not Authorized", "locations": [{"line": 1, "column": 22}], "path": ["apiToken"], "extensions": {"code": "INTERNAL_SERVER_ERROR"}}], "data": null}""")));
        var e = await Assert.ThrowsAsync<HostRefusedException>(() => refused.TeamsAsync(Acme));
        Assert.True(e.TokenProblem);
        Assert.StartsWith("Railway didn't accept the token", e.Message);

        var gone = new Railway().On("Project", """{"errors": [{"message": "Project not found", "path": ["project"]}], "data": null}""");
        e = await Assert.ThrowsAsync<HostRefusedException>(() => Make(gone.Host()).Source.ReadAsync(Acme, "prj-gone"));
        Assert.Equal(("The project is gone from Railway: it was deleted, or the token can't see it any more.", false), (e.Message, e.TokenProblem));

        var odd = new Railway().On("Project", $$$"""{"errors": [{"message": "Problem processing request for {{{Token}}}"}], "data": null}""");
        e = await Assert.ThrowsAsync<HostRefusedException>(() => Make(odd.Host()).Source.ReadAsync(Acme, "prj-shop"));
        Assert.Equal("Railway couldn't answer the request: try again in a few minutes.", e.Message);
        Assert.DoesNotContain(Token, e.ToString());

        // An environment that went missing between the two reads.
        var noEnvironment = Shop().On("Environment", """{"errors": [{"message": "Environment not found", "path": ["environment"]}], "data": null}""");
        e = await Assert.ThrowsAsync<HostRefusedException>(() => Make(noEnvironment.Host()).Source.ReadAsync(Acme, "prj-shop"));
        Assert.Equal("The project's production environment is gone from Railway: it was deleted, or the token can't see it any more.", e.Message);
    }

    [Fact]
    public async Task Too_many_requests_waits_as_railways_retry_after_says_and_tries_once_more()
    {
        var calls = 0;
        var (source, _, waits) = Make(new FakeHost().On(Graph, _ =>
        {
            if (++calls > 1) return FakeHost.Json("""{"data": {"apiToken": {"workspaces": [{"id": "ws-acme", "name": "Acme"}]}}}""");
            var answer = FakeHost.Json("""{"errors": [{"message": "Rate limit exceeded"}]}""", HttpStatusCode.TooManyRequests);
            answer.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            answer.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            return answer;
        }, "POST"));

        Assert.Empty(await source.TeamsAsync(Acme));
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task A_project_with_no_environment_has_nothing_to_bring()
    {
        var railway = new Railway().On("Project", """{"data": {"project": {"id": "prj-empty", "name": "empty", "services": {"edges": []}, "environments": {"edges": []}}}}""");

        var project = await Make(railway.Host()).Source.ReadAsync(Acme, "prj-empty");

        Assert.Empty(project.Services);
        Assert.Equal([new MoveNote(NoteKind.Info, "The project has no environment on Railway: there's nothing in it to bring.")], project.Notes);
        Assert.Equal(["Project"], railway.Operations);
    }

    [Fact]
    public async Task The_token_is_in_no_message_note_or_value_of_a_whole_read()
    {
        var project = await ReadShop();

        var json = JsonSerializer.Serialize(project);
        Assert.DoesNotContain(Token, json);
        Assert.DoesNotContain(Token, Acme.ToString());
    }

    // ---- the rules, alone ----

    [Fact]
    public void References_are_read_with_their_service_or_shared_and_a_value_of_one_alone_is_told_apart()
    {
        Assert.Equal([new RailwaySource.Reference("Postgres", "DATABASE_URL")], RailwaySource.References("${{Postgres.DATABASE_URL}}"));
        Assert.Equal([new RailwaySource.Reference("shared", "KEY")], RailwaySource.References("${{ shared.KEY }}"));
        Assert.Equal([new RailwaySource.Reference(null, "PORT")], RailwaySource.References("${{PORT}}"));
        Assert.Equal([new RailwaySource.Reference("My Service", "PORT"), new RailwaySource.Reference("api.v2", "HOST")],
            RailwaySource.References("http://${{My Service.PORT}}/${{api.v2.HOST}}"));
        Assert.Empty(RailwaySource.References("plain ${not a reference} and ${{unclosed"));
        Assert.True(RailwaySource.IsOnlyReference(" ${{Postgres.PGHOST}} "));
        Assert.False(RailwaySource.IsOnlyReference("${{Postgres.PGHOST}}:${{Postgres.PGPORT}}"));
        Assert.False(RailwaySource.IsOnlyReference("${{Postgres.DATABASE_URL}}?sslmode=disable"));
    }

    [Fact]
    public void A_databases_variables_name_its_parts()
    {
        Assert.Equal(DatastorePart.Url, RailwaySource.PartOf("DATABASE_PUBLIC_URL"));
        Assert.Equal(DatastorePart.Url, RailwaySource.PartOf("MONGO_URL"));
        Assert.Equal(DatastorePart.Host, RailwaySource.PartOf("REDISHOST"));
        Assert.Equal(DatastorePart.Host, RailwaySource.PartOf("RAILWAY_PRIVATE_DOMAIN"));
        Assert.Equal(DatastorePart.Port, RailwaySource.PartOf("RAILWAY_TCP_PROXY_PORT"));
        Assert.Equal(DatastorePart.Password, RailwaySource.PartOf("POSTGRES_PASSWORD"));
        Assert.Equal(DatastorePart.Database, RailwaySource.PartOf("POSTGRES_DB"));
        Assert.Null(RailwaySource.PartOf("PGDATA"));
    }

    [Theory]
    [InlineData("ghcr.io/railwayapp-templates/postgres-ssl:17", DatastoreKind.Postgres, "17")]
    [InlineData("postgres:16-alpine", DatastoreKind.Postgres, "16")]
    [InlineData("pgvector/pgvector:pg16", DatastoreKind.Postgres, "16")]
    [InlineData("timescale/timescaledb:latest-pg17", DatastoreKind.Postgres, null)]
    [InlineData("bitnami/redis:7.2.5", DatastoreKind.Redis, "7")]
    [InlineData("valkey/valkey:8", DatastoreKind.Redis, "8")]
    [InlineData("mysql:9.4", DatastoreKind.MySql, "9")]
    [InlineData("mariadb:11", DatastoreKind.MySql, "11")]
    [InlineData("mongo:8.0", DatastoreKind.Mongo, "8")]
    [InlineData("mongo-express:1.0", null, "1")]
    [InlineData("rediscommander/redis-commander", null, null)]
    [InlineData("ghcr.io/acme/admin:2.1@sha256:abc", null, "2")]
    public void An_images_name_says_which_database_it_is_and_its_tag_the_version(string image, DatastoreKind? kind, string? version)
    {
        Assert.Equal(kind, RailwaySource.KindOfImage(image));
        Assert.Equal(version, RailwaySource.VersionOf(image));
    }

    [Fact]
    public void A_service_from_a_repo_is_an_app_whatever_its_name_and_a_database_spec_decides()
    {
        static JsonElement Service(string json) => JsonDocument.Parse(json).RootElement;
        Assert.Null(RailwaySource.StoreKind(Service("""{"source": {"repo": "acme/postgres-tools", "image": "postgres:16"}}""")));
        Assert.Equal(DatastoreKind.Redis, RailwaySource.StoreKind(Service("""{"source": {"image": "ghcr.io/acme/cache:1"}, "databaseSpec": {"protocol": "redis"}}""")));
        Assert.Equal(DatastoreKind.Postgres, RailwaySource.StoreKind(Service("""{"source": {"image": "postgres:17"}}""")));
    }

    [Fact]
    public void Watch_patterns_are_watch_paths_and_a_negated_one_an_ignored_path()
    {
        Assert.Equal(("/backend/**\n*.go", "/backend/docs/**"), RailwaySource.WatchPaths(["/backend/**", " *.go ", "!/backend/docs/**", "", "/backend/**"]));
        Assert.Equal((null, null), RailwaySource.WatchPaths([]));
    }

    [Fact]
    public void A_repo_is_githubs_and_a_postgres_takes_tls_when_railways_own_image_does()
    {
        Assert.Equal("https://github.com/acme/shop", RailwaySource.RepoUrl("acme/shop"));
        Assert.Equal("https://github.com/acme/shop", RailwaySource.RepoUrl("acme/shop.git"));
        Assert.Equal("https://github.com/acme/shop", RailwaySource.RepoUrl("https://github.com/acme/shop.git"));
        Assert.Null(RailwaySource.RepoUrl("shop"));
        Assert.Null(RailwaySource.RepoUrl(null));

        const string url = "postgresql://postgres:not-a-real-password@roundhouse.proxy.rlwy.net:41234/railway";
        Assert.Equal(url + "?sslmode=require", RailwaySource.SslMode(url, "ghcr.io/railwayapp-templates/postgres-ssl:17"));
        Assert.Equal(url + "?sslmode=prefer", RailwaySource.SslMode(url, "postgres:16"));
        Assert.Equal(url + "?sslmode=disable", RailwaySource.SslMode(url + "?sslmode=disable", "ghcr.io/railwayapp-templates/postgres-ssl:17"));
    }

    [Fact]
    public void A_websites_fallback_is_a_rewrite_of_every_address_after_the_files()
    {
        var json = RailwaySource.FallbackRouting("/index.html");
        Assert.Equal("""{"rewrites":[{"source":"/(.*)","destination":"/index.html"}]}""", json);
        Assert.Null(RailwaySource.FallbackRouting(" "));
    }
}
