using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Hosts;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.MoveIn;

/// <summary>
/// Move in from Fly.io: the token's organizations (an organization token's own, else through Fly's GraphQL API) and their
/// apps, every page; an app read whole from its machines (its process groups as apps: the main web one, a worker, a machine
/// that runs daily as a scheduled command; their commands, port, health check, volumes, regions and sizes), the config it
/// was deployed with (its release command and Dockerfile), its secrets by name, its certificates as domains, its addresses
/// (no public one: a private app), the Managed Postgres it's attached to (made empty, with the step to copy it); a Fly
/// Postgres app, an image app, an app with no machines; Fly's refusals, its rate limit, and the token never in a message.
/// Every answer is canned, in Fly's own field names (the Machines API's OpenAPI spec, the GraphQL schema).
/// </summary>
public sealed class FlySourceTests
{
    private const string Token = "FlyV1 fm2_test-token-not-real-fly";
    private const string Macaroon = "fm2_test-token-not-real-fly";
    private static readonly HostAccess Acme = new(HostKind.Fly, Token, "acme");

    private static (FlySource Source, FakeHost Host, List<TimeSpan> Waits) Make(FakeHost? host = null)
    {
        host ??= new FakeHost();
        var source = new FlySource(host.Client(FlySource.ApiBase));
        var waits = new List<TimeSpan>();
        source.Api.Wait = (time, _) =>
        {
            waits.Add(time);
            return Task.CompletedTask;
        };
        source.Pause = (_, _) => Task.CompletedTask;
        return (source, host, waits);
    }

    // A source whose pauses between runs in a machine (and while one starts) are recorded.
    private static (FlySource Source, FakeHost Host, List<TimeSpan> Pauses) Machines(FakeHost host)
    {
        var (source, _, _) = Make(host);
        var pauses = new List<TimeSpan>();
        source.Pause = (time, _) =>
        {
            pauses.Add(time);
            return Task.CompletedTask;
        };
        return (source, host, pauses);
    }

