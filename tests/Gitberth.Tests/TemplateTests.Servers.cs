using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Network;
using Gitberth.Templates;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// A template installed onto a server (M6b2): one with one service goes there as an image app (its service's image, command,
/// variables, volumes, port and health check), its databases containers of their own beside it; one with more stays on this
/// host, said in a sentence. The file's values made of others are kept as written, for each deploy to fill in.
/// </summary>
public sealed partial class TemplateTests
{
    [Fact]
    public void Every_template_with_one_service_goes_to_a_server_and_one_with_more_says_it_stays_here()
    {
        foreach (var t in TemplateCatalog.Bundled.All)
        {
            var (settings, problems) = TemplateOnServer.Settings(t, "app");
            if (t.Services.Count > 1)
            {
                Assert.Null(settings);
                Assert.Equal([TemplateOnServer.OnThisHostOnly(t)!], problems);
                Assert.StartsWith($"It runs {t.Services.Count} services (", problems[0], StringComparison.Ordinal);
                continue;
            }
            Assert.True(problems.Count == 0, $"{t.Id}: {string.Join(" | ", problems)}");
            Assert.Null(TemplateOnServer.OnThisHostOnly(t));
            Assert.Equal(t.Images.Single(), settings!.Image);
            Assert.Equal([$"{t.Web.Port}/tcp:Internal"], settings.Ports.Select(p => $"{p.ContainerPort}/{p.Protocol}:{p.Access}"));
            Assert.True(settings.Resources.MemoryBytes >= 512L * 1024 * 1024, t.Id);
            Assert.Empty(Gitberth.Deploy.ServerRules.NotCarried(settings));
            // Its volumes are its own, named for it; none of the template's own names is passed on to itself.
            Assert.All(settings.Mounts, m => Assert.True(m.Kind == MountKind.Volume && m.Source.StartsWith("gb-app-", StringComparison.Ordinal), $"{t.Id}: {m.Source}"));
            Assert.DoesNotContain(settings.Env, e => e.Value == "${" + e.Key + "}" && t.Inputs.Any(i => i.Name == e.Key));
        }
        Assert.Equal(["ghost", "wordpress"], TemplateCatalog.Bundled.All.Where(t => t.Services.Count > 1).Select(t => t.Id).Order());
    }

    [Fact]
    public void A_templates_service_on_a_server_keeps_its_files_values_made_of_others_for_each_deploy_to_fill_in()
    {
        var (settings, problems) = TemplateOnServer.Settings(TemplateCatalog.Bundled.Find("miniflux")!, "reader");
        Assert.Empty(problems);
        Assert.Equal(["BASE_URL=${APP_URL}", "CREATE_ADMIN=1", "DATABASE_URL=${DATABASE_URL}?sslmode=disable", "RUN_MIGRATIONS=1"],
            settings!.Env.Select(e => $"{e.Key}={e.Value}").Order(StringComparer.Ordinal));
        Assert.Equal(("miniflux/miniflux:2.3.5", 512L * 1024 * 1024), (settings.Image, settings.Resources.MemoryBytes));

        // A command's words keep theirs too; a volume is the app's own; its health check is carried.
        var (loki, _) = TemplateOnServer.Settings(TemplateCatalog.Bundled.Find("loki")!, "logs");
        Assert.Contains("-store.retention=${KEEP_DAYS}d", loki!.Command!);
        Assert.Equal(["gb-logs-data:/loki"], loki.Mounts.Select(m => $"{m.Source}:{m.Target}"));
        var (umami, _) = TemplateOnServer.Settings(TemplateCatalog.Bundled.Find("umami")!, "stats");
        Assert.Equal(HealthMode.Custom, umami!.Health.Mode);
        Assert.Equal(["CMD-SHELL", "curl -fs http://localhost:3000/api/heartbeat || exit 1"], umami.Health.Test!);
        var (vikunja, _) = TemplateOnServer.Settings(TemplateCatalog.Bundled.Find("vikunja")!, "tasks");
        Assert.Equal("0:0", vikunja!.User);
    }

    [Theory]
    [InlineData("${DATABASE_URL}?sslmode=disable", "postgres://u:p@10.0.0.5:5432/d?sslmode=disable")]
    [InlineData("pg://${DB_HOST}:${DB_PORT}?u=$DB_USER", "pg://10.0.0.5:5432?u=u")]
    [InlineData("${APP_URL}/", "http://10.0.0.9:8080/")]
    [InlineData("${MISSING}", "")]
    [InlineData("${MISSING:-fallback}|${EMPTY:-colon}|${EMPTY-dash}", "fallback|colon|")]
    [InlineData("${DB_PORT:+set}|${MISSING:+set}|${MISSING?gone}", "set||")]
    [InlineData("cost $$5 and $${APP_URL}", "cost $5 and ${APP_URL}")]
    [InlineData("no variables", "no variables")]
    public void A_value_made_of_others_is_filled_in_as_compose_fills_it(string written, string filled)
    {
        var values = new Dictionary<string, string>
        {
            ["DATABASE_URL"] = "postgres://u:p@10.0.0.5:5432/d", ["DB_HOST"] = "10.0.0.5", ["DB_PORT"] = "5432", ["DB_USER"] = "u",
            ["APP_URL"] = "http://10.0.0.9:8080", ["EMPTY"] = "",
        };
        var used = new HashSet<string>();
        Assert.Equal(filled, TemplateOnServer.Resolve(written, n => values.GetValueOrDefault(n), used));
        Assert.Equal(TemplateOnServer.IsComposed(written), written.Contains('$'));
    }

