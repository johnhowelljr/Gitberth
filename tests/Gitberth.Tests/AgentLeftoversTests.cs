using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Agents;
using Gitberth.Agents.Tools;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Images;
using Gitberth.Network;
using Gitberth.Railpack;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The agents' plumbing and the tools' rarer answers: the throttles and denials forgetting what's old, a token whose use
/// can't be noted, a forbidden token, a call without a caller, the tool function's refusals by kind, the expired tokens'
/// sweep, and every tool's "still running" answer when its wait runs out (<see cref="AgentContext.ShorterWaits"/>), with an
/// update followed to its end.
/// </summary>
public sealed class AgentLeftoversTests
{
    // ---- throttles and denials ----

    [Fact]
    public void Throttles_and_denials_forget_what_is_old_once_they_hold_ten_thousand()
    {
        var at = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var throttle = new ApiTokenThrottle();
        for (var i = 0; i <= 10_000; i++)
        {
            throttle.Failed($"10.{i / 65536}.{i / 256 % 256}.{i % 256}", at);
            Assert.True(throttle.ShouldAudit($"10.{i / 65536}.{i / 256 % 256}.{i % 256}", at));
        }
        var later = at + ApiTokenThrottle.Window;
        throttle.Failed("192.168.1.9", later);
        Assert.True(throttle.ShouldAudit("192.168.1.9", later));
        // Forgotten: their first failure in a new window.
        for (var i = 0; i < ApiTokenThrottle.MaxFailures - 1; i++) throttle.Failed("10.0.0.1", later);
        Assert.False(throttle.Blocked("10.0.0.1", later));

        var now = at;
        var denials = new ToolDenials { Now = () => now };
        for (var i = 0; i <= 10_000; i++) Assert.Equal(0, denials.ShouldRecord(i, "delete_app"));
        now += ToolDenials.Every;
        Assert.Equal(0, denials.ShouldRecord(20_000, "delete_app"));
        Assert.Equal(0, denials.ShouldRecord(1, "delete_app"));
    }

    // ---- tokens on a server ----

    private sealed class Server : IAsyncDisposable
    {
        public AppsRig Rig { get; }
        public ApiTokens Tokens { get; }
        public WebApplication App { get; }
        public HttpClient Client { get; }

        private Server(AppsRig rig, ApiTokens tokens, WebApplication app)
        {
            Rig = rig;
            Tokens = tokens;
            App = app;
            Client = app.GetTestClient();
        }

        public static async Task<Server> StartAsync()
        {
            var rig = new AppsRig();
            var tokens = new ApiTokens(rig.Db, rig.Settings, new AuditLog());
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(rig.Db);
            builder.Services.AddSingleton(rig.Settings);
            builder.Services.AddSingleton(new AuditLog());
            builder.Services.AddAuthentication(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
            builder.Services.AddAuthorization();
            builder.Services.AddGitberthAgents();
            builder.Services.AddSingleton(tokens);
            var app = builder.Build();
            app.Use(AgentPaths.Middleware);
            app.UseAuthentication();
            app.UseAuthorization();
            // A policy on the token scheme that asks for more than a token: whoever has none is forbidden.
            app.MapGet("/api/v1/owners-only", () => "yours").RequireAuthorization(p => p.AddAuthenticationSchemes(ApiTokenHandler.SchemeName).RequireClaim("gitberth.owner"));
            app.MapGitberthAgents();
            await app.StartAsync();
            return new Server(rig, tokens, app);
        }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
            Rig.Dispose();
        }
    }

    [Fact]
    public async Task A_token_whose_use_cant_be_noted_still_gets_in_and_one_a_policy_refuses_is_forbidden_in_json()
    {
        await using var server = await Server.StartAsync();
        var token = (await server.Tokens.CreateAsync("agent", ApiAccess.Read, null)).Secret!;
        await using (var db = server.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_use BEFORE UPDATE ON ApiTokens BEGIN SELECT RAISE(ABORT, 'read-only'); END");

        using var tools = new HttpRequestMessage(HttpMethod.Get, "/api/v1/tools");
        tools.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await server.Client.SendAsync(tools)).StatusCode);

        using var owners = new HttpRequestMessage(HttpMethod.Get, "/api/v1/owners-only");
        owners.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var forbidden = await server.Client.SendAsync(owners);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal("This token can't do that.", JsonNode.Parse(await forbidden.Content.ReadAsStringAsync())!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_tool_call_without_a_caller_is_refused_401()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await AgentEndpoints.CallAsync(context, "list_apps");
        Assert.Equal(401, context.Response.StatusCode);
        Assert.Equal(("null", "as it is"), (ToolJson.Write(null), ToolJson.Write("as it is")));
    }

