using Bunit;
using Gitberth.Data;
using Gitberth.Previews;
using Microsoft.Extensions.DependencyInjection;
using AppPageView = Gitberth.Components.Pages.AppPage;

namespace Gitberth.Tests;

/// <summary>
/// A Git app's Environments tab, as its page shows it at /apps/{key}/environments: production, its environments with
/// what they follow, and Add environment, which makes one.
/// </summary>
public class EnvironmentsTabTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    [Fact]
    public async Task The_environments_tab_lists_production_and_its_environments_and_adds_one()
    {
        await using var page = new PageRig();
        var previews = page.Services.GetRequiredService<PreviewService>();
        Assert.Null((await previews.AddEnvironmentAsync(page.Rig.OrbId, new EnvironmentRequest("qa", "release/*"))).Problem);

        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, "environments"));

        // The tab's own card, not the Overview: production first, then the environment with its pattern.
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[aria-label='More for qa']")), Wait);
        var text = cut.Markup;
        Assert.Contains("Production", text);
        Assert.Contains("release/*", text);
        Assert.Contains("Waiting for a push to a branch that matches release/*", text);

        // Add environment: the dialog's name and branch follow each other, and Add makes it. The tab's click waits for the
        // dialog, so it's answered while the click is under way.
        var click = cut.FindAll("button").First(b => PageRig.Text(b) == "Add environment").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#gb-env-name")), Wait);
        Assert.Equal("staging", page.Layer.Find("#gb-env-branch").GetAttribute("value"));
        await page.Layer.FindAll(".mud-dialog button").First(b => PageRig.Text(b) == "Add environment").PressAsync();
        await click.WaitAsync(Wait);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[aria-label='More for staging']")), Wait);
        Assert.Equal(2, await previews.CountEnvironmentsAsync(page.Rig.OrbId));
    }
}
