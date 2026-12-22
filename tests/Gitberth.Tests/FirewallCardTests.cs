using Bunit;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Domains;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// The Network tab's Firewall card (G1), clicked as a person would: a country found by name and picked from the list (or
/// with Enter), its chip taken off again, addresses typed (a bad one said under its field), the rate limit turned on with
/// its numbers, under attack, Save firewall; and why it isn't at Cloudflare while domains are off.
/// </summary>
public sealed class FirewallCardTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static async Task<int> AppWithDomainAsync(PageRig page)
    {
        await using var db = await page.Rig.Db.CreateDbContextAsync();
        var app = await db.Apps.Include(a => a.Domains).FirstAsync(a => a.Id == page.Rig.OrbId);
        app.Domains.Add(new CustomDomain { Hostname = "orb.example.com" });
        await db.SaveChangesAsync();
        return app.Id;
    }

    [Fact]
    public async Task The_card_saves_every_part_and_says_why_it_isnt_at_cloudflare_yet()
    {
        await using var page = new PageRig();
        var id = await AppWithDomainAsync(page);
        var cut = page.Show<FirewallCard>(p => p.Add(c => c.AppId, id));
        cut.WaitForAssertion(() => Assert.Contains("Domains are turned off in Settings", PageRig.Text(cut.Find("#gb-firewall"))), Wait);

        // A country found by its name and picked from the list; another with Enter, then taken off by its chip.
        await page.TypeAsync(() => cut.Find("#fw-country"), "Fran");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-fw-opt[data-country='FR']")), Wait);
        await cut.Find(".gb-fw-opt[data-country='FR']").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Equal("France FR", PageRig.Text(cut.Find(".gb-fw-chip[data-country='FR']"))), Wait);
        Assert.Equal("", cut.Find("#fw-country").GetAttribute("value") ?? "");
        await page.TypeAsync(() => cut.Find("#fw-country"), "germ");
        await cut.Find("#fw-country").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-fw-chip[data-country='DE']")), Wait);
        await cut.Find(".gb-fw-chip[data-country='DE'] button").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-fw-chip[data-country='DE']")), Wait);

        // A bad address is said under its field, and nothing is saved.
        await page.TypeAsync(() => cut.Find("#fw-block"), "198.51.100.7/24\nnot-an-address");
        await PageRig.Button(cut, "Save firewall").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("\"not-an-address\" isn't an address or a range", PageRig.Text(cut.Find("#gb-firewall"))), Wait);
        await using (var db = await page.Rig.Db.CreateDbContextAsync())
            Assert.Null((await db.Apps.FirstAsync(a => a.Id == id)).Firewall);

        await page.TypeAsync(() => cut.Find("#fw-block"), "198.51.100.7/24");
        await page.TypeAsync(() => cut.Find("#fw-allow"), "203.0.113.7");
        Assert.Empty(cut.FindAll("#fw-requests"));
        await cut.FindAll(".gb-seg-btn").Single(b => PageRig.Text(b) == "On").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#fw-requests")), Wait);
        await page.TypeAsync(() => cut.Find("#fw-requests"), "50");
        await page.ChangeToAsync(() => cut.Find("#fw-period"), "60");
        await page.ChangeToAsync(() => cut.Find("#fw-timeout"), "600");
        await cut.Find("button[role='switch'][aria-label='Under attack']").ClickAsync(new());
        await PageRig.Button(cut, "Save firewall").PressAsync();

        cut.WaitForAssertion(() => Assert.Contains((Severity.Warning, "Saved. Some of it isn't at Cloudflare: see the card."), page.Said), Wait);
        Assert.StartsWith("Domains are turned off in Settings", PageRig.Text(cut.Find("#gb-firewall-said")));
        FirewallRules saved;
        await using (var db = await page.Rig.Db.CreateDbContextAsync())
            saved = FirewallRules.FromJson((await db.Apps.FirstAsync(a => a.Id == id)).Firewall);
        Assert.Equal(["FR"], saved.BlockCountries);
        Assert.Equal(["198.51.100.0/24"], saved.BlockAddresses);
        Assert.Equal(["203.0.113.7"], saved.AllowAddresses);
        Assert.Equal(new FirewallRateLimit(50, 60, 600), saved.RateLimit);
        Assert.True(saved.UnderAttack);
        // The card shows what's saved: the range from its first address.
        cut.WaitForAssertion(() => Assert.Equal("198.51.100.0/24", cut.Find("#fw-block").GetAttribute("value")), Wait);
    }
}
