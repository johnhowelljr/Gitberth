using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Pages;
using Gitberth.Components.Shared;
using Gitberth.Credentials;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Network;
using Gitberth.Railpack;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// Settings (/settings) as someone uses it: registries' sign-ins listed, added after the registry takes them, and removed
/// after asking; how often images are checked and when apps may update; domains, their Cloudflare token and protection;
/// what GitHub refused; the LAN address and its drift; own LAN addresses tested, turned on and off; the deploys' interval;
/// the admin password; and what this Gitberth talks to. Each failure is said where it happens: Docker or the database
/// failing, a registry or Cloudflare refusing. The sections with files of their own (GitLab, Git hosts, notifications, and
/// the rest) have their own tests: here they're stand-ins.
/// </summary>
public sealed class SettingsPageComponentTests
{
    // Generous: a full run on a busy host can hold a page's reads for seconds; a passing test never waits it out.
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private const string AccountId = "0123456789abcdef0123456789abcdef";
    private const string TunnelId = "11111111-2222-4333-8444-555555555555";

    // ---- What it shows ----

    [Fact]
    public async Task Every_section_comes_up_in_the_order_its_list_has_them()
    {
        await using var page = new PageRig();
        // Every section as it is, none a stand-in.
        var cut = Read(page.Show<SettingsPage>());

        Assert.Equal(SettingsPage.Toc.Select(t => t.Id), cut.FindAll("section[id]").Select(s => s.Id));
        Assert.Equal(SettingsPage.Toc.Select(t => $"settings#{t.Id}"), cut.FindAll("nav.gb-toc a").Select(a => a.GetAttribute("href")));
    }

    [Fact]
    public async Task Settings_lists_its_sections_and_says_what_this_gitberth_talks_to()
    {
        await using var page = new PageRig();
        var cut = Open(page);

        Assert.Equal(29, cut.FindAll("nav.gb-toc a").Count);
        Assert.Equal("settings#password", cut.Find("nav.gb-toc a").GetAttribute("href"));
        Assert.Contains("No token", Text(Section(cut, "github")));
        // No Docker answer to "docker version", no Railpack in this image.
        var system = Text(Section(cut, "system"));
        Assert.Contains("Docker engine Not reachable:", system);
        Assert.Contains("Railpack Not in this image", system);
        Assert.Contains($"Data folder {page.Rig.Options.DataDir}", system);
        Assert.Contains($"Version Gitberth {AppVersion.Display}", system);
    }

    [Fact]
    public async Task Railpack_that_cant_be_asked_says_why_in_system()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<IRailpackPlanner>(new BrokenRailpack());
        var cut = Open(page);