    private sealed class Heard : ILogger<ApiTokenExpiry>
    {
        public List<string> Said { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Said) Said.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task The_expired_tokens_sweep_reads_a_broken_record_as_none_and_carries_on_when_it_fails()
    {
        using var rig = new AppsRig();
        var tokens = new ApiTokens(rig.Db, rig.Settings, new AuditLog());
        await rig.Settings.SetAsync(ApiTokens.ExpiredNotedKey, "{not json");
        Assert.Equal(0, await tokens.NoteExpiredAsync());

        await using (var db = rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE ApiTokens RENAME TO ApiTokensGone");
        var heard = new Heard();
        var sweep = new ApiTokenExpiry(tokens, heard);
        await sweep.StartAsync(CancellationToken.None);
        try
        {
            await Eventually.UntilAsync(() => { lock (heard.Said) return heard.Said.Contains("Couldn't look for expired API tokens"); }, "the sweep's failure said");
        }
        finally
        {
            await sweep.StopAsync(CancellationToken.None);
        }
    }

    // ---- the tool function's refusals by kind ----

    [Fact]
    public async Task A_tool_says_what_failed_by_its_kind_and_a_cancelled_call_stays_cancelled()
    {
        await using var page = new PageRig();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AgentToolCalls.CallAsync(page.Services, "list_apps", null, ct: new CancellationToken(true)));
        Assert.Equal(400, (await page.RefusedAsync("list_deployments", new { app = "orb", limit = new { many = true } })).Status);

        // A service's own refusal is a conflict: a preview that has nothing deployed has nothing to promote.
        var id = await page.Rig.AddAsync(new AppDefinition { Name = "orb · PR #3", Slug = "orb-pr-3", Owner = "acme", Repo = "orb", ParentAppId = page.Rig.OrbId, AutoDeploy = false });
        await page.Rig.AddAsync(new PreviewInfo { AppId = id, ParentAppId = page.Rig.OrbId, Kind = PreviewKind.PullRequest, PullRequest = 3, Branch = "fix" });
        Assert.Equal((409, "The preview hasn't been deployed yet, so there's nothing to promote."), await page.RefusedAsync("promote_preview", new { preview = "orb-pr-3" }));
        // Anything else is Gitberth's own failure.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Domains RENAME TO DomainsGone");
        Assert.Equal(500, (await page.RefusedAsync("list_domains")).Status);
    }

    [Fact]
    public async Task Two_apps_of_one_name_are_named_by_key_and_a_variant_no_row_has_is_refused_with_the_ones_there_are()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new AppDefinition { Name = "Kanban", Slug = "kanban-2", Owner = "acme", Repo = "kanban2", CurrentImage = "gitberth/kanban2:1" });
        var (status, error) = await page.RefusedAsync("get_app", new { app = "kanban" });
        Assert.Equal(400, status);
        Assert.StartsWith("More than one app is called kanban: ", error);

