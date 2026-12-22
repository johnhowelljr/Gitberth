using Gitberth.Agents;
using Gitberth.Data;
using Gitberth.Security;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gitberth.Tests;

/// <summary>
/// What each role may do, decided in one place (<see cref="Rights"/>), and a table over every page, endpoint and agent tool
/// of the act it asks that place for: a new one fails here until it says.
/// </summary>
public sealed class RightsTests
{
    // What each role may do, act by act: the whole matrix, so a change to it is a change here.
    [Theory]
    [InlineData(UserRole.Owner, "See SeeSecrets Operate ChangeApps Terminal Settings Backups AllTokens Users Owners OwnAccount OwnTokens Host")]
    [InlineData(UserRole.Admin, "See SeeSecrets Operate ChangeApps Terminal Settings Backups AllTokens Users OwnAccount OwnTokens Host")]
    [InlineData(UserRole.Developer, "See SeeSecrets Operate ChangeApps Terminal OwnAccount OwnTokens")]
    [InlineData(UserRole.Viewer, "See OwnAccount OwnTokens")]
    public void Each_role_may_do_what_it_says_and_nothing_else(UserRole role, string acts)
    {
        var allowed = Enum.GetValues<Act>().Where(a => Rights.Allows(new Who(1, "dana", role), a)).Select(a => a.ToString());
        Assert.Equal(acts, string.Join(' ', allowed));
    }

    [Fact]
    public void A_guest_keeps_an_admins_rights_but_people_tokens_and_an_account_and_nobody_may_do_anything()
    {
        var guest = Who.ForGuest("guest 3fa94c21");
        Assert.Equal("See SeeSecrets Operate ChangeApps Terminal Settings Backups", string.Join(' ', Enum.GetValues<Act>().Where(a => Rights.Allows(guest, a))));
        Assert.Empty(Enum.GetValues<Act>().Where(a => Rights.Allows(null, a)));
        Assert.Empty(Enum.GetValues<Act>().Where(a => Rights.Allows(Who.ForGone("dana"), a)));
        Assert.Equal("Guests can't manage people: sign in at Gitberth's own address for that.", Rights.Refusal(guest, Act.Users));
        Assert.Equal("dana isn't one of Gitberth's users any more.", Rights.Refusal(Who.ForGone("dana"), Act.See));
        Assert.Equal("Sign in first.", Rights.Refusal(null, Act.See));
        Assert.Equal("Viewers can't see secret values. An Owner or Admin can give you the Developer role.", Rights.Refusal(new Who(2, "vic", UserRole.Viewer), Act.SeeSecrets));
        Assert.Equal("Developers can't save or restore Gitberth. An Owner or Admin can do it, or give you the Admin role.", Rights.Refusal(new Who(3, "dev", UserRole.Developer), Act.Backups));
    }

    [Fact]
    public void Each_act_has_a_policy_that_names_it()
    {
        foreach (var act in Enum.GetValues<Act>()) Assert.Equal(act, Rights.ActOf(Rights.Policy(act)));
        Assert.Null(Rights.ActOf(ApiTokenHandler.Policy));
        Assert.Null(Rights.ActOf(null));
        Assert.Equal((Rights.Policy(Act.See), Rights.Policy(Act.ChangeApps), Rights.Policy(Act.Settings), Rights.Policy(Act.OwnAccount)),
            (Rights.Policies.See, Rights.Policies.ChangeApps, Rights.Policies.Settings, Rights.Policies.OwnAccount));
    }

    // Every page Gitberth has, by its address, and the act it asks Rights for: none (anonymous on purpose), or one of the acts.
    private static readonly string[] Pages =
    [
        "/ => See", "/Error => anonymous", "/account => OwnAccount", "/apps => See", "/apps/move-in => ChangeApps", "/apps/new => ChangeApps",
        "/apps/{AppId:int}/deployments/{DeploymentId:int} => See", "/apps/{Key} => See", "/apps/{Key}/{Tab} => See", "/audit => See",
        "/containers => See", "/containers/{Name} => See", "/containers/{Name}/{Tab} => See", "/health => See", "/help => See", "/help/{*Page} => See",
        "/invite/{Token} => anonymous", "/login => anonymous", "/network => See", "/no-access => See", "/not-found => anonymous", "/restoring => See",
        "/settings => Settings", "/sites => See", "/sites/{Name} => See", "/sites/{Name}/{Tab} => See",
    ];