    // Fly's GraphQL API (POST /graphql on api.fly.io): each query answered by its operation's name.
    private static Func<HttpRequestMessage, HttpResponseMessage> Graph(Dictionary<string, string> byOperation, List<string>? hosts = null) => request =>
    {
        hosts?.Add(request.RequestUri!.Host);
        var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().Result)!;
        var query = body["query"]!.GetValue<string>();
        foreach (var (operation, answer) in byOperation)
            if (query.Contains("query " + operation, StringComparison.Ordinal)) return FakeHost.Json(answer);
        return FakeHost.Json("""{"data": null, "errors": [{"message": "Cannot query field", "extensions": {"code": "GRAPHQL_VALIDATION_FAILED"}}]}""");
    };

    private static string Machine(string id, string group, string region, string config, string state = "started", string updated = "2026-12-01T10:00:00Z",
        string imageRef = """{"registry": "registry.fly.io", "repository": "shop", "tag": "deployment-01JFAKE", "digest": "sha256:0000", "labels": {}}""") =>
        $$"""
        {"id": "{{id}}", "name": "{{id}}-name", "state": "{{state}}", "region": "{{region}}", "instance_id": "01J{{id}}", "version": "01J{{id}}",
         "private_ip": "fdaa:0:1234:a7b:1:{{id.Length}}::2", "created_at": "2026-01-01T00:00:00Z", "updated_at": "{{updated}}", "host_status": "ok",
         "image_ref": {{imageRef}},
         "config": {{config.Replace("@GROUP@", group)}}}
        """;

    private const string WebConfig = """
        {"image": "registry.fly.io/shop:deployment-01JFAKE",
         "env": {"FLY_PROCESS_GROUP": "@GROUP@", "PRIMARY_REGION": "iad", "PORT": "8080", "RAILS_ENV": "production", "RAILS_LOG_TO_STDOUT": "enabled"},
         "init": {"cmd": ["./bin/rails", "server"]},
         "guest": {"cpu_kind": "shared", "cpus": 1, "memory_mb": 1024},
         "metadata": {"fly_platform_version": "v2", "fly_process_group": "@GROUP@", "fly_release_id": "rel_1", "fly_release_version": "12", "fly_flyctl_version": "0.3.200"},
         "services": [{"protocol": "tcp", "internal_port": 8080, "autostop": "stop", "autostart": true, "min_machines_running": 0,
           "ports": [{"port": 80, "handlers": ["http"], "force_https": true}, {"port": 443, "handlers": ["tls", "http"]}],
           "checks": [{"type": "http", "interval": "10s", "timeout": "2s", "grace_period": "5s", "method": "GET", "path": "/up", "protocol": "http"}]},
          {"protocol": "tcp", "internal_port": 2525, "ports": [{"port": 25}]}],
         "mounts": [{"volume": "vol_data1", "path": "/data", "name": "data", "size_gb": 3}],
         "restart": {"policy": "on-failure", "max_retries": 10},
         "statics": [{"guest_path": "/rails/public", "url_prefix": "/assets"}]}
        """;

    private const string WorkerConfig = """
        {"image": "registry.fly.io/shop:deployment-01JFAKE",
         "env": {"FLY_PROCESS_GROUP": "@GROUP@", "PRIMARY_REGION": "iad", "RAILS_ENV": "production", "API_URL": "http://app.process.shop.internal:8080/api",
                 "LEGACY_URL": "http://billing.flycast/v1"},
         "init": {"cmd": ["bundle", "exec", "sidekiq"]},
         "guest": {"cpu_kind": "performance", "cpus": 2, "memory_mb": 4096},
         "metadata": {"fly_platform_version": "v2", "fly_process_group": "@GROUP@"}}
        """;

    private const string DailyConfig = """
        {"image": "registry.fly.io/shop:deployment-01JFAKE", "schedule": "daily",
         "env": {"RAILS_ENV": "production"}, "init": {"cmd": ["bin/rails", "runner", "Cleanup.run"]},
         "guest": {"cpu_kind": "shared", "cpus": 1, "memory_mb": 512}, "metadata": {"fly_process_group": "@GROUP@"}}
        """;

    private const string ReleaseConfig = """
        {"image": "registry.fly.io/shop:deployment-01JFAKE", "init": {"cmd": ["./bin/rails", "db:prepare"]}, "auto_destroy": true,
         "metadata": {"fly_process_group": "fly_app_release_command"}}
        """;

    private const string Deployed = """
        {"data": {"app": {"currentReleaseUnprocessed": {"configDefinition": {
          "app": "shop", "primary_region": "iad",
          "build": {"dockerfile": "./Dockerfile.production"},
          "deploy": {"release_command": "./bin/rails db:prepare"},
          "env": {"RAILS_ENV": "production"},
          "processes": {"app": "./bin/rails server", "worker": "bundle exec sidekiq -C config/sidekiq.yml"},
          "http_service": {"internal_port": 8080, "force_https": true, "auto_stop_machines": "stop", "processes": ["app"]}}}}}}
        """;

    private const string Ips = """
        {"ips": [{"ip": "66.241.124.10", "region": "", "shared": true, "created_at": null},
                 {"ip": "2a09:8280:1::4e:abcd", "region": "global", "shared": false, "created_at": "2026-01-01T00:00:00Z"},
                 {"ip": "fdaa:0:1234:0:1::5", "region": "global", "shared": false, "network": {"name": "", "org_slug": "acme"}},
                 {"ip": "137.66.1.2", "region": "iad", "egress": true}]}
        """;

    private const string PrivateIps = """{"ips": [{"ip": "fdaa:0:1234:0:1::5", "region": "global", "shared": false, "network": {"name": "", "org_slug": "acme"}}]}""";

    private const string Certificates = """
        {"certificates": [
          {"hostname": "www.shop.example.com", "configured": false, "status": "Awaiting configuration", "acme_requested": true, "created_at": "2026-03-01T00:00:00Z"},
          {"hostname": "Shop.Example.com", "configured": true, "status": "Ready", "acme_requested": true, "has_fly_certificate": true, "created_at": "2026-02-01T00:00:00Z"},
          {"hostname": "*.shop.example.com", "configured": true, "status": "Ready", "created_at": "2026-04-01T00:00:00Z"}],
         "total_count": 3}
        """;

    private const string Secrets = """
        {"secrets": [{"name": "DATABASE_URL", "digest": "d1", "created_at": "2026-01-01T00:00:00Z", "updated_at": "2026-01-01T00:00:00Z"},
                     {"name": "RAILS_MASTER_KEY", "digest": "d2"}, {"name": "SECRET_KEY_BASE", "digest": "d3"}]}
        """;

    private const string Clusters = """
        {"data": [{"id": "mpg1", "name": "shop-db", "plan": "basic", "region": "iad", "status": "ready", "attached_apps": [{"name": "shop"}], "created_at": "2026-01-01T00:00:00Z"},
                  {"id": "mpg2", "name": "other-db", "plan": "basic", "region": "iad", "status": "ready", "attached_apps": [{"name": "other"}]}]}
        """;

    private const string Cluster = """
        {"data": {"id": "mpg1", "name": "shop-db", "pg_major_version": "17", "replicas": 1, "disk_size_gb": 10, "status": "ready",
                  "organization": {"name": "Acme", "slug": "acme"}, "attached_apps": [{"name": "shop"}]}}
        """;

    // The shop app: two web machines (iad, lhr), a worker, a daily machine and a release command's machine, on two pages.
    // (A path's first route answers it: what a test changes is given here.)
    private static FakeHost Shop(string ips = Ips, string? clusters = Clusters, bool deployed = true, string? machines = null, string secrets = Secrets,
        Func<HttpRequestMessage, HttpResponseMessage>? graph = null, Func<HttpRequestMessage, HttpResponseMessage>? exec = null)
    {
        var host = new FakeHost()
            .On("/v1/apps/shop", """{"id": "app_1", "name": "shop", "machine_count": 4, "volume_count": 1, "status": "deployed", "network": "default", "organization": {"name": "Acme", "slug": "acme"}}""");
        if (machines is not null) host.On("/v1/apps/shop/machines?limit=500", machines);
        else
            host.On("/v1/apps/shop/machines?limit=500", _ =>
                {
                    var answer = FakeHost.Json("[" + string.Join(",", Machine("m1", "app", "iad", WebConfig), Machine("m2", "app", "lhr", WebConfig, "stopped", "2026-11-01T10:00:00Z"),
                        Machine("m3", "worker", "iad", WorkerConfig)) + "]");
                    answer.Headers.Add("fly-next-cursor", "next-2");
                    return answer;
                })
                .On("/v1/apps/shop/machines?limit=500&cursor=next-2", "[" + string.Join(",", Machine("m4", "app", "iad", DailyConfig),
                    Machine("m5", "app", "iad", ReleaseConfig, "destroyed"), Machine("m6", "fly_app_release_command", "iad", ReleaseConfig, "stopped")) + "]");
        host.On("/v1/apps/shop/secrets", secrets)
            .On("/v1/apps/shop/ip_assignments", ips)
            .On("/v1/apps/shop/certificates?limit=500", Certificates)
            .On("/v1/apps/shop/volumes?limit=500", """[{"id": "vol_data1", "name": "data", "size_gb": 3, "region": "iad", "attached_machine_id": "m1", "state": "created"}]""")
            .On("/graphql", graph ?? Graph(deployed ? new() { ["DeployedConfig"] = Deployed } : new()), "POST");
        if (clusters is not null) host.On("/v1/postgres?org_slug=acme", clusters).On("/v1/postgres/mpg1", Cluster);
        if (exec is not null)
            foreach (var m in new[] { "m1", "m2", "m3" }) host.On($"/v1/apps/shop/machines/{m}/exec", exec, "POST");
        return host;
    }

    /// <summary>
    /// The Machines API's exec as Fly answers it: the command's words from the body (kept in <paramref name="ran"/>), then its
    /// exit code (left out when it's 0, as Fly leaves it out) and output.
    /// </summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> Exec(Func<string[], (int Exit, string Stdout)> run, List<string[]>? ran = null) => request =>
    {
        var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().Result)!.AsObject();
        Assert.Equal(["command"], body.Select(p => p.Key));
        var command = body["command"]!.AsArray().Select(w => w!.GetValue<string>()).ToArray();
        ran?.Add(command);
        var (exit, stdout) = run(command);
        var answer = new JsonObject { ["stdout"] = stdout, ["stderr"] = exit == 0 ? "" : "env: unrecognized option: 0" };
        if (exit != 0) answer["exit_code"] = exit;
        return FakeHost.Json(answer.ToJsonString());
    };

    // What env -0 prints in the shop's machines: Fly's own, the plain values and the secrets, NUL after each.
    private const string MasterKey = "tok-9f8e7d6c5b4a";
    private const string KeyBase = "base=with=equals\nand a second line";
    private static readonly string ShopEnv = string.Join('\0', "PATH=/usr/local/bin:/usr/bin", "FLY_APP_NAME=shop", "RAILS_ENV=production",
        $"RAILS_MASTER_KEY={MasterKey}", "SECRET_KEY_BASE=" + KeyBase, "DATABASE_URL=postgres://shop:not-a-real-password@shop-db.flycast:5432/shop") + "\0";

    private static async Task<MoveProject> ReadShop(FakeHost? host = null) => await Make(host ?? Shop()).Source.ReadAsync(Acme, "shop");

    // ---- what the page shows of the host ----

    [Fact]
    public void It_asks_for_an_org_token_with_a_short_expiry_and_says_why()
    {
        var (source, _, _) = Make();
        Assert.Equal((HostKind.Fly, "Fly.io"), (source.Host, source.Name));
        Assert.Equal("https://fly.io/docs/flyctl/tokens-create-org/", source.TokenPage);
        Assert.Contains("fly tokens create org <organization> --expiry 1h", source.TokenHelp);
        Assert.Contains("FlyV1 and all", source.TokenHelp);
        Assert.Contains("Gitberth runs env once in one of each app's machines to bring them over", source.TokenHelp);
        Assert.Contains("for this move only and forgets it", source.TokenHelp);
        Assert.Contains("A read-only token (fly tokens create readonly) brings everything but the secrets' values.", source.TokenHelp);
    }

    [Fact]
    public void It_is_registered_as_a_typed_client_with_the_machines_api_and_gitberths_user_agent()
    {
        var services = new ServiceCollection();
        MoveSources.AddMoveSource<FlySource>(services, FlySource.ApiBase);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<FlySource>(Assert.Single(provider.GetServices<IMoveSource>()));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(FlySource));
        Assert.Equal(new Uri("https://api.machines.dev/"), client.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal($"Gitberth/{AppVersion.Number}", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Theory]
    [InlineData("FlyV1 fm2_test-token-not-real-fly", "FlyV1", "fm2_test-token-not-real-fly")]
    [InlineData("  fm2_test-token-not-real-fly,fm2_test-discharge-not-real \n", "FlyV1", "fm2_test-token-not-real-fly,fm2_test-discharge-not-real")]
    [InlineData("fo1_test-token-not-real-fly", "Bearer", "fo1_test-token-not-real-fly")]
    public async Task A_token_goes_as_fly_takes_it_flyv1_for_what_fly_tokens_create_prints_else_bearer(string token, string scheme, string credential)
    {
        var seen = new List<string>();
        var (source, host, _) = Make(new FakeHost().On("/v1/apps?org_slug=acme&limit=500", request =>
        {
            seen.Add(request.Headers.Authorization!.Scheme);
            return FakeHost.Json("""{"apps": []}""");
        }));

        await source.ProjectsAsync(new HostAccess(HostKind.Fly, token, "acme"));

        Assert.Equal([scheme], seen);
        Assert.Equal([credential], host.Tokens);
    }

    // ---- organizations and apps ----

    [Fact]
    public async Task An_organization_token_reaches_its_one_organization_so_theres_nothing_to_pick()
    {
        var (source, host, _) = Make(new FakeHost().On("/v1/tokens/current",
            """{"tokens": [{"org_slug": "acme", "organization": "Acme", "token_id": "tok_1", "user": "abc1234"}]}"""));

        Assert.Empty(await source.TeamsAsync(Acme with { Team = null }));
        Assert.DoesNotContain(host.Asked, a => a.Contains("graphql", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Several_organizations_of_the_tokens_are_teams()
    {
        var (source, _, _) = Make(new FakeHost().On("/v1/tokens/current",
            """{"tokens": [{"org_slug": "lab", "organization": "Lab"}, {"org_slug": "acme", "organization": "Acme"}, {"org_slug": "acme", "organization": "Acme"}]}"""));

        var teams = await source.TeamsAsync(Acme with { Team = null });

        Assert.Equal([new HostTeam("acme", "Acme"), new HostTeam("lab", "Lab")], teams);
    }

    [Fact]
    public async Task A_personal_tokens_organizations_come_from_flys_graphql_api_personal_first_every_page()
    {
        var hosts = new List<string>();
        var afters = new List<string?>();
        var pages = 0;
        var (source, host, _) = Make(new FakeHost()
            .On("/v1/tokens/current", """{"error": "no macaroon tokens"}""", HttpStatusCode.BadRequest)
            .On("/graphql", request =>
            {
                hosts.Add(request.RequestUri!.Host);
                afters.Add(JsonNode.Parse(request.Content!.ReadAsStringAsync().Result)!["variables"]!["after"]?.GetValue<string>());
                return ++pages == 1
                    ? FakeHost.Json("""{"data": {"organizations": {"nodes": [{"slug": "acme", "name": "Acme", "type": "SHARED"}], "pageInfo": {"hasNextPage": true, "endCursor": "c1"}}}}""")
                    : FakeHost.Json("""{"data": {"organizations": {"nodes": [{"slug": "personal", "name": "Pat Doe", "type": "PERSONAL"}], "pageInfo": {"hasNextPage": false, "endCursor": "c2"}}}}""");
            }, "POST"));

        var teams = await source.TeamsAsync(Acme with { Team = null });

        Assert.Equal([new HostTeam("personal", "Pat Doe (your personal organization)"), new HostTeam("acme", "Acme")], teams);
        Assert.Equal(["api.fly.io", "api.fly.io"], hosts);
        Assert.Equal([null, "c1"], afters);
        Assert.Equal(2, host.Asked.Count(a => a == "POST /graphql"));
    }

    [Fact]
    public async Task Apps_of_the_organization_picked_come_every_page_by_name_with_their_machines()
    {
        var (source, host, _) = Make(new FakeHost()
            .On("/v1/apps?org_slug=acme&limit=500", """
                {"apps": [{"id": "a1", "name": "shop", "machine_count": 4, "volume_count": 1, "status": "deployed", "organization": {"name": "Acme", "slug": "acme"}},
                          {"id": "a2", "name": "api", "machine_count": 1, "volume_count": 0, "status": "suspended"}],
                 "next_cursor": "cur-2", "total_apps": 3}
                """)
            .On("/v1/apps?org_slug=acme&limit=500&cursor=cur-2", """{"apps": [{"id": "a3", "name": "Blog", "machine_count": 0, "volume_count": 0, "status": "pending"}], "total_apps": 3}"""));

        var rows = await source.ProjectsAsync(Acme);

        Assert.Equal(["api", "Blog", "shop"], rows.Select(r => r.Name));
        Assert.Equal(["api", "Blog", "shop"], rows.Select(r => r.Id));
        Assert.Equal(["Suspended: 1 machine", "Not deployed yet", "4 machines, 1 volume"], rows.Select(r => r.Detail));
        Assert.All(rows, r => Assert.Null(r.Repo));
        Assert.Equal(2, host.Asked.Count);
    }

    [Fact]
    public async Task Without_a_team_the_apps_are_the_tokens_organizations_or_the_personal_ones()
    {
        var (source, host, _) = Make(new FakeHost()
            .On("/v1/tokens/current", """{"tokens": [{"org_slug": "acme", "organization": "Acme"}]}""")
            .On("/v1/apps?org_slug=acme&limit=500", """{"apps": [{"name": "shop", "machine_count": 2}]}"""));
        Assert.Equal(["shop"], (await source.ProjectsAsync(Acme with { Team = null })).Select(r => r.Name));

        var (personal, personalHost, _) = Make(new FakeHost()
            .On("/v1/apps?org_slug=personal&limit=500", """{"apps": [{"name": "mine", "machine_count": 1}]}"""));
        Assert.Equal(["mine"], (await personal.ProjectsAsync(Acme with { Team = null })).Select(r => r.Name));
        Assert.Contains("GET /v1/apps?org_slug=personal&limit=500", personalHost.Asked);
    }

    // ---- one app ----

    [Fact]
    public async Task Each_process_group_comes_over_as_an_app_with_its_command_port_check_and_volume()
    {
        var project = await ReadShop();

        Assert.Equal((HostKind.Fly, "shop", "shop"), (project.Host, project.Id, project.Name));
        Assert.Equal(["app", "worker", "daily"], project.Services.Select(s => s.Key));
        var web = project.Services[0];
        Assert.Equal(("shop", ServiceRole.Web), (web.Name, web.Role));
        Assert.True(web.Code.NeedsRepo);
        // The deployed config's line for the group wins over the machines' split command; its Dockerfile is the app's.
        Assert.Equal(("./bin/rails server", "app", "Dockerfile.production"), (web.Build.StartCommand, web.Build.Process, web.Build.DockerfilePath));
        Assert.Equal((8080, "/up", "./bin/rails db:prepare"), (web.Port, web.HealthPath, web.ReleaseCommand));
        Assert.Equal((2, "iad"), (web.Instances, web.Region));
        Assert.Equal([new MoveVolume("/data", 3, "data")], web.Volumes);
        Assert.Equal(["shop.flycast", "shop.internal", "app.process.shop.internal"], web.PrivateHosts);
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Info && n.Text == "Fly ran 2 machines of it in iad and lhr (shared-cpu-1x, 1024 MB): it runs once here.");
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Step && n.Text.StartsWith("Fly's volume data at /data (3 GB) comes over as an empty volume", StringComparison.Ordinal));
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Info && n.Text.Contains("stopped its machines when no requests came", StringComparison.Ordinal));
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("Fly took traffic on port 25 for it (tcp)", StringComparison.Ordinal));
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Cant && n.Text.Contains("/rails/public at /assets", StringComparison.Ordinal));

        var worker = project.Services[1];
        Assert.Equal(("shop-worker", ServiceRole.Worker, (int?)null, (string?)null), (worker.Name, worker.Role, worker.Port, worker.HealthPath));
        Assert.Equal(("bundle exec sidekiq -C config/sidekiq.yml", "worker"), (worker.Build.StartCommand, worker.Build.Process));
        Assert.Empty(worker.PrivateHosts);
        Assert.Null(worker.ReleaseCommand);
        Assert.Contains(worker.Notes, n => n.Text == "Fly ran one machine of it in iad (performance-cpu-2x, 4096 MB).");
    }

    [Fact]
    public async Task A_machine_that_runs_daily_is_a_scheduled_command_at_midnight_utc()
    {
        var project = await ReadShop();

        var daily = project.Services.Single(s => s.Key == "daily");
        Assert.Equal(("shop-daily", ServiceRole.Cron, 1), (daily.Name, daily.Role, daily.Instances));
        Assert.Equal([new MoveSchedule("daily", "0 0 * * *", "bin/rails runner Cleanup.run")], daily.Schedules);
        Assert.True(daily.Code.NeedsRepo);
        Assert.Contains(daily.Notes, n => n.Kind == NoteKind.Info && n.Text.StartsWith("Fly ran it daily, counting from when its machine was made: here it runs at midnight every day (UTC).", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_repo_is_asked_with_the_image_listed_and_fly_toml_read_there()
    {
        var project = await ReadShop();

        Assert.All(project.Services, s => Assert.True(s.Code.NeedsRepo));
        var note = Assert.Single(project.Notes, n => n.Text.StartsWith("Fly.io doesn't know which repo", StringComparison.Ordinal));
        Assert.Equal(NoteKind.Info, note.Kind);
        Assert.Contains("registry.fly.io/shop:deployment-01JFAKE", note.Text);
        Assert.Contains("its processes and release command come from the config Fly ran", note.Text);
    }

    [Fact]
    public async Task Plain_values_come_over_flys_own_are_left_out_and_a_read_only_tokens_secrets_come_by_name_to_type()
    {
        var project = await ReadShop(Shop(exec: _ => FakeHost.Json("""{"error": "unauthorized"}""", HttpStatusCode.Forbidden)));
        var web = project.Services[0];

        Assert.Equal(["PORT", "RAILS_ENV", "RAILS_LOG_TO_STDOUT", "DATABASE_URL", "RAILS_MASTER_KEY", "SECRET_KEY_BASE"], web.Variables.Select(v => v.Key));
        Assert.Equal(("8080", false, false), (web.Variables[0].Value, web.Variables[0].Secret, web.Variables[0].Unreadable));
        var master = web.Variables.Single(v => v.Key == "RAILS_MASTER_KEY");
        Assert.Equal(((string?)null, true, true, EnvScope.All), (master.Value, master.Unreadable, master.Secret, master.Scope));
        Assert.Equal("Fly didn't let this token run a command in a machine: make an org token (How to get one, step 2) to bring secrets over.", master.Note);
        Assert.Equal(FlySource.TokenNote + " Until then, it's the address of the database made for shop-db.", web.Variables.Single(v => v.Key == "DATABASE_URL").Note);
        Assert.Contains(project.Notes, n => n.Text == "Fly's own variables (FLY_PROCESS_GROUP and PRIMARY_REGION) are left out: they say how it ran on Fly.");
        // Every app of the project has the app's secrets.
        Assert.All(project.Services, s => Assert.Contains(s.Variables, v => v.Key == "SECRET_KEY_BASE" && v.Unreadable));
    }

    // ---- secrets' values, read inside a machine ----

    [Fact]
    public async Task Secrets_are_read_with_env_in_a_running_machine_and_only_the_secrets_names_are_kept()
    {
        var ran = new List<string[]>();
        var (source, host, pauses) = Machines(Shop(exec: Exec(_ => (0, ShopEnv), ran)));

        var project = await source.ReadAsync(Acme, "shop");

        // Once, in the running web machine: nothing started or stopped.
        Assert.Equal([["env", "-0"]], ran);
        Assert.Contains("POST /v1/apps/shop/machines/m1/exec", host.Asked);
        Assert.DoesNotContain(host.Asked, a => a.EndsWith("/start", StringComparison.Ordinal) || a.EndsWith("/stop", StringComparison.Ordinal));
        Assert.Empty(pauses);
        var web = project.Services[0];
        var master = web.Variables.Single(v => v.Key == "RAILS_MASTER_KEY");
        Assert.Equal((MasterKey, false, true, FlySource.ReadNote), (master.Value, master.Unreadable, master.Secret, master.Note));
        // A value with = and a new line in it comes whole.
        Assert.Equal(KeyBase, web.Variables.Single(v => v.Key == "SECRET_KEY_BASE").Value);
        // Every app of the project gets them; Fly's own and the plain values in env's output aren't taken from it.
        Assert.All(project.Services, s => Assert.Equal(MasterKey, s.Variables.Single(v => v.Key == "RAILS_MASTER_KEY").Value));
        Assert.DoesNotContain(project.Services.SelectMany(s => s.Variables), v => v.Key is "PATH" or "FLY_APP_NAME");
        // DATABASE_URL is the Managed Postgres's: it gets the new database's address.
        var url = web.Variables.Single(v => v.Key == "DATABASE_URL");
        Assert.Equal(("mpg-mpg1", false, true), (url.PointsAt, url.Unreadable, url.Secret));
        Assert.StartsWith(FlySource.ReadNote, url.Note);
        Assert.Single(project.Datastores);
    }

    [Fact]
    public void Env_minus_0s_output_keeps_values_whole_and_only_the_names_asked()
    {
        Assert.Equal(new Dictionary<string, string> { ["A"] = "x=y=z", ["B"] = "two\nlines", ["C"] = "" },
            FlySource.EnvZero("A=x=y=z\0B=two\nlines\0C=\0D=other\0=odd\0noequals\0", ["A", "B", "C"]));
        // Lines, not NULs: an env that didn't take -0.
        Assert.Null(FlySource.EnvZero("A=1\nB=2\n", ["A"]));
        Assert.Empty(FlySource.EnvZero("\0", ["A"])!);
    }

    [Fact]
    public async Task Printenv_reads_each_secret_one_a_second_when_env_wont_take_minus_0()
    {
        var ran = new List<string[]>();
        var (source, _, pauses) = Machines(Shop(clusters: """{"data": []}""", exec: Exec(command => command switch
        {
            ["printenv", "RAILS_MASTER_KEY"] => (0, MasterKey + "\n"),
            ["printenv", "SECRET_KEY_BASE"] => (0, KeyBase + "\n"),
            _ => (1, ""),
        }, ran)));

        var project = await source.ReadAsync(Acme, "shop");

        Assert.Equal([["env", "-0"], ["printenv", "DATABASE_URL"], ["printenv", "RAILS_MASTER_KEY"], ["printenv", "SECRET_KEY_BASE"]], ran);
        Assert.Equal([FlySource.ExecGap, FlySource.ExecGap, FlySource.ExecGap], pauses);
        var web = project.Services[0];
        Assert.Equal(MasterKey, web.Variables.Single(v => v.Key == "RAILS_MASTER_KEY").Value);
        Assert.Equal(KeyBase, web.Variables.Single(v => v.Key == "SECRET_KEY_BASE").Value);
        // One the machine doesn't have stays to type and says why; with no database known it's taken as a Fly Postgres's.
        var url = web.Variables.Single(v => v.Key == "DATABASE_URL");
        Assert.True(url.Unreadable);
        Assert.StartsWith("The app's machine on Fly.io didn't have it in its environment (a secret set after the machine started, or one only staged): here it's the address", url.Note);
        Assert.StartsWith("Fly keeps DATABASE_URL secret and Gitberth couldn't read it", Assert.Single(project.Datastores).Unreachable);
    }

    [Fact]
    public async Task An_env_too_big_for_flys_answer_is_read_with_printenv_instead()
    {
        var printenv = Exec(command => (0, command[1] == "RAILS_MASTER_KEY" ? MasterKey + "\n" : "v\n"));
        var (source, host, _) = Machines(Shop(exec: request => request.Content!.ReadAsStringAsync().Result.Contains("\"env\"", StringComparison.Ordinal)
            ? FakeHost.Json("""{"error": "exec output too large", "status": "exec_output_too_large"}""", HttpStatusCode.RequestEntityTooLarge)
            : printenv(request)));

        var project = await source.ReadAsync(Acme, "shop");

        Assert.Equal(MasterKey, project.Services[0].Variables.Single(v => v.Key == "RAILS_MASTER_KEY").Value);
        Assert.Equal(4, host.Asked.Count(a => a == "POST /v1/apps/shop/machines/m1/exec"));
    }

    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed, """{"error": "machine is not running"}""", "running env in one failed (machine is not running)")]
    [InlineData(HttpStatusCode.NotFound, "{}", "running env in one failed (it answered 404)")]
    public async Task Env_fly_wont_run_leaves_the_secrets_to_type_with_why(HttpStatusCode status, string body, string why)
    {
        var (source, _, _) = Machines(Shop(exec: _ => FakeHost.Json(body, status)));

        var master = (await source.ReadAsync(Acme, "shop")).Services[0].Variables.Single(v => v.Key == "RAILS_MASTER_KEY");

        Assert.Equal($"Fly shows a secret's value only inside the app's machines, and {why}: type it here.", master.Note);
        Assert.True(master.Unreadable);
    }

    [Fact]
    public async Task With_no_machine_running_nothing_is_started_and_the_secrets_are_left_to_paste()
    {
        // The owner: copying a project out never builds or changes anything on the old host. A stopped web machine and a
        // stopped worker: neither is started, stopped or run in.
        var host = Shop(machines: "[" + string.Join(",", Machine("m1", "app", "iad", WebConfig, "stopped"), Machine("m3", "worker", "iad", WorkerConfig, "suspended")) + "]",
            exec: Exec(_ => (0, ShopEnv)));
        var (source, _, _) = Machines(host);

        var project = await source.ReadAsync(Acme, "shop");

        Assert.DoesNotContain(host.Asked, a => a.EndsWith("/start", StringComparison.Ordinal) || a.EndsWith("/stop", StringComparison.Ordinal)
            || a.EndsWith("/exec", StringComparison.Ordinal));
        var master = project.Services[0].Variables.Single(v => v.Key == "RAILS_MASTER_KEY");
        Assert.True(master.Unreadable);
        Assert.Equal("Fly shows a secret's value only inside the app's machines, and none is running (Gitberth never starts or changes one): type it here.", master.Note);
    }

    [Fact]
    public async Task A_secret_database_address_read_in_the_machine_is_copied_when_gitberth_reaches_it()
    {
        const string Reachable = "postgres://shop:not-a-real-password@db.example.com:5432/shopdb";
        var (source, _, _) = Machines(Shop(clusters: """{"data": []}""", exec: Exec(_ => (0, $"DATABASE_URL={Reachable}\0RAILS_MASTER_KEY={MasterKey}\0"))));

        var project = await source.ReadAsync(Acme, "shop");

        var store = Assert.Single(project.Datastores);
        Assert.Equal(("postgres-database-url", Reachable, DataChoice.Copy, (string?)null), (store.Key, store.Url, store.Suggested, store.Unreachable));
        var url = project.Services[0].Variables.Single(v => v.Key == "DATABASE_URL");
        Assert.Equal(("postgres-database-url", true, FlySource.ReadNote), (url.PointsAt, url.Secret, url.Note));
        // SECRET_KEY_BASE wasn't in the machine's environment.
        Assert.True(project.Services[0].Variables.Single(v => v.Key == "SECRET_KEY_BASE").Unreadable);
    }

    [Fact]
    public async Task Secrets_values_are_in_no_note()
    {
        var project = await ReadShop(Shop(exec: Exec(_ => (0, ShopEnv))));

        var notes = JsonSerializer.Serialize(project.Notes.Concat(project.Services.SelectMany(s => s.Notes)).Select(n => n.Text)
            .Concat(project.Services.SelectMany(s => s.Variables).Select(v => v.Note)));
        Assert.DoesNotContain(MasterKey, notes);
        Assert.DoesNotContain("second line", notes);
    }

    [Fact]
    public async Task The_managed_postgres_its_attached_to_is_made_empty_with_the_step_to_copy_it_and_database_url_points_at_it()
    {
        var project = await ReadShop();

        var store = Assert.Single(project.Datastores);
        Assert.Equal(("mpg-mpg1", DatastoreKind.Postgres, "shop-db", "17"), (store.Key, store.Kind, store.Name, store.Version));
        Assert.Equal(((string?)null, DataChoice.Empty), (store.Url, store.Suggested));
        Assert.Equal(FlySource.PrivatePostgres, store.Unreachable);
        Assert.Equal(project.Services.Select(s => new DatastoreUse(s.Key, "DATABASE_URL")), store.UsedBy);
        var url = project.Services[0].Variables.Single(v => v.Key == "DATABASE_URL");
        Assert.Equal(("mpg-mpg1", true, true), (url.PointsAt, url.Unreadable, url.Secret));
        var step = Assert.Single(project.Notes, n => n.Kind == NoteKind.Step && n.Text.Contains("Managed Postgres shop-db", StringComparison.Ordinal));
        Assert.Contains("fly mpg proxy shop-db", step.Text);
        Assert.Contains("pg_dump --format=custom --no-owner --no-acl", step.Text);
        Assert.Contains("Import data", step.Text);
        Assert.Contains("fly ssh console -a shop -C \"printenv DATABASE_URL\"", step.Text);
    }

    [Fact]
    public async Task A_database_url_secret_with_no_managed_postgres_is_taken_as_a_fly_postgres_made_empty()
    {
        var project = await ReadShop(Shop(clusters: """{"data": []}"""));

        var store = Assert.Single(project.Datastores);
        Assert.Equal(("postgres", "shop's Postgres", DataChoice.Empty, (string?)null), (store.Key, store.Name, store.Suggested, store.Url));
        Assert.StartsWith("Fly keeps DATABASE_URL secret", store.Unreachable);
        Assert.Equal("postgres", project.Services[1].Variables.Single(v => v.Key == "DATABASE_URL").PointsAt);
        var step = Assert.Single(project.Notes, n => n.Kind == NoteKind.Step);
        Assert.Contains("fly proxy 15432:5432 -a <its Postgres app>, or fly mpg proxy <cluster>", step.Text);
    }

    [Fact]
    public async Task Values_naming_another_groups_private_name_point_at_it_and_another_fly_apps_say_so()
    {
        var project = await ReadShop();
        var worker = project.Services.Single(s => s.Key == "worker");

        var api = worker.Variables.Single(v => v.Key == "API_URL");
        Assert.Equal(("app", "http://app.process.shop.internal:8080/api"), (api.PointsAt, api.Value));
        var legacy = worker.Variables.Single(v => v.Key == "LEGACY_URL");
        Assert.Null(legacy.PointsAt);
        Assert.Equal("It names the Fly app billing on Fly's private network (billing.flycast): if billing moves in too, change it to that app's name here.", legacy.Note);
    }

    [Fact]
    public async Task A_postgres_address_in_a_plain_value_is_copied_when_reachable_and_made_empty_when_its_flys_private_one()
    {
        const string Reachable = "postgres://shop:not-a-real-password@db.example.com:5432/shop";
        var config = WebConfig.Replace("\"PORT\": \"8080\"", $"\"PORT\": \"8080\", \"REPORTS_DB\": \"{Reachable}\", \"CACHE_DB\": \"postgres://cache:not-a-real-password@shop-pg.flycast:5432/cache\"");
        var host = Shop(clusters: """{"data": []}""", machines: "[" + Machine("m1", "app", "iad", config) + "]", secrets: """{"secrets": []}""");

        var project = await ReadShop(host);

        var reports = project.Datastores.Single(d => d.Key == "postgres-reports-db");
        Assert.Equal((Reachable, DataChoice.Copy, (string?)null, "shop"), (reports.Url, reports.Suggested, reports.Unreachable, reports.Name));
        var cache = project.Datastores.Single(d => d.Key == "postgres-cache-db");
        Assert.Equal(((string?)null, DataChoice.Empty, FlySource.PrivatePostgres, "shop-pg"), (cache.Url, cache.Suggested, cache.Unreachable, cache.Name));
        Assert.Equal([new DatastoreUse("app", "CACHE_DB")], cache.UsedBy);
        Assert.Equal("postgres-cache-db", project.Services[0].Variables.Single(v => v.Key == "CACHE_DB").PointsAt);
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Step && n.Text.Contains("fly proxy 15432:5432 -a shop-pg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Certificates_are_the_main_apps_domains_oldest_first_and_flys_own_address_stays()
    {
        var project = await ReadShop();
        var web = project.Services[0];

        Assert.Equal(["shop.example.com", "www.shop.example.com"], web.Domains.Select(d => d.Hostname));
        Assert.Equal([true, false], web.Domains.Select(d => d.Main));
        Assert.Null(web.Domains[0].Note);
        Assert.Equal("Fly's certificate for it wasn't ready (Awaiting configuration): its DNS may not point at Fly yet.", web.Domains[1].Note);
        Assert.Contains(web.Notes, n => n.Kind == NoteKind.Cant && n.Text.StartsWith("*.shop.example.com doesn't come over", StringComparison.Ordinal));
        Assert.Contains(web.Notes, n => n.Text == "shop.fly.dev is Fly's own address: it stays there.");
        Assert.All(project.Services.Skip(1), s => Assert.Empty(s.Domains));
    }

    [Fact]
    public async Task An_app_with_only_a_private_address_is_a_private_app_reached_by_its_flycast_name()
    {
        var project = await ReadShop(Shop(ips: PrivateIps));
        var web = project.Services[0];

        Assert.Equal(ServiceRole.Private, web.Role);
        Assert.Contains(web.Notes, n => n.Text.StartsWith("The app has no public address on Fly: other apps reached it by shop.flycast, shop.internal and app.process.shop.internal.", StringComparison.Ordinal));
        Assert.DoesNotContain(web.Notes, n => n.Text.Contains("fly.dev", StringComparison.Ordinal));
        Assert.Empty(web.Domains);
        Assert.Contains(project.Notes, n => n.Text == "shop.example.com isn't brought over: the app has no public address on Fly, so nothing reached it there.");
        Assert.Equal(ServiceRole.Worker, project.Services[1].Role);
    }

    [Fact]
    public async Task Without_the_deployed_config_the_machines_commands_are_used_and_the_release_command_is_left_to_fly_toml()
    {
        var project = await ReadShop(Shop(deployed: false));
        var web = project.Services[0];

        Assert.Equal(("./bin/rails server", (string?)null, (string?)null), (web.Build.StartCommand, web.Build.DockerfilePath, web.ReleaseCommand));
        Assert.Equal("bundle exec sidekiq", project.Services[1].Build.StartCommand);
        Assert.Contains(project.Notes, n => n.Text.StartsWith("Fly didn't give the config the app was deployed with, so its release command", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_fly_postgres_app_comes_over_as_a_database_with_the_step_to_copy_it()
    {
        var pg = """
            {"image": "flyio/postgres-flex:16.4", "env": {"PRIMARY_REGION": "iad"}, "metadata": {"fly-managed-postgres": "true", "fly_process_group": "app"},
             "services": [{"protocol": "tcp", "internal_port": 5432, "ports": [{"port": 5432, "handlers": ["pg_tls"]}]}], "mounts": [{"volume": "vol_pg1", "path": "/data"}]}
            """;
        var dockerHub = """{"registry": "registry-1.docker.io", "repository": "flyio/postgres-flex", "tag": "16.4", "labels": {}}""";
        var (source, _, _) = Make(new FakeHost()
            .On("/v1/apps/shop-db", """{"name": "shop-db", "organization": {"slug": "acme"}}""")
            .On("/v1/apps/shop-db/machines?limit=500", "[" + Machine("p1", "app", "iad", pg, imageRef: dockerHub) + "," + Machine("p2", "app", "iad", pg, imageRef: dockerHub) + "]"));

        var project = await source.ReadAsync(Acme, "shop-db");

        Assert.Empty(project.Services);
        var store = Assert.Single(project.Datastores);
        Assert.Equal(("shop-db", DatastoreKind.Postgres, "shop-db", "16", DataChoice.Empty, (string?)null), (store.Key, store.Kind, store.Name, store.Version, store.Suggested, store.Url));
        Assert.Equal(FlySource.PrivatePostgres, store.Unreachable);
        Assert.Contains(project.Notes, n => n.Kind == NoteKind.Step && n.Text.Contains("fly proxy 15432:5432 -a shop-db", StringComparison.Ordinal) && n.Text.Contains("Import data", StringComparison.Ordinal));
        Assert.Contains(project.Notes, n => n.Text.StartsWith("shop-db is a Fly Postgres app: it comes over as a database", StringComparison.Ordinal));
        Assert.Contains(project.Notes, n => n.Text == "Fly ran it on 2 machines (a primary and its replicas): here it's one database.");
    }

    [Fact]
    public async Task An_app_of_an_image_from_another_registry_comes_over_as_an_image_app()
    {
        var config = """
            {"image": "ghcr.io/acme/status:1.4", "env": {"PORT": "3000"},
             "services": [{"protocol": "tcp", "internal_port": 3000, "ports": [{"port": 443, "handlers": ["tls", "http"]}]}], "metadata": {}}
            """;
        var (source, _, _) = Make(new FakeHost()
            .On("/v1/apps/status", """{"name": "status", "organization": {"slug": "acme"}}""")
            .On("/v1/apps/status/machines?limit=500", "[" + Machine("s1", "app", "ams", config,
                imageRef: """{"registry": "ghcr.io", "repository": "acme/status", "tag": "1.4", "labels": {"org.opencontainers.image.source": "https://github.com/acme/status"}}""") + "]"));

        var project = await source.ReadAsync(Acme, "status");

        var app = Assert.Single(project.Services);
        Assert.Equal(("app", "status", ServiceRole.Web, 3000), (app.Key, app.Name, app.Role, app.Port));
        Assert.Equal(new MoveCode(null, Image: "ghcr.io/acme/status:1.4"), app.Code);
        Assert.False(app.Code.NeedsRepo);
        Assert.Contains(project.Notes, n => n.Text == "Fly ran the image ghcr.io/acme/status:1.4: it comes over as an image app. Give it a repo instead to build it from code.");
        // No process group of its own: the image's command, no Process; Fly's own secrets list is refused (a note), nothing else is said.
        Assert.Equal(((string?)null, (string?)null), (app.Build.StartCommand, app.Build.Process));
        Assert.Contains(project.Notes, n => n.Text.StartsWith("Fly didn't list the app's secrets", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_label_naming_the_repo_is_offered_in_the_note_but_never_taken_as_the_repo()
    {
        var host = Shop(machines: "[" + Machine("m1", "app", "iad", WebConfig,
            imageRef: """{"registry": "registry.fly.io", "repository": "shop", "tag": "deployment-01JFAKE", "labels": {"org.opencontainers.image.source": "https://github.com/acme/shop"}}""") + "]");

        var project = await ReadShop(host);

        Assert.True(project.Services[0].Code.NeedsRepo);
        Assert.Contains(project.Notes, n => n.Text.EndsWith("The image's label names https://github.com/acme/shop: if the code is there, give that.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_app_with_no_machines_comes_over_as_its_deployed_config_describes_it()
    {
        var (source, _, _) = Make(new FakeHost()
            .On("/v1/apps/shop", """{"name": "shop", "status": "pending", "organization": {"slug": "acme"}}""")
            .On("/v1/apps/shop/machines?limit=500", "[]")
            .On("/graphql", Graph(new() { ["DeployedConfig"] = Deployed }), "POST"));

        var project = await source.ReadAsync(Acme, "shop");

        Assert.Equal(["app", "worker"], project.Services.Select(s => s.Key));
        Assert.Equal((ServiceRole.Web, 8080, "./bin/rails db:prepare"), (project.Services[0].Role, project.Services[0].Port, project.Services[0].ReleaseCommand));
        Assert.Equal(ServiceRole.Worker, project.Services[1].Role);
        Assert.All(project.Services, s => Assert.True(s.Code.NeedsRepo));
        Assert.Contains(project.Notes, n => n.Text.StartsWith("Fly has no machines for the app", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Machines_come_every_page_by_flys_next_cursor_header()
    {
        var (source, host, _) = Make(Shop());

        await source.ReadAsync(Acme, "shop");

        Assert.Contains("GET /v1/apps/shop/machines?limit=500", host.Asked);
        Assert.Contains("GET /v1/apps/shop/machines?limit=500&cursor=next-2", host.Asked);
        Assert.Contains("POST /graphql", host.Asked);
        Assert.All(host.Tokens, t => Assert.Equal(Macaroon, t));
    }

    // ---- Fly's refusals; the token is never in a message ----

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, "didn't accept the token")]
    [InlineData(HttpStatusCode.Forbidden, true, "refused the token")]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, "had a problem (503)")]
    [InlineData(HttpStatusCode.BadRequest, false, "refused the request (400")]
    public async Task A_refusal_is_a_message_for_the_owner(HttpStatusCode status, bool tokenProblem, string says)
    {
        var (source, _, _) = Make(new FakeHost().Always(_ => FakeHost.Json($$"""{"error": "bad token {{Token}}"}""", status)));

        // The organizations are only nice to know: the apps' list says what's wrong with the token.
        Assert.Empty(await source.TeamsAsync(Acme with { Team = null }));
        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.ProjectsAsync(Acme));

        Assert.Equal(tokenProblem, e.TokenProblem);
        Assert.Contains(says, e.Message);
        Assert.StartsWith("Fly.io", e.Message);
        Assert.DoesNotContain(Macaroon, e.ToString());
    }

    [Fact]
    public async Task An_app_thats_gone_says_so()
    {
        var (source, _, _) = Make(new FakeHost());

        var e = await Assert.ThrowsAsync<HostRefusedException>(() => source.ReadAsync(Acme, "nope"));

        Assert.Equal("The app is gone from Fly.io: it was deleted, or the token can't see it any more.", e.Message);
        Assert.False(e.TokenProblem);
    }

    [Fact]
    public async Task Too_many_requests_waits_as_retry_after_says_and_tries_once_more()
    {
        var calls = 0;
        var (source, _, waits) = Make(new FakeHost().On("/v1/apps?org_slug=acme&limit=500", _ =>
        {
            if (++calls > 1) return FakeHost.Json("""{"apps": []}""");
            var answer = FakeHost.Json("""{"error": "rate limit exceeded"}""", HttpStatusCode.TooManyRequests);
            answer.Headers.TryAddWithoutValidation("Retry-After", "3");
            return answer;
        }));

        Assert.Empty(await source.ProjectsAsync(Acme));
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task A_graphql_refusal_doesnt_stop_the_read()
    {
        var host = Shop(graph: _ => FakeHost.Json($$"""{"errors": [{"message": "unauthorized: {{Token}}"}]}""", HttpStatusCode.Unauthorized));

        var project = await ReadShop(host);

        Assert.Equal(3, project.Services.Count);
        Assert.Null(project.Services[0].ReleaseCommand);
        Assert.Contains(project.Notes, n => n.Text.StartsWith("Fly didn't give the config the app was deployed with", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_token_is_in_no_message_note_or_value_of_a_whole_read()
    {
        var project = await ReadShop();

        var json = JsonSerializer.Serialize(project);
        Assert.DoesNotContain(Macaroon, json);
        Assert.DoesNotContain("not-real-fly", json);
        Assert.DoesNotContain(Macaroon, Acme.ToString());
    }
}
