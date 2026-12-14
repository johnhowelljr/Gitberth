using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Domains;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>
/// Domains where the other tests don't go, on CT 101's containers with Cloudflare in memory: host names refused because
/// something else has them or Cloudflare can't be asked, a sync that drops an app's routes, can't reach Gitberth's own
/// pages or finishes a removal that's served again, the card's checks (no token, a tunnel on neither network, a record
/// whose proxy is off, a CNAME chain), pointing DNS here when Cloudflare refuses halfway, a domain added as it is, a token
/// Cloudflare refuses, a tunnel joined to Gitberth's network, protection that can't be checked, and the down page's words.
/// </summary>
public sealed class DomainsLeftoversTests
{
    private const string AccountId = "0123456789abcdef0123456789abcdef";
    private const string TunnelId = "11111111-2222-4333-8444-555555555555";
    private const string Target = TunnelId + ".cfargotunnel.com";

    // Domains on (with a Cloudflare token unless said), cloudflared on the host's network running the tunnel from a token
    // Gitberth reads, Cloudflare in memory, and the domain service as Program.cs builds it.
    private static async Task<(DomainService Domains, CloudflareStandIn Cloudflare)> OnAsync(PageRig page, bool token = true)
    {
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        if (token) await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        var tunnelToken = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{AccountId}}","t":"{{TunnelId}}","s":"c2VjcmV0"}"""));
        var inspect = page.Rig.Engine.Inspect("cloudflare-tunnel");
        inspect["Args"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", tunnelToken);
        inspect["Config"]!["Cmd"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", tunnelToken);
        var cloudflare = new CloudflareStandIn(AccountId, TunnelId);
        page.Http.Answer = cloudflare.Answer;
        page.Services.AddSingleton<DomainService>();
        page.Services.AddSingleton<AppService>();
        return (page.Services.GetRequiredService<DomainService>(), cloudflare);
    }

    private static Task DomainAsync(PageRig page, int appId, string hostname, string? service = null, bool redirect = false) =>
        page.Rig.AddAsync(new CustomDomain { AppId = appId, Hostname = hostname, Service = service, RedirectTwin = redirect });

    // cloudflared on Docker's default bridge: on neither the host's network nor Gitberth's.
    private static void TunnelOnBridge(PageRig page)
    {
        var inspect = page.Rig.Engine.Inspect("cloudflare-tunnel");
        inspect["HostConfig"]!["NetworkMode"] = "bridge";
        inspect["NetworkSettings"]!["Networks"] = new JsonObject { ["bridge"] = new JsonObject() };
    }

    private static Func<string, string?> Refusing(string prefix, string why = "Cloudflare can't do that now.") =>
        call => call.StartsWith(prefix, StringComparison.Ordinal) ? why : null;

    [Fact]
    public async Task Host_names_another_part_of_gitberth_has_are_refused_and_so_are_names_cloudflare_cant_check()
    {
        await using var page = new PageRig();
        var (domains, cloudflare) = await OnAsync(page);
        await DomainAsync(page, page.Rig.OrbId, "orb.example.com", "http://localhost:3000");
        await DomainAsync(page, page.Rig.KanbanId, "example.com", "http://localhost:3001", redirect: true);
        await page.Rig.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "hooks.example.com");
        await page.Rig.Settings.SetAsync(SettingKeys.StatusHost, "status.example.com");

        Assert.StartsWith("orb.example.com is a domain of orb.", (await domains.SetStatusHostAsync("orb.example.com")).Error);
        Assert.StartsWith("hooks.example.com is where GitHub's webhooks reach Gitberth.", (await domains.SetStatusHostAsync("hooks.example.com")).Error);
        Assert.StartsWith("status.example.com is the status page's", (await domains.SetWebhookHostAsync("status.example.com")).Error);
        Assert.Equal("www.example.com redirects to example.com (Kanban's domain). Turn that redirect off first.", (await domains.SetStatusHostAsync("www.example.com")).Error);
        Assert.StartsWith("status.example.com is the status page's", (await domains.AddAsync(page.Rig.OrbId, "status.example.com")).Error);

        // Cloudflare can't show the tunnel's routes: whether a name is free can't be told, so it isn't taken.
        cloudflare.Fails = Refusing("GET accounts/");
        Assert.StartsWith("Cloudflare didn't let Gitberth's token", (await domains.SetStatusHostAsync("new-status.example.com")).Error);
        Assert.StartsWith("Cloudflare didn't let Gitberth's token", (await domains.SetWebhookHostAsync("new-hooks.example.com")).Error);
        Assert.Empty(await domains.TunnelHostPortsAsync());
        Assert.StartsWith("Cloudflare didn't let Gitberth's token", (await domains.GetOverviewAsync(page.Rig.OrbId)).Problem);
        cloudflare.Fails = Refusing("GET zones");
        Assert.Contains((await domains.PointDnsHereAsync(page.Rig.OrbId, "orb.example.com")).Notes, n => n.Problem);
    }

    [Fact]
    public async Task A_sync_drops_an_apps_routes_without_a_web_port_says_what_cant_reach_gitberth_and_finishes_a_removal_served_again()
    {
        await using var page = new PageRig();
        var (domains, _) = await OnAsync(page);
        // Once the tunnel is in step (as a sync leaves it), a check of Gitberth's that can't be read: nothing is known to take off.
        await page.Rig.Settings.SetAsync(SettingKeys.ProtectionChecks, "{not json");
        typeof(DomainService).GetField("_tunnelBehind", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(domains, false);
        Assert.Null(await domains.RetryRemovalsAsync());

        var worker = await page.Rig.AddAsync(new AppDefinition { Name = "worker", Slug = "worker", Source = AppSource.Registry, Container = "gb-worker" });
        await DomainAsync(page, worker, "worker.example.com", "http://localhost:9999");
        await DomainAsync(page, page.Rig.OrbId, "orb.example.com", "http://localhost:3000");
        await page.Rig.AddAsync(new DomainRemoval { Hostname = "orb.example.com", Service = "http://localhost:3000" });
        await page.Rig.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "hooks.example.com");
        await page.Rig.Settings.SetAsync(SettingKeys.StatusHost, "status.example.com");

        var report = await domains.SyncAsync();

        var notes = report.Notes.Select(n => n.Text).ToList();
        Assert.Contains("worker.example.com isn't routed: worker has no web port.", notes);
        Assert.Contains(notes, n => n.StartsWith("GitHub's webhooks can't reach Gitberth through hooks.example.com", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.StartsWith("The status page can't be reached through status.example.com", StringComparison.Ordinal));
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.False(await db.DomainRemovals.AnyAsync(r => r.Hostname == "orb.example.com"));
    }

    [Fact]
    public async Task The_domains_card_says_what_it_cant_check_and_a_sync_turns_cloudflares_proxy_on()
    {
        await using var page = new PageRig();
        var (domains, cloudflare) = await OnAsync(page, token: false);
        await DomainAsync(page, page.Rig.OrbId, "orb.example.com", "http://localhost:3000");
        Assert.All((await domains.GetOverviewAsync(page.Rig.OrbId)).Domains, d => Assert.Equal("Not routed yet: Gitberth has no Cloudflare token.", d.Summary));

        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        // Its record leads to the tunnel, with Cloudflare's proxy off; another name gets there through two of the owner's names.
        cloudflare.Record("CNAME", "orb.example.com", Target, proxied: false);
        await DomainAsync(page, page.Rig.OrbId, "chain.example.com", "http://localhost:3000");
        cloudflare.Record("CNAME", "chain.example.com", "hop1.example.com");
        cloudflare.Record("CNAME", "hop1.example.com", "hop2.example.com");
        cloudflare.Record("CNAME", "hop2.example.com", Target);

        // A sync routes them, and turns the proxy on.
        Assert.Contains((await domains.SyncAsync()).Notes, n => n.Text == "Turned on Cloudflare's proxy for orb.example.com");
        var record = cloudflare.Records.Single(r => (string?)r["name"] == "orb.example.com");
        Assert.True((bool)record["proxied"]!);
        // Turned off again in Cloudflare: the card says so.
        record["proxied"] = false;
        var overview = await domains.GetOverviewAsync(page.Rig.OrbId);
        Assert.Contains(overview.Domains, d => d.Hostname == "orb.example.com" && d.Summary == "Its DNS record leads to the tunnel, but Cloudflare's proxy is off for it.");
        Assert.Contains(overview.Domains, d => d.Hostname == "chain.example.com" && d.Working);

        // cloudflared on neither the host's network nor Gitberth's: nothing can be routed.
        TunnelOnBridge(page);
        Assert.StartsWith("cloudflared (cloudflare-tunnel) is on neither the host's network nor the shared network gitberth",
            (await page.Services.GetRequiredService<DomainService>().GetOverviewAsync(page.Rig.OrbId)).Problem);
    }

    [Fact]
    public async Task Pointing_dns_here_puts_back_what_it_removed_when_cloudflare_refuses_halfway()
    {
        await using var page = new PageRig();
        var (domains, cloudflare) = await OnAsync(page);
        await DomainAsync(page, page.Rig.OrbId, "orb.example.com", "http://localhost:3000");
        await DomainAsync(page, page.Rig.OrbId, "orb.other.org", "http://localhost:3000");
        cloudflare.Record("A", "orb.example.com", "203.0.113.5");
        cloudflare.Record("AAAA", "orb.example.com", "2001:db8::5");

        // The second record can't be removed: the first is put back.
        var deletes = 0;
        cloudflare.Fails = call => call.StartsWith("DELETE zones/", StringComparison.Ordinal) && ++deletes == 2 ? "That record is locked." : null;
        var report = await domains.PointDnsHereAsync(page.Rig.OrbId, "orb.example.com");
        Assert.Contains(report.Notes, n => n.Text == "Put back orb.example.com's A record to 203.0.113.5");
        Assert.Contains(report.Notes, n => n.Problem && n.Text.StartsWith("Cloudflare didn't let Gitberth's token remove", StringComparison.Ordinal));

        // Again, and now it can't be put back either: the note says what to add again by hand.
        deletes = 0;
        cloudflare.Fails = call => call.StartsWith("DELETE zones/", StringComparison.Ordinal) && ++deletes == 2 ? "That record is locked."
            : call.StartsWith("POST zones/", StringComparison.Ordinal) ? "No new records now." : null;
        report = await domains.PointDnsHereAsync(page.Rig.OrbId, "orb.example.com");
        Assert.Contains(report.Notes, n => n.Problem && n.Text.StartsWith("Couldn't put back orb.example.com's", StringComparison.Ordinal));

        // A name in no zone the token sees.
        cloudflare.Fails = null;
        Assert.Contains((await domains.PointDnsHereAsync(page.Rig.OrbId, "orb.other.org")).Notes,
            n => n.Text == "Gitberth's token can't see a Cloudflare zone for orb.other.org in the tunnel's account.");
    }

    [Fact]
    public async Task A_domain_is_added_as_it_is_takes_back_a_removal_and_a_refusal_that_cant_be_recorded_is_let_go()
    {
        await using var page = new PageRig();
        var (domains, _) = await OnAsync(page);

        // orb's web port is on the LAN: the tunnel reaches it as it is, so the domain is just added.
        Assert.Null((await domains.AddAndPublishAsync(page.Rig.OrbId, "orb.example.com")).Error);
        // A name still on its way out from another app: its route is this domain's to replace.
        await page.Rig.AddAsync(new DomainRemoval { Hostname = "kanban.example.com", Service = "http://localhost:3001" });
        var (error, report) = await domains.AddAsync(page.Rig.KanbanId, "kanban.example.com");
        Assert.Null(error);
        Assert.NotNull(report);
        await using (var db = page.Rig.Db.CreateDbContext())
            Assert.Equal("http://localhost:3001", (await db.Domains.AsNoTracking().SingleAsync(d => d.Hostname == "kanban.example.com")).Service);

        // The apps can't be read when the refusal is recorded: it's refused all the same.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Apps\" RENAME TO \"AppsGone\";");
        Assert.NotNull((await domains.AddAsync(page.Rig.OrbId, "not a name!")).Error);
    }

    [Fact]
    public async Task A_token_cloudflare_refuses_is_never_saved_and_a_tunnel_off_gitberths_network_joins_it()
    {
        await using var page = new PageRig();
        var (domains, cloudflare) = await OnAsync(page, token: false);
        cloudflare.Fails = Refusing("GET accounts/", "This token can't read the tunnel.");
        Assert.StartsWith("Cloudflare didn't let Gitberth's token", (await domains.SaveTokenAsync("cf-token-2")).Error);
        Assert.False(await domains.TokenSavedAsync());

        // cloudflared on neither network: it joins Gitberth's, or says why it couldn't.
        cloudflare.Fails = null;
        TunnelOnBridge(page);
        page.Rig.Engine.Failing["network connect"] = "Error response from daemon: network gitberth not found";
        Assert.StartsWith("cloudflared (cloudflare-tunnel) can't reach Gitberth's apps", (await domains.SaveTokenAsync("cf-token-2")).Error);
        page.Rig.Engine.Failing.Clear();
        var (saved, _, tunnel) = await domains.SaveTokenAsync("cf-token-2");
        Assert.Null(saved);
        Assert.True(tunnel!.OnAppNetwork);
    }

    [Fact]
    public async Task Turning_domains_off_stops_a_tunnel_lookup_or_a_protection_check_under_way()
    {
        await using var page = new PageRig();
        var looking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // What cloudflared's inspect does: 0 answers, 1 waits until the lookup is called off, 2 fails as nothing expects.
        var mode = 0;
        page.Services.AddSingleton(new Docker.DockerCli(page.Rig.Options)
        {
            Runner = async (args, options, ct) =>
            {
                if (args is ["container", "inspect", "cloudflare-tunnel"] && Volatile.Read(ref mode) is var now and > 0)
                {
                    if (now == 2) throw new InvalidOperationException("The docker CLI broke.");
                    looking.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                return await page.Rig.Engine.RunAsync(args, options, ct);
            },
        });
        var (domains, _) = await OnAsync(page);
        await page.Rig.Settings.SetAsync(SettingKeys.ProtectionEmails, "ann@example.com");
        Volatile.Write(ref mode, 1);

        var finding = domains.FindTunnelAsync();
        await looking.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await domains.SetEnabledAsync(false);
        Assert.Equal((null, DomainService.TurnedOff), await finding.WaitAsync(TimeSpan.FromSeconds(30)));

        // On again (the setting alone: turning them on syncs), and off while protection is checked.
        looking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        var checking = domains.ProtectionAsync();
        await looking.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await domains.SetEnabledAsync(false);
        Assert.Equal(DomainService.TurnedOff, (await checking.WaitAsync(TimeSpan.FromSeconds(30))).Problem);

        // On again, and a sync that fails in a way nothing expects: said, and nothing changed.
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        Volatile.Write(ref mode, 2);
        var report = await domains.SyncAsync();
        Assert.Contains(report.Notes, n => n.Problem && n.Text.StartsWith("Gitberth couldn't work out the tunnel's routes (The docker CLI broke.)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Protection_that_cant_be_checked_says_why()
    {
        await using var page = new PageRig();
        var (domains, cloudflare) = await OnAsync(page);
        await page.Rig.Settings.SetAsync(SettingKeys.ProtectionLeftovers, "{not json");
        cloudflare.Fails = Refusing("GET accounts/" + AccountId + "/access/apps", "This token can't read Access.");

        var protection = await domains.ProtectionAsync();

        Assert.StartsWith("Cloudflare didn't let Gitberth's token", protection.Problem);
    }

    [Fact]
    public async Task A_sync_keeps_a_narrowed_domain_on_its_paths_and_withholds_protected_domains_it_cant_protect()
    {
        await using var page = new PageRig();
        var (domains, cloudflare) = await OnAsync(page);
        // Zero Trust isn't set up: a protected domain can't be put behind Access.
        cloudflare.TeamDomain = null;
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "orb.example.com", Service = "http://localhost:3000", Protected = true });
        var index = (await page.Rig.Catalog.AdoptAsync("sample-index")).Id;
        await page.Rig.AddAsync(new CustomDomain { AppId = index, Hostname = "index.example.com", Service = "http://localhost:9100", Protected = true });
        // Kanban's domain was narrowed in Cloudflare's dashboard to some paths.
        await DomainAsync(page, page.Rig.KanbanId, "kanban.example.com", "http://localhost:3001");
        cloudflare.Ingress = (JsonArray)JsonNode.Parse("""
            [{"hostname":"kanban.example.com","path":"^/api","service":"http://localhost:3001"},{"service":"http_status:404"}]
            """)!;

        var report = await domains.SyncAsync();

        Assert.Contains(report.Notes, n => n.Text.StartsWith("kanban.example.com sends only some addresses to Kanban now", StringComparison.Ordinal));
        Assert.DoesNotContain(cloudflare.Ingress.OfType<JsonObject>(), r => (string?)r["hostname"] is "orb.example.com" or "index.example.com");

        // Once Gitberth can reach its own pages, the withheld domain of the app that doesn't run shows only the down page.
        page.Rig.Engine.AddLike("gitberth", AppsRig.Self);
        await domains.SyncAsync();
        Assert.Contains(cloudflare.Ingress.OfType<JsonObject>(), r => (string?)r["hostname"] == "index.example.com");
    }

    [Fact]
    public async Task A_down_page_gitberth_cant_serve_is_said_and_a_save_refused_meanwhile_asks_to_check_again()
    {
        await using var page = new PageRig();
        var (domains, _) = await OnAsync(page);
        await DomainAsync(page, page.Rig.OrbId, "orb.example.com", "http://localhost:3000");
        page.Services.GetRequiredService<DownStates>().Set(page.Rig.OrbId, DownReason.Stopped);

        var report = await domains.SyncAsync();
        Assert.Contains(report.Notes, n => n.Text.StartsWith("orb.example.com can't show Gitberth's down page", StringComparison.Ordinal));

        // The domains can't be written as the sync saves where it sent them (moved since): another change got there first.
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Domains\" SET \"Service\" = 'http://localhost:3999'");
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER refuse_domains BEFORE UPDATE ON \"Domains\" BEGIN SELECT RAISE(ABORT, 'database is locked'); END;");
        }
        page.Services.GetRequiredService<DownStates>().Set(page.Rig.OrbId, null);
        Assert.Contains((await domains.SyncAsync()).Notes, n => n.Text == "Another change to the domains was saved at the same moment. Check again in a few seconds.");
    }

    [Fact]
    public async Task The_card_says_vercel_rules_wait_for_the_edge()
    {
        await using var page = new PageRig();
        // orb's image carries vercel.json's routing; Gitberth's edge isn't there.
        page.Services.AddSingleton(new Docker.DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args is ["container", "inspect", "--format", var format, ..] && format == DomainService.RoutesFormat
                ? Task.FromResult(new Docker.ProcessResult(0, "\"/gb-orb\"\t" + System.Text.Json.JsonSerializer.Serialize("""{"redirects":[{"source":"/old","destination":"/new"}]}""") + "\n", ""))
                : page.Rig.Engine.RunAsync(args, options, ct),
        });
        var (domains, _) = await OnAsync(page);
        await DomainAsync(page, page.Rig.OrbId, "orb.example.com", "http://localhost:3000");

        var overview = await domains.GetOverviewAsync(page.Rig.OrbId);

        Assert.Equal("vercel.json's rules don't apply yet: Gitberth's edge doesn't run. Fix starts it.", Assert.Single(overview.Domains).Summary);
    }

    [Fact]
    public void A_domain_a_wildcard_rule_caught_first_is_moved_above_it()
    {
        var orb = new AppDefinition { Id = 1, Name = "orb", Slug = "orb", Ports = [new PortMapping { ContainerPort = 80, HostPort = 3000, IsWeb = true }] };
        var ingress = (JsonArray)JsonNode.Parse("""
            [{"hostname":"*.example.com","service":"http://localhost:9000"},{"hostname":"orb.example.com","service":"http://localhost:3000"},{"service":"http_status:404"}]
            """)!;

        var plan = TunnelRoutes.Plan(ingress, [orb], [new DomainRoute("orb.example.com", 1, "http://localhost:3000")], []);

        Assert.Contains(plan.Notes, n => n.Text == "Moved orb.example.com above the wildcard rule that was catching its traffic first");
    }

    [Fact]
    public async Task The_watchers_say_why_when_they_cant_look_sync_or_retry()
    {
        using var rig = new AppsRig();
        await rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await rig.AddAsync(new CustomDomain { AppId = rig.OrbId, Hostname = "orb.example.com" });
        var clock = new HeldClock();
        var states = new DownStates();
        var log = new LogLines<DownWatcher>();
        var watcher = new DownWatcher(states, rig.Domains, rig.Home, rig.Events, rig.Db, log, clock);
        await watcher.StartAsync(CancellationToken.None);
        try
        {
            // Its first look asks for a sync, which waits a moment for more changes: the settings go away meanwhile.
            await clock.NextWaitAsync();
            await using (var db = rig.Db.CreateDbContext())
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\";");
            clock.Advance(watcher.Settle);
            await Eventually.UntilAsync(() => log.Has("Couldn't route domains to or from the down page"), "the sync's failure to be logged");
            states.Nudge(rig.OrbId);
            await Eventually.UntilAsync(() => log.Has("Couldn't work out which apps show the down page"), "the look's failure to be logged");
        }
        finally
        {
            await watcher.StopAsync(CancellationToken.None);
        }

        // The retry, with Gitberth's records unreadable: said, and tried again next time.
        var retries = new LogLines<RemovalRetry>();
        var retry = new RemovalRetry(rig.Domains, retries) { Interval = TimeSpan.FromMilliseconds(50) };
        var tried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(RemovalRetry).GetEvent("Tried", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .AddMethod!.Invoke(retry, [new Action<SyncReport?>(_ => tried.TrySetResult())]);
        await using (var db = rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DomainRemovals\" RENAME TO \"DomainRemovalsGone\";");
        await retry.StartAsync(CancellationToken.None);
        await tried.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await retry.StopAsync(CancellationToken.None);
        Assert.True(retries.Has("Trying the pending domain changes again failed"));
    }

    [Fact]
    public async Task The_edge_that_wont_start_be_made_or_go_says_why()
    {
        using var rig = new AppsRig();
        var state = "e1 false";
        var runs = 0;
        var cli = new Docker.DockerCli(rig.Options)
        {
            Runner = (args, _, _) => Task.FromResult(args switch
            {
                ["container", "inspect", "--format", _, EdgeService.Container] => state.Length == 0 ? new Docker.ProcessResult(1, "", "No such container") : new Docker.ProcessResult(0, state + "\n", ""),
                ["start", ..] => new Docker.ProcessResult(1, "", "Error: cannot start: port is already allocated"),
                ["rm", ..] => new Docker.ProcessResult(1, "", "Error: removal in progress"),
                ["run", ..] => new Docker.ProcessResult(++runs > 0 ? 1 : 0, "", "Error: port 41234 is already allocated"),
                _ => new Docker.ProcessResult(0, "", ""),
            }),
        };
        var log = new LogLines<EdgeService>();
        var edge = new EdgeService(TestEngines.Home(cli: cli), rig.Settings, rig.Options, log);

        // There, stopped, and it won't start.
        Assert.StartsWith($"{EdgeService.Container} didn't start", (await edge.ApplyAsync("server {}")).Error);
        // It won't go when nothing needs it any more.
        await edge.RemoveAsync();
        Assert.True(log.Has($"Removing {EdgeService.Container} failed"));
        // Not there: made on the port it had, then on one Docker picks, and neither run works.
        state = "";
        await rig.Settings.SetAsync(SettingKeys.EdgePort, "41234");
        Assert.StartsWith($"{EdgeService.Container} couldn't be made", (await edge.ApplyAsync("server {}")).Error);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task A_www_redirect_takes_back_its_old_route_and_is_refused_when_its_name_is_gitberths_or_cloudflare_cant_say()
    {
        await using var page = new PageRig();
        var (domains, cloudflare) = await OnAsync(page);
        await DomainAsync(page, page.Rig.OrbId, "example.com", "http://localhost:3000");
        await page.Rig.Settings.SetAsync(SettingKeys.GitHubWebhookHost, "www.example.com");
        Assert.Equal("www.example.com is where Gitberth's webhooks or its status page are reached, so it can't redirect to example.com.",
            (await domains.SetRedirectAsync(page.Rig.OrbId, "example.com", true)).Error);
        await page.Rig.Settings.SetAsync(SettingKeys.GitHubWebhookHost, null);

        cloudflare.Fails = Refusing("GET zones");
        Assert.StartsWith("Cloudflare didn't let Gitberth's token", (await domains.SetRedirectAsync(page.Rig.OrbId, "example.com", true)).Error);
        cloudflare.Fails = null;

        // www.example.com is still on its way out from before: its old route is the redirect's to replace.
        await page.Rig.AddAsync(new DomainRemoval { Hostname = "www.example.com", Service = "http://localhost:3999" });
        Assert.Null((await domains.SetRedirectAsync(page.Rig.OrbId, "example.com", true)).Error);
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.Equal("http://localhost:3999", (await db.Domains.AsNoTracking().SingleAsync(d => d.Hostname == "example.com")).TwinService);
        Assert.False(await db.DomainRemovals.AnyAsync(r => r.Hostname == "www.example.com"));
    }

    // Gitberth's edge as Docker has it running (its port on 127.0.0.1), and cloudflared's log that can't be read.
    private static void EdgeRuns(PageRig page, Action? logsRead = null) =>
        page.Services.AddSingleton(new Docker.DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args switch
            {
                ["container", "inspect", "--format", "{{.Id}} {{.State.Running}}", EdgeService.Container] => Task.FromResult(new Docker.ProcessResult(0, "e1 true\n", "")),
                ["port", EdgeService.Container, ..] => Task.FromResult(new Docker.ProcessResult(0, "127.0.0.1:41234\n", "")),
                ["logs", ..] => throw new InvalidOperationException(Fire(logsRead)),
                _ => page.Rig.Engine.RunAsync(args, options, ct),
            },
        });

    private static string Fire(Action? done)
    {
        done?.Invoke();
        return "Docker isn't answering.";
    }

    [Fact]
    public async Task A_redirect_whose_name_goes_elsewhere_is_said_and_an_edge_nothing_needs_goes_even_when_cloudflareds_log_cant_be_read()
    {
        await using var page = new PageRig();
        var logsRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EdgeRuns(page, () => logsRead.TrySetResult());
        var (domains, cloudflare) = await OnAsync(page);
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "example.com", Service = "http://localhost:3000", RedirectTwin = true });
        cloudflare.Ingress = (JsonArray)JsonNode.Parse("""
            [{"hostname":"example.com","service":"http://localhost:3000"},{"hostname":"www.example.com","service":"http://localhost:9999"},{"service":"http_status:404"}]
            """)!;
        var overview = await domains.GetOverviewAsync(page.Rig.OrbId);
        Assert.Equal("The tunnel sends www.example.com somewhere else, not to Gitberth's edge. Fix points it there.", Assert.Single(overview.Domains).TwinSummary);

        // The redirect goes (and another domain comes): nothing needs the edge, which goes once cloudflared runs the new routes
        // without it, which can't be told (its log can't be read).
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("UPDATE \"Domains\" SET \"RedirectTwin\" = 0");
        await DomainAsync(page, page.Rig.OrbId, "orb.example.com", "http://localhost:3000");
        await domains.SyncAsync();
        await logsRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Access_apps_without_their_policies_are_read_whole_and_one_used_by_a_tunnel_gitberth_cant_read_is_removed()
    {
        await using var page = new PageRig();
        var (domains, cloudflare) = await OnAsync(page);
        await page.Rig.Settings.SetAsync(SettingKeys.ProtectionEmails, "ann@example.com");
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "orb.example.com", Service = "http://localhost:3000", Protected = true });
        // Cloudflare lists Gitberth's application without its policies.
        cloudflare.AccessApps.Add(new JsonObject
        {
            ["id"] = "app1", ["name"] = CloudflareApi.AccessAppPrefix + "orb.example.com", ["domain"] = "orb.example.com", ["aud"] = "aud1", ["type"] = "self_hosted",
        });
        await domains.SyncAsync();
        Assert.Contains(cloudflare.Calls, c => c.StartsWith("GET accounts/" + AccountId + "/access/apps/app1", StringComparison.Ordinal));

        // The domain is gone, its application left to remove, while its name's record sends it to another tunnel Gitberth's
        // token can't read (another account's, which can't check this account's sign-in): the application goes.
        cloudflare.AccessApps.Single()["aud"] = "aud1";
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"Domains\"");
        await page.Rig.Settings.SetAsync(SettingKeys.ProtectionLeftovers, """{"orb.example.com":"app1"}""");
        cloudflare.Record("CNAME", "orb.example.com", "99999999-2222-4333-8444-555555555555.cfargotunnel.com");
        await domains.SyncAsync();
        Assert.Contains(cloudflare.Calls, c => c.StartsWith("GET accounts/" + AccountId + "/cfd_tunnel/99999999-2222-4333-8444-555555555555/configurations", StringComparison.Ordinal));
        Assert.Empty(cloudflare.AccessApps);
    }

    // nginx in the edge, as the edge's container answers: `refuse` says which pushed files nginx refuses (exit 3), and
    // `checkRefuses` which files checked on their own it refuses (none unless it's given).
    private static DomainService EdgeDomains(AppsRig rig, Func<string, bool> refuse, Func<string, bool>? checkRefuses = null)
    {
        const string good = """{"redirects":[{"source":"/old","destination":"/new"}]}""";
        var cli = new Docker.DockerCli(rig.Options)
        {
            Runner = (args, options, _) => Task.FromResult(args switch
            {
                ["container", "inspect", "--format", var format, ..] when format == DomainService.RoutesFormat =>
                    new Docker.ProcessResult(0, string.Concat(args.Skip(4).Select(n => $"\"/{n}\"\t{System.Text.Json.JsonSerializer.Serialize(good)}\n")), ""),
                ["container", "inspect", "--format", "{{.Id}} {{.State.Running}}", EdgeService.Container] => new Docker.ProcessResult(0, "e1 true\n", ""),
                ["port", EdgeService.Container, "80/tcp"] => new Docker.ProcessResult(0, "127.0.0.1:41234\n", ""),
                ["exec", _, EdgeService.Container, _, _, var script] when script == EdgeService.Push =>
                    refuse(options!.Stdin!) ? new Docker.ProcessResult(3, "", "nginx: [emerg] unknown directive in /etc/nginx/conf.d/gitberth-edge.conf:4\n") : new Docker.ProcessResult(0, "", ""),
                ["exec", _, EdgeService.Container, _, _, var script] when script == EdgeService.Check =>
                    new Docker.ProcessResult(0, string.Concat(options!.Stdin!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select((b64, n) =>
                        checkRefuses?.Invoke(Encoding.UTF8.GetString(Convert.FromBase64String(b64))) == true
                            ? $"{n + 1} refused {Convert.ToBase64String(Encoding.UTF8.GetBytes("nginx: [emerg] unknown directive"))}\n"
                            : $"{n + 1} ok\n")), ""),
                _ => new Docker.ProcessResult(1, "", "not expected: " + string.Join(' ', args)),
            }),
        };
        var edge = new EdgeService(TestEngines.Home(cli: cli), rig.Settings, rig.Options, Microsoft.Extensions.Logging.Abstractions.NullLogger<EdgeService>.Instance);
        return new DomainService(rig.Db, rig.Settings, null!, null!, TestEngines.Home(cli: cli), Microsoft.Extensions.Logging.Abstractions.NullLogger<DomainService>.Instance, edge: edge);
    }

    private static List<AppDefinition> EdgeApps() =>
    [
        new()
        {
            Id = 1, Name = "a", Slug = "a", Container = "gb-a", Ports = [new PortMapping { ContainerPort = 3000, IsWeb = true }],
            Domains = [new CustomDomain { Id = 1, AppId = 1, Hostname = "a.example.com" }],
        },
        new()
        {
            Id = 2, Name = "c", Slug = "c", Container = "gb-c", Ports = [new PortMapping { ContainerPort = 3000, IsWeb = true }],
            Domains = [new CustomDomain { Id = 2, AppId = 2, Hostname = "example.com", RedirectTwin = true }],
        },
    ];

    [Fact]
    public async Task Rules_nginx_refuses_only_together_leave_the_redirects_working_or_say_the_edge_isnt()
    {
        using var rig = new AppsRig();
        var tunnel = new TunnelInfo("tunnel", AccountId, TunnelId, HostNetwork: true, OnAppNetwork: false);

        // Each app's file passes on its own, the whole one doesn't: the www redirects stay, and the apps' rules wait.
        var notes = new List<DomainNote>();
        var plan = await EdgeDomains(rig, config => config.Contains("server_name a.example.com", StringComparison.Ordinal))
            .PlanEdgeAsync(EdgeApps(), new Dictionary<int, (string, string)>(), tunnel, notes, CancellationToken.None);
        Assert.Equal(("http://127.0.0.1:41234", 0), (plan.Service, plan.Apps.Count));
        Assert.StartsWith("vercel.json's rules don't apply on the domains of a, c:", Assert.Single(notes).Text);

        // nginx takes nothing (a's own file fails its check, and the rest doesn't go either), the redirects alone neither: the
        // edge isn't working, and Fix tries again.
        notes.Clear();
        plan = await EdgeDomains(rig, _ => true, checkRefuses: config => config.Contains("server_name a.example.com", StringComparison.Ordinal))
            .PlanEdgeAsync(EdgeApps(), new Dictionary<int, (string, string)>(), tunnel, notes, CancellationToken.None);
        Assert.Null(plan.Service);
        Assert.EndsWith("Fix tries again.", Assert.Single(notes).Text);

        // cloudflared on neither network can't reach the edge at all.
        notes.Clear();
        plan = await EdgeDomains(rig, _ => false).PlanEdgeAsync(EdgeApps(), new Dictionary<int, (string, string)>(), tunnel with { HostNetwork = false }, notes,
            CancellationToken.None);
        Assert.Null(plan.Service);
        Assert.StartsWith("cloudflared (tunnel) can't reach Gitberth's edge", Assert.Single(notes).Text);
    }

    [Fact]
    public async Task Cloudflare_that_doesnt_answer_in_time_says_so()
    {
        var http = new FakeHttp { Answer = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.") };
        var refused = await Assert.ThrowsAsync<CloudflareApiException>(() => new CloudflareApi(http).VerifyTokenAsync("cf-token", AccountId));
        Assert.StartsWith("api.cloudflare.com didn't answer in time to", refused.Message);
    }

    [Fact]
    public void The_down_pages_words_say_why_for_each_reason()
    {
        var app = new AppDefinition { Name = "orb" };
        var domain = new CustomDomain { Hostname = "orb.example.com" };
        Assert.Equal("Shows the down page while a deploy replaces the app's container.", DomainService.DownSummary(app, domain, DownReason.Updating, false, false, null).Summary);
        Assert.Equal("Shows the down page: orb's container isn't running.", DomainService.DownSummary(app, domain, DownReason.NotRunning, false, false, null).Summary);
        Assert.Equal((("The tunnel still shows the down page, though orb runs again."), DomainFix.Sync), DomainService.DownSummary(app, domain, null, false, true, null));
        Assert.Equal("Shows the down page: orb isn't running.", DomainService.DownSummary(app, domain, null, false, false, null).Summary);
    }
}