    [Fact]
    public void A_template_app_on_a_server_is_reached_at_its_domain_or_its_own_address_or_localhost_before_it_has_one()
    {
        Assert.Equal(("https://news.example.com", "news.example.com", true), Parts(TemplateAddress.OnServer("news.example.com", "10.1.3.40", 8080)));
        Assert.Equal(("http://10.1.3.40:8080", "10.1.3.40", false), Parts(TemplateAddress.OnServer(null, "10.1.3.40", 8080)));
        Assert.Equal(("http://localhost:8080", "localhost", false), Parts(TemplateAddress.OnServer(null, null, 8080)));

        static (string, string, bool) Parts(TemplateAddress a) => (a.Url, a.Host, a.Https);
    }

    [Fact]
    public async Task Installing_a_template_on_a_server_makes_an_image_app_there_with_its_database_and_queues_its_first_deploy()
    {
        using var rig = new AppsRig();
        await rig.AddServerAsync();
        var (installer, log) = InstallerFor(rig, TemplateCatalog.Bundled);
        var request = new TemplateRequest("miniflux", "Reader", new Dictionary<string, string>(), EngineId: "pve-1");

        // No Postgres server here is needed, and no host port: its database and its port are its own on the server.
        var plan = await installer.PlanAsync(request, "192.168.1.20");
        Assert.True(plan.CanInstall, string.Join(" ", plan.Problems));
        Assert.Equal((false, false, (int?)null, true), (plan.NeedsServer, plan.NeedsServerChoice, plan.HostPort, plan.OnServer));

        var installed = await installer.InstallAsync(request, "192.168.1.20");
        Assert.True(installed.Ok, installed.Message);
        Assert.Equal("gb-reader", installed.Key);
        Assert.Contains("Installed Reader on its server", installed.Message);
        var app = await AppAsync(rig, installed.AppId!.Value);
        Assert.Equal(("pve-1", AppSource.Registry, "miniflux", "miniflux/miniflux:2.3.5", "/healthcheck", false), (app.EngineId, app.Source, app.TemplateId, app.ImageRef, app.HealthCheckPath, app.IsCompose));
        Assert.Equal("8080/tcp:Internal::True", string.Join(",", app.Ports.Select(p => $"{p.ContainerPort}/{p.Protocol}:{p.Access}:{p.HostPort}:{p.IsWeb}")));
        Assert.Equal(512, app.MemoryLimitMb);
        // Its input and its new secret, and the file's own values, the ones made of others as they're written.
        Assert.Equal(["ADMIN_PASSWORD:True", "ADMIN_USERNAME:False", "BASE_URL:False", "CREATE_ADMIN:False", "DATABASE_URL:False", "RUN_MIGRATIONS:False"],
            app.EnvVars.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}:{v.IsSecret}"));
        Assert.Equal("${DATABASE_URL}?sslmode=disable", rig.Protector.TryUnprotect(app.EnvVars.Single(v => v.Key == "DATABASE_URL").ProtectedValue));
        // Its Postgres, a container of its own beside it there, made by its first deploy.
        await using (var db = rig.Db.CreateDbContext())
        {
            var database = await db.ManagedDatabases.AsNoTracking().SingleAsync(d => d.AppId == app.Id);
            Assert.Equal((DatabaseKind.Postgres, "gb-reader--postgres", "DATABASE_URL"), (database.Kind, database.Server, database.Variable));
            var deploy = await db.Deployments.AsNoTracking().SingleAsync(d => d.AppId == app.Id);
            Assert.Equal((installed.DeploymentId, DeployTrigger.Created), (deploy.Id, deploy.Trigger));
        }
        var entry = log.Entries.Count == 0 ? null : log.Entries.FirstOrDefault(e => e.Action == "app.created");
        var password = rig.Protector.TryUnprotect(app.EnvVars.Single(v => v.Key == "ADMIN_PASSWORD").ProtectedValue);
        Assert.DoesNotContain(password, installed.Message);
        if (entry is not null) Assert.DoesNotContain(password, System.Text.Json.JsonSerializer.Serialize(entry));
    }

    [Fact]
    public async Task A_template_with_more_than_one_service_isnt_installed_on_a_server_and_nothing_is_made()
    {
        using var rig = new AppsRig();
        await rig.AddServerAsync();
        var (installer, _) = InstallerFor(rig, TemplateCatalog.Bundled);
        var request = new TemplateRequest("ghost", null, new Dictionary<string, string>(), EngineId: "pve-1");
        var plan = await installer.PlanAsync(request, "host");
        Assert.Contains(TemplateOnServer.OnThisHostOnly(TemplateCatalog.Bundled.Find("ghost")!)!, plan.Problems);
        var before = await rig.CountAppsAsync();
        var installed = await installer.InstallAsync(request, "host");
        Assert.False(installed.Ok);
        Assert.Contains("a server runs one container per app", installed.Message);
        Assert.Equal(before, await rig.CountAppsAsync());

        // A server that isn't there any more is said before Install too.
        var gone = await installer.PlanAsync(new TemplateRequest("uptime-kuma", null, new Dictionary<string, string>(), EngineId: "pve-9"), "host");
        Assert.False(gone.CanInstall);
    }
}