        var hub = new DockerHubStandIn("library", "nginx");
        foreach (var tag in new[] { "1.27.3", "1.27", "latest" }) hub.Tag(tag, "a");
        page.Http.Answer = request => hub.Answer(request) ?? FakeHttp.Json("{}", HttpStatusCode.NotFound);
        var (variant, why) = await page.RefusedAsync("list_image_tags", new { image = "nginx", variant = "alpine" });
        Assert.Equal(400, variant);
        Assert.StartsWith("nginx has no variant alpine: its variants are ", why);
    }

    [Fact]
    public async Task A_grep_that_takes_too_long_on_a_line_skips_it()
    {
        // A pattern whose matcher can't keep a small automaton, on a line long enough to take it past its 200 ms.
        var match = AppReadTools.Matcher("/(a|b)*a(a|b){24}c/");
        var random = new Random(7);
        var line = string.Create(6_000_000, random, (span, r) => { for (var i = 0; i < span.Length; i++) span[i] = r.Next(2) == 0 ? 'a' : 'b'; });
        Assert.False(match(line));
    }

    // ---- create, change and add: the answers the other tests don't see ----

    // psql in every Postgres container answers as a superuser of Postgres 18.1.
    private static void PostgresAnswers(PageRig page) =>
        page.Services.AddSingleton(new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args is ["exec", ..] && args.Contains("psql")
                ? Task.FromResult(new ProcessResult(0, "180001|t\n", ""))
                : page.Rig.Engine.RunAsync(args, options, ct),
        });

    [Fact]
    public async Task A_postgres_database_is_added_on_the_one_server_there_is()
    {
        await using var page = new PageRig();
        var cli = new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args is ["exec", ..] && args.Contains("psql")
                ? Task.FromResult(new ProcessResult(0, "180001|t\n", ""))
                : page.Rig.Engine.RunAsync(args, options, ct),
        };
        page.Services.AddSingleton(new DatabaseService(page.Rig.Db, TestEngines.Home(cli: cli), page.Rig.Protector,
            new DatabaseServers(TestEngines.Home(cli: cli), page.Rig.Settings, page.Rig.Options, NullLogger<DatabaseServers>.Instance), page.Rig.Options,
            NullLogger<DatabaseService>.Instance, catalog: page.Rig.Catalog));
        page.Rig.Engine.SetRunning("postgres", DateTime.UtcNow.AddHours(-1));
        var added = await page.OkAsync("add_database", new { app = "orb", kind = "postgres" });
        Assert.Equal("orb", added.Str("app"));
        Assert.NotNull(added["database_id"]);
    }

    [Fact]
    public async Task A_repos_create_says_railpack_was_asked_for_reads_its_compose_files_variables_and_takes_no_free_port_when_none_can_be_read()
    {
        await using var page = new PageRig();
        var git = new GitServerStandIn();
        git.Branch("main", ("compose.yaml", """
            services:
              web:
                image: nginx:1.27
                ports: ["8080:80"]
                environment: ["API_URL=${API_URL}"]
            """));
        git.Branch("node", ("package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"4.19.0"}}"""), ("server.js", "x"));
        page.Services.AddSingleton(new GitClient(page.Rig.Options, page.Rig.Settings) { Runner = git.RunAsync });
        // The app service as Program.cs builds it: with the host-port map, which asks Docker for the ports in use.
        page.Services.AddSingleton<AppService>();
        Assert.Equal(400, (await page.RefusedAsync("create_app", new { source = "git", build = "railpack", repo = "not a url" })).Status);

        var (status, made) = await page.CallAsync("create_app", new { source = "git", repo = "https://github.com/acme/site", use_compose = true });
        Assert.True(status == 200, made.ToJsonString());
        await using (var db = page.Rig.Db.CreateDbContext())
            Assert.Contains(await db.EnvVars.AsNoTracking().Select(v => v.Key).ToListAsync(), k => k == "API_URL");

        // Docker can't say which host ports are taken: no free one is suggested, and the check after it says why.
        page.Rig.Engine.BeforeRequest = _ => throw new InvalidOperationException("Docker isn't answering.");
        page.Rig.Engine.BeforeCommand = _ => throw new InvalidOperationException("Docker isn't answering.");
        var (failed, body) = await page.CallAsync("create_app", new { source = "git", repo = "https://github.com/acme/site", branch = "node", name = "api" });
        Assert.True(failed is 409 or 500, body.ToJsonString());
    }

    [Fact]
    public async Task A_non_git_apps_internal_web_port_is_published_through_a_change_before_its_domain_is_added()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<Gitberth.Domains.DomainService>();
        page.Services.AddSingleton<AppService>();
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        const string account = "0123456789abcdef0123456789abcdef", tunnel = "11111111-2222-4333-8444-555555555555";
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{account}}","t":"{{tunnel}}","s":"c2VjcmV0"}"""));
        page.Rig.Engine.Inspect("cloudflare-tunnel")["Args"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        page.Rig.Engine.Inspect("cloudflare-tunnel")["Config"]!["Cmd"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        page.Http.Answer = new CloudflareStandIn(account, tunnel).Answer;
        page.Rig.Engine.AddLike("sample-index", "web-int");
        page.Rig.Engine.Inspect("web-int")["HostConfig"]!["PortBindings"] = new JsonObject();
        page.Rig.Engine.Listed("web-int")["Ports"] = new JsonArray(new JsonObject { ["PrivatePort"] = 80, ["Type"] = "tcp" });

        // The tests never change a container: the change's refusal is said, and the domain isn't added.
        var (status, error) = await page.RefusedAsync("add_domain", new { app = "web-int", hostname = "shop.example.com" });
        Assert.Equal(409, status);
        Assert.StartsWith("shop.example.com wasn't added: its web port wasn't published.", error);
    }

    [Fact]
    public async Task A_non_git_apps_web_port_published_by_its_change_gets_the_domain()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<Gitberth.Domains.DomainService>();
        page.Services.AddSingleton<AppService>();
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        const string account = "0123456789abcdef0123456789abcdef", tunnel = "11111111-2222-4333-8444-555555555555";
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{account}}","t":"{{tunnel}}","s":"c2VjcmV0"}"""));
        page.Rig.Engine.Inspect("cloudflare-tunnel")["Args"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        page.Rig.Engine.Inspect("cloudflare-tunnel")["Config"]!["Cmd"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        page.Http.Answer = new CloudflareStandIn(account, tunnel).Answer;
        page.Rig.Engine.AddLike("sample-index", "web-int");
        page.Rig.Engine.Inspect("web-int")["HostConfig"]!["PortBindings"] = new JsonObject();
        page.Rig.Engine.Listed("web-int")["Ports"] = new JsonArray(new JsonObject { ["PrivatePort"] = 80, ["Type"] = "tcp" });
        // The change engine recreates web-int in an engine kept in memory, which does change containers.
        var engine = new FakeEngine(new FakeClock());
        var inspect = (JsonObject)page.Rig.Engine.Inspect("web-int").DeepClone();
        engine.Images[(string)inspect["Config"]!["Image"]!] = new JsonObject { ["Id"] = (string)inspect["Image"]!, ["Config"] = new JsonObject() };
        engine.Add(inspect).Listens = [80];
        page.Services.AddSingleton(new Gitberth.Engines.HomeEngine(page.Rig.Api, page.Rig.Cli, engine));
        page.Services.GetRequiredService<PortChanger>().StableFor = TimeSpan.Zero;

        var done = await page.OkAsync("add_domain", new { app = "web-int", hostname = "shop.example.com" });

        Assert.Equal("shop.example.com", (string)done["hostname"]!);
        Assert.Contains(engine.Calls, c => c.StartsWith("create web-int_new_", StringComparison.Ordinal));
    }

    // ---- "still running" ----

    [Fact]
    public async Task Every_wait_that_runs_out_says_its_still_going()
    {
        AgentContext.ShorterWaits.Value = TimeSpan.FromMilliseconds(50);
        await using var rig = new NewAppRig();
        rig.Image('a', ["nginx:1.27"], exposed: ["80/tcp"]);
        var page = rig.Page;
        var held = new TaskCompletionSource();
        try
        {
            // A new image app whose create doesn't end in time.
            rig.Steps.RowGate = held;
            var creating = await page.OkAsync("create_app", new { source = "image", image = "nginx:1.27", name = "slow", wait = true });
            Assert.True(creating["still_running"]!.GetValue<bool>());

            // A pull that doesn't end in time, and a change that doesn't.
            rig.Docker.Pulls["docker.io/library/postgres:19"] = (["{\"status\":\"Pulling from library/postgres\"}"], null);
            rig.Docker.PullGate = held;
            page.Rig.Engine.BeforeRequest = async path =>
            {
                if (path.Contains("/containers/create", StringComparison.Ordinal)) await held.Task;
            };
            var (pulling, why) = await page.RefusedAsync("update_app_settings", new { app = "postgres", image = "postgres:19" });
            Assert.Equal((409, "Still pulling postgres:19 after 10 minutes: call again once it's pulled (list_images shows it then)."), (pulling, why));
            var (status, changing) = await page.CallAsync("set_env_vars", new { app = "postgres", set = new[] { new { name = "MODE", value = "live" } }, wait = true });
            Assert.True(status == 200, changing.ToJsonString());
            Assert.True(changing["still_running"]?.GetValue<bool>() ?? changing["changed"] is not null, changing.ToJsonString());

            // A Postgres server whose setup doesn't end in time.
            var servers = page.Services.GetRequiredService<DatabaseServers>();
            typeof(DatabaseServers).GetField("_creation", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(servers, new ServerCreation { Completion = new TaskCompletionSource<CreateResult>().Task });
            Assert.True((await page.OkAsync("create_postgres_server", new { wait = true }))["still_running"]!.GetValue<bool>());
        }
        finally
        {
            held.TrySetResult();
            AgentContext.ShorterWaits.Value = null;
        }
    }

    // An UpdateService on ImageKit's images and steps, with postgres:18 newer on Docker Hub: its pull brings the new image.
    private const string Old = "sha256:3a4264520e121176619f54ff867d12774bc81e95e7b84db58d63bccdb6144b81";
    private const string Remote = "sha256:e3d24f6906d0760bf4da0dae872415391ededefad23fd471c47dc53b0ddf3c42";

    /// <summary>A database whose contexts, once <see cref="Holding"/> says so, wait for <see cref="Gate"/>.</summary>
    private sealed class HeldDb(ImageKit.Db inner) : IDbContextFactory<GitberthDb>
    {
        public Func<bool> Holding { get; set; } = () => false;
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public GitberthDb CreateDbContext() => inner.CreateDbContext();

        public async Task<GitberthDb> CreateDbContextAsync(CancellationToken ct = default)
        {
            if (Holding()) await Gate.Task.WaitAsync(ct);
            return inner.CreateDbContext();
        }
    }

    private static (UpdateService Updates, ImageKit.UpdateSteps Steps, HeldDb Db) Newer(ImageKit.Db kit)
    {
        var engine = new ImageKit.Engine();
        var steps = new ImageKit.UpdateSteps(kit);
        engine.Add(DockerFixtures.Json("image-postgres.json").AsObject());
        steps.Containers["postgres"] = DockerFixtures.Inspect("postgres");
        engine.Uses("postgres", Old, "postgres:18");
        using (var db = kit.CreateDbContext())
        {
            db.ImageChecks.Add(new ImageCheck { Reference = "docker.io/library/postgres:18", RemoteDigest = Remote, CheckedAt = DateTime.UtcNow });
            db.SaveChanges();
        }
        var fresh = ImageKit.Id('9');
        engine.Pulls["docker.io/library/postgres:18"] = (ImageKit.Fixture("Images", "pull-postgres-18.jsonl").Split('\n'), () =>
        {
            engine.Add(ImageKit.Image(fresh, [], ["postgres@" + Remote], exposed: ["5432/tcp"], volumes: ["/var/lib/postgresql"]));
            engine.Tag("postgres:18", fresh);
        });
        var held = new HeldDb(kit);
        return (new UpdateService(steps, ImageKit.Images(engine, kit), held, NullLogger<UpdateService>.Instance), steps, held);
    }

    [Fact]
    public async Task An_update_is_started_or_followed_to_its_end_and_a_follow_up_that_takes_long_isnt_waited_for()
    {
        using var kit = new ImageKit.Db();
        await using var page = new PageRig();
        var (updates, steps, held) = Newer(kit);
        page.Services.AddSingleton(updates);
        var started = await page.OkAsync("apply_update", new { app = "postgres" });
        Assert.Equal((true, true, "Started: Gitberth is going to update postgres. get_app shows how it ended, or call again with wait."),
            (started["changed"]!.GetValue<bool>(), started["started"]!.GetValue<bool>(), started.Str("message")));
        Assert.Equal("Stopped orb.", (await page.OkAsync("stop_app", new { app = "orb", confirm = "orb" })).Str("message"));

        // Again, followed: the job ends, its follow-up (writing what it ran before) is held, and isn't waited for long.
        steps.Containers["postgres"]["Image"] = Old;
        held.Holding = () => steps.Calls.Count(c => c.StartsWith("start ", StringComparison.Ordinal)) >= 2;
        AgentContext.ShorterWaits.Value = TimeSpan.FromMilliseconds(50);
        try
        {
            var followed = await page.OkAsync("apply_update", new { app = "postgres", wait = true });
            Assert.Equal((true, "Done"), (followed["changed"]!.GetValue<bool>(), followed.Str("outcome")));

            // And one whose job doesn't end in time.
            held.Gate.TrySetResult();
            steps.Containers["postgres"]["Image"] = Old;
            steps.Pending = new TaskCompletionSource<PortChangeResult>().Task;
            var running = await page.OkAsync("apply_update", new { app = "postgres", wait = true });
            Assert.True(running["still_running"]!.GetValue<bool>());
        }
        finally
        {
            held.Gate.TrySetResult();
            AgentContext.ShorterWaits.Value = null;
        }

        // Followed with nothing held: its follow-up is waited for to its end.
        held.Holding = () => false;
        steps.Pending = null;
        steps.Containers["postgres"]["Image"] = Old;
        Assert.Equal("Done", (await page.OkAsync("apply_update", new { app = "postgres", wait = true })).Str("outcome"));
    }
}
