using Bunit;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Protection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// The Network tab's Protection card (D1): the choice (Off, Password, Cloudflare Access) and where it applies, a password
/// saved, then its share links and bypass secret, each made and shown from the card; a preview's card only points at its
/// app's.
/// </summary>
public sealed class ProtectionCardTests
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
    public async Task A_password_is_saved_from_the_card_then_a_share_link_and_the_bypass_secret_are_made_there()
    {
        await using var page = new PageRig();
        var id = await AppWithDomainAsync(page);
        var cut = page.Show<ProtectionCard>(p => p.Add(c => c.AppId, id));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#gb-protection")), Wait);
        // Off to begin with: no password field, Save waits for a change.
        Assert.Empty(cut.FindAll("#protection-password"));
        Assert.True(PageRig.Button(cut, "Save protection").HasAttribute("disabled"));

        await cut.FindAll(".gb-seg-btn").Single(b => PageRig.Text(b) == "Password").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#protection-password")), Wait);
        await cut.FindAll(".gb-seg-btn").Single(b => PageRig.Text(b) == "Production only").ClickAsync(new());
        await page.TypeAsync(() => cut.Find("#protection-password"), "lantern-works-42");
        await PageRig.Button(cut, "Save protection").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains((Severity.Success, "Saved: Gitberth's edge asks visitors for the password."), page.Said), Wait);
        var saved = (await page.Services.GetRequiredService<ProtectionService>().GetAsync(id))!;
        Assert.Equal((ProtectionMode.Password, PasswordScope.Production, true), (saved.Mode, saved.Scope, saved.HasPassword));
        Assert.Equal("New password", PageRig.Text(cut.Find("label[for='protection-password']")));

        // A share link for 7 days: shown to copy, and listed with who made it and that it's never been used.
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#gb-share-links")), Wait);
        await PageRig.Button(cut, "Make a share link").PressAsync();
        cut.WaitForAssertion(() => Assert.StartsWith("https://orb.example.com/?_vercel_share=", PageRig.Text(cut.Find("#gb-share-made-url"))), Wait);
        var row = cut.Find("[data-share]");
        Assert.Contains("orb.example.com", PageRig.Text(row));
        Assert.Contains("Never", PageRig.Text(row));
        await PageRig.Button(cut, "Revoke").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Revoked", PageRig.Text(cut.Find("[data-share]"))), Wait);

        // The bypass secret: made, shown, and made again.
        await PageRig.Button(cut, "Make a secret").PressAsync();
        cut.WaitForAssertion(() => Assert.Matches("^[A-Za-z0-9_-]{32}$", PageRig.Text(cut.Find("#gb-bypass-secret"))), Wait);
        var first = PageRig.Text(cut.Find("#gb-bypass-secret"));
        await PageRig.Button(cut, "Make it again").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEqual(first, PageRig.Text(cut.Find("#gb-bypass-secret"))), Wait);
    }

    [Fact]
    public async Task A_previews_card_points_at_its_apps()
    {
        await using var page = new PageRig();
        var cut = page.Show<ProtectionCard>(p => p.Add(c => c.AppId, page.Rig.OrbId).Add(c => c.IsPreview, true));
        cut.WaitForAssertion(() => Assert.Contains("A preview follows its app's protection", PageRig.Text(cut.Find("#gb-protection"))), Wait);
        Assert.Empty(cut.FindAll(".gb-seg-btn"));
    }
}
