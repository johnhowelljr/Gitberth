using Bunit;
using Gitberth.Components.Layout;
using Gitberth.Health;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace Gitberth.Tests;

/// <summary>
/// The frame around every page as someone uses it: the top bar's search (opened, moved through, hovered, closed), the
/// phone's menu drawer, the sign-in page's own frame, the side menu without its settings, and the attention pill.
/// </summary>
public class LayoutComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    [Fact]
    public async Task The_top_bars_search_is_opened_moved_through_hovered_and_closed()
    {
        await using var page = new PageRig();
        page.JSInterop.SetupVoid("gitberth.focusIn", _ => true).SetException(new JSException("The box is gone."));
        page.JSInterop.SetupVoid("gitberth.blur", _ => true).SetException(new JSException("The box is gone."));
        var cut = page.Show<TopSearch>();

        await cut.Find("label.gb-cmdk").ClickAsync(new MouseEventArgs());
        Assert.Contains("open", cut.Find(".gb-search").ClassList);
        await cut.Find("#gb-search-input").FocusAsync(new FocusEventArgs());
        await cut.Find("#gb-search-input").InputAsync(new ChangeEventArgs { Value = "a" });
        var hits = cut.FindAll("[role=option]");
        Assert.True(cut.FindAll(".gb-search-hit--doc").Count > 0 && hits.Count > cut.FindAll(".gb-search-hit--doc").Count, cut.Markup);
        Assert.Equal("true", hits[0].GetAttribute("aria-selected"));

        // ↓, ↑, ↑ from the top goes to the last.
        await cut.Find("#gb-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal("true", cut.Find("#gb-hit-1").GetAttribute("aria-selected"));
        await cut.Find("#gb-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" });
        await cut.Find("#gb-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" });
        Assert.Equal("true", cut.FindAll("[role=option]")[^1].GetAttribute("aria-selected"));

        // Hovering picks; an app's hit and a help page's hit.
        await cut.FindAll(".gb-search-hit:not(.gb-search-hit--doc)")[0].MouseOverAsync(new MouseEventArgs());
        Assert.Equal("true", cut.FindAll(".gb-search-hit:not(.gb-search-hit--doc)")[0].GetAttribute("aria-selected"));
        await cut.FindAll(".gb-search-hit--doc")[0].MouseOverAsync(new MouseEventArgs());
        Assert.Equal("true", cut.FindAll(".gb-search-hit--doc")[0].GetAttribute("aria-selected"));
        await cut.FindAll(".gb-search-hit--doc")[0].ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("[role=option]"));

        // Escape closes it, as far as the page's script lets it.
        await cut.Find("#gb-search-input").InputAsync(new ChangeEventArgs { Value = "orb" });
        await cut.Find("#gb-search-input").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll("[role=option]"));
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.blur");

        // The apps can't be listed: the search goes on with what it read last (here, nothing but the help).
        await PageSteps.LoseAsync(page, "Apps");
        var lost = page.Show<TopSearch>();
        await lost.Find("#gb-search-input").FocusAsync(new FocusEventArgs());
        await lost.Find("#gb-search-input").InputAsync(new ChangeEventArgs { Value = "orb" });
        Assert.Contains("No app matches “orb”.", lost.Find(".gb-search-pop").TextContent);
        await PageSteps.FindAsync(page, "Apps");
    }

    [Fact]
    public async Task The_frame_opens_and_closes_its_menu_drawer_and_frames_the_sign_in_page_alone()
    {
        await using var page = new PageRig();
        page.JSInterop.SetupVoid("gitberth.ready", _ => true).SetException(new JSDisconnectedException("The page went."));
        var auth = page.AddAuthorization();
        auth.SetAuthorized("admin");
        RenderFragment body = b => b.AddMarkupContent(0, "<p id='the-page'>The page</p>");
        // MainLayout has MudBlazor's providers itself: rendered alone, not beside the rig's.
        var cut = page.Render<MainLayout>(p => p.Add(x => x.Body, body));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#the-page")), Wait);

        await cut.Find("button[aria-label='Open the menu']").ClickAsync(new MouseEventArgs());
        Assert.Equal("true", cut.Find("button[aria-label='Open the menu']").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll(".gb-side--drawer"));
        await cut.Find(".gb-scrim").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll(".gb-side--drawer"));
        // Opened again, then another page: it closes by itself.
        await cut.Find("button[aria-label='Open the menu']").ClickAsync(new MouseEventArgs());
        page.Nav.NavigateTo("apps");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-side--drawer")), Wait);

        // Signed out: the page alone, under the brand (one frame at a time: each has the providers).
        await page.DisposeComponentsAsync();
        auth.SetNotAuthorized();
        var signedOut = page.Render<MainLayout>(p => p.Add(x => x.Body, body));
        signedOut.WaitForAssertion(() => Assert.NotEmpty(signedOut.FindAll(".gb-page--alone #the-page")), Wait);
        Assert.Empty(signedOut.FindAll("button[aria-label='Open the menu']"));
    }

    [Fact]
    public async Task The_side_menu_goes_on_without_its_settings_or_its_apps()
    {
        await using var page = new PageRig();
        await PageSteps.LoseAsync(page, "Settings");
        await PageSteps.LoseAsync(page, "Apps");
        var cut = page.Show<NavMenu>();
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("a"), a => a.GetAttribute("href") == "network"), Wait);
        Assert.DoesNotContain(cut.FindAll("a"), a => a.GetAttribute("href") == "apps/gb-orb");
        await PageSteps.FindAsync(page, "Apps");
        await PageSteps.FindAsync(page, "Settings");
    }

    [Fact]
    public async Task The_attention_pill_shows_the_worst_item_and_how_many_more_ask_for_one()
    {
        await using var page = new PageRig();
        var board = page.Services.GetRequiredService<AttentionBoard>();
        board.Set(new AttentionItem("disk", "test", AttentionLevel.Warn, "Docker's disk is getting full", "12 GB left.", Href: "settings#disk") { Pill = "Disk getting full" });
        board.Set(new AttentionItem("token", "test", AttentionLevel.Warn, "The GitHub token expires soon", "In 3 days.", Href: "settings") { Pill = "Token expires soon" });
        var cut = page.Show<AttentionPill>();
        Assert.Equal("+1", cut.Find(".gb-attnpill-more").TextContent);
        Assert.Contains("gb-tone-warn", cut.Find(".gb-attnpill").ClassList);

        board.Replace("test", [new AttentionItem("note", "test", AttentionLevel.Info, "Backups are off", "Turn them on in Settings.", Href: "settings#backups") { Pill = "Backups are off" }]);
        cut.WaitForAssertion(() => Assert.Contains("gb-tone-info", cut.Find(".gb-attnpill").ClassList), Wait);
        Assert.Empty(cut.FindAll(".gb-attnpill-more"));
        Assert.Equal("settings#backups", cut.Find(".gb-attnpill").GetAttribute("href"));
    }
}
