using Bunit;
using Gitberth.Data;
using Gitberth.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using AppPageView = Gitberth.Components.Pages.AppPage;

namespace Gitberth.Tests;

/// <summary>
/// A link from one app's page to another's (a pinned app, a search hit, a preview's "Its page") as MainLayout renders it:
/// the signed-in person is cascaded anew first, so the page draws the app it shows once more, and then it gets the other
/// app's key. Whatever its open tab, the other app's page shows, and nothing drawn for the first one reads what the new key
/// cleared.
/// </summary>
public sealed class AppPageLinkTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(null)]
    [InlineData("environment")]
    [InlineData("network")]
    [InlineData("environments")]
    [InlineData("previews")]
    [InlineData("settings")]
    [InlineData("logs")]
    [InlineData("analytics")]
    [InlineData("terminal")]
    [InlineData("files")]
    [InlineData("activity")]
    public async Task A_link_to_another_apps_page_shows_it_whatever_tab_was_open(string? tab)
    {
        await using var page = new PageRig();
        _ = page.Snackbar;
        _ = page.Layer;
        var host = page.Render<Layout>(p => p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, tab).Add(x => x.Person, Owner()));
        host.WaitForAssertion(() => Assert.Equal("orb", host.Find(".gb-hero h1").TextContent.Trim()), Wait);

        // The link: the person cascaded anew (a new Who, as MainLayout reads it on every navigation) and the other key.
        host.Render(p => p.Add(x => x.Key, "gb-kanban").Add(x => x.Tab, tab).Add(x => x.Person, Owner()));

        host.WaitForAssertion(() => Assert.Equal("Kanban", host.Find(".gb-hero h1").TextContent.Trim()), Wait);
    }

    private static Who Owner() => new(1, "admin", UserRole.Owner);

    /// <summary>MainLayout's shape: the person in a CascadingValue that isn't fixed, and the page under AuthorizeView.</summary>
    private sealed class Layout : ComponentBase
    {
        [Parameter] public string Key { get; set; } = "";
        [Parameter] public string? Tab { get; set; }
        [Parameter] public Who? Person { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<Who?>>(0);
            builder.AddComponentParameter(1, nameof(CascadingValue<Who?>.Value), Person);
            builder.AddComponentParameter(2, nameof(CascadingValue<Who?>.IsFixed), false);
            builder.AddComponentParameter(3, nameof(CascadingValue<Who?>.ChildContent), (RenderFragment)(inside =>
            {
                inside.OpenComponent<Between>(0);
                inside.AddComponentParameter(1, nameof(Between.ChildContent), (RenderFragment)(body =>
                {
                    body.OpenComponent<AppPageView>(0);
                    body.AddComponentParameter(1, nameof(AppPageView.Key), Key);
                    body.AddComponentParameter(2, nameof(AppPageView.Tab), Tab);
                    body.CloseComponent();
                }));
                inside.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }

    /// <summary>AuthorizeView's place: a component of its own between the CascadingValue and the page (MainLayout's @Body).</summary>
    private sealed class Between : ComponentBase
    {
        [Parameter] public RenderFragment? ChildContent { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, ChildContent);
    }
}