    [Fact]
    public void Every_page_asks_rights_for_its_act()
    {
        var pages = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetCustomAttributes(typeof(RouteAttribute), inherit: false).Cast<RouteAttribute>().Select(r => (Type: t, r.Template)))
            .Select(p => $"{p.Template} => {(Rights.PageAct(p.Type) is { } act ? act.ToString() : "anonymous")}")
            .Order(StringComparer.Ordinal).ToList();
        Assert.True(Pages.Order(StringComparer.Ordinal).SequenceEqual(pages), "The pages and their acts are now:\n" + string.Join("\n", pages.Select(p => $"\"{p}\",")));
    }

    // Every endpoint besides the pages, by its methods and address, and what it asks: an act (a policy or its own check), an
    // API token (whose user bounds it), or anonymous on purpose (signed hooks, the health check, the status page).
    private static readonly string[] Endpoints =
    [
        "* /api/{**rest} => anonymous", "* /hooks/bitbucket => anonymous", "* /hooks/deploy/{**token} => anonymous", "* /hooks/git/{host}/{key} => anonymous",
        "* /hooks/gitea/{host} => anonymous", "* /hooks/github => anonymous", "* /hooks/gitlab => anonymous", "* /terminal => checks Terminal",
        "DELETE /api/v1/sites/{name} => token", "GET /account/renew => anonymous", "GET /signin/{provider} => anonymous", "GET /signin/{provider}/callback => anonymous", "GET /api/v1/apps/{name}/env => token", "GET /api/v1/openapi.json => token",
        "GET /api/v1/sites/ => token", "GET /api/v1/sites/{name} => token", "GET /api/v1/tools => token", "GET /api/v1/whoami => token",
        "GET /audit/export => See", "GET /backup/download/{id} => Backups", "GET /down-page/preview => See", "GET /files/download => checks Terminal",
        "GET /help-media/{**path} => See", "GET /help-tips.json => See", "GET /logs/export => See", "GET /templates/{id}/icon => See",
        "GET,HEAD /healthz => anonymous", "GET,HEAD /status => anonymous", "GET,HEAD /status.json => anonymous",
        "POST /api/v1/apps/{name}/upload => token", "POST /api/v1/sites/ => token", "POST /api/v1/sites/{name} => token",
        "POST /api/v1/sites/{name}/move => token", "POST /api/v1/sites/{name}/rollback => token", "POST /api/v1/tools/{name} => token",
        "POST /backup/upload => checks Backups", "POST /databases/dump-upload => checks ChangeApps", "POST /files/upload => checks Terminal",
        "POST /logout => anonymous", "POST /mcp/ => token", "POST /uploads => checks ChangeApps",
        "POST /account/passkeys => OwnAccount", "POST /account/passkeys/options => OwnAccount", "POST /login/passkey => anonymous", "POST /login/passkey/options => anonymous",
    ];

    // Every interface and every class of Gitberth's is a service here: the endpoints are only looked at, never called, so
    // their delegates need nothing real behind them.
    private sealed class Lenient(IServiceProvider inner) : IServiceProvider, IServiceProviderIsService, IDisposable, IAsyncDisposable
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IServiceProviderIsService) ? this : inner.GetService(serviceType);

        public bool IsService(Type serviceType) =>
            serviceType.IsInterface || (serviceType.IsClass && serviceType.Namespace?.StartsWith("Gitberth", StringComparison.Ordinal) == true)
            || (inner as IServiceProviderIsService)?.IsService(serviceType) == true;

        public void Dispose() => (inner as IDisposable)?.Dispose();

        public ValueTask DisposeAsync() => inner is IAsyncDisposable a ? a.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class LenientFactory : IServiceProviderFactory<IServiceCollection>
    {
        public IServiceCollection CreateBuilder(IServiceCollection services) => services;

        public IServiceProvider CreateServiceProvider(IServiceCollection containerBuilder) => new Lenient(containerBuilder.BuildServiceProvider());
    }

    [Fact]
    public async Task Every_endpoint_asks_rights_for_its_act_takes_a_token_or_is_anonymous_on_purpose()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.Host.UseServiceProviderFactory(new LenientFactory());
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        builder.Services.AddAuthorization(Rights.AddPolicies);
        builder.Services.AddAntiforgery();
        builder.Services.AddGitberthAgents();
        await using var app = builder.Build();
        GitberthEndpoints.Map(app);

        var found = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Select(e =>
            {
                var methods = e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } m ? string.Join(',', m) : "*";
                var policies = e.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToList();
                var decision = e.Metadata.GetMetadata<ChecksActAttribute>() is { } checks ? $"checks {checks.Act}"
                    : policies.Contains(ApiTokenHandler.Policy) ? "token"
                    : policies.Select(Rights.ActOf).FirstOrDefault(a => a is not null) is { } act ? act.ToString()
                    : e.Metadata.GetMetadata<IAllowAnonymous>() is not null ? "anonymous"
                    : policies.Count > 0 ? "a bare RequireAuthorization: name its act"
                    : "nothing: it must name its act, take a token, or be anonymous on purpose";
                return $"{methods} /{e.RoutePattern.RawText!.TrimStart('/')} => {decision}";
            })
            .Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(Endpoints.Order(StringComparer.Ordinal).SequenceEqual(found), "The endpoints and what they ask are now:\n" + string.Join("\n", found.Select(f => $"\"{f}\",")));
    }

    [Fact]
    public async Task The_services_refuse_a_viewer_what_their_pages_never_offer()
    {
        using var rig = new AppsRig();
        const int app = 1;
        using (Rights.Begin(new Who(5, "vic", UserRole.Viewer)))
        {
            var refused = await Assert.ThrowsAsync<RightsException>(() => rig.Actions.RestartAsync(app));
            Assert.Equal("Viewers can't deploy, restart, start or stop apps. An Owner or Admin can give you the Developer role.", refused.Message);
            await Assert.ThrowsAsync<RightsException>(() => rig.Actions.StopAsync(app));
            await Assert.ThrowsAsync<RightsException>(() => rig.Actions.DeployAsync(app));
            Assert.Throws<RightsException>(() => rig.Actions.CancelDeploy(app));
            Assert.Equal("Viewers can't change apps. An Owner or Admin can give you the Developer role.",
                (await Assert.ThrowsAsync<RightsException>(() => rig.Actions.DeleteAsync(app, false, false))).Message);
        }
        // A removed user's open page acts for someone who may do nothing at all.
        using (Rights.Begin(Who.ForGone("dana")))
            await Assert.ThrowsAsync<RightsException>(() => rig.Actions.StartAsync(app));
        // A Developer may (the refusal, if any, is the app's own, never Rights'): nothing is thrown before the work.
        using (Rights.Begin(new Who(6, "dev", UserRole.Developer)))
            Assert.False(rig.Actions.CancelDeploy(app));
    }

    // Every agent tool by the act Rights asks of its token's user; its access level is asked as well (ToolAccess).
    private static readonly Dictionary<Act, string[]> Tools = new()
    {
        [Act.See] = ["list_apps", "get_app", "get_app_logs", "get_app_stats", "get_app_analytics", "list_deployments", "get_deployment", "list_previews",
            "list_environments", "get_app_firewall", "get_app_protection", "get_health", "list_domains", "get_uptime", "query_audit_log", "list_databases",
            "list_updates", "list_images", "search_images", "list_image_tags", "list_templates", "list_git_hosts", "get_settings"],
        [Act.Operate] = ["deploy_app", "restart_app", "start_app", "stop_app", "rollback_app", "cancel_deploy", "advance_rollout", "roll_back_rollout",
            "promote_preview", "promote_environment", "check_updates", "apply_update", "run_cron_now", "set_previews"],
        [Act.ChangeApps] = ["move_app", "create_app", "delete_app", "set_env_vars", "update_app_settings", "set_preview_settings", "add_database",
            "remove_database", "set_file_storage_public", "create_deploy_hook", "delete_deploy_hook", "add_environment", "remove_environment",
            "set_app_firewall", "add_domain", "remove_domain", "set_main_domain", "protect_domain", "set_domain_redirect", "set_app_protection",
            "make_share_link", "revoke_share_link", "make_bypass_secret"],
        [Act.Settings] = ["list_shared_variables", "set_shared_variable", "set_notifications", "set_update_settings", "set_uptime_settings",
            "set_status_page", "create_mysql_server", "create_mongodb_server", "create_postgres_server"],
        [Act.SeeSecrets] = ["get_bypass_secret"],
    };

    [Fact]
    public void Every_agent_tool_asks_rights_for_its_act()
    {
        var expected = Tools.SelectMany(t => t.Value.Select(name => $"{name} => {t.Key}")).Order(StringComparer.Ordinal).ToList();
        var found = ToolCatalog.All.Select(t => $"{t.Name} => {t.Act}").Order(StringComparer.Ordinal).ToList();
        Assert.True(expected.SequenceEqual(found), "The tools and their acts are now:\n" + string.Join("\n", found));
        // A Viewer's token is shown only the tools that see; a Developer's every tool but Gitberth's settings.
        var viewer = new ApiCaller(1, "t", ApiAccess.Admin, Audit.AuditVia.Mcp, null, 2, "vic", UserRole.Viewer);
        Assert.Equal(Tools[Act.See].Order(StringComparer.Ordinal), ToolCatalog.All.Where(viewer.May).Select(t => t.Name).Order(StringComparer.Ordinal));
        var developer = viewer with { Role = UserRole.Developer };
        Assert.Equal(ToolCatalog.All.Count - Tools[Act.Settings].Length, ToolCatalog.All.Count(developer.May));
    }
}
