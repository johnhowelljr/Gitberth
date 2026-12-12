using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Network;
using Gitberth.Services;
using Gitberth.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What TemplateTests left: inputs, secrets and databases that aren't mappings, a secret's alphabet or key Gitberth doesn't
/// know, a database of another kind, two Redis, a Compose file that isn't one, one whose variables read as duplicate keys,
/// a service that isn't a mapping, a volume entry that isn't one, a deploy section the preview check can't read, a build
/// (its context checked all the same), a PNG icon that isn't a PNG, and what the log says of them; a list-form environment and a
/// long-form volume taken; an install whose servers Docker can't list, or whose every free name is taken; one whose host
/// port another app takes meanwhile, one whose database fails outright, and one whose domain can't go behind Cloudflare
/// Access as planned (Access stopped being ready, or the tunnel stopped taking changes).
/// </summary>
public sealed partial class TemplateTests
{
    [Theory]
    [InlineData("inputs:\n  - name: ADMIN_EMAIL", "inputs:\n  - ADMIN_EMAIL\n  - name: ADMIN_EMAIL", "Each input is a mapping.")]
    [InlineData("secrets:\n  - name: SECRET_KEY", "secrets:\n  - OTHER_KEY\n  - name: SECRET_KEY", "Each secret is a mapping.")]
    [InlineData("    length: 32", "    length: 32\n    alphabet: base64", "has an alphabet Gitberth doesn't know: base64")]
    [InlineData("    length: 32", "    length: 32\n    colour: blue", "The secret SECRET_KEY has a key Gitberth doesn't know: colour.")]
    [InlineData("databases:\n  - kind: postgres", "databases:\n  - postgres\n  - kind: postgres", "Each database is a mapping.")]
    [InlineData("  - kind: postgres", "  - kind: mysql", "A database's kind is postgres or redis, not mysql.")]
    [InlineData("    variable: DATABASE_URL\n", "    variable: DATABASE_URL\n  - kind: redis\n    variable: REDIS_A\n  - kind: redis\n    variable: REDIS_B\n", "It has one Redis at most.")]
    [InlineData("compose: |\n  services:\n", "compose: |\n  - services\n  - more\n  services:\n", "Its Compose file: ")]
    [InlineData("        PUBLIC_URL: ${APP_URL}", "        PUBLIC_URL: ${APP_URL}\n        ${ADMIN_EMAIL}: one\n        ${SIGNUPS}: two", "Its Compose file isn't valid YAML: ")]
    [InlineData("  volumes:\n    data:", "  volumes:\n    data: [x]", "Its Compose file's volume data isn't a mapping.")]
    // A service that's only a value: Compose refuses the file at the deploy, so the gallery does at once.
    [InlineData("        - data:/data\n", "        - data:/data\n    worker: just-text\n", "Its Compose file's service worker isn't a mapping.")]
    [InlineData("        - data:/data\n", "        - data:/data\n    worker:\n      - image: example/notes:1.2.3\n", "Its Compose file's service worker isn't a mapping.")]
    [InlineData("        - data:/data\n", "        - ./data:/data\n", "isn't a named volume")]
    [InlineData("      image: example/notes:1.2.3", "      image: example/notes:1.2.3\n      deploy: x", "Its Compose file couldn't be checked as a preview's: ")]
    [InlineData("      image: example/notes:1.2.3", "      image: example/notes:1.2.3\n      build:\n        context: /data/compose/template/release", "web has build, which a template doesn't use.")]
    public void A_template_that_breaks_another_rule_is_left_out_with_why(string from, string to, string why)
    {
        var yaml = Good.Replace(from.Replace("\n", Environment.NewLine, StringComparison.Ordinal), to.Replace("\n", Environment.NewLine, StringComparison.Ordinal), StringComparison.Ordinal);
        if (yaml == Good) yaml = Good.Replace(from, to, StringComparison.Ordinal);
        Assert.NotEqual(Good, yaml);
        var catalog = CatalogOf(yaml);
        Assert.Empty(catalog.All);
        Assert.Contains(catalog.LoadProblems, p => p.Contains(why, StringComparison.Ordinal));
    }

