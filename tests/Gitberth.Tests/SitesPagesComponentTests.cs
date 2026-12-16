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
    private static async Task<Gitberth.Sites.SitePut> PutFromOutsideAsync(PageRig page, string fileName, string? name = null, string html = "<h1>hi</h1>")
    {
        var zip = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var entry = archive.CreateEntry("index.html").Open();
            await entry.WriteAsync(System.Text.Encoding.UTF8.GetBytes(html));
        }
        zip.Position = 0;
        var staged = await page.Services.GetRequiredService<Gitberth.Sources.UploadStore>().ReceiveArchiveAsync(fileName, zip, CancellationToken.None);
        return await page.Services.GetRequiredService<Gitberth.Sites.SiteService>().PutAsync(staged, name, mayMakeApp: false);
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
        cut.WaitForAssertion(() => Assert.Equal("*.example.net", cut.Find("#set-sites-domain .gb-sites-domain-value").TextContent), Wait);
        Assert.Contains("A new site is named after the folder: my-site.example.net", cut.Markup);
        Assert.Equal("sites", cut.Find("#set-sites-domain a").GetAttribute("href"));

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
    public async Task After_change_then_cancel_the_drop_zone_takes_uploads_again()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var cut = page.Show<SitesList>();
        cut.WaitForAssertion(() => Assert.Single(page.JSInterop.Invocations, i => i.Identifier == "gitberthUploads.bind"), Wait);

        // Change, then Cancel: the list's drop zone is drawn again (a new element), so it's bound again, or a drop does nothing.
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Change").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains("Change the sites' domain", cut.Markup), Wait);
        await cut.FindAll("#sites-domain button").First(b => b.TextContent.Trim() == "Cancel").ClickAsync(new());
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
        // Each site of files says when it goes; an app's name goes with the app.
        Assert.Equal(4, cut.FindAll(".gb-sites-row--head > span").Count);
        var goes = cut.FindAll(".gb-sites-goes").Select(e => e.TextContent.Trim()).ToList();
        Assert.Contains("With the app", goes);
        Assert.Contains(goes, g => g.StartsWith("in 5 h", StringComparison.Ordinal));
        Assert.Contains("6 hours after it was put up. No visit yet.", cut.Markup);

        // 48 hours at most, and no limit without a visit.
        await page.TypeAsync(() => cut.Find("#gb-sites-ttl-max"), "48");
        await page.TypeAsync(() => cut.Find("#gb-sites-ttl-idle"), "0");
        await PageRig.Button(cut.Find("#gb-sites-ttl"), "Save").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("A site goes 2 days after it's put up, visited or not.", cut.Markup), Wait);
        Assert.Equal("48", await page.Rig.Settings.GetAsync(SettingKeys.SitesLifetime));
        Assert.Equal("0", await page.Rig.Settings.GetAsync(SettingKeys.SitesIdle));
        Assert.Contains(cut.FindAll(".gb-sites-goes"), e => e.TextContent.Trim().StartsWith("in 1 d 23 h", StringComparison.Ordinal));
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
        Assert.StartsWith("in 5 h", cut.Find("#gb-site-goes").TextContent.Trim());
        Assert.Contains("6 hours after it was put up", cut.Find("#gb-site-goes").TextContent);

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
        Assert.StartsWith("in 3 h 5", visited.Find("#gb-site-goes").TextContent.Trim());
        Assert.Contains("6 hours after its last visit", visited.Find("#gb-site-goes").TextContent);

        // No limit: it doesn't go on its own.
        await page.Rig.Settings.SetAsync(SettingKeys.SitesLifetime, "0");
        await page.Rig.Settings.SetAsync(SettingKeys.SitesIdle, "0");
        var kept = page.Show<SitePage>(p => p.Add(x => x.Name, "docs"));
        kept.WaitForAssertion(() => Assert.Contains("Not on its own", kept.Find("#gb-site-goes").TextContent), Wait);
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
}
