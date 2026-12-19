using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using AppPageView = Gitberth.Components.Pages.AppPage;

namespace Gitberth.Tests;

/// <summary>
/// An app's page as someone uses it: old links (an app's number, the old tab names) go to the new addresses; the app is
/// pinned to the menu and unpinned from its More menu; an app whose container is gone says what Start does for its
/// source, and is forgotten only after asking; and what the page says when Gitberth's settings or apps can't be read or
/// saved.
/// </summary>
public sealed class AppPageComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(AppState.Missing, AppSource.Compose, true, "Gitberth still has its Compose file and its last release. Start brings its services up again from that release.")]
    [InlineData(AppState.Missing, AppSource.Compose, false, "Gitberth still has its Compose file. Start deploys it again.")]
    [InlineData(AppState.NotCreated, AppSource.Compose, false, "Start it to deploy it.")]
    [InlineData(AppState.Missing, AppSource.Upload, true, "Gitberth still has its settings and its last image. Start makes its container again from that image, without a build.")]
    [InlineData(AppState.Missing, AppSource.Upload, false, "Gitberth still has its settings, but its last image isn't on this host any more. Start builds its newest upload again and deploys it.")]
    [InlineData(AppState.NotCreated, AppSource.Upload, false, "Start it to deploy it.")]
    [InlineData(AppState.Missing, AppSource.Existing, false, "ghost was removed outside Gitberth. Gitberth kept its record (its name, ports and domains); forget it if it's gone for good.")]
    [InlineData(AppState.Missing, AppSource.Registry, false, "Gitberth still has its settings. Create it again makes the container from them; Forget drops the record.")]
    [InlineData(AppState.NotCreated, AppSource.Git, false, "Start it to deploy it.")]
    [InlineData(AppState.NotCreated, AppSource.Registry, false, "Gitberth has its settings but never made its container. Start creates it; Forget drops the record.")]
    public void An_app_without_a_container_says_what_Start_does_for_its_source(AppState state, AppSource source, bool lastImage, string said)
    {
        var app = new AppSummary("ghost", 9, "ghost", "ghost", source, ContainerRole.App, ImageOrigin.Registry, "acme/ghost:1", null,
            state, state.ToString(), null, [], null, null, null, false, false, null);

        Assert.Equal(said, AppPageView.MissingLine(app, lastImage, "main"));
    }

    [Fact]
    public async Task Old_links_go_to_the_new_addresses()
    {
        await using var page = new PageRig();
        // An app's number, with an old tab's name: its key, and the tab's new name.
        page.Show<AppPageView>(p => p.Add(x => x.Key, page.Rig.KanbanId.ToString(System.Globalization.CultureInfo.InvariantCulture)).Add(x => x.Tab, "env"));
        Assert.EndsWith("/apps/gb-kanban/environment", page.Nav.Uri);
        Assert.True(page.Nav.History.First().Options.ReplaceHistoryEntry);
        page.Show<AppPageView>(p => p.Add(x => x.Key, page.Rig.OrbId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.EndsWith("/apps/gb-orb", page.Nav.Uri);

        // The old tab names, under the app's key.
        page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, "deployments"));
        Assert.EndsWith("/apps/gb-orb/activity", page.Nav.Uri);
    }

    [Fact]
    public async Task A_moved_in_apps_hero_says_where_it_came_from_and_another_says_nothing()
    {
        await using var page = new PageRig();
        var plain = Shown(page, "gb-orb");
        plain.WaitForAssertion(() => Assert.NotEmpty(plain.FindAll(".gb-hero-meta")), Wait);
        Assert.Empty(plain.FindAll(".gb-moved-in"));

        var from = new Gitberth.MoveIn.MovedFrom(Gitberth.MoveIn.HostKind.Vercel, "shop", null, new DateTime(2026, 12, 16, 9, 0, 0));
        await using (var db = await page.Rig.Db.CreateDbContextAsync())
            await db.Apps.Where(a => a.Id == page.Rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.MovedFrom, Gitberth.MoveIn.MovedFrom.ToJson(from)));
        var cut = Shown(page, "gb-orb");
        cut.WaitForAssertion(() => Assert.StartsWith("Moved in from Vercel (project shop) on 16 December", PageRig.Text(cut.Find(".gb-moved-in"))), Wait);
        Assert.Equal("app.hero.moved-in", cut.Find(".gb-moved-in").GetAttribute("data-tip"));
    }

    [Fact]
    public async Task An_app_is_unpinned_and_pinned_again_from_its_More_menu_and_a_pin_that_cant_be_saved_is_said()
    {
        await using var page = new PageRig();
        var cut = Shown(page, "gb-orb");

        await PickAsync(page, cut, "Unpin from the menu");
        cut.WaitForAssertion(() => Assert.Equal((Severity.Success, "Unpinned orb."), page.Said[^1]), Wait);
        Assert.False((await page.Rig.RowAsync(a => a.Id == page.Rig.OrbId))!.Pinned);
        await PickAsync(page, cut, "Pin to the menu");
        cut.WaitForAssertion(() => Assert.Equal((Severity.Success, "Pinned orb to the menu."), page.Said[^1]), Wait);
        Assert.True((await page.Rig.RowAsync(a => a.Id == page.Rig.OrbId))!.Pinned);

        await RefuseWritesAsync(page, "Apps");
        await PickAsync(page, cut, "Unpin from the menu");
        cut.WaitForAssertion(() => Assert.Equal(Severity.Error, page.Said[^1].Severity), Wait);
        Assert.True((await page.Rig.RowAsync(a => a.Id == page.Rig.OrbId))!.Pinned);
    }

    [Fact]
    public async Task An_app_whose_container_is_gone_is_forgotten_only_after_asking_and_a_forget_that_fails_is_said()
    {
        await using var page = new PageRig();
        var ghost = await page.Rig.AddAsync(new AppDefinition { Name = "ghost", Slug = "ghost", Container = "ghost", Source = AppSource.Existing, CurrentImage = "acme/ghost:1" });
        var cut = Shown(page, "ghost");
        Assert.Contains("Its container is gone", PageRig.Text(cut.Find(".gb-banner")));
        Assert.Contains("ghost was removed outside Gitberth.", PageRig.Text(cut.Find(".gb-banner")));

        // Cancelled: it stays.
        await AnswerAsync(page, PageRig.Button(cut.Find(".gb-banner"), "Forget…"), "Forget ghost?", "Cancel");
        Assert.NotNull(await page.Rig.RowAsync(a => a.Id == ghost));

        // Its record can't be deleted: said, and it stays.
        await RefuseWritesAsync(page, "Apps");
        await AnswerAsync(page, PageRig.Button(cut.Find(".gb-banner"), "Forget…"), "No container, volume or image is touched", "Forget it");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.NotNull(await page.Rig.RowAsync(a => a.Id == ghost));
        Assert.False(PageRig.Button(cut.Find(".gb-banner"), "Forget…").HasAttribute("disabled"));

        // Forgotten: said, and back to Apps.
        await SqlAsync(page, "DROP TRIGGER \"refuse_INSERT_Apps\"; DROP TRIGGER \"refuse_UPDATE_Apps\"; DROP TRIGGER \"refuse_DELETE_Apps\";");
        await AnswerAsync(page, PageRig.Button(cut.Find(".gb-banner"), "Forget…"), "Forget ghost?", "Forget it");
        Assert.Equal((Severity.Success, "Forgot ghost."), page.Said[^1]);
        Assert.EndsWith("/apps", page.Nav.Uri);
        Assert.Null(await page.Rig.RowAsync(a => a.Id == ghost));
    }

    [Fact]
    public async Task When_Gitberths_settings_cant_be_read_the_page_says_so()
    {
        await using var page = new PageRig();
        await SqlAsync(page, "PRAGMA foreign_keys=OFF; ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\";");
        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb"));

        cut.WaitForAssertion(() => Assert.Contains(page.Said, s => s.Severity == Severity.Error && s.Text.Contains("no such table: Settings")), Wait);
    }

    // ---- helpers ----

    private static IRenderedComponent<AppPageView> Shown(PageRig page, string key)
    {
        var cut = page.Show<AppPageView>(p => p.Add(x => x.Key, key));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[aria-label='More actions']")), Wait);
        return cut;
    }

    // The More menu opened, and one of its items picked.
    private static async Task PickAsync(PageRig page, IRenderedComponent<AppPageView> cut, string item)
    {
        await cut.Find("button[aria-label='More actions']").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Contains(page.Layer.FindAll(".mud-popover-open .mud-menu-item"), i => PageRig.Text(i) == item), Wait);
        await page.Layer.FindAll(".mud-popover-open .mud-menu-item").First(i => PageRig.Text(i) == item).ClickAsync(new MouseEventArgs());
    }

    // A click that asks first (a MudBlazor message box): the question shows, it's answered, and the click finishes.
    private static async Task AnswerAsync(PageRig page, IElement button, string question, string answer)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains(question, PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await PageRig.Button(page.Layer, answer).PressAsync();
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-dialog")), Wait);
    }

    private static async Task SqlAsync(PageRig page, string sql)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    // The database refuses every change to the table from now on, as a full disk would; it reads as before.
    private static Task RefuseWritesAsync(PageRig page, string table) => SqlAsync(page,
        string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on =>
            $"CREATE TRIGGER \"refuse_{on}_{table}\" BEFORE {on} ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;")));
}