    [Fact]
    public void A_template_left_out_is_said_in_the_log_once_and_the_bundled_ones_never_are()
    {
        var catalog = CatalogOf(Good.Replace("  - kind: postgres", "  - kind: mysql", StringComparison.Ordinal));
        var log = new LogLines<TemplateTests>();
        TemplateEndpoints.WarnLeftOut(log, catalog);
        Assert.Equal(["Warning: App template left out: " + Assert.Single(catalog.LoadProblems)], log.All);
        Assert.Contains("not mysql", log.All[0], StringComparison.Ordinal);

        var quiet = new LogLines<TemplateTests>();
        TemplateEndpoints.WarnLeftOut(quiet, TemplateCatalog.Bundled);
        Assert.Empty(quiet.All);
    }

    [Fact]
    public void A_list_form_environment_and_a_long_form_volume_are_taken_and_a_png_icon_must_be_one()
    {
        var environment = string.Join(Environment.NewLine, "ADMIN_EMAIL: ${ADMIN_EMAIL}", "SIGNUPS: ${SIGNUPS}", "SECRET_KEY: ${SECRET_KEY}",
            "DB_HOST: ${DATABASE_URL_HOST}", "DB_PASSWORD: ${DATABASE_URL_PASSWORD}", "PUBLIC_URL: ${APP_URL}").Split(Environment.NewLine);
        var yaml = Good.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (var line in environment)
            yaml = yaml.Replace("        " + line + "\n", "        - " + line.Replace(": ", "=", StringComparison.Ordinal) + "\n", StringComparison.Ordinal);
        yaml = yaml.Replace("        - PUBLIC_URL=${APP_URL}\n", "        - PUBLIC_URL=${APP_URL}\n        - VERBOSE\n", StringComparison.Ordinal)
            .Replace("        - data:/data\n", "        - type: volume\n          source: data\n          target: /data\n", StringComparison.Ordinal);

        var catalog = CatalogOf(yaml);

        Assert.Empty(catalog.LoadProblems);
        Assert.Single(catalog.All);

        var png = new TemplateCatalog([("notes.yaml", Encoding.UTF8.GetBytes(Good.Replace("icon: notes.svg", "icon: notes.png", StringComparison.Ordinal))),
            ("notes.png", Encoding.UTF8.GetBytes("not a picture at all"))]);
        Assert.Contains("Its icon notes.png isn't a PNG.", png.LoadProblems.Single());
    }

    [Fact]
    public async Task An_install_docker_wont_say_the_free_host_ports_for_says_so()
    {
        await using var page = new PageRig();
        // The app service as Program.cs builds it: with the host-port map, which asks Docker for every container.
        page.Services.AddSingleton<Gitberth.Services.AppService>();
        var installer = page.Services.GetRequiredService<TemplateInstaller>();
        // The host-port map can't be read (the apps' ports with it, from Gitberth's database); the names still can.
        await PageSteps.LoseAsync(page, "Ports");

        var plan = await installer.PlanAsync(new TemplateRequest("it-tools", null, new Dictionary<string, string>()), "host");

        Assert.Contains(plan.Problems, p => p.StartsWith("Docker didn't say which host ports are free (", StringComparison.Ordinal) && p.EndsWith("). Try again in a moment.", StringComparison.Ordinal));
        Assert.False(plan.CanInstall);
        await PageSteps.FindAsync(page, "Ports");
    }

