using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Gitberth.Components.Shared;
using Gitberth.Guests;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>Settings › Guest passes as someone uses it: a pass made and shown once, listed and revoked; and nothing of it for a guest.</summary>
public sealed class GuestPassesSectionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Without_the_sites_domain_it_says_what_a_pass_needs()
    {
        await using var page = new PageRig();
        var cut = page.Show<GuestPassesSection>();
        cut.WaitForAssertion(() => Assert.Contains("Guest passes need the sites' domain", cut.Find("#guests-no-domain").TextContent), Wait);
        Assert.Empty(cut.FindAll("#guests-new"));
    }

    [Fact]
    public async Task A_pass_is_made_shown_once_listed_and_revoked()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var cut = page.Show<GuestPassesSection>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#guests-new")), Wait);

        // One-time, open 30 minutes.
        await cut.FindAll("#guests-new .gb-seg-btn").First(b => b.TextContent.Trim() == "One-time").ClickAsync(new());
        await cut.FindAll("#guests-new .gb-seg-btn").First(b => b.TextContent.Trim() == "30 minutes").ClickAsync(new());
        await PageRig.Button(cut.Find("#guests"), "Create guest pass").PressAsync();
        cut.WaitForAssertion(() => Assert.Matches("^[0-9a-f]{256}$", cut.Find("#guests-made-key").TextContent.Trim()), Wait);
        var address = cut.Find("#guests-made-address").TextContent.Trim();
        Assert.Matches("^https://[0-9a-f]{8}\\.example\\.net$", address);
        Assert.Contains("Copy both now: the key isn't shown again.", cut.Markup);
        var pass = Assert.Single(await page.Services.GetRequiredService<GuestPasses>().ListAsync());
        Assert.True(pass.OneTime);
        Assert.Equal(pass.Address, address);
        var row = cut.Find($".gb-guest-row[data-guest='{pass.Label}']");
        Assert.Contains("Waiting", row.TextContent);
        Assert.Contains("one-time", row.TextContent);

        // Done: the key is gone from the page for good.
        await PageRig.Button(cut.Find("#guests-made"), "Done").PressAsync();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#guests-made")), Wait);
        Assert.DoesNotContain(pass.KeyEnd + "</code>", cut.Markup);

        // Revoked: it ends.
        await PageRig.Button(cut.Find($".gb-guest-row[data-guest='{pass.Label}']"), "Revoke").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Ended: revoked", cut.Find($".gb-guest-row[data-guest='{pass.Label}']").TextContent), Wait);
        Assert.Empty(cut.Find($".gb-guest-row[data-guest='{pass.Label}']").GetElementsByTagName("button"));
    }

    [Fact]
    public async Task A_guest_is_booted_the_moment_the_pass_is_revoked()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var auth = page.AddAuthorization();
        var passes = page.Services.GetRequiredService<GuestPasses>();
        var made = (await passes.CreateAsync(oneTime: false, GuestOpenFor.Hour, "admin")).Made!;
        var other = (await passes.CreateAsync(oneTime: false, GuestOpenFor.Hour, "admin")).Made!;
        auth.SetAuthorized($"guest {made.Pass.Label}");
        auth.SetClaims(new Claim(GuestPasses.Claim, made.Pass.Id.ToString()), new Claim(GuestPasses.LabelClaim, made.Pass.Label));
        // The page goes back to its address at once; what would end its connection waits past this test.
        var was = Gitberth.Components.Layout.GuestWatch.EndAfter;
        Gitberth.Components.Layout.GuestWatch.EndAfter = TimeSpan.FromMinutes(5);
        try
        {
            var cut = page.Show<Gitberth.Components.Layout.GuestWatch>();
            // Another pass ending isn't this guest's.
            Assert.Null(await passes.RevokeAsync(other.Pass.Id));
            Assert.DoesNotContain(page.Nav.History, h => h.Options.ForceLoad);
            Assert.Null(await passes.RevokeAsync(made.Pass.Id));
            cut.WaitForAssertion(() => Assert.Contains(page.Nav.History, h => h.Options.ForceLoad && h.Uri == "/"), Wait);
        }
        finally
        {
            Gitberth.Components.Layout.GuestWatch.EndAfter = was;
        }
    }

    [Fact]
    public async Task Signed_in_with_a_guest_pass_no_pass_or_token_is_made_there()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        var auth = page.AddAuthorization();
        auth.SetAuthorized("guest 3fa94c21");
        auth.SetClaims(new Claim(GuestPasses.Claim, "1"), new Claim(GuestPasses.LabelClaim, "3fa94c21"));
        var guests = page.Show<GuestPassesSection>();
        guests.WaitForAssertion(() => Assert.Contains("guest passes are made and revoked from Gitberth's own address only", guests.Find("#guests-as-guest").TextContent), Wait);
        Assert.Empty(guests.FindAll("#guests-new"));
        Assert.DoesNotContain("Create guest pass", guests.Markup);
        var tokens = page.Show<ApiTokensSection>();
        tokens.WaitForAssertion(() => Assert.Contains("tokens are made from Gitberth's own address only", tokens.Find("#agents-as-guest").TextContent), Wait);
        Assert.DoesNotContain(">Create token<", tokens.Markup.Replace(" ", ""));
    }
}
