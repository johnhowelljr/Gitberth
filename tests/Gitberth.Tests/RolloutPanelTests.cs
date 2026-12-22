using Bunit;
using Gitberth.Data;
using Gitberth.Deploy;
using Microsoft.EntityFrameworkCore;
using AppPageView = Gitberth.Components.Pages.AppPage;
using DeploymentPage = Gitberth.Components.Pages.DeploymentView;

namespace Gitberth.Tests;

/// <summary>
/// A rolling release where people see it: the deploy's page (its stages, each version's numbers, Advance and Roll back,
/// how it ended) and the app's page (a banner while one is under way).
/// </summary>
public class RolloutPanelTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static async Task<int> DeployAsync(PageRig page, RolloutState state, DeployStatus status)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        var dep = new Deployment { AppId = page.Rig.OrbId, Trigger = DeployTrigger.Poll, Status = status, CommitSha = "2222222222222222222222222222222222222222",
            ImageTag = "gitberth/orb:2222222", StartedAt = DateTime.UtcNow.AddMinutes(-2), Rollout = RolloutState.ToJson(state) };
        db.Deployments.Add(dep);
        await db.SaveChangesAsync();
        return dep.Id;
    }

    private static async Task<RolloutAsk?> AskedAsync(PageRig page, int id)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return (await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id)).RolloutAsk;
    }

    [Fact]
    public async Task The_deploys_page_shows_the_release_under_way_and_advance_and_roll_back_ask_it()
    {
        await using var page = new PageRig();
        var state = RolloutState.Start(new RollingRelease { Stages = [new(10, 5), new(50, 10)] }, "gb-orb_next", DateTime.UtcNow.AddMinutes(-1));
        var id = await DeployAsync(page, state, DeployStatus.RollingOut);

        var cut = page.Show<DeploymentPage>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.DeploymentId, id));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#deploy-rollout")), Wait);
        var text = PageRig.Text(cut.Find("#deploy-rollout"));
        Assert.Contains("Rolling release", text);
        Assert.Contains("Stage 1 of 2: 10% of visitors go to the new version, until", text);
        Assert.Contains("New version", text);
        Assert.Contains("Running version", text);
        Assert.Contains("It rolls back by itself when the new version's share of server errors is at least 3 times the running one's", text);
        Assert.Equal(["10%", "50%", "Everyone"], cut.FindAll(".gb-rollout-stage-t").Select(PageRig.Text).ToList());
        Assert.Single(cut.FindAll(".gb-rollout-stage.now"));
        Assert.Contains(cut.FindAll(".gb-pill--pulse"), p => PageRig.Text(p).Trim() == "Rolling out");

        // Advance asks the release for its next stage.
        await page.PressAsync(() => cut.Find("#deploy-rollout-advance"));
        Assert.Contains("Advance to 50%", PageRig.Text(cut.Find("#deploy-rollout-advance")));
        await Eventually.UntilAsync(async () => await AskedAsync(page, id) == RolloutAsk.Advance, "Advance to be asked of the release");

        // Roll back asks first, then asks the release to roll back.
        await PageSteps.AnswerAsync(page, () => cut.Find("#deploy-rollout-back"), "Roll back the rolling release?", "Roll back");
        await Eventually.UntilAsync(async () => await AskedAsync(page, id) == RolloutAsk.RollBack, "Roll back to be asked of the release");
    }

    [Fact]
    public async Task The_deploys_page_says_how_a_release_ended_without_its_buttons()
    {
        await using var page = new PageRig();
        var state = RolloutState.Start(RollingRelease.Standard, "gb-orb_next", DateTime.UtcNow.AddMinutes(-9)) with
        {
            Ended = RolloutEnd.RolledBack, EndedAt = DateTime.UtcNow.AddMinutes(-8), Why = "Rolled back by itself: the new version's share of server errors went well above the running version's",
            Counts = new RolloutCounts(40, 38, 300, 1),
        };
        var id = await DeployAsync(page, state, DeployStatus.RolledBack);
        var cut = page.Show<DeploymentPage>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.DeploymentId, id));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#deploy-rollout")), Wait);
        var text = PageRig.Text(cut.Find("#deploy-rollout"));
        Assert.Contains("Rolled back by itself: the new version's share of server errors went well above the running version's.", text);
        Assert.Contains("40 requests · 38 server errors (95%)", text);
        Assert.Contains("300 requests · 1 server error (0.3%)", text);
        Assert.Empty(cut.FindAll("#deploy-rollout-advance"));
        Assert.Empty(cut.FindAll("#deploy-rollout-back"));
    }

    [Fact]
    public async Task The_apps_page_says_a_release_is_under_way_and_opens_its_deploy()
    {
        await using var page = new PageRig();
        var id = await DeployAsync(page, RolloutState.Start(RollingRelease.Standard, "gb-orb_next", DateTime.UtcNow), DeployStatus.RollingOut);
        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-rollout-banner")), Wait);
        var banner = cut.Find(".gb-rollout-banner");
        Assert.Contains($"A rolling release is under way: deploy #{id}", PageRig.Text(banner));
        Assert.Contains("Stage 1 of 1: 10% of visitors go to the new version, for 5 minutes.", PageRig.Text(banner));
        Assert.Equal($"apps/{page.Rig.OrbId}/deployments/{id}", banner.QuerySelectorAll("a").Single(a => PageRig.Text(a).Contains("Open the deploy")).GetAttribute("href"));
    }
}
