using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Gitberth.UiTests;

/// <summary>
/// The sign-in's key (AdminAuthService.Keyed, LiveKey): kept in the storage of Gitberth's own address, which the browser
/// gives no app on another port of its host, as it gives them Gitberth's cookie. A copy of the cookie alone opens nothing
/// (the security review of 2026-12-17). Read-only.
/// </summary>
[Collection(GitberthCollection.Name)]
public sealed class SignInKeyTests(GitberthBrowser gitberth)
{
    [UiFact]
    public async Task A_sign_in_keeps_its_key_in_this_addresss_storage_and_its_pages_work_with_it()
    {
        var (page, errors) = await gitberth.OpenAsync("/settings");
        await page.Locator("h1", new() { HasTextString = "Settings" }).WaitForAsync(new() { Timeout = 60_000 });
        Assert.Matches("^[A-Za-z0-9_-]{43}$", await page.EvaluateAsync<string>("() => localStorage.getItem('gitberth.key')"));
        // The page names the key it was signed in with (not the key): this browser holds that one.
        Assert.Equal(await page.EvaluateAsync<string>("() => localStorage.getItem('gitberth.key-id')"),
            await page.Locator("meta[name='gitberth-key']").GetAttributeAsync("content"));
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task A_copy_of_the_cookie_without_the_key_opens_nothing()
    {
        await using var context = await gitberth.ContextAsync(cookieOnly: true);
        var page = await context.NewPageAsync();
        // Its page sends the browser to the sign-in, rather than showing one whose live connection is refused.
        await page.GotoAsync(UiTarget.Url + "/settings");
        await page.WaitForURLAsync(new Regex(@"/login\?ReturnUrl=%2Fsettings$"), new() { Timeout = 30_000 });
        // The live connection itself, a backup's upload, an export without its page's ticket: refused to the cookie alone.
        var negotiate = await context.APIRequest.PostAsync(UiTarget.Url + "/_blazor/negotiate?negotiateVersion=1");
        Assert.Equal(401, negotiate.Status);
        Assert.Contains("sign in to Gitberth again here", await negotiate.TextAsync());
        Assert.Equal(401, (await context.APIRequest.PostAsync(UiTarget.Url + "/backup/upload")).Status);
        Assert.Equal(403, (await context.APIRequest.GetAsync(UiTarget.Url + "/audit/export?format=csv&range=all")).Status);
        Assert.Equal(403, (await context.APIRequest.GetAsync(UiTarget.Url + "/logs/export?key=postgres")).Status);

        // Signing in where it was sent: the hand-off gives this browser a key of its own, then goes on to the page it asked
        // for, not round to the sign-in again.
        await page.FillAsync("#username", "admin");
        await page.FillAsync("#password", UiTarget.Password!);
        await page.ClickAsync("button[type=submit]");
        await page.WaitForURLAsync(UiTarget.Url + "/settings", new() { Timeout = 30_000 });
        await page.Locator("h1", new() { HasTextString = "Settings" }).WaitForAsync(new() { Timeout = 60_000 });
        Assert.Matches("^[A-Za-z0-9_-]{43}$", await page.EvaluateAsync<string>("() => localStorage.getItem('gitberth.key')"));
        Assert.Equal(UiTarget.Url + "/settings", page.Url);
    }

    [UiFact]
    public async Task A_browser_that_keeps_no_site_data_is_told_so_at_sign_in()
    {
        await using var context = await gitberth.ContextAsync(cookieOnly: false);
        await context.AddInitScriptAsync("""
            for (const o of [Window.prototype, window]) {
              try { Object.defineProperty(o, 'localStorage', { configurable: true, get() { throw new DOMException('Site data is blocked', 'SecurityError'); } }); } catch { }
            }
            """);
        var page = await context.NewPageAsync();
        await page.GotoAsync(UiTarget.Url + "/login");
        var said = page.Locator("#gb-storage-blocked");
        await said.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 15_000 });
        Assert.StartsWith("This browser keeps no site data for ", await said.InnerTextAsync());
    }
}
