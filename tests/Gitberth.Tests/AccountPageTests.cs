using System.Globalization;
using System.Security.Claims;
using Bunit;
using Gitberth.Components.Pages;
using Gitberth.Data;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// Your account: a person's own display name, email and password. Changing the password signs this browser in again at
/// once (every other browser of theirs is signed out), and the page says so when it's back.
/// </summary>
public sealed class AccountPageTests
{
    // The first Owner, signed in on the page, with the password given.
    private static async Task<(IRenderedComponent<Account> Cut, UserView Me)> OpenAsync(PageRig page, string password = "the-old-password", string? at = null)
    {
        // The sign-in's stand-in goes in before any service is read.
        var auth = page.AddAuthorization();
        if (at is not null) page.Nav.NavigateTo(at);
        await page.Rig.Settings.SetAsync(SettingKeys.AdminPasswordHash, AdminPassword.Hash(password));
        await page.Services.GetRequiredService<AdminAuthService>().EnsureAdminPasswordAsync();
        var me = page.Services.GetRequiredService<UserAccounts>().FirstOwner!;
        auth.SetAuthorized(me.UserName);
        auth.SetClaims(new Claim(Rights.UserIdClaim, me.Id.ToString(CultureInfo.InvariantCulture)));
        var cut = page.Show<Account>();
        cut.WaitForState(() => cut.FindAll("#pw-now").Count == 1, TimeSpan.FromSeconds(30));
        return (cut, me);
    }

    [Fact]
    public async Task A_new_password_must_match_and_the_current_one_be_right_then_this_browser_signs_in_again()
    {
        await using var page = new PageRig();
        var (cut, _) = await OpenAsync(page);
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
        await OpenAsync(page, at: "account?password=changed");

        Assert.Contains("Password changed. Every other browser of yours is signed out.", page.Snacks);
        Assert.Equal("http://localhost/account", page.Nav.Uri);
        Assert.True(page.Nav.History.First().Options.ReplaceHistoryEntry);
    }

    [Fact]
    public async Task The_display_name_and_email_are_saved_and_checked()
    {
        await using var page = new PageRig();
        var (cut, me) = await OpenAsync(page);
        Assert.Contains("You sign in as admin, an Owner", PageRig.Text(cut.Find("#profile")));

        await page.TypeAsync(() => cut.Find("#account-email"), "not-an-address");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal((Severity.Error, "That doesn't look like an email address."), page.Said[^1]);

        await page.TypeAsync(() => cut.Find("#account-display"), "Ada L");
        await page.TypeAsync(() => cut.Find("#account-email"), "ada@example.com");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal((Severity.Success, "Saved"), page.Said[^1]);
        var saved = page.Services.GetRequiredService<UserAccounts>().Find(me.Id)!;
        Assert.Equal(("Ada L", "ada@example.com"), (saved.DisplayName, saved.Email));
    }
}
