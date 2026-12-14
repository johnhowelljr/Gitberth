using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Templates;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// A template's app on a server (M6b2): an image app whose variables keep the values its template's file makes of others,
/// which each deploy fills in from its own variables, its databases' (in parts too) and where it's reached (APP_URL…), as
/// Compose fills in the file on this host; so are its own command's words.
/// </summary>
public sealed partial class ServerDeployTests
{
    private async Task<string?> TemplateAddressAsync()
    {
        await using var db = _db.CreateDbContext();
        var key = TemplateBuiltIns.AddressKey(_appId);
        return await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).SingleOrDefaultAsync();
    }

    [Fact]
    public async Task A_template_apps_values_made_of_others_and_its_command_are_filled_in_at_each_deploy_with_where_its_reached()
    {
        var row = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        await ChangeAppAsync(app =>
        {
            app.TemplateId = "miniflux";
            app.EnvVars.Add(new EnvVar { Key = "DATABASE_URL", ProtectedValue = _protector.Protect("${DATABASE_URL}?sslmode=disable") });
            app.EnvVars.Add(new EnvVar { Key = "BASE_URL", ProtectedValue = _protector.Protect("${APP_URL}/") });
            app.EnvVars.Add(new EnvVar { Key = "DB_HOST", ProtectedValue = _protector.Protect("${DATABASE_URL_HOST}:${DATABASE_URL_PORT}") });
            app.EnvVars.Add(new EnvVar { Key = "DB_PASS", ProtectedValue = _protector.Protect("${DATABASE_URL_PASSWORD}") });
            app.EnvVars.Add(new EnvVar { Key = "SAY", ProtectedValue = _protector.Protect("${GREETING} at $${HOME}") });
            app.RuntimeExtras = GitExtras.Write(new GitExtras { Command = ["serve", "--greeting=${GREETING}", "--key=${API_TOKEN}"] });
        });
        var password = _protector.TryUnprotect(row.ProtectedPassword);

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        var database = GuestNamed("gb-shop--postgres");
        var first = GuestNamed("gb-shop");
        var env = EnvOf(first.Vmid);
        // Its database's URL and parts in the values its file made of them (the URL its own value, not the database's alone).
        Assert.Contains($"DATABASE_URL=postgres://shop:{password}@{database.Address}:5432/shop?sslmode=disable", env);
        Assert.Contains($"DB_HOST={database.Address}:5432", env);
        Assert.Contains($"DB_PASS={password}", env);
        Assert.Contains("SAY=hello there at ${HOME}", env);
        // Before its container had an address there, localhost; which one its values were made with is kept.
        Assert.Contains("BASE_URL=http://localhost:8080/", env);
        Assert.Equal("", await TemplateAddressAsync());
        Assert.Contains("Where it's reached, as its template asks: APP_URL=http://localhost:8080, APP_HOST=localhost, APP_SCHEME=http, APP_HTTPS=false.", log);
        Assert.Contains("the keep-running look deploys it again without a build", log);
        Assert.Contains("Its template's values made of others, filled in: BASE_URL, DATABASE_URL, DB_HOST, DB_PASS, SAY.", log);
        // Its own command's words too; nothing secret in the log.
        Assert.Equal(["serve", "--greeting=hello there", "--key=s3cr3t-value"], JsonNode.Parse(_home.Layer!.Value.RunJson)!["Cmd"]!.AsArray().Select(w => (string)w!));
        Assert.DoesNotContain(password, log, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t-value", log, StringComparison.Ordinal);

        // The next deploy is told its own address there.
        _server.Refresh();
        var (again, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, again.Status);
        Assert.Contains($"BASE_URL=http://{first.Address}:8080/", EnvOf(GuestNamed("gb-shop").Vmid));
        Assert.Equal(first.Address, await TemplateAddressAsync());
    }

    [Fact]
    public async Task An_image_app_that_isnt_a_templates_keeps_its_values_as_they_are()
    {
        await ChangeAppAsync(app => app.EnvVars.Add(new EnvVar { Key = "SAY", ProtectedValue = _protector.Protect("${GREETING} at $${HOME}") }));
        var (dep, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Contains("SAY=${GREETING} at $${HOME}", EnvOf(GuestNamed("gb-shop").Vmid));
        Assert.Null(await TemplateAddressAsync());
    }
}
