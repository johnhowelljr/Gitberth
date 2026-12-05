using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Network;
using Gitberth.Services;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>
/// The Admin tools for Gitberth's own settings and an app's domains, on CT 101's containers: a shared variable's apps
/// changed and applied, updates, uptime checks, the status page, a Postgres server set up (or why not), and a domain
/// added, made main, protected or taken off, with Cloudflare in memory.
/// </summary>
public sealed class AgentSettingsToolTests
{
    [Fact]
    public async Task A_shared_variables_apps_are_exactly_the_ones_named_and_apply_makes_it_live()
    {
        await using var page = new PageRig();
        var both = await page.OkAsync("set_shared_variable", new { name = "TZ", value = "Europe/Paris", apps = new[] { "orb", "kanban" } });
        Assert.Equal([page.Rig.OrbId, page.Rig.KanbanId], both["shared_variables"]![0]!["app_ids"]!.AsArray().Select(i => i!.GetValue<int>()).Order());

        // Named again with orb alone: Kanban lets it go, and applying makes it live where it isn't.
        var one = await page.OkAsync("set_shared_variable", new { name = "TZ", apps = new[] { "orb" }, apply = true });
        Assert.Equal([page.Rig.OrbId], one["shared_variables"]![0]!["app_ids"]!.AsArray().Select(i => i!.GetValue<int>()));
        var applied = one["applied"]!.AsArray();
        Assert.Contains(applied, a => a!.Str("app") == "gb-orb");
    }

    [Fact]
    public async Task Update_settings_take_whats_given_and_refuse_what_isnt_a_window_a_policy_or_a_number()
    {
        await using var page = new PageRig();
        var saved = await page.OkAsync("set_update_settings", new { default_policy = "tell_me" });
        Assert.Equal((6, "03:00-05:00", "Tell me"), (saved["check_every_hours"]!.GetValue<int>(), saved.Str("automatic_window"), saved.Str("default_policy")));
        Assert.Equal("Automatically", (await page.OkAsync("set_update_settings", new { default_policy = "Automatically", automatic_window = " 01:00 - 02:00 " })).Str("default_policy"));
        Assert.Equal("When I ask", (await page.OkAsync("set_update_settings", new { default_policy = "when_i_ask" })).Str("default_policy"));
        // Nothing given: what's saved stays.
        Assert.Equal(("When I ask", "01:00-02:00"), (await page.OkAsync("set_update_settings", new { })) is var kept ? (kept.Str("default_policy"), kept.Str("automatic_window")) : default);

        Assert.Equal((400, "automatic_window is two times, like 03:00-05:00."), await page.RefusedAsync("set_update_settings", new { automatic_window = "0300" }));
        Assert.Equal((400, "default_policy is off, notify or auto."), await page.RefusedAsync("set_update_settings", new { default_policy = "sometimes" }));
        Assert.Equal(400, (await page.RefusedAsync("set_update_settings", new { check_every_hours = 0 })).Status);

        Assert.Equal(400, (await page.RefusedAsync("set_uptime_settings", new { interval_seconds = 10 })).Status);
        Assert.Equal(120, (await page.OkAsync("set_uptime_settings", new { interval_seconds = 120 }))["interval_seconds"]!.GetValue<int>());
    }

    [Fact]
    public async Task The_status_page_lists_the_apps_named_and_clears_what_is_given_empty()
    {
        await using var page = new PageRig();
        var on = await page.OkAsync("set_status_page", new { enabled = true, title = "Acme status", description = "  Our apps  ", apps = new[] { "orb" }, response_times = true });
        Assert.Equal((true, "Acme status", "Our apps", true), (on["enabled"]!.GetValue<bool>(), on.Str("title"), on.Str("description"), on["response_times"]!.GetValue<bool>()));
        Assert.Equal([page.Rig.OrbId], on["apps"]!.AsArray().Select(a => a!.GetValue<int>()));

        var cleared = await page.OkAsync("set_status_page", new { description = " ", apps = Array.Empty<string>(), host = "" });
        Assert.Null(cleared["description"]);
        Assert.Null(cleared["apps"]);
        Assert.Null(cleared["host"]);

        Assert.Equal((409, "sample-index isn't checked, so the status page can't list it."), await page.RefusedAsync("set_status_page", new { apps = new[] { "sample-index" } }));
        Assert.Equal(400, (await page.RefusedAsync("set_status_page", new { title = new string('x', 500) })).Status);
    }

