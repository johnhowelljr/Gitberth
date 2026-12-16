using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Gitberth.UiTests;

/// <summary>
/// The Settings page: its sections and their index, the LAN address of this host, the shared network, own LAN addresses
/// (the Block field's line never has a gap), and the new Registries and Updates sections. It only looks.
/// </summary>
[Collection(GitberthCollection.Name)]
public sealed class SettingsPageTests(GitberthBrowser gitberth)
{
    private static readonly LocatorWaitForOptions Slow = new() { Timeout = 60_000 };

    [UiFact]
    public async Task Has_every_section_with_its_index()
    {
        var (page, errors) = await gitberth.OpenAsync("/settings");
        await page.Locator("#system").WaitForAsync(Slow);
        // The index lists every section the page has, in the page's order, each link leading to its own section; it
        // grows with the page, so it isn't listed here whole.
        var links = page.Locator(".gb-toc a");
        var targets = new List<string>();
        foreach (var link in await links.AllAsync())
            targets.Add(((await link.GetAttributeAsync("href")) ?? "").Split('#').Last());
        var sections = await page.Locator(".gb-settings section.gb-sec").EvaluateAllAsync<string[]>("els => els.map(e => e.id)");
        Assert.Equal(sections, targets);
        var texts = (await links.AllInnerTextsAsync()).Select(t => t.Trim()).ToList();
        Assert.All(texts, t => Assert.False(string.IsNullOrEmpty(t)));
        Assert.Equal(texts.Count, texts.Distinct().Count());
        // In alphabetical order, the sections it began with among them.
        Assert.Equal(texts.Order(StringComparer.OrdinalIgnoreCase), texts);
        string[] first = ["Admin password", "Deploys", "Domains", "GitHub access", "Network", "Own LAN addresses", "Registries", "System", "Updates"];
        Assert.Equal(first, texts.Where(t => first.Contains(t)).ToList());
        foreach (var id in new[] { "github", "registries", "updates", "domains", "network", "own-lan", "deploys", "password", "system" })
            Assert.Equal(1, await page.Locator($"section#{id}").CountAsync());
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task Shows_the_detected_lan_address_and_the_shared_network()
    {
        var (page, errors) = await gitberth.OpenAsync("/settings");
        var network = page.Locator("section#network");
        await network.Locator("code", new() { HasTextString = "gitberth" }).WaitForAsync(Slow);
        Assert.Equal("LAN address of this host", (await network.Locator("label[for=lan-host]").InnerTextAsync()).Trim());
        // The line says what the look at the host found once it's back, a moment after the page.
        var help = network.Locator(".gb-help", new() { HasTextRegex = new Regex("Detected|Not detected") }).First;
        await help.WaitForAsync(Slow);
        Assert.Matches(@"Detected: \d+\.\d+\.\d+\.\d+ on \S+\. Every LAN address", (await help.InnerTextAsync()).Trim());
        Assert.Matches(@"bridge · \d+\.\d+\.\d+\.\d+/\d+ · (.+ · )?\d+ containers?", await network.InnerTextAsync());
        Assert.Equal(1, await network.Locator("a[href='network']").CountAsync());
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task Own_lan_addresses_are_off_and_the_block_line_has_no_gap()
    {
        var (page, errors) = await gitberth.OpenAsync("/settings");
        var own = page.Locator("section#own-lan");
        await own.Locator("#lan-block, .gb-kv").First.WaitForAsync(Slow);
        var text = await own.InnerTextAsync();
        Assert.Contains("Docker can't use your router's DHCP, so automatic addresses come from a block you keep out of the router's DHCP range.", text);
        // The old line read "like , or a range" when the host's network couldn't be read.
        Assert.DoesNotContain("like ,", text);
        if (await own.Locator("#lan-block").CountAsync() > 0)
        {
            Assert.Equal("Off", (await own.Locator(".gb-h3 .gb-tag").InnerTextAsync()).Trim());
            Assert.Equal(1, await own.Locator("button", new() { HasTextString = "Turn on" }).CountAsync());
        }
        Assert.DoesNotContain("ipvlan", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("macvlan", text, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task Registries_never_show_a_secret_and_updates_have_their_window()
    {
        var (page, errors) = await gitberth.OpenAsync("/settings");
        var registries = page.Locator("section#registries");
        await registries.Locator("#reg-host").WaitForAsync(Slow);
        Assert.Equal("password", await registries.Locator("#reg-secret").GetAttributeAsync("type"));
        Assert.Equal("", await registries.Locator("#reg-secret").InputValueAsync());
        Assert.True(await registries.Locator("button", new() { HasTextString = "Verify and save" }).IsDisabledAsync());

        var updates = page.Locator("section#updates");
        Assert.InRange(int.Parse(await updates.Locator("#upd-hours").InputValueAsync()), 1, 168);
        Assert.Equal(2, await updates.Locator("input[type=time]").CountAsync());
        // The app's own words for the three policies of new apps (Gitberth's own updates have a choice of their own above).
        var policies = updates.Locator("[role=radiogroup][aria-label='Update policy for new apps'] [role=radio]");
        Assert.Equal(["When I ask", "Tell me", "Automatically"], (await policies.AllInnerTextsAsync()).Select(t => t.Trim()).ToList());
        Assert.Empty(errors);
    }
}