    [Fact]
    public async Task An_install_whose_servers_docker_cant_list_says_so_and_one_whose_every_name_is_taken_keeps_the_last()
    {
        using var rig = new AppsRig();
        var cli = new DockerCli(rig.Options) { Runner = (a, _, _) => Task.FromResult(a is ["ps", ..] ? new ProcessResult(1, "", "Cannot connect to the Docker daemon") : new ProcessResult(0, "", "")) };
        var (installer, _) = InstallerFor(rig, TemplateCatalog.Bundled, servers: new DatabaseServers(TestEngines.Home(cli: cli), rig.Settings, rig.Options, NullLogger<DatabaseServers>.Instance));
        var plan = await installer.PlanAsync(new TemplateRequest("miniflux", null, new Dictionary<string, string>()), "host");
        Assert.Contains(plan.Problems, p => p.StartsWith("Docker didn't list its containers (", StringComparison.Ordinal));

        // Every name it would try is another app's already.
        var tools = TemplateCatalog.Bundled.Find("it-tools")!;
        for (var i = 1; i <= 50; i++)
        {
            var name = TemplateInstaller.FreeName(tools.Name, i);
            await rig.AddAsync(new AppDefinition { Name = name, Slug = $"taken-{i}", Owner = "acme", Repo = "x", CurrentImage = "x:1" });
        }
        var (again, _) = InstallerFor(rig, TemplateCatalog.Bundled);
        var last = await again.PlanAsync(new TemplateRequest("it-tools", null, new Dictionary<string, string>()), "host");
        Assert.Equal(TemplateInstaller.FreeName(tools.Name, 50), last.Name);
    }

    [Fact]
    public async Task An_install_whose_host_port_another_app_takes_meanwhile_makes_nothing_and_says_why()
    {
        using var rig = new AppsRig();
        var map = new HostPortMap(rig.Network, rig.Db, rig.Domains,
            new HostScanner(rig.Home, rig.Options, NullLogger<HostScanner>.Instance) { InContainer = false, OnLinux = false }, rig.Settings, rig.Events,
            NullLogger<HostPortMap>.Instance);
        var apps = new AppService(rig.Db, rig.Protector, rig.Engines, rig.Settings, rig.Health, rig.Domains, rig.Options, rig.Restarts, new WatchState(),
            hostPorts: map, network: rig.Network);
        var (installer, _) = InstallerFor(rig, TemplateCatalog.Bundled, apps);
        // The plan the page showed a moment ago: host port 80 is free, and the map keeps that view.
        Assert.Equal(80, (await installer.PlanAsync(new TemplateRequest("it-tools", null, new Dictionary<string, string>()), "host")).HostPort);
        // As the install picks the app's name the second time (making it), Kanban's page saves host port 80 for it.
        var lists = 0;
        rig.Engine.BeforeRequest = async path =>
        {
            if (!path.EndsWith("/containers/json", StringComparison.Ordinal) || Interlocked.Increment(ref lists) != 2) return;
            await using (var db = rig.Db.CreateDbContext())
            {
                db.Ports.Add(new PortMapping { AppId = rig.KanbanId, ContainerPort = 9999, Protocol = "tcp", Access = PortAccess.Lan, HostPort = 80 });
                await db.SaveChangesAsync();
            }
            apps.ForgetSavedPorts();
        };
        var before = await rig.CountAppsAsync();

        var installed = await installer.InstallAsync(new TemplateRequest("it-tools", null, new Dictionary<string, string>()), "host");

        Assert.False(installed.Ok);
        Assert.Contains("80", installed.Message, StringComparison.Ordinal);
        Assert.Equal(before, await rig.CountAppsAsync());
    }

    [Fact]
    public async Task An_install_whose_database_fails_outright_takes_the_app_away_again()
    {
        using var rig = new AppsRig();
        var host = new PostgresHost();
        host.Containers.Add(PostgresHost.Server("analytics-db"));
        var servers = new DatabaseServers(TestEngines.Home(cli: new DockerCli(rig.Options) { Runner = host.RunAsync }), rig.Settings, rig.Options, NullLogger<DatabaseServers>.Instance);
        Assert.Null(await servers.SetDefaultAsync("analytics-db"));
        var (installer, _) = InstallerFor(rig, TemplateCatalog.Bundled, servers: servers);
        var before = await rig.CountAppsAsync();
        // Docker's CLI breaks off the first time the server is looked at for the new database.
        var once = 0;
        rig.Engine.BeforeCommand = line => line.StartsWith("container inspect analytics-db", StringComparison.Ordinal) && Interlocked.Exchange(ref once, 1) == 0
            ? throw new IOException("The docker CLI was interrupted.") : Task.CompletedTask;

        var installed = await installer.InstallAsync(new TemplateRequest("miniflux", null, new Dictionary<string, string>()), "host");

        Assert.False(installed.Ok);
        Assert.Equal("Its Postgres database couldn't be made: The docker CLI was interrupted. Nothing was kept.", installed.Message);
        Assert.Equal(before, await rig.CountAppsAsync());
    }

