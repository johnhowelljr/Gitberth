using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Gitberth.UiTests;

/// <summary>
/// Connecting to the shared postgres, and the start of publishing it. Read-only: the publish is only opened and
/// cancelled, which changes nothing, and the password is never shown.
/// </summary>
[Collection(GitberthCollection.Name)]
public sealed class ConnectTests(GitberthBrowser gitberth)
{
    private static readonly LocatorWaitForOptions Slow = new() { Timeout = 60_000 };

    [UiFact]
    public async Task Postgres_hands_over_its_internal_address_with_the_password_hidden()
    {
        var (page, errors) = await gitberth.OpenAsync("/apps/postgres");
        var connect = page.Locator(".gb-hero-actions .gb-btn", new() { HasTextString = "Connect" });
        await connect.WaitForAsync(Slow);
        await connect.ClickAsync();
        var dialog = page.Locator(".mud-dialog");
        await dialog.WaitForAsync();
        Assert.Contains("Connect to postgres", await dialog.Locator(".gb-dialog-title").InnerTextAsync());

        // Inside Docker, apps reach it by its name, on its own port. Each value by its label (a label with a tip has its
        // word in a span of its own).
        await dialog.Locator(".mud-tab", new() { HasTextString = "Internal" }).ClickAsync();
        var fields = dialog.Locator("dl.gb-connect");
        await fields.WaitForAsync();
        ILocator Value(string label) =>
            fields.Locator("dt", new() { HasTextRegex = new Regex($"^{label}$") }).Locator("xpath=following-sibling::dd[1]//code");
        Assert.Equal("postgres", (await Value("Host").InnerTextAsync()).Trim());
        Assert.Equal("5432", (await Value("Port").InnerTextAsync()).Trim());

        // The password shows as dots, in its field and in the URL, until Show; copying it is there all the same.
        Assert.Equal("••••••••", (await Value("Password").InnerTextAsync()).Trim());
        var url = (await Value("URL").InnerTextAsync()).Trim();
        Assert.StartsWith("postgres://", url);
        Assert.Contains(":••••@postgres:5432/", url);
        Assert.Equal("false", await fields.Locator("button[aria-pressed]").GetAttributeAsync("aria-pressed"));
        Assert.Equal(1, await fields.Locator("button[aria-label='Copy the password']").CountAsync());

        // Only the separate values and the URL: no other formats to pick from.
        Assert.Equal(0, await dialog.Locator("text=JDBC").CountAsync());
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task Cancelling_publish_changes_nothing()
    {
        var (page, errors) = await gitberth.OpenAsync("/apps/postgres");
        var id = await ContainerIdAsync(page);
        Assert.False(string.IsNullOrEmpty(id));

        // Publishing starts on the Network tab, from the drawing's LAN path. Published already: there's nothing to cancel.
        await page.GotoAsync($"{UiTarget.Url}/apps/postgres/network");
        await page.Locator(".gb-stage .gb-fn--ctr").WaitForAsync(Slow);
        var lan = page.Locator(".gb-fl.gb-fl--ghost", new() { HasTextString = "Not published" });
        if (await lan.CountAsync() == 0) return;
        // The button comes with the recreate verdict, a moment after the drawing.
        var publish = lan.Locator("button", new() { HasTextString = "Publish on LAN" });
        await publish.WaitForAsync(Slow);
        await publish.ClickAsync();
        var dialog = page.Locator(".gb-cdlg");
        try
        {
            await dialog.WaitForAsync(new() { Timeout = 15_000 });
        }
        catch (TimeoutException)
        {
            // Compose owns it: publishing is the edit to make in its file, which the page shows, and nothing changed.
            Assert.Contains("Docker Compose manages postgres", await page.Locator(".gb-stage").InnerTextAsync());
            return;
        }

        // What would change, worked out on a fresh look at Docker: its port goes from Internal onto the LAN. Nothing
        // changes until it's confirmed.
        var text = await dialog.InnerTextAsync();
        Assert.Matches(@"Port 5432/tcp\s+Internal\s+LAN at \S+:\d+", text);
        Assert.Contains("Nothing changes until you press Recreate.", text);
        await dialog.Locator("button", new() { HasTextString = "Cancel" }).ClickAsync();
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 10_000 });
        // The button made a draft of the change, which stays in the bar until it's discarded.
        var bar = page.Locator(".gb-applybar");
        await bar.Locator("button", new() { HasTextString = "Discard" }).ClickAsync();
        await bar.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 10_000 });

        // The same container, still not on the LAN.
        await page.ReloadAsync();
        await lan.First.WaitForAsync(Slow);
        await page.GotoAsync($"{UiTarget.Url}/apps/postgres");
        Assert.Equal(id, await ContainerIdAsync(page));
        Assert.Empty(errors);
    }

    // The container's full ID, from the Overview's Container card: its short form shows, and the whole of it is its tip.
    private static async Task<string?> ContainerIdAsync(IPage page)
    {
        var id = page.Locator("dt", new() { HasTextRegex = new Regex("^Container ID$") }).Locator("xpath=following-sibling::dd[1]/span[@data-tip-text]");
        await id.WaitForAsync(Slow);
        return await id.GetAttributeAsync("data-tip-text");
    }
}
