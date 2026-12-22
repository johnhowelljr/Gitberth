using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Previews;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// An app's Previews tab and its Terminal tab as someone uses them: a preview redeployed without the build cache, and its
/// redeploy, promote and remove when they fail; a list that can't be read. The terminal: signed out, refused, the page's
/// script failing to open it, a Compose app's service and root picked, connected, focused, disconnected and closed.
/// </summary>
public class AppPreviewsTerminalComponentTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;

    private static async Task<AppView> ViewAsync(PageRig page, string key) =>
        await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");

    private static string Text<T>(IRenderedComponent<T> cut) where T : IComponent => NewAppRig.Text(cut);

    // orb previews pull requests: PR #7's preview ran 9f8e7d6.
    private static async Task<int> PreviewAsync(PageRig page)
    {
        var orb = page.Rig.OrbId;
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == orb).ExecuteUpdateAsync(s => s.SetProperty(a => a.PreviewMode, PreviewMode.PullRequests));
        var preview = await page.Rig.AddAsync(new AppDefinition
        {
            Name = "orb-pr-7", Slug = "orb-pr-7", ParentAppId = orb, Owner = "acme", Repo = "orb", Branch = "feature", CurrentCommit = "9f8e7d6c5b4a",
            CurrentImage = "gitberth/orb-pr-7:9f8e7d6",
        });
        await page.Rig.AddAsync(new PreviewInfo
        {
            AppId = preview, ParentAppId = orb, Kind = PreviewKind.PullRequest, PullRequest = 7, Branch = "feature", Ref = "refs/pull/7/head", Title = "Faster search",
            HeadSha = "9f8e7d6c5b4a",
        });
        return preview;
    }

    // A menu's item that asks first: the menu opened, the item picked, the question answered; each control found as it's
    // clicked (the tab reads its previews again every 5 seconds, and renders them again).
    private static async Task AnswerFromMenuAsync(PageRig page, Func<IElement> menuButton, string item, string question, string answer)
    {
        await page.PressAsync(menuButton);
        page.Layer.WaitForAssertion(() => Assert.Contains(page.Layer.FindAll(".mud-popover-open .mud-menu-item"), i => PageRig.Text(i) == item), Wait);
        await PageSteps.AnswerAsync(page, () => page.Layer.FindAll(".mud-popover-open .mud-menu-item").First(i => PageRig.Text(i) == item), question, answer);
    }

    [Theory]
    [InlineData(false, false, "Nor are added capabilities, security options, sysctls or GPUs, unless an Owner or Admin gives them to previews and environments in Settings › Previews.")]
    [InlineData(true, false, "Added capabilities, security options, sysctls and GPUs are passed in, as an Owner or Admin chose in Settings › Previews.")]
    [InlineData(false, true, "Nor are added capabilities, security options, sysctls or GPUs, unless an Owner or Admin gives them to previews and environments in Settings › Previews. A pull request from a fork also runs without the app's secrets.")]
    [InlineData(true, true, "Added capabilities, security options, sysctls and GPUs are passed in, as an Owner or Admin chose in Settings › Previews, but never to a pull request from a fork. A pull request from a fork also runs without the app's secrets.")]
    public async Task The_tab_says_what_previews_get_of_the_apps_extra_permissions_and_names_forks_only_while_theyre_on(bool hostAccess, bool forks, string said)
    {
        await using var page = new PageRig();
        await PreviewAsync(page);
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == page.Rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.PreviewHostAccess, hostAccess).SetProperty(a => a.PreviewForks, forks));
        var view = await ViewAsync(page, "gb-orb");
        var cut = page.Show<AppPreviewsTab>(p => p.Add(x => x.View, view).Add(x => x.LanHost, "10.1.1.80"));
        cut.WaitForAssertion(() => Assert.Contains(said, PageRig.Text(cut.Find(".gb-card-foot"))), Wait);
        Assert.Equal(forks, PageRig.Text(cut.Find(".gb-card-foot")).Contains("fork", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_preview_is_redeployed_without_the_build_cache_and_a_redeploy_promote_or_remove_that_fails_is_said()
    {
        await using var page = new PageRig();
        var preview = await PreviewAsync(page);
        var view = await ViewAsync(page, "gb-orb");
        var cut = page.Show<AppPreviewsTab>(p => p.Add(x => x.View, view).Add(x => x.LanHost, "10.1.1.80"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[aria-label^='More for']")), Wait);
        IElement More() => cut.Find("button[aria-label^='More for']");

        // The database takes no deploy now: a redeploy says so. Before any deploy of the preview is under way: the tab reads
        // its previews again every 5 seconds, and once one is, it shows the preview building and greys Redeploy out.
        await PageSteps.RefuseWritesAsync(page, "Deployments");
        await PageSteps.PickAsync(page, More, "Redeploy");
        cut.WaitForAssertion(() => Assert.Equal(Severity.Error, page.Said[^1].Severity), Wait);
        await PageSteps.AllowWritesAsync(page, "Deployments");

        // Without the build cache: its deploy opens.
        await PageSteps.PickAsync(page, More, "Redeploy without the build cache");
        cut.WaitForAssertion(() => Assert.Contains($"/apps/{preview}/deployments/", page.Nav.Uri), Wait);

        // The production branch's newest commit can't be read: promoting says so, and nothing is deployed.
        page.Services.GetRequiredService<PreviewService>().ProductionHead = (_, _) => Task.FromResult<string?>(null);
        var said = page.Said.Count;
        await AnswerFromMenuAsync(page, More, "Promote to production…", "Promote PR #7 to production?", "Promote");
        cut.WaitForAssertion(() => Assert.True(page.Said.Count > said), Wait);
        Assert.StartsWith("Gitberth can't see the newest commit on main right now", page.Said[^1].Text);

        // Its skipped commit can't be saved: removing it says so, and it stays.
        await PageSteps.RefuseWritesAsync(page, "Settings");
        said = page.Said.Count;
        await AnswerFromMenuAsync(page, More, "Remove…", "Remove the preview of PR #7?", "Remove");
        cut.WaitForAssertion(() => Assert.True(page.Said.Count > said), Wait);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.NotNull(await page.Rig.RowAsync(a => a.Id == preview));
        await PageSteps.AllowWritesAsync(page, "Settings");

        // The previews can't be listed: said once the tab has tried, and none shown.
        await PageSteps.LoseAsync(page, "Previews");
        var lost = page.Show<AppPreviewsTab>(p => p.Add(x => x.View, view).Add(x => x.LanHost, "10.1.1.80"));
        lost.WaitForAssertion(() => Assert.Contains(page.Said, s => s.Severity == Severity.Error && s.Text.Contains("no such table", StringComparison.Ordinal)), Wait);
        lost.WaitForAssertion(() => Assert.Equal("No previews yet", lost.Find(".gb-empty-title").TextContent.Trim()), Wait);
        Assert.Empty(lost.FindAll("button[aria-label^='More for']"));
        await PageSteps.FindAsync(page, "Previews");
    }

    [Fact]
    public async Task The_terminal_says_when_its_signed_out_refused_or_cant_open_and_connects_focuses_and_disconnects()
    {
        await using var page = new PageRig();
        var view = await ViewAsync(page, "gb-orb");
        var (failOpen, failFocus, failClose) = (true, true, 1);
        page.JSInterop.SetupVoid("gitberthTerminal.open", _ => failOpen).SetException(new JSException("xterm.js isn't loaded."));
        page.JSInterop.SetupVoid("gitberthTerminal.focus", _ => failFocus).SetException(new JSException("The terminal is gone."));
        page.JSInterop.SetupVoid("gitberthTerminal.close", _ => failClose == 1).SetException(new JSException("The terminal is gone."));
        page.JSInterop.SetupVoid("gitberthTerminal.close", _ => failClose == 2).SetException(new JSDisconnectedException("The page went."));
        var cut = page.Show<AppTerminalTab>(p => p.Add(x => x.View, view));
        string Banner() => PageRig.Text(cut.Find(".gb-banner"));

        // Signed out: said, nothing asked of the server.
        await PageRig.Button(cut, "Connect").PressAsync();
        Assert.Contains("You're signed out. Sign in again, then connect.", Banner());

        using (AuditScope.Begin(AuditActor.User("admin", "10.1.1.5")))
        {
            // As root; the page's terminal can't open: said, and it can be connected again.
            await NewAppWizardComponentTests.Seg(cut, "Run as", "root").PressAsync();
            await PageRig.Button(cut, "Connect").PressAsync();
            Assert.Contains("xterm.js isn't loaded.", Banner());
            failOpen = false;
            await PageRig.Button(cut, "Connect again").PressAsync();
            Assert.Empty(cut.FindAll(".gb-banner"));
            Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberthTerminal.open");
        }

        // Connected: a click in it focuses it (the script's failure is let go); Disconnect asks the script to close it,
        // whatever it answers.
        await cut.InvokeAsync(() => cut.Instance.Connected());
        Assert.Contains("gb-orb · connected", Text(cut));
        await cut.Find("#gb-term").ClickAsync(new MouseEventArgs());
        failFocus = false;
        await cut.Find("#gb-term").ClickAsync(new MouseEventArgs());
        Assert.Equal(2, page.JSInterop.Invocations.Count(i => i.Identifier == "gitberthTerminal.focus"));
        await PageRig.Button(cut, "Disconnect").PressAsync();
        failClose = 2;
        await PageRig.Button(cut, "Disconnect").PressAsync();
        Assert.Equal(2, page.JSInterop.Invocations.Count(i => i.Identifier == "gitberthTerminal.close"));
        await cut.InvokeAsync(() => cut.Instance.Ended("It had no input for 30 minutes."));
        Assert.Contains("It had no input for 30 minutes.", Text(cut));
        Assert.NotEmpty(cut.FindAll("button").Where(b => b.TextContent.Contains("Connect again", StringComparison.Ordinal)));

        // The app stops in another tab before Connect: the server refuses, and it's said.
        page.Rig.Engine.Remove("gb-orb");
        using (AuditScope.Begin(AuditActor.User("admin", "10.1.1.5")))
            await PageRig.Button(cut, "Connect again").PressAsync();
        Assert.Contains("The terminal didn't open", Banner());

        // The page goes while the script can't be reached: closing is let go.
        failClose = 2;
        await page.DisposeComponentsAsync();
    }

    [Fact]
    public async Task A_compose_apps_terminal_opens_in_the_service_picked()
    {
        await using var page = new PageRig();
        var view = await ComposeShop.AddAsync(page);
        var cut = page.Show<AppTerminalTab>(p => p.Add(x => x.View, view).Add(x => x.Services, (IReadOnlyList<string>)["web", "worker"]));
        Assert.Contains("gb-shop_web", Text(cut));
        Assert.DoesNotContain("gb-shop_worker", Text(cut));
        await NewAppWizardComponentTests.Seg(cut, "Service", "worker").PressAsync();
        Assert.Contains("Connect opens a shell in gb-shop_worker.", Text(cut));
        using (AuditScope.Begin(AuditActor.User("admin", "10.1.1.5")))
            await PageRig.Button(cut, "Connect").PressAsync();
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberthTerminal.open");
        Assert.Empty(cut.FindAll(".gb-banner"));
    }
}
