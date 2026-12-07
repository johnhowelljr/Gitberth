using Bunit;
using Gitberth.Components.Layout;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Gitberth.Tests;

/// <summary>
/// The router's focus after a navigation (Routes.razor's FocusPageTitle): once another page is drawn it asks the page's
/// script to put the focus on its title (gitberth.focusTitle, which leaves it where someone moved it meanwhile; group 34
/// checks that part in a browser), never again for the same page drawn with other parameters, and a page whose script
/// can't be called keeps its focus without failing.
/// </summary>
public sealed class FocusPageTitleComponentTests
{
    private static RouteData Route<TPage>(string? key = null) =>
        new(typeof(TPage), key is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["Key"] = key });

    private static List<string> Asked(PageRig page) =>
        page.JSInterop.Invocations.Where(i => i.Identifier == "gitberth.focusTitle").Select(i => (string)i.Arguments[0]!).ToList();

    [Fact]
    public async Task Another_page_asks_for_the_focus_on_its_title_once_drawn_and_the_same_page_drawn_again_doesnt()
    {
        await using var page = new PageRig();
        var cut = page.Render<FocusPageTitle>(p => p.Add(x => x.RouteData, Route<Gitberth.Components.Pages.Apps>()).Add(x => x.Selector, "h1"));
        Assert.Equal(["h1"], Asked(page));

        // The same page with other parameters (another app's page, a tab): the focus stays where it is.
        cut.Render(p => p.Add(x => x.RouteData, Route<Gitberth.Components.Pages.AppPage>("gb-orb")));
        Assert.Equal(["h1", "h1"], Asked(page));
        cut.Render(p => p.Add(x => x.RouteData, Route<Gitberth.Components.Pages.AppPage>("gb-kanban")));
        Assert.Equal(["h1", "h1"], Asked(page));

        // Another page: asked again.
        cut.Render(p => p.Add(x => x.RouteData, Route<Gitberth.Components.Pages.SettingsPage>()));
        Assert.Equal(["h1", "h1", "h1"], Asked(page));
    }

    [Fact]
    public async Task A_page_whose_script_cant_be_called_keeps_its_focus_and_goes_on()
    {
        await using var page = new PageRig();
        var refusing = page.JSInterop.SetupVoid("gitberth.focusTitle", _ => true);
        refusing.SetException(new JSException("Could not find 'gitberth.focusTitle'."));
        var cut = page.Render<FocusPageTitle>(p => p.Add(x => x.RouteData, Route<Gitberth.Components.Pages.Apps>()).Add(x => x.Selector, "h1"));

        // The connection closed as the next page came: nothing fails either.
        page.JSInterop.SetupVoid("gitberth.focusTitle", _ => true).SetException(new JSDisconnectedException("The circuit is gone."));
        cut.Render(p => p.Add(x => x.RouteData, Route<Gitberth.Components.Pages.Health>()));

        Assert.Equal(["h1", "h1"], Asked(page));
        Assert.Empty(cut.Markup.Trim());
    }
}
