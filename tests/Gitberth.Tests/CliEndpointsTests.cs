using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Gitberth.Agents;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.SharedVariables;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gitberth.Tests;

/// <summary>
/// What the `gitberth` command line reads besides the tools, on an in-memory server: GET /api/v1/whoami (the token
/// itself), and GET /api/v1/apps/{name}/env, an app's variables for production or previews as its deploys get them. A
/// secret one comes by name only, unless an Admin token asks for the values (secrets=true): that read is in the audit log
/// with the names, never the values, and a Read or Operate token asking for them is refused (403, audited). And list_apps'
/// commit and last deploy, which `gitberth ls` shows.
/// </summary>
public sealed class CliEndpointsTests : IAsyncLifetime
{
    private readonly AppsRig _rig = new();
    private readonly AuditLog _audit = new();
    private ApiTokens _tokens = default!;
    private WebApplication _app = default!;
    private HttpClient _client = default!;
    private int _shop, _site;

    public async Task InitializeAsync()
    {
        string P(string value) => _rig.Protector.Protect(value);
        var shop = new AppDefinition { Name = "shop", Slug = "shop", Owner = "acme", Repo = "shop", CurrentImage = "gitberth/shop:abc1234", CurrentCommit = "abc1234def56" };
        shop.EnvVars.AddRange(
        [
            new EnvVar { Key = "API_URL", ProtectedValue = P("https://api.example.com"), Scope = EnvScope.All },
            new EnvVar { Key = "API_URL", ProtectedValue = P("https://staging.example.com"), Scope = EnvScope.Preview },
            new EnvVar { Key = "STRIPE_KEY", ProtectedValue = P("sk_live_123"), IsSecret = true, Scope = EnvScope.Production },
            new EnvVar { Key = "DATABASE_URL", ProtectedValue = P("postgres://shop:hunter2@postgres:5432/shop") },
            new EnvVar { Key = "NEXT_PUBLIC_NAME", ProtectedValue = P("Shop"), BuildTime = true },
            // Empty: not set, as a deploy leaves it out.
            new EnvVar { Key = "UNSET", ProtectedValue = P("") },
        ]);
        _shop = await _rig.AddAsync(shop);
        _site = await _rig.AddAsync(new AppDefinition { Name = "site", Slug = "site", Source = AppSource.Upload, UploadName = "site.zip", UploadSha = new string('a', 64) });
        await _rig.AddAsync(new SharedVariable { Key = "TZ", ProtectedValue = P("Europe/Oslo"), EveryApp = true });
        // The app's own value of a name wins over a shared one.
        await _rig.AddAsync(new SharedVariable { Key = "API_URL", ProtectedValue = P("https://shared.example.com"), EveryApp = true });

        _tokens = new ApiTokens(_rig.Db, _rig.Settings, _audit);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_rig.Db);
        builder.Services.AddSingleton(_rig.Settings);
        builder.Services.AddSingleton(_rig.Options);
        builder.Services.AddSingleton(_rig.Catalog);
        builder.Services.AddSingleton(_rig.Apps);
        builder.Services.AddSingleton(_rig.Book);
        builder.Services.AddSingleton(_rig.Protector);
        builder.Services.AddSingleton(new SharedStore(_rig.Db, _rig.Protector));
        builder.Services.AddSingleton(_audit);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        builder.Services.AddAuthorization();
        builder.Services.AddGitberthAgents();
        builder.Services.AddSingleton(_tokens);
        _app = builder.Build();
        _app.Use(AgentPaths.Middleware);
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.Use(AgentPaths.ActorMiddleware);
        CliEndpoints.Map(_app);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _rig.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonNode Body)> GetAsync(string path, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _client.SendAsync(request);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private async Task<string> TokenAsync(string name, ApiAccess access, int? days = null) => (await _tokens.CreateAsync(name, access, days)).Secret!;

    private static Dictionary<string, JsonNode> ByName(JsonNode body) =>
        body["variables"]!.AsArray().Select(v => v!).ToDictionary(v => v["name"]!.GetValue<string>());

    [Fact]
    public async Task Whoami_says_the_tokens_name_access_and_expiry_and_gitberths_version()
    {
        var token = await TokenAsync("laptop", ApiAccess.Operate, days: 30);

        var (status, body) = await GetAsync("/api/v1/whoami", token);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("laptop", "Operate", AppVersion.Number), (body["token"]!.GetValue<string>(), body["access"]!.GetValue<string>(), body["version"]!.GetValue<string>()));
        Assert.True(body["expires_at"]!.GetValue<DateTime>() > DateTime.UtcNow.AddDays(29));
        Assert.StartsWith("http", body["address"]!.GetValue<string>());
        // A token that isn't one gets the API's 401.
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("/api/v1/whoami", "gbt_" + new string('x', 43))).Status);
    }

    [Fact]
    public async Task A_read_token_gets_the_production_variables_with_secret_ones_by_name_only()
    {
        var token = await TokenAsync("reader", ApiAccess.Read);

        var (status, body) = await GetAsync("/api/v1/apps/shop/env", token);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("shop", "production", false), (body["app"]!.GetValue<string>(), body["environment"]!.GetValue<string>(), body["secrets"]!.GetValue<bool>()));
        var vars = ByName(body);
        Assert.Equal(["API_URL", "DATABASE_URL", "NEXT_PUBLIC_NAME", "STRIPE_KEY", "TZ"], vars.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("https://api.example.com", "app"), (vars["API_URL"]["value"]!.GetValue<string>(), vars["API_URL"]["from"]!.GetValue<string>()));
        Assert.Equal(("Europe/Oslo", "shared"), (vars["TZ"]["value"]!.GetValue<string>(), vars["TZ"]["from"]!.GetValue<string>()));
        Assert.True(vars["NEXT_PUBLIC_NAME"]["build_time"]!.GetValue<bool>());
        // Marked secret, or secret by its value (a URL with a password): by name only.
        foreach (var secret in new[] { "STRIPE_KEY", "DATABASE_URL" })
        {
            Assert.True(vars[secret]["secret"]!.GetValue<bool>(), secret);
            Assert.Null(vars[secret]["value"]);
        }
        Assert.DoesNotContain("hunter2", body.ToJsonString());
        Assert.DoesNotContain(_audit.Entries, e => e.Action == "app.env.secrets.read");
    }

    [Fact]
    public async Task Previews_get_their_own_values_and_an_app_without_previews_says_so()
    {
        var token = await TokenAsync("reader", ApiAccess.Read);

        var (status, body) = await GetAsync("/api/v1/apps/shop/env?environment=preview", token);

        Assert.Equal(HttpStatusCode.OK, status);
        var vars = ByName(body);
        Assert.Equal("https://staging.example.com", vars["API_URL"]["value"]!.GetValue<string>());
        Assert.False(vars.ContainsKey("STRIPE_KEY"));

        var (refused, why) = await GetAsync("/api/v1/apps/site/env?environment=preview", token);
        Assert.Equal(HttpStatusCode.Conflict, refused);
        Assert.Equal("site isn't deployed from a repo, so it has no previews: leave the environment at production.", why["error"]!.GetValue<string>());

        var (bad, said) = await GetAsync("/api/v1/apps/shop/env?environment=development", token);
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Equal("The environment is production, preview, or the name of one of the app's environments (staging).", said["error"]!.GetValue<string>());

        var (missing, _) = await GetAsync("/api/v1/apps/nothing/env", token);
        Assert.Equal(HttpStatusCode.NotFound, missing);
    }

    [Fact]
    public async Task An_environment_gets_its_own_values_over_the_ones_for_every_deploy_by_its_name()
    {
        var token = await TokenAsync("reader", ApiAccess.Read);
        var staging = await _rig.AddAsync(new AppDefinition { Name = "shop · staging", Slug = "shop-staging", Owner = "acme", Repo = "shop", Branch = "staging", ParentAppId = _shop });
        await _rig.AddAsync(new PreviewInfo { AppId = staging, ParentAppId = _shop, Kind = PreviewKind.Environment, Branch = "staging", Ref = "refs/heads/staging", Environment = "staging" });
        await _rig.AddAsync(new EnvVar { AppId = _shop, Key = "API_URL", ProtectedValue = _rig.Protector.Protect("https://env.example.com"), Scope = EnvScope.Environment, Environment = "staging" });

        var (status, body) = await GetAsync("/api/v1/apps/shop/env?environment=staging", token);
        Assert.Equal(HttpStatusCode.OK, status);
        var vars = ByName(body);
        Assert.Equal("https://env.example.com", vars["API_URL"]["value"]!.GetValue<string>());
        Assert.False(vars.ContainsKey("STRIPE_KEY"));
        Assert.Equal("staging", body["environment"]!.GetValue<string>());

        // The environment's own row: its variables for it, and production's refused.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/api/v1/apps/gb-shop-staging/env?environment=staging", token)).Status);
        var (refused, why) = await GetAsync("/api/v1/apps/gb-shop-staging/env", token);
        Assert.Equal(HttpStatusCode.Conflict, refused);
        Assert.Contains("is the staging environment", why["error"]!.GetValue<string>());
        var (missing, said) = await GetAsync("/api/v1/apps/shop/env?environment=qa", token);
        Assert.Equal(HttpStatusCode.NotFound, missing);
        Assert.Equal("shop has no environment called qa.", said["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Secret_values_go_to_an_admin_token_alone_and_each_read_is_audited_by_name()
    {
        var operate = await TokenAsync("ci", ApiAccess.Operate);
        var admin = await TokenAsync("owner", ApiAccess.Admin);

        var (refused, why) = await GetAsync("/api/v1/apps/shop/env?secrets=true", operate);

        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.Equal("The token ci has Operate access, and reading secret variables' values needs Admin. "
            + "A person can make a token with Admin access in Gitberth's Settings › AI agents and API.", why["error"]!.GetValue<string>());
        Assert.Contains(_audit.Entries, e => e.Action == "auth.token.denied" && e.Outcome == AuditOutcome.Denied && e.Actor.Name == "ci" && e.Target == "env secrets");

        var (status, body) = await GetAsync("/api/v1/apps/shop/env?secrets=true", admin);

        Assert.Equal(HttpStatusCode.OK, status);
        var vars = ByName(body);
        Assert.Equal(("sk_live_123", "postgres://shop:hunter2@postgres:5432/shop"), (vars["STRIPE_KEY"]["value"]!.GetValue<string>(), vars["DATABASE_URL"]["value"]!.GetValue<string>()));
        Assert.True(vars["STRIPE_KEY"]["secret"]!.GetValue<bool>());
        var read = Assert.Single(_audit.Entries, e => e.Action == "app.env.secrets.read");
        Assert.Equal(("owner", AuditActorKind.ApiToken, _shop, "production"), (read.Actor.Name, read.Actor.Kind, read.AppId, read.Target));
        Assert.Equal("Gave the values of 2 secret variables of shop for production to the token owner: STRIPE_KEY, DATABASE_URL.", read.Summary);
        Assert.DoesNotContain("hunter2", read.Summary + string.Join(' ', (read.Changes ?? []).Select(c => c.To)));
        Assert.True(_site > 0);
    }

    [Fact]
    public async Task An_app_gitberth_doesnt_deploy_has_its_containers_own_variables_for_production_only()
    {
        await using var page = new PageRig();
        var view = await page.Services.GetRequiredService<AgentContext>().AppAsync("postgres");

        var lines = await CliEndpoints.LinesAsync(page.Services, view, preview: false, page.Rig.Db, page.Rig.Protector, default);

        // The variables its Environment tab (and get_app) shows as its own, the password secret by its name.
        var password = Assert.Single(lines, l => l.Name == "POSTGRES_PASSWORD");
        Assert.Equal((true, "app"), (password.Secret, password.From));
        var shown = (await page.OkAsync("get_app", new { app = "postgres" }))["env"]!.AsArray().Select(e => e!.Str("name"));
        Assert.Equal(shown.Order(StringComparer.Ordinal), lines.Select(l => l.Name).Order(StringComparer.Ordinal));
        var refused = await Assert.ThrowsAsync<ToolError>(() => CliEndpoints.LinesAsync(page.Services, view, preview: true, page.Rig.Db, page.Rig.Protector, default));
        Assert.Equal((409, "postgres isn't deployed from a repo, so it has no previews: leave the environment at production."), (refused.Status, refused.Message));
    }

    [Fact]
    public async Task List_apps_says_the_commit_each_app_runs_and_its_last_deploy()
    {
        await using var page = new PageRig();
        var older = new Deployment { AppId = page.Rig.OrbId, Status = DeployStatus.Failed, QueuedAt = DateTime.UtcNow.AddHours(-2), FinishedAt = DateTime.UtcNow.AddHours(-2) };
        var newest = new Deployment { AppId = page.Rig.OrbId, Status = DeployStatus.Succeeded, QueuedAt = DateTime.UtcNow.AddMinutes(-5), FinishedAt = DateTime.UtcNow.AddMinutes(-4) };
        await page.Rig.AddAsync(older);
        await page.Rig.AddAsync(newest);

        var listed = await page.OkAsync("list_apps");

        var orb = listed["apps"]!.AsArray().Single(a => a!["name"]!.GetValue<string>() == "orb")!;
        Assert.Equal("1d2948c", orb.Str("commit"));
        Assert.Equal((newest.Id, "Succeeded"), (orb["last_deploy"]!["id"]!.GetValue<int>(), orb["last_deploy"]!.Str("status")));
        // Kanban never deployed here: no last deploy, but the commit it runs.
        var kanban = listed["apps"]!.AsArray().Single(a => a!["name"]!.GetValue<string>() == "Kanban")!;
        Assert.Equal("425df8a", kanban.Str("commit"));
        Assert.Null(kanban["last_deploy"]);
    }
}
