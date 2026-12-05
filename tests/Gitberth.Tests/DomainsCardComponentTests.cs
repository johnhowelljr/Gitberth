using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Shared;
using Gitberth.Components.Shared.Network;
using Gitberth.Data;
using Gitberth.Domains;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// An app's Domains card as someone uses it, with Cloudflare kept in memory (<see cref="CloudflareStandIn"/>) and cloudflared
/// on the host's network: domains added (Enter adds too), made main, given a down page message; a domain whose DNS points
/// elsewhere or whose route serves only some paths fixed after asking; an Internal web port published for the tunnel first,
/// a Git app's by a deploy and any other app's through the change dialog; and what the card says when domains are off,
/// when there's no token, and when Gitberth's database, Docker or Cloudflare won't do it.
/// </summary>
public sealed class DomainsCardComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private const string AccountId = "0123456789abcdef0123456789abcdef";
    private const string TunnelId = "11111111-2222-4333-8444-555555555555";

    [Fact]
    public async Task Without_a_record_the_card_says_whether_domains_are_on_whether_theres_a_token_and_what_cant_be_read()
    {
        await using var page = new PageRig();
        var web = new PortMapping { ContainerPort = 80, HostPort = 8080, IsWeb = true };

        var off = Shown(Card(page, null, "sample-index", "sample-index", [web]));
        Assert.Equal("Domains are off Gitberth leaves Cloudflare alone. Turn them on in Settings to give sample-index a domain here.", PageRig.Text(off.Find(".gb-empty")));
        Assert.Empty(off.FindAll("input[aria-label='New domain']"));

        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        var noToken = Shown(Card(page, null, "sample-index", "sample-index", [web]));
        Assert.Contains("No Cloudflare token yet", PageRig.Text(noToken.Find(".gb-banner")));

        await LoseAsync(page, "Settings");
        var unread = Shown(Card(page, null, "sample-index", "sample-index", [web]));
        Assert.StartsWith("The tunnel needs a look ", PageRig.Text(unread.Find(".gb-banner")));
        Assert.Contains("no such table: Settings", PageRig.Text(unread.Find(".gb-banner")));
    }

    [Fact]
    public async Task Domains_are_added_with_enter_made_main_and_given_a_down_page_message()
    {
        await using var page = new PageRig();
        var cloudflare = await DomainsOnAsync(page);
        var changed = 0;
        var cut = Shown(Card(page, page.Rig.OrbId, "gb-orb", "orb", [OrbWeb], running: true, fromRepo: true, changed: () => changed++));
        Assert.Contains("No domains yet", PageRig.Text(cut.Find(".gb-empty")));

        // Typed, then Enter: added, routed, and its record made.
        cut.Find("input[aria-label='New domain']").Input("Shop.Example.com");
        await cut.Find("input[aria-label='New domain']").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Assert.Equal(["shop.example.com"], Hosts(cut)), Wait);
        Assert.Equal(1, changed);
        Assert.Contains(cloudflare.Records, r => (string?)r["name"] == "shop.example.com" && ((string)r["content"]!).StartsWith(TunnelId, StringComparison.Ordinal));
        Assert.Null(cut.Find("input[aria-label='New domain']").GetAttribute("value"));

        // Not a domain: refused, and what was typed stays to correct.
        cut.Find("input[aria-label='New domain']").Input("not a domain");
        await PageRig.Button(cut, "Add domain").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("not a domain", cut.Find("input[aria-label='New domain']").GetAttribute("value"));

        // A name two levels down: Cloudflare's free certificate doesn't cover it, which the row says.
        cut.Find("input[aria-label='New domain']").Input("a.b.example.com");
        await PageRig.Button(cut, "Add domain").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(["shop.example.com", "a.b.example.com"], Hosts(cut)), Wait);
        Assert.Contains("needs Total TLS or an advanced certificate", PageRig.Text(Row(cut, "a.b.example.com")));

        // The shorter name is main until another is chosen.
        Assert.Contains("Main", PageRig.Text(Row(cut, "a.b.example.com")));
        await PageRig.Button(Row(cut, "shop.example.com"), "Make main: shop.example.com").PressAsync();
        Assert.Equal((Severity.Success, "shop.example.com is the main domain now. The app gets it as its address with its next build."), page.Said[^1]);
        cut.WaitForAssertion(() => Assert.Contains("Main", PageRig.Text(Row(cut, "shop.example.com"))), Wait);

        // The down page's message: saved, cleared, and one too long refused.
        cut.Find("#down-message").Input("Back by 9:00 UTC.");
        await PageRig.Button(cut, "Save message").PressAsync();
        Assert.Equal((Severity.Success, "Saved the down page's message."), page.Said[^1]);
        Assert.True(PageRig.Button(cut, "Save message").HasAttribute("disabled"));
        cut.Find("#down-message").Input(new string('x', 300));
        await PageRig.Button(cut, "Save message").PressAsync();
        Assert.Equal((Severity.Error, "Keep the message to 280 characters."), page.Said[^1]);
        cut.Find("#down-message").Input("  ");
        await PageRig.Button(cut, "Save message").PressAsync();
        Assert.Equal((Severity.Success, "The down page has no message of yours now."), page.Said[^1]);

        // Domains turned off meanwhile: making one main says so.
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "false");
        await PageRig.Button(Row(cut, "a.b.example.com"), "Make main: a.b.example.com").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
    }

    [Fact]
    public async Task A_domain_whose_dns_points_elsewhere_or_whose_route_serves_some_paths_is_fixed_after_asking()
    {
        await using var page = new PageRig();
        var cloudflare = await DomainsOnAsync(page);
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "elsewhere.example.com" });
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "paths.example.com", KeepPaths = true });
        cloudflare.Record("A", "elsewhere.example.com", "203.0.113.7");
        cloudflare.Record("CNAME", "paths.example.com", $"{TunnelId}.cfargotunnel.com");
        cloudflare.Ingress = new JsonArray(
            new JsonObject { ["hostname"] = "elsewhere.example.com", ["service"] = "http://localhost:3000" },
            new JsonObject { ["hostname"] = "paths.example.com", ["path"] = "^/api", ["service"] = "http://localhost:3000" },
            new JsonObject { ["service"] = "http_status:404" });
        var cut = Shown(Card(page, page.Rig.OrbId, "gb-orb", "orb", [OrbWeb], running: true, fromRepo: true));
        Assert.Contains("Its DNS points somewhere else (A 203.0.113.7)", PageRig.Text(Row(cut, "elsewhere.example.com")));
        Assert.Contains("Only addresses matching \"^/api\" reach the app", PageRig.Text(Row(cut, "paths.example.com")));

        await AnswerAsync(page, PageRig.Button(Row(cut, "elsewhere.example.com"), "Point it here: elsewhere.example.com"), "Point elsewhere.example.com at your tunnel?", "Cancel");
        Assert.Contains(cloudflare.Records, r => (string?)r["content"] == "203.0.113.7");
        await AnswerAsync(page, PageRig.Button(Row(cut, "elsewhere.example.com"), "Point it here: elsewhere.example.com"), "Whatever it points at now stops getting its visitors.", "Point it here");
        Assert.DoesNotContain(cloudflare.Records, r => (string?)r["content"] == "203.0.113.7");

        await AnswerAsync(page, PageRig.Button(Row(cut, "paths.example.com"), "Serve every path on paths.example.com"), "Serve every path on paths.example.com?", "Cancel");
        await AnswerAsync(page, PageRig.Button(Row(cut, "paths.example.com"), "Serve every path on paths.example.com"), "every page, script, API and admin path", "Serve every path");
        cut.WaitForAssertion(() => Assert.DoesNotContain("Only addresses matching", PageRig.Text(Row(cut, "paths.example.com"))), Wait);
    }

    [Fact]
    public async Task An_internal_web_port_is_published_for_the_tunnel_first_by_a_deploy_of_a_git_app()
    {
        await using var page = new PageRig();
        await DomainsOnAsync(page);
        await InternalWebAsync(page, page.Rig.OrbId);
        var web = new PortMapping { ContainerPort = 80, Access = PortAccess.Internal, IsWeb = true };

        // Docker can't say which host ports are free: the line says "a free host port", and adding says why it can't.
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/containers/json", StringComparison.Ordinal) ? throw new HttpRequestException("Docker isn't answering") : Task.CompletedTask;
        var away = Shown(Card(page, page.Rig.OrbId, "gb-orb", "orb", [web], running: true, fromRepo: true));
        var foot = PageRig.Text(away.Find(".gb-card-foot"));
        Assert.True(foot.Contains("(on a free host port), and orb restarts once.", StringComparison.Ordinal), foot);
        away.Find("input[aria-label='New domain']").Input("shop.example.com");
        await PageRig.Button(away, "Add domain and publish").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("Docker didn't say which host ports are in use", page.Said[^1].Text);

        page.Rig.Engine.BeforeRequest = null;
        var cut = Shown(Card(page, page.Rig.OrbId, "gb-orb", "orb", [web], running: true, fromRepo: true));
        cut.WaitForAssertion(() => Assert.Contains("(127.0.0.1:", PageRig.Text(cut.Find(".gb-card-foot"))), Wait);
        cut.Find("input[aria-label='New domain']").Input("shop.example.com");
        await PageRig.Button(cut, "Add domain and publish").PressAsync();
        Assert.Matches(@"^Added shop\.example\.com\. Port 80 is published as Host only \(127\.0\.0\.1:\d+\)", page.Said[^1].Text);
        var row = await page.Rig.RowAsync(a => a.Id == page.Rig.OrbId);
        Assert.Equal(PortAccess.HostOnly, row!.Ports.Single(p => p.IsWeb).Access);

        // While a deploy runs it waits for it: nothing can be added meanwhile.
        var deploying = Shown(Card(page, page.Rig.KanbanId, "gb-kanban", "Kanban", [web], running: false, fromRepo: true, deploying: true));
        Assert.Contains("Kanban takes it when it starts. The LAN still can't reach it. A deploy is running: add it when it finishes.", PageRig.Text(deploying.Find(".gb-card-foot")));
        Assert.True(deploying.Find("input[aria-label='New domain']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Any_other_apps_web_port_is_published_through_the_change_dialog_before_its_domain_is_added()
    {
        await using var page = new PageRig();
        await DomainsOnAsync(page);
        page.ComponentFactories.Add<ChangeDialog, PublishDialogStandIn>();
        var answer = new PublishAnswer();
        page.Services.AddSingleton(answer);
        var shop = await page.Services.GetRequiredService<AppCatalog>().AdoptAsync("sample-index");
        await InternalWebAsync(page, shop.Id);
        var web = new PortMapping { ContainerPort = 80, Access = PortAccess.Internal, IsWeb = true };
        var cut = Shown(Card(page, shop.Id, "sample-index", "sample-index", [web], running: false));
        Assert.Contains("sample-index is recreated once, after you confirm the change", PageRig.Text(cut.Find(".gb-card-foot")));

        async Task AddAsync(string? press, string host = "shop.example.com")
        {
            cut.Find("input[aria-label='New domain']").Input(host);
            var add = PageRig.Button(cut, "Add domain and publish").PressAsync();
            page.Layer.WaitForAssertion(() => Assert.Contains($"Publish port 80 for {host}?", page.Layer.Markup), Wait);
            await PageRig.Button(page.Layer, press ?? "Cancel").PressAsync();
            await add.WaitAsync(Wait);
        }

        // Cancelled: nothing added.
        await AddAsync(null);
        Assert.Empty(Hosts(cut));
        // Compose's to change, say: no change ran, and it says why.
        answer.Outcome = new SettingsOutcome(false, "Docker Compose manages it.");
        await AddAsync("Recreate it stopped and add the domain");
        Assert.Equal((Severity.Error, "shop.example.com wasn't added: Docker Compose manages it."), page.Said[^1]);
        // The change failed: the domain waits for nothing.
        answer.Outcome = new SettingsOutcome(true, "", Job(new PortChangeResult(PortChangeOutcome.RolledBack, "The new sample-index didn't start.")));
        await AddAsync("Recreate it stopped and add the domain");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("shop.example.com wasn't added: its web port wasn't published.", page.Said[^1].Text);
        // Published, while it's stopped: added, and said that nothing answers yet.
        answer.Outcome = new SettingsOutcome(true, "", Job(new PortChangeResult(PortChangeOutcome.WaitsForStart, "Recreated: sample-index stays stopped")));
        await AddAsync("Recreate it stopped and add the domain");
        Assert.Matches(@"^Added shop\.example\.com\. Port 80 is published as Host only \(127\.0\.0\.1:\d+\)\. sample-index is stopped", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.Equal(["shop.example.com"], Hosts(cut)), Wait);
        // Published while it runs: added, and its route said.
        answer.Outcome = new SettingsOutcome(true, "", Job(new PortChangeResult(PortChangeOutcome.Done, "Recreated sample-index")));
        await AddAsync("Recreate it stopped and add the domain", "web.example.com");
        Assert.StartsWith("Added web.example.com. Port 80 is published as Host only", page.Said[^1].Text);
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
    }

    [Fact]
    public async Task What_the_database_or_cloudflare_wont_do_is_said_on_the_card()
    {
        await using var page = new PageRig();
        var cloudflare = await DomainsOnAsync(page);
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "example.com" });
        cloudflare.Record("CNAME", "example.com", $"{TunnelId}.cfargotunnel.com");
        var cut = Shown(Card(page, page.Rig.OrbId, "gb-orb", "orb", [OrbWeb], running: true, fromRepo: true));

        // The www redirect whose name Kanban has taken meanwhile: refused, and why said.
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.KanbanId, Hostname = "www.example.com" });
        await AnswerAsync(page, cut.Find("button[aria-label='Redirect www.example.com to example.com']"), "Redirect www.example.com to example.com?", "Redirect");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("www.example.com", page.Said[^1].Text);
        Assert.Equal("false", cut.Find("button[aria-label='Redirect www.example.com to example.com']").GetAttribute("aria-checked"));

        // Removing a domain the database won't let go of: said, and it stays.
        await RefuseWritesAsync(page, "Domains");
        await AnswerAsync(page, cut.Find("button[aria-label='Remove example.com']"), "Remove example.com?", "Remove");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("An error occurred while saving", page.Said[^1].Text);
        Assert.Equal(["example.com"], Hosts(cut));

        // The app went meanwhile: its down page can't be switched.
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; DELETE FROM \"Apps\" WHERE \"Id\" = {0};", page.Rig.OrbId);
        await cut.Find(".gb-downset button[role=switch]").PressAsync();
        Assert.Equal((Severity.Error, "This app doesn't exist any more."), page.Said[^1]);
        Assert.Equal("true", cut.Find(".gb-downset button[role=switch]").GetAttribute("aria-checked"));

        // Nor can its domains be read now.
        await LoseAsync(page, "Apps");
        var unread = Shown(Card(page, page.Rig.KanbanId, "gb-kanban", "Kanban", [OrbWeb]));
        Assert.Contains("no such table: Apps", PageRig.Text(unread.Find(".gb-banner")));
    }

    [Fact]
    public async Task A_tunnel_found_only_when_adding_says_the_web_port_needs_publishing_first()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        page.Http.Answer = new CloudflareStandIn(AccountId, TunnelId).Answer;
        Wired(page);
        await InternalWebAsync(page, page.Rig.OrbId);
        var web = new PortMapping { ContainerPort = 80, Access = PortAccess.Internal, IsWeb = true };
        // cloudflared's token can't be read yet: the card knows of no tunnel.
        var cut = Shown(Card(page, page.Rig.OrbId, "gb-orb", "orb", [web], running: true, fromRepo: true));
        Assert.Equal("Add domain", PageRig.Button(cut, "Add domain").TextContent.Trim());

        TunnelFromToken(page);
        cut.Find("input[aria-label='New domain']").Input("shop.example.com");
        await PageRig.Button(cut, "Add domain").PressAsync();
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        Assert.Equal("Add domain and publish", PageRig.Button(cut, "Add domain and publish").TextContent.Trim());
    }

    // ---- helpers ----

    private static readonly PortMapping OrbWeb = new() { ContainerPort = 80, HostPort = 3000, IsWeb = true };

    private static IRenderedComponent<DomainsCard> Card(PageRig page, int? appId, string key, string name, IReadOnlyList<PortMapping> ports, bool running = false,
        bool fromRepo = false, bool deploying = false, Action? changed = null) =>
        page.Show<DomainsCard>(p => p.Add(x => x.AppId, appId).Add(x => x.Key, key).Add(x => x.AppName, name).Add(x => x.Ports, ports).Add(x => x.Running, running)
            .Add(x => x.FromRepo, fromRepo).Add(x => x.Deploying, deploying).Add(x => x.OnChanged, changed ?? (() => { })));

    // The card once it has read the app's domains.
    private static IRenderedComponent<DomainsCard> Shown(IRenderedComponent<DomainsCard> cut)
    {
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-skel")), Wait);
        return cut;
    }

    private static List<string> Hosts(IRenderedComponent<DomainsCard> cut) => cut.FindAll(".gb-drow-host > a").Select(a => a.TextContent).ToList();

    private static IElement Row(IRenderedComponent<DomainsCard> cut, string host) =>
        cut.FindAll(".gb-drow").Single(r => r.QuerySelector(".gb-drow-host > a")!.TextContent == host);

    // Domains on, with a Cloudflare token, cloudflared on the host's network running the tunnel from a token Gitberth can read,
    // Cloudflare in memory, and the domain service as Program.cs builds it (its host-port map, app actions and settings).
    private static async Task<CloudflareStandIn> DomainsOnAsync(PageRig page)
    {
        await page.Rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await page.Rig.Settings.SetSecretAsync(SettingKeys.CloudflareToken, "cf-token");
        TunnelFromToken(page);
        var cloudflare = new CloudflareStandIn(AccountId, TunnelId);
        page.Http.Answer = cloudflare.Answer;
        Wired(page);
        return cloudflare;
    }

    // The domain service and the app service as Program.cs builds them: with the host-port map, app actions and settings.
    private static void Wired(PageRig page)
    {
        page.Services.AddSingleton<DomainService>();
        page.Services.AddSingleton<AppService>();
    }

    private static void TunnelFromToken(PageRig page)
    {
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a":"{{AccountId}}","t":"{{TunnelId}}","s":"c2VjcmV0"}"""));
        var inspect = page.Rig.Engine.Inspect("cloudflare-tunnel");
        inspect["Args"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
        inspect["Config"]!["Cmd"] = new JsonArray("tunnel", "--no-autoupdate", "run", "--token", token);
    }

    // The app's web port is Internal: only containers on its network reach it.
    private static async Task InternalWebAsync(PageRig page, int appId)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        var ports = await db.Ports.Where(p => p.AppId == appId).ToListAsync();
        db.Ports.RemoveRange(ports);
        db.Ports.Add(new PortMapping { AppId = appId, ContainerPort = 80, Access = PortAccess.Internal, IsWeb = true });
        await db.SaveChangesAsync();
    }

    private static PortChangeJob Job(PortChangeResult result) =>
        new(new PortChangePlan { Container = "sample-index", Verdict = RecreateVerdict.Yes }) { Completion = Task.FromResult(result) };

    // A click that asks first (a MudBlazor message box): the question shows, it's answered, and the click finishes.
    private static async Task AnswerAsync(PageRig page, IElement button, string question, string answer)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains(question, PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await PageRig.Button(page.Layer, answer).PressAsync();
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-dialog")), Wait);
    }

    private static async Task SqlAsync(PageRig page, string sql)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private static Task RefuseWritesAsync(PageRig page, string table) => SqlAsync(page,
        string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on =>
            $"CREATE TRIGGER \"refuse_{on}_{table}\" BEFORE {on} ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;")));

    private static Task LoseAsync(PageRig page, string table) => SqlAsync(page, $"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");

    /// <summary>What the stand-in change dialog closes with when its apply button is pressed.</summary>
    public sealed class PublishAnswer
    {
        public SettingsOutcome? Outcome { get; set; }
    }

    /// <summary>
    /// The change dialog as the domains card opens it, for these tests: it shows the card's heading, and closes with the
    /// test's outcome when its apply button is pressed, or cancelled. ChangeDialog itself has tests of its own.
    /// </summary>
    public sealed class PublishDialogStandIn : ComponentBase
    {
        [CascadingParameter] public IMudDialogInstance MudDialog { get; set; } = default!;
        [Parameter] public SettingsPlan? Plan { get; set; }
        [Parameter] public string? Title { get; set; }
        [Parameter] public bool Running { get; set; }
        [Parameter] public string? Heading { get; set; }
        [Parameter] public string? ApplyText { get; set; }
        [Inject] public PublishAnswer Answer { get; set; } = default!;

        protected override void BuildRenderTree(RenderTreeBuilder b)
        {
            b.OpenElement(0, "h2");
            b.AddContent(1, Heading);
            b.CloseElement();
            b.OpenElement(2, "button");
            b.AddAttribute(3, "type", "button");
            b.AddAttribute(4, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => MudDialog.Close(DialogResult.Ok(Answer.Outcome))));
            b.AddContent(5, ApplyText);
            b.CloseElement();
            b.OpenElement(6, "button");
            b.AddAttribute(7, "type", "button");
            b.AddAttribute(8, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => MudDialog.Cancel()));
            b.AddContent(9, "Cancel");
            b.CloseElement();
        }
    }
}