    private const string CfAccount = "0123456789abcdef0123456789abcdef";
    private const string CfTunnel = "11111111-2222-4333-8444-555555555555";

    // Domains on with a Cloudflare token, cloudflared running the tunnel from a token Gitberth reads, Cloudflare in memory,
    // somebody allowed in through Access, and the domain and app services as Program.cs builds them.
    private static async Task<(TemplateInstaller Installer, CloudflareStandIn Cloudflare)> ProtectingAsync(PageRig page)
    {
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        await page.Rig.Settings.SetAsync(SettingKeys.ProtectionEmails, "ann@example.com");
        var tunnelToken = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{CfAccount}}","t":"{{CfTunnel}}","s":"c2VjcmV0"}"""));
        var inspect = page.Rig.Engine.Inspect("cloudflare-tunnel");
        inspect["Args"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", tunnelToken);
        inspect["Config"]!["Cmd"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", tunnelToken);
        var cloudflare = new CloudflareStandIn(CfAccount, CfTunnel);
        page.Http.Answer = cloudflare.Answer;
        page.Services.AddSingleton<DomainService>();
        page.Services.AddSingleton<AppService>();
        return (page.Services.GetRequiredService<TemplateInstaller>(), cloudflare);
    }

    private static async Task<CustomDomain?> DomainAsync(PageRig page, string hostname)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return await db.Domains.AsNoTracking().FirstOrDefaultAsync(d => d.Hostname == hostname);
    }

    [Fact]
    public async Task An_install_whose_cloudflare_access_stops_being_ready_takes_its_domain_off_again()
    {
        await using var page = new PageRig();
        var (installer, cloudflare) = await ProtectingAsync(page);
        var plan = await installer.PlanAsync(new TemplateRequest("memos", null, new Dictionary<string, string>(), "notes.example.com"), "host");
        Assert.True(plan.ProtectDomain && plan.CanInstall, string.Join(" ", plan.Problems));

        // Zero Trust is switched off once the domain's DNS record is made: protecting it finds Access isn't ready any more.
        var pointed = false;
        cloudflare.Fails = call =>
        {
            if (call.StartsWith("POST zones/", StringComparison.Ordinal)) pointed = true;
            return pointed && call.EndsWith("/access/organizations", StringComparison.Ordinal) ? "Zero Trust was switched off." : null;
        };
        var installed = await installer.InstallAsync(new TemplateRequest("memos", null, new Dictionary<string, string>(), "notes.example.com"), "host");

        Assert.True(installed.Ok, installed.Message);
        Assert.Contains(" Its domain notes.example.com wasn't added: notes.example.com can't be protected yet: ", installed.Message, StringComparison.Ordinal);
        Assert.EndsWith(TemplateInstaller.ClaimDomain, installed.Message, StringComparison.Ordinal);
        Assert.Null(await DomainAsync(page, "notes.example.com"));
    }

    [Fact]
    public async Task An_install_whose_domain_cant_go_behind_access_at_once_says_so_and_keeps_it_protected()
    {
        await using var page = new PageRig();
        var (installer, cloudflare) = await ProtectingAsync(page);
        // Once the domain's DNS record is made, the tunnel can't be read: protecting it doesn't get as far as the tunnel.
        var pointed = false;
        cloudflare.Fails = call =>
        {
            if (call.StartsWith("POST zones/", StringComparison.Ordinal)) pointed = true;
            return pointed && call.EndsWith("/configurations", StringComparison.Ordinal) ? "The tunnel can't be read now." : null;
        };

        var installed = await installer.InstallAsync(new TemplateRequest("memos", null, new Dictionary<string, string>(), "notes.example.com"), "host");

        Assert.True(installed.Ok, installed.Message);
        Assert.Contains(" notes.example.com isn't behind Cloudflare Access yet, so anyone may still open it.", installed.Message, StringComparison.Ordinal);
        Assert.True((await DomainAsync(page, "notes.example.com"))!.Protected);
    }
}
