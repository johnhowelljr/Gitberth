using Bunit;
using Gitberth.Components.Apps;
using Gitberth.Components.Pages;
using Gitberth.Components.Shared;
using Gitberth.Data;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SitesList = Gitberth.Components.Pages.Sites;

namespace Gitberth.Tests;

/// <summary>
/// The Sites pages as someone meets them: choosing the domain, the list a page at a time, a site's page with its versions
/// and roll back, and an app's site name on its Network tab.
/// </summary>
public sealed class SitesPagesComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static async Task<SiteDefinition> SiteAsync(PageRig page, string name, int versions = 1, int? appId = null)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        var site = new SiteDefinition { Name = name, AppId = appId };
        db.Sites.Add(site);
        await db.SaveChangesAsync();
        for (var i = 1; i <= versions && appId is null; i++)
        {
            var version = new SiteVersion { SiteId = site.Id, Sha = new string((char)('a' + i), 64), FileName = $"{name}-v{i}.zip", Size = 1000 * i, Files = 3, By = "admin" };
            db.SiteVersions.Add(version);
            await db.SaveChangesAsync();
            site.CurrentVersionId = version.Id;
        }
        await db.SaveChangesAsync();
        return site;
    }

    // A site put up as the API puts one (curl, a script): through Gitberth's SiteService, not through the page that's open.
    private static async Task<Gitberth.Sites.SitePut> PutFromOutsideAsync(PageRig page, string fileName, string? name = null, string html = "<h1>hi</h1>",
        string? domain = null, (string Path, string Text)[]? more = null)
    {
        var zip = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in (more ?? []).Prepend(("index.html", html)))
            {
                await using var entry = archive.CreateEntry(path).Open();
                await entry.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
            }
        zip.Position = 0;
        var staged = await page.Services.GetRequiredService<Gitberth.Sources.UploadStore>().ReceiveArchiveAsync(fileName, zip, CancellationToken.None);
        return await page.Services.GetRequiredService<Gitberth.Sites.SiteService>().PutAsync(staged, name, mayMakeApp: false, domain);
    }

    private static async Task TwoDomainsAsync(PageRig page)
    {
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomains, """["example.net","example.org"]""");
    }

    private static List<string> Names(IRenderedComponent<SitesList> cut) =>
        cut.FindAll(".gb-sites-row:not(.gb-sites-row--head) .gb-sites-link").Select(a => a.TextContent.Trim()).ToList();

    private static Task HeadAsync(IRenderedComponent<SitesList> cut, string label) =>
        cut.FindAll(".gb-sites-row--head .gb-sorth").First(b => b.TextContent.Trim() == label).ClickAsync(new());

    [Fact]
    public async Task The_list_sorts_by_its_headings_and_each_row_has_a_trash_that_asks_first()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await PutFromOutsideAsync(page, "b.zip", "bravo", new string('b', 300));
        await PutFromOutsideAsync(page, "a.zip", "alpha", "a");
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Equal(["alpha", "bravo"], Names(cut)), Wait);
        Assert.Equal(["Site", "Serves", "Expires", "Changed"], cut.FindAll(".gb-sites-row--head .gb-sorth").Select(b => b.TextContent.Trim()));
        Assert.DoesNotContain("Goes", cut.Find(".gb-sites-row--head").TextContent);

        // By name, then the other way, then by size, biggest first.
        await HeadAsync(cut, "Site");
        cut.WaitForAssertion(() => Assert.Equal("ascending", cut.FindAll(".gb-sites-row--head [role=columnheader]")[0].GetAttribute("aria-sort")), Wait);
        Assert.Equal(["alpha", "bravo"], Names(cut));
        await HeadAsync(cut, "Site");
        cut.WaitForAssertion(() => Assert.Equal(["bravo", "alpha"], Names(cut)), Wait);
        await HeadAsync(cut, "Serves");
        cut.WaitForAssertion(() => Assert.Equal("descending", cut.FindAll(".gb-sites-row--head [role=columnheader]")[1].GetAttribute("aria-sort")), Wait);
        Assert.Equal(["bravo", "alpha"], Names(cut));
        await HeadAsync(cut, "Expires");
        cut.WaitForAssertion(() => Assert.Equal(["bravo", "alpha"], Names(cut)), Wait);

        // The trash asks first: Cancel keeps the site, Delete deletes it.
        var asked = cut.Find(".gb-sites-row[data-site=alpha] .gb-sites-del button").ClickAsync(new());
        page.Layer.WaitForAssertion(() => Assert.Contains("Delete alpha?", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        Assert.Contains("every version Gitberth kept of it goes", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await PageRig.Button(page.Layer, "Cancel").PressAsync();
        await asked.WaitAsync(Wait);
        Assert.Equal(2, Names(cut).Count);
        asked = cut.Find(".gb-sites-row[data-site=alpha] .gb-sites-del button").ClickAsync(new());
        page.Layer.WaitForAssertion(() => Assert.Contains("Delete alpha?", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await PageRig.Button(page.Layer, "Delete").PressAsync();
        await asked.WaitAsync(Wait);
        cut.WaitForAssertion(() => Assert.Equal(["bravo"], Names(cut)), Wait);
        Assert.Null(await page.Services.GetRequiredService<Gitberth.Sites.SiteService>().GetAsync("alpha"));
    }

    [Fact]
    public async Task With_two_domains_the_page_shows_both_and_new_sites_go_under_the_one_chosen()
    {
        await using var page = new PageRig();
        await TwoDomainsAsync(page);
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Equal(["*.example.net", "*.example.org"], cut.FindAll(".gb-sites-domain-value").Select(e => e.TextContent)), Wait);
        Assert.Contains("Default", cut.FindAll(".gb-sites-domain-one")[0].TextContent);
        Assert.DoesNotContain("Default", cut.FindAll(".gb-sites-domain-one")[1].TextContent);
        Assert.Equal("settings#sites", cut.FindAll("a").First(a => a.TextContent.Trim() == "Domains").GetAttribute("href"));
        // The domain shown is the one the upload goes under, the default to begin with.
        cut.WaitForAssertion(() => Assert.EndsWith("&domain=example.net", (string)page.JSInterop.Invocations.Last(i => i.Identifier == "gitberthUploads.bind").Arguments[3]!), Wait);

        cut.Find("#gb-sites-under").Change("example.org");
        cut.WaitForAssertion(() => Assert.EndsWith("&domain=example.org", (string)page.JSInterop.Invocations.Last(i => i.Identifier == "gitberthUploads.bind").Arguments[3]!), Wait);
        Assert.Contains("A new site is named after the folder: my-site.example.org", cut.Markup);
    }

    [Fact]
    public async Task A_sites_page_browses_its_files_and_moves_it_under_another_domain()
    {
        await using var page = new PageRig();
        await TwoDomainsAsync(page);
        await PutFromOutsideAsync(page, "docs.zip", "docs", "<h1>docs</h1>", more: [("css/site.css", "body { color: red }"), ("css/img/logo.png", "\u0089PNG\0")]);
        var cut = page.Show<SitePage>(p => p.Add(x => x.Name, "docs"));
        List<string> Listed() => cut.FindAll("#gb-site-browse .gb-files-row:not(.gb-files-head) .gb-linkbtn").Select(b => b.TextContent.Trim()).ToList();
        cut.WaitForAssertion(() => Assert.Equal(["css/", "index.html"], Listed()), Wait);

        // Into css, a look at site.css, and back up by the path.
        await cut.FindAll("#gb-site-browse .gb-linkbtn").First(b => b.TextContent.Trim() == "css/").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Equal(["img/", "site.css"], Listed()), Wait);
        await cut.FindAll("#gb-site-browse .gb-linkbtn").First(b => b.TextContent.Trim() == "site.css").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains("body { color: red }", cut.Find("#gb-site-view").TextContent), Wait);
        Assert.Equal("https://docs.example.net/css/site.css", cut.Find("#gb-site-browse .gb-files-row[data-path='css/site.css'] a").GetAttribute("href"));
        await cut.FindAll("#gb-site-browse .gb-crumb")[0].ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Equal(["css/", "index.html"], Listed()), Wait);

        // Under example.org: the name stays, the address moves.
        cut.Find("#site-domain").Change("example.org");
        await PageRig.Button(cut.Find("#gb-site-move"), "Move").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("https://docs.example.org", cut.Find(".gb-sites-headaddr").TextContent), Wait);
        Assert.Equal("https://docs.example.org", (await page.Services.GetRequiredService<Gitberth.Sites.SiteService>().GetAsync("docs"))!.Summary.Address);
    }

    [Fact]
    public async Task Settings_lists_the_domains_makes_one_the_default_and_takes_one_off()
    {
        await using var page = new PageRig();
        await TwoDomainsAsync(page);
        await PutFromOutsideAsync(page, "a.zip", "alpha");
        var sites = page.Services.GetRequiredService<Gitberth.Sites.SiteService>();
        var cut = page.Show<SitesSection>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("#set-sites-domains .gb-sites-dom").Count), Wait);
        Assert.Contains("Default", cut.Find(".gb-sites-dom[data-domain='example.net']").TextContent);
        Assert.Contains("1 site", cut.Find(".gb-sites-dom[data-domain='example.net']").TextContent);
        Assert.Contains("0 sites", cut.Find(".gb-sites-dom[data-domain='example.org']").TextContent);

        // example.org the default: the sites stay where they are.
        await PageRig.Button(cut.Find(".gb-sites-dom[data-domain='example.org']"), "Make default").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Default", cut.Find(".gb-sites-dom[data-domain='example.org']").TextContent), Wait);
        Assert.Equal(["example.org", "example.net"], await sites.DomainsAsync());
        Assert.Equal("https://alpha.example.net", (await sites.GetAsync("alpha"))!.Summary.Address);

        // example.net taken off: asked first, with where its site goes.
        var asked = PageRig.Button(cut.Find(".gb-sites-dom[data-domain='example.net']"), "Remove").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Its 1 site goes under example.org", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await PageRig.Button(page.Layer, "Remove").PressAsync();
        await asked.WaitAsync(Wait);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("#set-sites-domains .gb-sites-dom")), Wait);
        Assert.Equal("https://alpha.example.org", (await sites.GetAsync("alpha"))!.Summary.Address);
    }

    [Fact]
    public async Task An_apps_site_name_can_go_under_another_of_the_domains()
    {
        await using var page = new PageRig();
        await TwoDomainsAsync(page);
        var cut = page.Show<SiteNameCard>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.AppName, "Orb Shop").Add(x => x.HasWebPort, true));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#app-site-domain")), Wait);
        await page.TypeAsync(() => cut.Find("#app-site-name"), "shop");
        cut.Find("#app-site-domain").Change("example.org");
        await PageRig.Button(cut.Find("#gb-sitename"), "Give it this name").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("https://shop.example.org", cut.Markup), Wait);
    }

    [Fact]
    public async Task A_site_put_up_or_deleted_elsewhere_shows_in_the_open_list_by_itself()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Equal("*.example.net", cut.Find(".gb-sites-domain-value").TextContent), Wait);
        Assert.Empty(cut.FindAll(".gb-sites-row:not(.gb-sites-row--head)"));

        // Put up with curl, as the owner did: the open page shows it without a reload.
        await PutFromOutsideAsync(page, "launch.zip");
        cut.WaitForAssertion(() => Assert.Contains("https://launch.example.net", cut.Markup), Wait);
        Assert.Single(cut.FindAll(".gb-sites-row:not(.gb-sites-row--head)"));

        // Deleted elsewhere (another browser, the API, its time to live): it leaves the list too.
        Assert.Null(await page.Services.GetRequiredService<Gitberth.Sites.SiteService>().DeleteAsync("launch"));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-sites-row:not(.gb-sites-row--head)")), Wait);
    }

    [Fact]
    public async Task Settings_sites_section_sets_names_and_hours_and_follows_changes_made_elsewhere()
    {
        await using var page = new PageRig();
        // No domain yet: asked for, and why it can't be used is said.
        var bare = page.Show<SitesSection>();
        bare.WaitForAssertion(() => Assert.NotNull(bare.Find("#set-sites-domain-input")), Wait);
        await page.TypeAsync(() => bare.Find("#set-sites-domain-input"), "example.net");
        await PageRig.Button(bare.Find("#set-sites-domain"), "Save").PressAsync();
        bare.WaitForAssertion(() => Assert.Contains("Sites need Gitberth's domains", bare.Markup), Wait);
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.SitesDomain));

        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var cut = page.Show<SitesSection>();
        cut.WaitForAssertion(() => Assert.Equal("*.example.net", cut.Find("#set-sites-domains .gb-sites-domain-value").TextContent), Wait);
        Assert.Contains("A new site is named after the folder: my-site.example.net", cut.Markup);
        Assert.Contains(cut.FindAll("a"), a => a.GetAttribute("href") == "sites");
        Assert.Contains("Add a domain", cut.Markup);

        // Random names, clicked here.
        await cut.FindAll("#set-sites-names .gb-seg-btn")[1].ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains("A new site is at 4 random hex digits: 3fa9.example.net", cut.Markup), Wait);
        Assert.Equal("random", await page.Rig.Settings.GetAsync(SettingKeys.SitesNames));

        // Hours, saved here.
        await page.TypeAsync(() => cut.Find("#set-sites-ttl-max"), "48");
        await page.TypeAsync(() => cut.Find("#set-sites-ttl-idle"), "0");
        await PageRig.Button(cut.Find("#set-sites-ttl"), "Save").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("A site goes 2 days after it's put up, visited or not.", cut.Markup), Wait);
        Assert.Equal("48", await page.Rig.Settings.GetAsync(SettingKeys.SitesLifetime));
        Assert.Equal("0", await page.Rig.Settings.GetAsync(SettingKeys.SitesIdle));

        // Changed elsewhere (the Sites page, another browser): shown here without a reload.
        var sites = page.Services.GetRequiredService<Gitberth.Sites.SiteService>();
        await sites.SetRandomNamesAsync(false);
        cut.WaitForAssertion(() => Assert.Contains("A new site is named after the folder: my-site.example.net", cut.Markup), Wait);
        Assert.Null(await sites.SetLifetimeAsync(12, 3));
        cut.WaitForAssertion(() => Assert.Equal("12", cut.Find("#set-sites-ttl-max").GetAttribute("value")), Wait);
        Assert.Equal("3", cut.Find("#set-sites-ttl-idle").GetAttribute("value"));

        // Hours being typed stay as typed when they change elsewhere meanwhile.
        await page.TypeAsync(() => cut.Find("#set-sites-ttl-max"), "30");
        Assert.Null(await sites.SetLifetimeAsync(12, 4));
        cut.WaitForAssertion(() => Assert.Contains("once it's had no visit for 4 hours.", cut.Markup), Wait);
        Assert.Equal("30", cut.Find("#set-sites-ttl-max").GetAttribute("value"));
    }

    [Fact]
    public async Task When_the_sites_get_their_domain_back_the_drop_zone_takes_uploads_again()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Single(page.JSInterop.Invocations, i => i.Identifier == "gitberthUploads.bind"), Wait);

        // Taken off its domain elsewhere (Settings › Sites): the zone goes, and the page asks for a domain.
        var sites = page.Services.GetRequiredService<Gitberth.Sites.SiteService>();
        Assert.Null(await sites.RemoveDomainAsync("example.net"));
        cut.WaitForAssertion(() => Assert.Contains("Choose the sites' domain", cut.Markup), Wait);
        Assert.Empty(cut.FindAll("#gb-sites-zone"));

        // A domain again: the zone is drawn anew (a new element), so it's bound again, or a drop on it would do nothing.
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await sites.SetRandomNamesAsync(true);
        cut.WaitForAssertion(() => Assert.Equal(2, page.JSInterop.Invocations.Count(i => i.Identifier == "gitberthUploads.bind")), Wait);
        Assert.NotEmpty(cut.FindAll("#gb-sites-zone"));
    }

    [Fact]
    public async Task A_sites_page_shows_a_version_put_up_elsewhere_by_itself()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await PutFromOutsideAsync(page, "docs.zip", "docs");
        var cut = page.Show<SitePage>(p => p.Add(x => x.Name, "docs"));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".gb-sites-vrow")), Wait);

        await PutFromOutsideAsync(page, "docs-v2.zip", "docs", "<h1>v2</h1>");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".gb-sites-vrow").Count), Wait);
        Assert.Contains("docs-v2.zip", cut.Find(".gb-sites-vrow--current").TextContent);
    }

    [Fact]
    public async Task Without_a_domain_the_page_asks_for_one_and_says_why_it_cant_be_used()
    {
        await using var page = new PageRig();
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Contains("Choose the sites' domain", cut.Markup), Wait);
        Assert.Contains("disabled", cut.Find("#sites-domain .gb-btn--primary").OuterHtml);
        cut.Find("#sites-domain-input").Input("example.net");
        Assert.Contains("example.net", cut.Find(".gb-sites-setup-head code").TextContent);
        await cut.Find("#sites-domain .gb-btn--primary").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains("Sites need Gitberth's domains", cut.Markup), Wait);
    }

    [Fact]
    public async Task With_a_domain_the_page_lists_the_sites_and_says_the_route_isnt_there()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await SiteAsync(page, "docs", versions: 2);
        await SiteAsync(page, "orb", appId: page.Rig.OrbId);
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".gb-sites-row:not(.gb-sites-row--head)").Count), Wait);
        Assert.Equal("*.example.net", cut.Find(".gb-sites-domain-value").TextContent);
        Assert.Contains("1 site of files · 1 app", cut.Markup);
        Assert.Contains("https://docs.example.net", cut.Markup);
        Assert.Contains("The app", cut.Markup);
        Assert.Contains("3 files", cut.Markup);
        cut.WaitForAssertion(() => Assert.Contains("The sites aren't reachable yet", cut.Markup), Wait);
        Assert.Contains("Domains are turned off", cut.Markup);
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberthUploads.bind" && (string)i.Arguments[0]! == "gb-sites-zone");

        // Search narrows the list.
        cut.Find("#gb-sites-search").Input("doc");
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".gb-sites-row:not(.gb-sites-row--head)")), Wait);
        cut.Find("#gb-sites-search").Input("nothing-like-it");
        cut.WaitForAssertion(() => Assert.Contains("No site's name has", cut.Markup), Wait);
    }

    [Fact]
    public async Task New_sites_names_switch_between_after_the_folder_and_random()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Contains("A new site is named after the folder: my-site.example.net", cut.Markup), Wait);
        Assert.Contains("It's named after the folder", cut.Find(".gb-dropzone-s").TextContent);
        Assert.Equal(["After the folder", "Random"], cut.FindAll("#gb-sites-names .gb-seg-btn").Select(b => b.TextContent.Trim()).ToList());

        await cut.FindAll("#gb-sites-names .gb-seg-btn")[1].ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains("A new site is at 4 random hex digits: 3fa9.example.net", cut.Markup), Wait);
        Assert.Equal("true", cut.FindAll("#gb-sites-names .gb-seg-btn")[1].GetAttribute("aria-checked"));
        Assert.Contains("It gets a random name, like 3fa9", cut.Find(".gb-dropzone-s").TextContent);
        Assert.Contains("<code>3fa9.example.net</code>", cut.Markup);
        Assert.Equal("random", await page.Rig.Settings.GetAsync(SettingKeys.SitesNames));

        await cut.FindAll("#gb-sites-names .gb-seg-btn")[0].ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains("A new site is named after the folder: my-site.example.net", cut.Markup), Wait);
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.SitesNames));
    }

    [Fact]
    public async Task The_time_to_live_says_when_each_site_goes_saves_new_hours_and_asks_before_a_site_goes()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await SiteAsync(page, "docs");
        await SiteAsync(page, "orb", appId: page.Rig.OrbId);
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Contains("A site goes 24 hours after it's put up, or once it's had no visit for 6 hours. 0 is no limit.", cut.Markup), Wait);
        Assert.Equal("24", cut.Find("#gb-sites-ttl-max").GetAttribute("value"));
        Assert.Equal("6", cut.Find("#gb-sites-ttl-idle").GetAttribute("value"));
        Assert.True(PageRig.Button(cut.Find("#gb-sites-ttl"), "Save").HasAttribute("disabled"));
        // Each site of files says when it expires; an app's name never does. Site, Serves, Expires, Changed and the trash.
        Assert.Equal(5, cut.FindAll(".gb-sites-row--head > span").Count);
        var goes = cut.FindAll(".gb-sites-expires").Select(e => e.TextContent.Trim()).ToList();
        Assert.Contains("Never", goes);
        Assert.Contains(goes, g => g.StartsWith("in 5 h", StringComparison.Ordinal));
        Assert.Contains("6 hours after it was put up. No visit yet.", cut.Markup);

        // 48 hours at most, and no limit without a visit.
        await page.TypeAsync(() => cut.Find("#gb-sites-ttl-max"), "48");
        await page.TypeAsync(() => cut.Find("#gb-sites-ttl-idle"), "0");
        await PageRig.Button(cut.Find("#gb-sites-ttl"), "Save").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("A site goes 2 days after it's put up, visited or not.", cut.Markup), Wait);
        Assert.Equal("48", await page.Rig.Settings.GetAsync(SettingKeys.SitesLifetime));
        Assert.Equal("0", await page.Rig.Settings.GetAsync(SettingKeys.SitesIdle));
        Assert.Contains(cut.FindAll(".gb-sites-expires"), e => e.TextContent.Trim().StartsWith("in 1 d 23 h", StringComparison.Ordinal));
        Assert.Contains(page.Snacks, s => s.StartsWith("Saved. A site goes 2 days after it's put up", StringComparison.Ordinal));

        // Not whole hours: said, and nothing saved.
        await page.TypeAsync(() => cut.Find("#gb-sites-ttl-max"), "1.5");
        await PageRig.Button(cut.Find("#gb-sites-ttl"), "Save").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal("Whole hours, from 0 (no limit) to 8,760.", cut.Find(".gb-sites-ttl-error").TextContent), Wait);
        Assert.Equal("48", await page.Rig.Settings.GetAsync(SettingKeys.SitesLifetime));

        // A time to live docs is past (it was put up 3 hours ago): asked first, and Cancel keeps it as it was.
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            var row = await db.Sites.SingleAsync(s => s.Name == "docs");
            row.CreatedAt = row.UpdatedAt = DateTime.UtcNow.AddHours(-3);
            await db.SaveChangesAsync();
        }
        await page.TypeAsync(() => cut.Find("#gb-sites-ttl-max"), "2");
        var save = PageRig.Button(cut.Find("#gb-sites-ttl"), "Save").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("A site is past this time to live", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        Assert.Contains("So one site goes within a minute, with every version Gitberth kept of it.", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await PageRig.Button(page.Layer, "Cancel").PressAsync();
        await save.WaitAsync(Wait);
        Assert.Equal("48", await page.Rig.Settings.GetAsync(SettingKeys.SitesLifetime));
        Assert.Equal(2, cut.FindAll(".gb-sites-row:not(.gb-sites-row--head)").Count);

        // Saved all the same: docs goes at once.
        save = PageRig.Button(cut.Find("#gb-sites-ttl"), "Save").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("A site is past this time to live", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await PageRig.Button(page.Layer, "Save").PressAsync();
        await save.WaitAsync(Wait);
        Assert.Equal("2", await page.Rig.Settings.GetAsync(SettingKeys.SitesLifetime));
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".gb-sites-row:not(.gb-sites-row--head)")), Wait);
        Assert.DoesNotContain("https://docs.example.net", cut.Markup);
    }

    [Fact]
    public async Task A_sites_page_says_its_last_visit_and_when_it_goes()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var site = await SiteAsync(page, "docs");
        var cut = page.Show<SitePage>(p => p.Add(x => x.Name, "docs"));
        cut.WaitForAssertion(() => Assert.Contains("None yet", cut.Find("#gb-site-visited").TextContent), Wait);
        Assert.StartsWith("in 5 h", cut.Find("#gb-site-expires").TextContent.Trim());
        Assert.Contains("6 hours after it was put up", cut.Find("#gb-site-expires").TextContent);

        // Put up 10 hours ago, visited 2 hours ago: it goes 6 hours after that visit.
        await using (var db = page.Rig.Db.CreateDbContext())
        {
            var row = await db.Sites.SingleAsync(s => s.Id == site.Id);
            row.CreatedAt = row.UpdatedAt = DateTime.UtcNow.AddHours(-10);
            row.VisitedAt = DateTime.UtcNow.AddHours(-2);
            await db.SaveChangesAsync();
        }
        var visited = page.Show<SitePage>(p => p.Add(x => x.Name, "docs"));
        visited.WaitForAssertion(() => Assert.Equal("2 h ago", visited.Find("#gb-site-visited").TextContent.Trim()), Wait);
        Assert.StartsWith("in 3 h 5", visited.Find("#gb-site-expires").TextContent.Trim());
        Assert.Contains("6 hours after its last visit", visited.Find("#gb-site-expires").TextContent);

        // No limit: it doesn't go on its own.
        await page.Rig.Settings.SetAsync(SettingKeys.SitesLifetime, "0");
        await page.Rig.Settings.SetAsync(SettingKeys.SitesIdle, "0");
        var kept = page.Show<SitePage>(p => p.Add(x => x.Name, "docs"));
        kept.WaitForAssertion(() => Assert.Contains("Never: the sites' time to live has no limit", kept.Find("#gb-site-expires").TextContent), Wait);
    }

    [Fact]
    public async Task With_random_names_an_apps_site_name_is_a_random_one_to_begin_with()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await page.Rig.Settings.SetAsync(SettingKeys.SitesNames, "random");
        var cut = page.Show<SiteNameCard>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.AppName, "Orb Shop").Add(x => x.HasWebPort, true));
        cut.WaitForAssertion(() => Assert.Matches("^[0-9a-f]{4}$", cut.Find("#app-site-name").GetAttribute("value")), Wait);
    }

    [Fact]
    public async Task A_sites_page_shows_its_versions_and_rolls_back_to_one()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var site = await SiteAsync(page, "docs", versions: 3);
        // Its kept tars, for the roll back.
        foreach (var c in new[] { 'b', 'c', 'd' })
        {
            var dir = Path.Combine(page.Rig.Options.DataDir, "sites", site.Id.ToString());
            Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(Path.Combine(dir, new string(c, 64) + ".tar"), new byte[1024]);
        }
        var cut = page.Show<SitePage>(p => p.Add(x => x.Name, "docs"));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll(".gb-sites-vrow").Count), Wait);
        Assert.Contains("https://docs.example.net", cut.Markup);
        Assert.Single(cut.FindAll(".gb-sites-vrow--current"));
        Assert.Equal(2, cut.FindAll(".gb-sites-vrow button").Count);
        await cut.FindAll(".gb-sites-vrow button")[1].ClickAsync(new());
        await using var db = page.Rig.Db.CreateDbContext();
        var current = await db.Sites.AsNoTracking().Where(s => s.Id == site.Id).Select(s => s.CurrentVersionId).SingleAsync();
        Assert.Equal("docs-v1.zip", (await db.SiteVersions.AsNoTracking().SingleAsync(v => v.Id == current)).FileName);
    }

    [Fact]
    public async Task A_site_that_isnt_there_says_so()
    {
        await using var page = new PageRig();
        var cut = page.Show<SitePage>(p => p.Add(x => x.Name, "nope"));
        cut.WaitForAssertion(() => Assert.Contains("There's no site called nope", cut.Markup), Wait);
    }

    [Fact]
    public async Task An_apps_network_tab_gives_it_a_site_name()
    {
        await using var page = new PageRig();
        var none = page.Show<SiteNameCard>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.AppName, "orb").Add(x => x.HasWebPort, true));
        Assert.DoesNotContain("Site name", none.Markup);

        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var cut = page.Show<SiteNameCard>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.AppName, "Orb Shop").Add(x => x.HasWebPort, true));
        cut.WaitForAssertion(() => Assert.Equal("orb-shop", cut.Find("#app-site-name").GetAttribute("value")), Wait);
        await cut.Find(".gb-btn--primary").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains("https://orb-shop.example.net", cut.Markup), Wait);
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.Equal("orb-shop", (await db.Sites.AsNoTracking().SingleAsync(s => s.AppId == page.Rig.OrbId)).Name);
    }

    // The security review of 2026-12-21: each row's trash deleted the site whoever pressed it, a Viewer too, and a Developer
    // changed the sites' time to live and new sites' names, which Settings › Sites keeps for Owners and Admins.
    [Fact]
    public async Task A_viewer_gets_no_trash_and_a_developer_doesnt_change_the_sites_settings()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await PutFromOutsideAsync(page, "a.zip", "alpha", "a");
        var viewer = page.Show<SitesList>(p => p.AddCascadingValue(new Gitberth.Security.Who(5, "vic", UserRole.Viewer)));
        viewer.WaitForAssertion(() => Assert.Equal(["alpha"], Names(viewer)), Wait);
        Assert.Empty(viewer.FindAll(".gb-sites-row[data-site=alpha] .gb-sites-del button"));

        var developer = page.Show<SitesList>(p => p.AddCascadingValue(new Gitberth.Security.Who(6, "dev", UserRole.Developer)));
        developer.WaitForAssertion(() => Assert.Equal(["alpha"], Names(developer)), Wait);
        Assert.Single(developer.FindAll(".gb-sites-row[data-site=alpha] .gb-sites-del button"));
        Assert.Equal("true", developer.Find("#gb-sites-ttl .gb-btn").GetAttribute("data-no-rights"));
        Assert.NotEmpty(developer.FindAll("#gb-sites-names button"));
        Assert.All(developer.FindAll("#gb-sites-names button"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.All(developer.FindAll("#gb-sites-ttl input"), i => Assert.True(i.HasAttribute("disabled")));
    }
}