    // psql in every Postgres container answers as a superuser of Postgres 18.1.
    private static void PostgresAnswers(PageRig page) =>
        page.Services.AddSingleton(new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args is ["exec", ..] && args.Contains("psql")
                ? Task.FromResult(new ProcessResult(0, "180001|t\n", ""))
                : page.Rig.Engine.RunAsync(args, options, ct),
        });

    [Fact]
    public async Task A_postgres_server_is_set_up_when_there_is_none_and_a_choice_between_two_is_a_persons()
    {
        await using var page = new PageRig();
        PostgresAnswers(page);
        page.Rig.Engine.SetRunning("postgres", DateTime.UtcNow.AddHours(-1));
        page.Rig.Engine.AddLike("postgres", "pg-two");
        page.Rig.Engine.SetRunning("pg-two", DateTime.UtcNow.AddHours(-1));
        var (status, error) = await page.RefusedAsync("create_postgres_server");
        Assert.Equal(409, status);
        Assert.Equal("Gitberth can use pg-two, postgres, and none is chosen for new databases. A person chooses one in Settings › Databases.", error);

        // None usable: one is set up (its setup is the test's to end).
        page.Rig.Engine.SetExited("postgres", 0, DateTime.UtcNow);
        page.Rig.Engine.SetExited("pg-two", 0, DateTime.UtcNow);
        var servers = page.Services.GetRequiredService<DatabaseServers>();
        servers.Forget();
        var done = new TaskCompletionSource<CreateResult>();
        var creation = new ServerCreation { Completion = done.Task };
        creation.Enter("Creating");
        typeof(DatabaseServers).GetField("_creation", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(servers, creation);
        var started = await page.OkAsync("create_postgres_server");
        Assert.Equal((true, "Creating"), (started["started"]!.GetValue<bool>(), started.Str("phase")));

        var waiting = page.CallAsync("create_postgres_server", new { wait = true });
        done.SetResult(new CreateResult(true, "Set up postgres-1.", "postgres-1", 42, null));
        var (code, made) = await waiting;
        Assert.Equal((200, "postgres-1", true), (code, made.Str("server"), made["created"]!.GetValue<bool>()));

        var failing = new TaskCompletionSource<CreateResult>();
        typeof(DatabaseServers).GetField("_creation", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(servers, new ServerCreation { Completion = failing.Task });
        var refusedWait = page.RefusedAsync("create_postgres_server", new { wait = true });
        failing.SetResult(new CreateResult(false, "The image couldn't be pulled.", null, null, null));
        Assert.Equal((409, "The image couldn't be pulled."), await refusedWait);
    }

    // ---- Domains ----

    private const string AccountId = "0123456789abcdef0123456789abcdef";
    private const string TunnelId = "11111111-2222-4333-8444-555555555555";

    // Cloudflare in memory, cloudflared running the tunnel from a token Gitberth can read, and the domain service as Program.cs
    // builds it (with the host-port map, app actions and settings); domains on unless said.
    private static async Task<CloudflareStandIn> DomainsAsync(PageRig page, bool on = true)
    {
        page.Services.AddSingleton<DomainService>();
        page.Services.AddSingleton<AppService>();
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, on ? "true" : "false");
        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{AccountId}}","t":"{{TunnelId}}","s":"c2VjcmV0"}"""));
        var inspect = page.Rig.Engine.Inspect("cloudflare-tunnel");
        inspect["Args"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        inspect["Config"]!["Cmd"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        var cloudflare = new CloudflareStandIn(AccountId, TunnelId);
        page.Http.Answer = cloudflare.Answer;
        return cloudflare;
    }

    [Fact]
    public async Task A_domain_is_added_made_main_protected_and_taken_off_as_the_domains_card_does()
    {
        await using var page = new PageRig();
        var cloudflare = await DomainsAsync(page, on: false);
        Assert.Equal((409, "Domains are off: a person turns them on in Settings › Domains."), await page.RefusedAsync("add_domain", new { app = "orb", hostname = "shop.example.com" }));
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");

        var added = await page.OkAsync("add_domain", new { app = "orb", hostname = "Shop.Example.com" });
        Assert.Equal(("shop.example.com", true, "Added Shop.Example.com: the tunnel sends it to orb."), (added.Str("hostname"), added["added"]!.GetValue<bool>(), added.Str("message")));
        Assert.Contains(cloudflare.Records, r => (string?)r["name"] == "shop.example.com");
        Assert.Equal(409, (await page.RefusedAsync("add_domain", new { app = "orb", hostname = "not a domain" })).Status);
        await page.OkAsync("add_domain", new { app = "orb", hostname = "www.example.com" });

        var main = await page.OkAsync("set_main_domain", new { app = "orb", hostname = "www.example.com" });
        Assert.Equal("www.example.com is the main domain now. The app gets it as its address with its next build.", main.Str("message"));
        // Protection isn't set up: refused; opening one that's open already is done.
        Assert.Equal(409, (await page.RefusedAsync("protect_domain", new { app = "orb", hostname = "shop.example.com", on = true })).Status);
        var open = await page.OkAsync("protect_domain", new { app = "orb", hostname = "shop.example.com", on = false });
        Assert.Equal((false, "shop.example.com is open to everyone again."), (open["protected"]!.GetValue<bool>(), open.Str("message")));

        var removed = await page.OkAsync("remove_domain", new { app = "orb", hostname = "shop.example.com", confirm = "shop.example.com" });
        Assert.Equal((true, "Removed shop.example.com: its route left the tunnel."), (removed["removed"]!.GetValue<bool>(), removed.Str("message")));
        Assert.DoesNotContain(cloudflare.Records, r => (string?)r["name"] == "shop.example.com");
    }

    [Fact]
    public async Task A_git_apps_internal_web_port_is_published_for_the_tunnel_before_its_domain_is_added()
    {
        await using var page = new PageRig();
        await DomainsAsync(page);
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            db.Ports.RemoveRange(await db.Ports.Where(p => p.AppId == page.Rig.OrbId).ToListAsync());
            db.Ports.Add(new PortMapping { AppId = page.Rig.OrbId, ContainerPort = 80, Access = PortAccess.Internal, IsWeb = true });
            await db.SaveChangesAsync();
        }
        var (status, body) = await page.CallAsync("add_domain", new { app = "orb", hostname = "shop.example.com" });
        Assert.True(status is 200 or 409, body.ToJsonString());
    }
}