        Assert.Equal("Couldn't be read: the railpack container wouldn't start.", cut.Find("#system-railpack").TextContent);
    }

    [Fact]
    public async Task System_says_the_docker_calls_counted_since_gitberth_started_and_then_the_last_10_minutes()
    {
        await using var page = new PageRig();
        var clock = new HeldClock();
        var calls = new DockerCalls(clock);
        page.Services.AddSingleton(calls);
        using (DockerCalls.As("stats")) for (var i = 0; i < 12; i++) calls.Count("GET containers/{id}/stats");
        calls.Count("docker ps");
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal("Since Gitberth started: 6.5 a minute (stats 6, other 0.5)", Open(page).Find("#system-docker-calls").TextContent);

        clock.Advance(TimeSpan.FromMinutes(8));
        calls.Roll();
        Assert.Equal("Last 10 minutes: 1.3 a minute (stats 1.2, other 0.1)", Read(page.Show<SettingsPage>()).Find("#system-docker-calls").TextContent);
    }

    // ---- Registries ----

    [Fact]
    public async Task Saved_sign_ins_are_listed_with_their_state_and_one_is_removed_only_after_asking()
    {
        await using var page = new PageRig();
        var lost = new SecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        await page.Rig.AddAsync(new RegistryCredential { Host = "docker.io", Username = "someone", ProtectedSecret = page.Rig.Protector.Protect("s3cret"), VerifiedAt = DateTime.UtcNow.AddDays(-3) });
        await page.Rig.AddAsync(new RegistryCredential { Host = "ghcr.io", Username = "deployer", ProtectedSecret = page.Rig.Protector.Protect("ghp_x") });
        await page.Rig.AddAsync(new RegistryCredential { Host = "registry.lan:5000", Username = "builder", ProtectedSecret = lost.Protect("gone") });
        // The registry refused ghcr.io's sign-in when it was last used.
        await page.Services.GetRequiredService<CredentialWatch>().SavedAsync(CredentialWatch.RegistryPrefix + "ghcr.io", took: false);
        var cut = Open(page);

        var rows = Registries(cut);
        Assert.Equal(3, rows.Count);
        Assert.Equal("docker.io: someone · signed in 3 days ago", rows[0]);
        Assert.Matches(@"^ghcr\.io: deployer · refused on \w+ \d+: enter its password again$", rows[1]);
        Assert.Equal("registry.lan:5000: builder · needs its password again: enter it below", rows[2]);
        Assert.All(cut.FindAll(".gb-regrow .r-when"), when => Assert.StartsWith("added ", when.TextContent));

        // Cancelled, nothing goes.
        await AnswerAsync(page, PageRig.Button(cut.FindAll(".gb-regrow")[1], "Remove"), "Remove the sign-in for ghcr.io?", "Cancel");
        Assert.Equal(3, cut.FindAll(".gb-regrow").Count);

        await AnswerAsync(page, PageRig.Button(cut.FindAll(".gb-regrow")[1], "Remove"), "Remove the sign-in for ghcr.io?", "Remove");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".gb-regrow").Count), Wait);
        Assert.Contains("Removed the sign-in for ghcr.io.", page.Snacks);
        Assert.Equal(["docker.io", "registry.lan:5000"], Registries(cut).Select(r => r[..r.IndexOf(": ", StringComparison.Ordinal)]));
    }

    [Fact]
    public async Task A_new_sign_in_is_verified_with_the_registry_before_its_saved()
    {
        await using var page = new PageRig();
        var cut = Open(page);
        var save = () => PageRig.Button(cut, "Verify and save");
        Assert.Contains("No registry sign-ins", Text(Section(cut, "registries")));
        Assert.True(save().HasAttribute("disabled"));

        // Each field typed into and awaited: the button is looked at once the page has taken the text.
        await page.TypeAsync(() => cut.Find("#reg-host"), "GHCR.io ");
        await page.TypeAsync(() => cut.Find("#reg-user"), "deployer");
        Assert.True(save().HasAttribute("disabled"));
        await page.TypeAsync(() => cut.Find("#reg-secret"), "ghp_wrong");
        Assert.False(save().HasAttribute("disabled"));

        // The registry refuses it: nothing is saved, the secret field is emptied, the rest stays to correct.
        await page.PressAsync(save);
        Assert.Equal("Not saved ghcr.io refused the sign-in, so nothing was saved. Docker said: refused: the tests never change a container",
            Text(cut.Find("#registries .gb-banner")));
        Assert.Null(cut.Find("#reg-secret").GetAttribute("value"));
        Assert.Equal("GHCR.io ", cut.Find("#reg-host").GetAttribute("value"));

        // It takes the right one.
        page.Rig.Engine.Answers = r => r.RequestUri!.AbsolutePath.EndsWith("/auth", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"Status":"Login Succeeded"}""", Encoding.UTF8, "application/json") }
            : null;
        await page.TypeAsync(() => cut.Find("#reg-secret"), "ghp_right");
        await page.PressAsync(save);
        Assert.Contains("Signed in to ghcr.io as deployer. Saved.", page.Snacks);
        Assert.Empty(cut.FindAll("#registries .gb-banner"));
        Assert.Equal(["ghcr.io: deployer · signed in today"], Registries(cut));
        Assert.Null(cut.Find("#reg-host").GetAttribute("value"));
        Assert.Null(cut.Find("#reg-user").GetAttribute("value"));
    }

    [Fact]
    public async Task Sign_ins_the_database_cant_read_or_change_are_said()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new RegistryCredential { Host = "docker.io", Username = "someone", ProtectedSecret = page.Rig.Protector.Protect("s3cret") });
        var cut = Open(page);
        await LoseAsync(page, "Registries");

        await AnswerAsync(page, PageRig.Button(cut.Find(".gb-regrow"), "Remove"), "Remove the sign-in for docker.io?", "Remove");
        Assert.Contains("no such table: Registries", page.Said[^1].Text);
        Assert.Single(cut.FindAll(".gb-regrow"));

        await page.TypeAsync(() => cut.Find("#reg-host"), "ghcr.io");
        await page.TypeAsync(() => cut.Find("#reg-user"), "someone");
        await page.TypeAsync(() => cut.Find("#reg-secret"), "ghp_x");
        await PageRig.Button(cut, "Verify and save").PressAsync();
        Assert.Contains("no such table: Registries", Text(cut.Find("#registries .gb-banner")));

        // Opened again, the list can't be read at all.
        var again = Read(page.Show<SettingsPage>());
        Assert.Contains("no such table: Registries", Text(again.Find("#registries .gb-banner")));
        Assert.Contains("No registry sign-ins", Text(again.Find("section#registries")));
    }

    // ---- Updates ----

    [Fact]
    public async Task How_often_images_are_checked_and_when_apps_update_are_saved_with_what_each_policy_does()
    {
        await using var page = new PageRig();
        var cut = Open(page);
        var updates = () => Section(cut, "updates");
        Assert.Contains("New apps show an update badge", Text(updates()));

        // Each field changed and each choice made, awaited and found as it's used: every change renders the page again,
        // and with it the policy's buttons, which get new handlers.
        await page.ChangeToAsync(() => cut.Find("#upd-hours"), "0");
        Assert.Contains("Every 1 to 168 hours.", Text(updates()));
        Assert.True(PageRig.Button(updates(), "Save").HasAttribute("disabled"));
        await page.ChangeToAsync(() => cut.Find("#upd-hours"), "12");
        await page.ChangeToAsync(() => cut.Find("#updates input[aria-label=From]"), "02:30");
        await page.ChangeToAsync(() => cut.Find("#updates input[aria-label=To]"), "02:30");
        Assert.Contains("Give the window some length.", Text(updates()));
        await page.ChangeToAsync(() => cut.Find("#updates input[aria-label=To]"), "04:00");

        await page.PressAsync(() => Option(updates(), "When I ask"));
        Assert.Contains("New apps are only checked for updates when you ask", Text(updates()));
        await page.PressAsync(() => Option(updates(), "Automatically"));
        Assert.Contains("New apps update on their own in the window above", Text(updates()));

        await page.PressAsync(() => PageRig.Button(updates(), "Save"));
        Assert.Contains("Saved", page.Snacks);
        Assert.Equal("12", await page.Rig.Settings.GetAsync(Gitberth.Images.UpdateWatcher.CheckHoursKey));
        Assert.Equal("02:30-04:00", await page.Rig.Settings.GetAsync(Gitberth.Images.UpdateWatcher.AutoWindowKey));
        Assert.Equal("Auto", await page.Rig.Settings.GetAsync(Gitberth.Images.UpdateWatcher.DefaultPolicyKey));

        // A database that won't take the change says so.
        await RefuseWritesAsync(page, "Settings");
        await page.ChangeToAsync(() => cut.Find("#upd-hours"), "24");
        await page.PressAsync(() => PageRig.Button(updates(), "Save"));
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("12", await page.Rig.Settings.GetAsync(Gitberth.Images.UpdateWatcher.CheckHoursKey));
    }

    // ---- Domains ----

    [Fact]
    public async Task Domains_on_without_a_tunnel_say_so_and_a_token_cloudflare_cant_use_isnt_saved()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        page.Rig.Engine.Remove("cloudflare-tunnel");
        var cut = Open(page);

        cut.WaitForAssertion(() => Assert.Contains("No cloudflared container is running on this host.", Text(Section(cut, "domains"))), Wait);
        await page.TypeAsync(() => cut.Find("#cf-token"), "cf-token-value");
        await PageRig.Button(Section(cut, "domains"), "Save token").PressAsync();
        Assert.Equal((Severity.Error, "No cloudflared container is running on this host. Gitberth reads which tunnel to use from it, so start the tunnel first."), page.Said[^1]);
        Assert.False(await page.Rig.Domains.TokenSavedAsync());
    }

    [Fact]
    public async Task A_domains_switch_whose_change_cant_be_saved_shows_what_was_saved()
    {
        await using var page = new PageRig();
        var cut = Open(page);
        var toggle = () => cut.Find("#domains button[role=switch]");
        Assert.Equal("false", toggle().GetAttribute("aria-checked"));

        // The database reads but won't take the change: the switch stays off.
        await RefuseWritesAsync(page, "Settings");
        await toggle().PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("false", toggle().GetAttribute("aria-checked"));

        // Nor can it be read: the switch keeps what it showed.
        await LoseAsync(page, "Settings");
        await toggle().PressAsync();
        Assert.Contains("no such table: Settings", page.Said[^1].Text);
        Assert.Equal("false", toggle().GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task Protection_ready_says_who_signs_in_where_and_checks_again_on_demand()
    {
        await using var page = new PageRig();
        await DomainsOnAsync(page);
        await page.Rig.Settings.SetAsync(SettingKeys.ProtectionEmails, "ann@example.com");
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "orb.example.com", Protected = true });
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.KanbanId, Hostname = "kanban.example.com", Protected = true });
        var cut = Open(page);

        cut.WaitForAssertion(() => Assert.Contains("Protection Ready", Text(Section(cut, "domains"))), Wait);
        var domains = Text(Section(cut, "domains"));
        Assert.Contains($"Tunnel {TunnelId[..8]} from the cloudflare-tunnel container", domains);
        Assert.Contains("Protection Ready", domains);
        Assert.Contains("Visitors sign in at acme.cloudflareaccess.com. 2 domains are protected.", domains);
        Assert.Equal("ann@example.com", cut.Find("#protect-emails").GetAttribute("value"));

        // Zero Trust turned off on Cloudflare's side meanwhile: Check again says so.
        var asked = page.Http.Requests.Count;
        page.Http.Answer = r => r.RequestUri!.AbsolutePath.EndsWith("/access/organizations", StringComparison.Ordinal)
            ? FakeHttp.Json("""{"success":false,"errors":[{"code":9999,"message":"Zero Trust isn't set up"}]}""", HttpStatusCode.NotFound) : Cloudflare(r);
        await PageRig.Button(cut, "Check again").PressAsync();
        Assert.True(page.Http.Requests.Count > asked);
        Assert.Contains("Protection Not set up", Text(Section(cut, "domains")));

        // Who may sign in can't be saved while the database refuses it.
        await page.TypeAsync(() => cut.Find("#protect-emails"), "ann@example.com\nbob@example.com");
        await RefuseWritesAsync(page, "Settings");
        await PageRig.Button(Section(cut, "domains"), "Save").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("ann@example.com", await page.Rig.Settings.GetAsync(SettingKeys.ProtectionEmails));
    }

    [Fact]
    public async Task Checking_the_cloudflare_token_when_its_state_cant_be_read_says_why()
    {
        await using var page = new PageRig();
        await DomainsOnAsync(page);
        var cut = Open(page);

        await LoseAsync(page, "Settings");
        await PageRig.Button(Section(cut, "domains"), "Check the token").PressAsync();
        Assert.Contains("no such table: Settings", page.Said[^1].Text);
        Assert.False(PageRig.Button(Section(cut, "domains"), "Check the token").HasAttribute("disabled"));
    }

    // ---- GitHub ----

    [Fact]
    public async Task What_github_refused_is_said_at_the_top_of_the_integration()
    {
        await using var page = new PageRig();
        var state = page.Services.GetRequiredService<GitHubIntegrationState>();
        state.Report(GitHubFeature.Comments, "GitHub refused the token for comments.", DateTime.UtcNow);
        state.Refused(GitHubFeature.Comments, "acme/web", "No access to acme/web's pull requests.", DateTime.UtcNow);
        state.Report(GitHubFeature.Webhooks, "GitHub refused the token for webhooks.", DateTime.UtcNow);
        var cut = Open(page);

        var titles = cut.FindAll("#github-integration .gb-banner").Select(Text).ToList();
        Assert.Equal(
        [
            "Pull request comments aren't made: GitHub refused the token GitHub refused the token for comments.",
            "The webhook isn't added to your repos: GitHub refused the token GitHub refused the token for webhooks.",
            "Pull request comments aren't made on acme/web No access to acme/web's pull requests.",
        ], titles);
    }

    [Fact]
    public async Task Save_token_in_github_access_saves_it_as_move_ins_review_does_and_says_who_it_is()
    {
        await using var page = new PageRig();
        page.Http.Answer = request => request.RequestUri!.AbsoluteUri == "https://api.github.com/user" && request.Headers.Authorization?.Parameter == "tok-9f8e7d6c5b4a"
            ? FakeHttp.Json("""{"login":"octocat"}""") : FakeHttp.Json("""{"message":"Bad credentials"}""", HttpStatusCode.Unauthorized);
        var cut = Open(page);
        var box = () => Section(cut, "github").QuerySelector("#gh-token")!;

        // One GitHub refuses: said, and not saved.
        await page.TypeAsync(box, "tok-wrong");
        await page.PressAsync(() => PageRig.Button(Section(cut, "github"), "Save token"));
        Assert.Equal((Severity.Error, "GitHub says this token is invalid or expired."), page.Said[^1]);
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.GitHubToken));

        await page.TypeAsync(box, "tok-9f8e7d6c5b4a");
        await page.PressAsync(() => PageRig.Button(Section(cut, "github"), "Save token"));
        Assert.Equal((Severity.Success, "Token saved for octocat"), page.Said[^1]);
        Assert.Equal("tok-9f8e7d6c5b4a", await page.Rig.Settings.GetSecretAsync(SettingKeys.GitHubToken));
        Assert.Equal(["Didn't save the GitHub token: GitHub refused it.", "Saved the GitHub token for octocat."],
            page.Audit.Entries.Where(e => e.Action == "settings.github.token.saved").Select(e => e.Summary));
        Assert.Contains("Token saved for octocat", Text(Section(cut, "github")));
        Assert.Null(box().GetAttribute("value"));
    }

    [Fact]
    public async Task A_github_switch_or_token_check_the_database_refuses_says_so()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetSecretAsync(SettingKeys.GitHubToken, "github_pat_x");
        var cut = Open(page);
        var statuses = () => cut.FindAll("#github-integration button[role=switch]")[0];
        Assert.Equal("true", statuses().GetAttribute("aria-checked"));

        await RefuseWritesAsync(page, "Settings");
        await statuses().PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("true", statuses().GetAttribute("aria-checked"));

        await LoseAsync(page, "Settings");
        await PageRig.Button(cut, "Check the token").PressAsync();
        Assert.Contains("no such table: Settings", page.Said[^1].Text);
    }

    [Fact]
    public async Task Instant_deploys_that_cant_be_turned_on_say_why()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        var cut = Open(page);

        await page.TypeAsync(() => cut.Find("#hook-host"), "hooks.example.com");
        await LoseAsync(page, "Domains");
        await PageRig.Button(cut, "Turn on").PressAsync();
        Assert.Contains("no such table: Domains", page.Said[^1].Text);
        Assert.Null(await page.Rig.Domains.WebhookHostAsync());
    }

    // ---- Network ----

    [Fact]
    public async Task A_lan_address_that_isnt_the_hosts_any_more_offers_the_detected_one_and_a_typed_one_is_saved()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.PublicHost, "10.1.1.99");
        var cut = Open(page);

        var drift = cut.Find("#network .gb-banner");
        Assert.Equal("10.1.1.99 isn't an address of this host any more Detected: 10.1.1.80. Use it", Text(drift));
        await PageRig.Button(drift, "Use it").PressAsync();
        Assert.Contains("Saved. Every LAN address uses 10.1.1.80 now.", page.Snacks);
        Assert.Equal("10.1.1.80", await page.Rig.Settings.GetAsync(SettingKeys.PublicHost));
        Assert.Empty(cut.FindAll("#network .gb-banner"));
        Assert.Equal("10.1.1.80", cut.Find("#lan-host").GetAttribute("value"));

        await page.TypeAsync(() => cut.Find("#lan-host"), " ct101.lan ");
        await PageRig.Button(Section(cut, "network"), "Save").PressAsync();
        Assert.Equal("ct101.lan", await page.Rig.Settings.GetAsync(SettingKeys.PublicHost));
        // Saved again as it is: nothing changes.
        await PageRig.Button(Section(cut, "network"), "Save").PressAsync();
        var audited = await page.Audit.QueryAsync(new Gitberth.Audit.AuditQuery());
        Assert.Equal(2, audited.Entries.Count(e => e.Action == "settings.network.changed"));
    }

    [Fact]
    public async Task A_host_whose_address_isnt_detected_says_so()
    {
        await using var page = new PageRig();
        page.Proc["/proc/net/route"] = page.Proc["/proc/net/route"].Split('\n')[0] + "\n";
        var cut = Open(page);

        Assert.Contains("Not detected. Every LAN address and connection string Gitberth shows uses it.", Text(Section(cut, "network")));
    }

    // ---- Own LAN addresses ----

    [Fact]
    public async Task A_block_is_tested_then_turned_on_only_when_it_passes()
    {
        await using var page = new PageRig();
        var (engine, lan, _) = OwnLan(page);
        lan.Devices["10.1.1.230"] = [80];
        var cut = Open(page);
        var section = () => Section(cut, "own-lan");
        Assert.Contains("Off", Text(cut.Find("#own-lan .gb-tag")));

        await page.TypeAsync(() => cut.Find("#lan-block"), "10.1.1.224/28");
        await PageRig.Button(section(), "Test").PressAsync();
        Assert.Equal(["A device answers on 10.1.1.230: pick a block no device uses.", "The router answers from the block"],
            cut.FindAll("#own-lan .gb-impact-row").Select(Text).ToList());

        // Turned on anyway: made, tested from, and removed again.
        await PageRig.Button(section(), "Turn on").PressAsync();
        Assert.Contains("Gitberth removed gitberth-lan again.", Text(section()));

        // Docker won't make the network.
        engine.Fail = (call, target) => call == "create-network" && target == "gitberth-lan" ? new EngineException(500, "the interface is busy") : null;
        await PageRig.Button(section(), "Turn on").PressAsync();
        Assert.Equal("Docker didn't make gitberth-lan: the interface is busy", Text(cut.Find("#own-lan .gb-impact-row")));
        engine.Fail = null;

        // A new block makes the last results stale; a free one passes, and says what it's doing meanwhile.
        lan.Devices.Clear();
        await page.TypeAsync(() => cut.Find("#lan-block"), "10.1.1.208/28");
        Assert.Empty(cut.FindAll("#own-lan .gb-impact-row"));
        var make = new TaskCompletionSource();
        engine.Gates["create-network gitberth-lan"] = make;
        var on = PageRig.Button(section(), "Turn on").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Turning on: Gitberth makes gitberth-lan and tests the block from it…", Text(section())), Wait);
        make.SetResult();
        await on;
        cut.WaitForAssertion(() => Assert.Contains("On", Text(cut.Find("#own-lan .gb-tag"))), Wait);
        Assert.Contains("Own LAN addresses are on. Give a container one on its Network tab.", page.Snacks);
        var shown = Text(section());
        Assert.Contains("Block 10.1.1.208/28", shown);
        Assert.Contains("None has one yet. Give one an address on its Network tab.", shown);
        Assert.Contains("Detected: interface eth0 · network 10.1.1.0/24 · router 10.1.1.1", shown);
    }

    [Fact]
    public async Task Own_lan_addresses_on_list_who_has_one_and_turn_off_only_after_asking()
    {
        await using var page = new PageRig();
        var (_, _, _) = OwnLan(page);
        var addresses = page.Services.GetRequiredService<LanAddresses>();
        Assert.True((await addresses.TurnOnAsync("10.1.1.224/28")).Passed);
        Assert.True((await addresses.GiveAsync("sample-index", "10.1.1.230")).Ok);
        var cut = Open(page);

        var holder = cut.Find("#own-lan .gb-tag--outline");
        Assert.Equal("sample-index 10.1.1.230", Text(holder));
        Assert.Equal("containers/sample-index", holder.QuerySelector("a")!.GetAttribute("href"));

        await AnswerAsync(page, PageRig.Button(Section(cut, "own-lan"), "Turn off…"),
            "sample-index (10.1.1.230) loses its own address, and devices using it lose it. Gitberth removes gitberth-lan.", "Cancel");
        Assert.Contains("On", Text(cut.Find("#own-lan .gb-tag")));

        await AnswerAsync(page, PageRig.Button(Section(cut, "own-lan"), "Turn off…"), "Turn off own LAN addresses?", "Turn off");
        cut.WaitForAssertion(() => Assert.Contains("Off", Text(cut.Find("#own-lan .gb-tag"))), Wait);
        Assert.Contains("Own LAN addresses are off.", page.Snacks);
    }

    [Fact]
    public async Task Suggest_finds_the_highest_free_block_or_says_every_one_is_used()
    {
        await using var page = new PageRig();
        var (_, lan, _) = OwnLan(page);
        var cut = Open(page);

        await PageRig.Button(Section(cut, "own-lan"), "Suggest a block").PressAsync();
        // The highest /28 that's a block at all: one with the network's broadcast address isn't.
        Assert.Contains("No device answers on 10.1.1.224-10.1.1.239. Test it, then turn it on.", page.Snacks);
        Assert.Equal("10.1.1.224/28", cut.Find("#lan-block").GetAttribute("value"));

        // A device in every /28.
        for (var last = 2; last < 255; last += 16) lan.Devices[$"10.1.1.{last}"] = [80];
        await PageRig.Button(Section(cut, "own-lan"), "Suggest a block").PressAsync();
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        Assert.StartsWith("Devices answer in every /28 of ", page.Said[^1].Text);
    }

    [Fact]
    public async Task Own_lan_addresses_say_what_docker_or_the_database_wouldnt_do()
    {
        await using var page = new PageRig();
        var (_, _, api) = OwnLan(page);
        api.Fails = new HttpRequestException("Docker isn't answering");
        var cut = Open(page);
        Assert.Contains("Docker didn't say (Docker isn't answering).", Text(Section(cut, "own-lan")));

        // Docker back, the block can't be saved: said, and the section reads again.
        api.Fails = null;
        var second = Read(page.Show<SettingsPage>());
        Assert.Contains("Suggest a block", Text(second.Find("section#own-lan")));
        await page.TypeAsync(() => second.Find("#lan-block"), "10.1.1.208/28");
        await RefuseWritesAsync(page, "Settings");
        await PageRig.Button(second.Find("section#own-lan"), "Turn on").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        second.WaitForAssertion(() => Assert.Contains("On", Text(second.Find("#own-lan .gb-tag"))), Wait);
    }

    [Fact]
    public async Task A_block_whose_network_went_away_says_own_lan_addresses_are_off()
    {
        await using var page = new PageRig();
        OwnLan(page);
        await page.Rig.Settings.SetAsync(SettingKeys.OwnLanBlock, "10.1.1.224/28");
        var cut = Open(page);

        Assert.Equal("Worth knowing gitberth-lan isn't there any more, so own LAN addresses are off. Turn them on again to use 10.1.1.224/28.",
            Text(cut.Find("#own-lan .gb-banner")));
        Assert.Equal("10.1.1.224/28", cut.Find("#lan-block").GetAttribute("value"));
    }

    // ---- Deploys and the password ----

    [Fact]
    public async Task The_interval_for_new_commits_is_saved_only_from_10_to_3600_seconds()
    {
        await using var page = new PageRig();
        var cut = Open(page);

        await page.ChangeToAsync(() => cut.Find("#watch-interval"), "5");
        await PageRig.Button(Section(cut, "deploys"), "Save").PressAsync();
        Assert.Equal((Severity.Error, "Check for new commits every 10 to 3600 seconds."), page.Said[^1]);
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.WatchIntervalSeconds));

        await page.ChangeToAsync(() => cut.Find("#watch-interval"), "90");
        await PageRig.Button(Section(cut, "deploys"), "Save").PressAsync();
        Assert.Equal("90", await page.Rig.Settings.GetAsync(SettingKeys.WatchIntervalSeconds));
    }

    [Fact]
    public async Task A_new_password_must_match_and_the_current_one_be_right_then_this_browser_signs_in_again()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.AdminPasswordHash, AdminPassword.Hash("the-old-password"));
        var cut = Open(page);
        var change = () => PageRig.Button(cut, "Change password");

        await page.TypeAsync(() => cut.Find("#pw-now"), "the-old-password");
        await page.TypeAsync(() => cut.Find("#pw-new"), "a-new-password");
        await page.TypeAsync(() => cut.Find("#pw-again"), "a-new-passwort");
        await change().PressAsync();
        Assert.Equal((Severity.Error, "The new passwords don't match."), page.Said[^1]);

        await page.TypeAsync(() => cut.Find("#pw-now"), "not-the-password");
        await page.TypeAsync(() => cut.Find("#pw-again"), "a-new-password");
        await change().PressAsync();
        Assert.Equal((Severity.Error, "The current password is wrong."), page.Said[^1]);
        Assert.Equal("a-new-password", cut.Find("#pw-new").GetAttribute("value"));

        await page.TypeAsync(() => cut.Find("#pw-now"), "the-old-password");
        await change().PressAsync();
        Assert.StartsWith("http://localhost/account/renew?renewal=", page.Nav.Uri);
        Assert.True(page.Nav.History.First().Options.ForceLoad);
        Assert.Equal("", cut.Find("#pw-now").GetAttribute("value"));
    }

    [Fact]
    public async Task Back_from_signing_in_again_the_page_says_the_password_changed()
    {
        await using var page = new PageRig();
        page.Nav.NavigateTo("settings?password=changed");
        Open(page);

        Assert.Contains("Password changed. Every other browser is signed out.", page.Snacks);
        Assert.Equal("http://localhost/settings#password", page.Nav.Uri);
        Assert.True(page.Nav.History.First().Options.ReplaceHistoryEntry);
    }

    // ---- helpers ----

    private static string Text(IElement e) => PageRig.Text(e);

    private static IElement Section(IRenderedComponent<SettingsPage> cut, string id) => cut.Find($"section#{id}");

    // Each saved sign-in as its row says it: "ghcr.io: deployer · signed in today".
    private static List<string> Registries(IRenderedComponent<SettingsPage> cut) =>
        cut.FindAll(".gb-regrow").Select(r => $"{Text(r.QuerySelector(".gb-regrow-t")!)}: {Text(r.QuerySelector(".gb-regrow-s")!)}").ToList();

    // Settings, with the sections that have tests of their own as stand-ins, once its reads are done.
    private static IRenderedComponent<SettingsPage> Open(PageRig page)
    {
        page.ComponentFactories.AddStub<GitLabSection>();
        page.ComponentFactories.AddStub<GitHostsSection>();
        page.ComponentFactories.AddStub<NotificationsSection>();
        page.ComponentFactories.AddStub<UptimeSection>();
        page.ComponentFactories.AddStub<HealthAlertsSection>();
        page.ComponentFactories.AddStub<KeepRunningSection>();
        page.ComponentFactories.AddStub<LogsSection>();
        page.ComponentFactories.AddStub<EnginesSection>();
        page.ComponentFactories.AddStub<SharedVariablesSection>();
        page.ComponentFactories.AddStub<DiskSection>();
        page.ComponentFactories.AddStub<DatabaseServersSection>();
        page.ComponentFactories.AddStub<AutoBackupSection>();
        page.ComponentFactories.AddStub<BackupSection>();
        page.ComponentFactories.AddStub<ApiTokensSection>();
        page.ComponentFactories.AddStub<AuditLogSection>();
        page.ComponentFactories.AddStub<GitberthUpdateCard>();
        return Read(page.Show<SettingsPage>());
    }

    // The page once it has read everything: it first shows while git's version is asked, with Docker's engine already
    // there but Docker's networks and own LAN addresses not yet. The wait ends as soon as the render shows it, while the
    // renderer still ends that render: settled, a test's next click or change goes through before the call returns.
    private static IRenderedComponent<SettingsPage> Read(IRenderedComponent<SettingsPage> cut)
    {
        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("Checking…", cut.Find("section#system").TextContent);
            Assert.DoesNotContain("Reading it from Docker…", cut.Find("section#network").TextContent);
            Assert.DoesNotContain("Reading it from Docker…", cut.Find("section#own-lan").TextContent);
        }, Wait);
        PageRig.Settle(cut);
        return cut;
    }

    // A click that asks first (a MudBlazor message box): the question shows, it's answered (found as it's clicked, see
    // PageRig.PressAsync), and the click finishes.
    private static async Task AnswerAsync(PageRig page, IElement button, string question, string answer)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains(question, page.Layer.Markup), Wait);
        await page.PressAsync(() => PageRig.Button(page.Layer, answer));
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.DoesNotContain(question, page.Layer.Markup), Wait);
    }

    // A choice of a segmented control in the section.
    private static IElement Option(IElement section, string option) =>
        section.QuerySelectorAll(".gb-seg-btn").Single(b => b.TextContent.Trim().StartsWith(option, StringComparison.Ordinal));

    private static async Task SqlAsync(PageRig page, string sql)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    // The database refuses every change to the table from now on, as a full disk would; it reads as before.
    private static Task RefuseWritesAsync(PageRig page, string table) => SqlAsync(page,
        string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on =>
            $"CREATE TRIGGER \"refuse_{on}_{table}\" BEFORE {on} ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;")));

    // The table is gone: every read and change of it fails.
    private static Task LoseAsync(PageRig page, string table) => SqlAsync(page, $"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");

    // Domains on, with a Cloudflare token, cloudflared on the host's network running the tunnel from a token Gitberth can
    // read, and Cloudflare answering for Zero Trust (team acme) and its Access applications.
    private static async Task DomainsOnAsync(PageRig page)
    {
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{AccountId}}","t":"{{TunnelId}}","s":"c2VjcmV0"}"""));
        var inspect = page.Rig.Engine.Inspect("cloudflare-tunnel");
        inspect["Args"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        inspect["Config"]!["Cmd"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        page.Http.Answer = Cloudflare;
    }

    private static HttpResponseMessage Cloudflare(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        JsonNode? result = path.EndsWith("/access/organizations", StringComparison.Ordinal) ? new JsonObject { ["auth_domain"] = "acme.cloudflareaccess.com" }
            : path.EndsWith("/access/apps", StringComparison.Ordinal) ? new JsonArray()
            : null;
        return result is null
            ? FakeHttp.Json("""{"success":false,"errors":[{"code":7003,"message":"No route for that URI"}]}""", HttpStatusCode.NotFound)
            : FakeHttp.Json(new JsonObject { ["success"] = true, ["result"] = result }.ToJsonString());
    }

    // Own LAN addresses on CT 101's LAN kept in memory (LanAddressTests' rig): the engine its helpers run on, the LAN, and
    // the Engine API over it, which a test can make fail.
    private static (FakeEngine Engine, LanAddressTests.Lan Lan, Flaky Api) OwnLan(PageRig page)
    {
        var (engine, lan) = LanAddressTests.NewLan(new FakeClock());
        var flaky = new Flaky { InnerHandler = lan };
        var api = new DockerApi("unix:///var/run/docker.sock", flaky);
        var helpers = new HostHelpers(TestEngines.Home(recreate: engine), page.Rig.Options, NullLogger<HostHelpers>.Instance) { InContainer = true, Image = "gitberth:local" };
        page.Services.AddSingleton(new LanAddresses(page.Rig.Settings, page.Scanner, TestEngines.Home(api: api, recreate: engine), helpers,
            new NetworkService(TestEngines.Home(api: api), page.Rig.Db, page.Rig.Options), page.Rig.Db, NullLogger<LanAddresses>.Instance, page.Audit));
        return (engine, lan, flaky);
    }

    /// <summary>The Engine API's way in, failing with <see cref="Fails"/> while it's set.</summary>
    private sealed class Flaky : DelegatingHandler
    {
        public Exception? Fails { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Fails is { } fails ? Task.FromException<HttpResponseMessage>(fails) : base.SendAsync(request, cancellationToken);
    }

    private sealed class BrokenRailpack : IRailpackPlanner
    {
        public Task<RailpackPlanResult> PlanAsync(RailpackPlanRequest request, Action<string>? onLine, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> VersionAsync(CancellationToken ct) => throw new InvalidOperationException("the railpack container wouldn't start.");
    }
}
