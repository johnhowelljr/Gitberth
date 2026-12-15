using Bunit;
using Gitberth.Components.Apps;
using Gitberth.Components.Pages;
using Gitberth.Data;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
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
