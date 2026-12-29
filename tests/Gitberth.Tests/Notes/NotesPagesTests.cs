using Bunit;
using Gitberth.Audit;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Logs;
using Gitberth.Notes;
using Gitberth.Security;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using static Gitberth.Tests.PageSteps;
using AppPageView = Gitberth.Components.Pages.AppPage;

namespace Gitberth.Tests.Notes;

/// <summary>An app's notes on its page: the Notes tab, the Overview's card, the terminal's Save to Notes, and what fills them by itself.</summary>
public sealed class NotesPagesTests
{
    private const string Key = "ej_3kXbQ9vT2mZc7RpL";

    private static NotesService Notes(PageRig page) => page.Services.GetRequiredService<NotesService>();

    private static IRenderedComponent<AppPageView> Shown(PageRig page, string? tab, Who? person = null)
    {
        var cut = page.Show<AppPageView>(p =>
        {
            p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, tab);
            if (person is not null) p.AddCascadingValue(person);
        });
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button[aria-label='More actions']")), Wait);
        return cut;
    }

    private static string Row(IRenderedComponent<AppPageView> cut, string label) => PageRig.Text(cut.Find($"[data-signin='{label}']"));

    [Fact]
    public async Task What_an_app_prints_when_it_starts_is_on_its_notes_tab_hidden_until_its_shown()
    {
        await using var page = new PageRig();
        // As the log collector reads a new container's first lines.
        var watch = page.Services.GetRequiredService<SignInWatcher>().Begin(new LogSource("app:orb", "orb", "gb-orb"), DateTime.UtcNow)!;
        foreach (var line in new[] { "Listening on :3000", "Created the first user. Username: admin", "Password: x7Kq29LmPz" })
            Assert.True(watch.Read(new RawLine(LogStreamKind.Stdout, DateTime.UtcNow, line)));
        await watch.Saving;

        var cut = Shown(page, "notes");
        cut.WaitForAssertion(() => Assert.Contains("From its output", Row(cut, "Password")), Wait);
        Assert.Contains("admin", Row(cut, "User name"));
        Assert.DoesNotContain("x7Kq29LmPz", cut.Markup);
        await page.PressAsync(() => cut.Find("button[aria-label='Show Password']"));
        Assert.Contains("x7Kq29LmPz", Row(cut, "Password"));
        await page.PressAsync(() => cut.Find("button[aria-label='Hide Password']"));
        Assert.DoesNotContain("x7Kq29LmPz", cut.Markup);

        // Gitberth's own output and a database server's aren't read, and neither is what comes long after the start.
        var watcher = page.Services.GetRequiredService<SignInWatcher>();
        Assert.Null(watcher.Begin(new LogSource("ctr:gitberth", "gitberth", "gitberth", Own: true), DateTime.UtcNow));
        Assert.Null(watcher.Begin(new LogSource("app:orb/db:postgres", "orb", "gb-orb-postgres"), DateTime.UtcNow));
        Assert.False(watch.Read(new RawLine(LogStreamKind.Stdout, DateTime.UtcNow + SignInWatcher.For + TimeSpan.FromSeconds(5), "Password: later-one-55")));
    }

    [Fact]
    public async Task A_detail_is_added_changed_and_deleted_and_a_note_written_from_the_tab()
    {
        await using var page = new PageRig();
        var cut = Shown(page, "notes");
        cut.WaitForAssertion(() => Assert.Contains("Nothing's needed to sign in to orb", PageRig.Text(cut.Find("#gb-signin-card"))), Wait);

        // The click is done once its dialog closes.
        var adding = page.PressAsync(() => PageRig.Button(cut, "Add a detail"));
        page.Layer.WaitForAssertion(() => page.Layer.Find("#note-label"), Wait);
        await page.Layer.Find("#note-label").InputAsync("Sign-in key");
        await DialogButton(page, "Add").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Sign-in key has no value.", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await page.Layer.Find("#note-value").InputAsync(Key);
        await DialogButton(page, "Add").PressAsync();
        await adding;
        cut.WaitForAssertion(() => Assert.Contains("Added by", Row(cut, "Sign-in key")), Wait);
        Assert.Equal((Severity.Success, "Saved Sign-in key."), page.Said[^1]);

        // Edited without its value: the saved one isn't put on the page, and stays.
        var editing = page.PressAsync(() => cut.Find("button[aria-label='Edit Sign-in key']"));
        page.Layer.WaitForAssertion(() => Assert.Equal("", page.Layer.Find("#note-value").GetAttribute("value") ?? ""), Wait);
        await page.Layer.Find("#note-label").InputAsync("Admin key");
        await DialogButton(page, "Save").PressAsync();
        await editing;
        cut.WaitForAssertion(() => cut.Find("[data-signin='Admin key']"), Wait);
        Assert.Equal(Key, Assert.Single((await Notes(page).ReadAsync(page.Rig.OrbId))!.Details).Value);
        Assert.DoesNotContain(Key, cut.Markup);

        // A note, in Markdown.
        await page.PressAsync(() => PageRig.Button(cut, "Write a note"));
        await cut.Find("#gb-notes-text").InputAsync("A new key: `node cli.mjs key admin` <script>alert(1)</script>");
        await page.PressAsync(() => PageRig.Button(cut, "Save"));
        cut.WaitForAssertion(() => Assert.Equal("node cli.mjs key admin", cut.Find(".gb-notes-body code").TextContent), Wait);
        Assert.Empty(cut.FindAll(".gb-notes-body script"));

        // The Overview shows both.
        cut.Render(p => p.Add(x => x.Tab, null));
        cut.WaitForAssertion(() => cut.Find("[data-signin='Admin key']"), Wait);
        Assert.Contains("A new key:", PageRig.Text(cut.Find(".gb-notes-body--cut")));
        cut.Render(p => p.Add(x => x.Tab, "notes"));

        await AnswerAsync(page, () => cut.Find("button[aria-label='Delete Admin key']"), "Delete Admin key?", "Delete");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-signin='Admin key']")), Wait);
        Assert.Empty((await Notes(page).ReadAsync(page.Rig.OrbId))!.Details);
    }

    [Fact]
    public async Task A_note_being_written_stays_through_another_tab_and_leaving_the_app_asks_first()
    {
        await using var page = new PageRig();
        var cut = Shown(page, "notes");
        await page.PressAsync(() => PageRig.Button(cut, "Write a note"));
        await cut.Find("#gb-notes-text").InputAsync("Half a sente");
        cut.Render(p => p.Add(x => x.Tab, "logs"));
        cut.Render(p => p.Add(x => x.Tab, "notes"));
        cut.WaitForAssertion(() => Assert.Equal("Half a sente", cut.Find("#gb-notes-text").GetAttribute("value")), Wait);

        await AnswerAsync(page, () => PageRig.Button(cut, "Cancel"), "Discard what you wrote?", "Keep writing");
        Assert.Equal("Half a sente", cut.Find("#gb-notes-text").GetAttribute("value"));
        await AnswerAsync(page, () => PageRig.Button(cut, "Cancel"), "Discard what you wrote?", "Discard");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#gb-notes-text")), Wait);
    }

    [Fact]
    public async Task A_viewer_has_no_notes_tab_and_no_card()
    {
        await using var page = new PageRig();
        await Notes(page).SaveDetailAsync("gb-orb", null, new DetailInput("Sign-in key", Key));
        var viewer = Shown(page, null, new Who(5, "vic", UserRole.Viewer));
        Assert.Empty(viewer.FindAll("a[href$='/notes']"));
        Assert.Empty(viewer.FindAll("[data-signin]"));
        // Its address typed by hand shows the Overview.
        viewer.Render(p => p.Add(x => x.Tab, "notes"));
        Assert.Empty(viewer.FindAll("#gb-signin-card"));

        var developer = Shown(page, null, new Who(6, "dev", UserRole.Developer));
        developer.WaitForAssertion(() => developer.Find("[data-signin='Sign-in key']"), Wait);
        Assert.NotEmpty(developer.FindAll("a[href$='/notes']"));
    }

    [Fact]
    public async Task What_was_selected_in_the_terminal_is_saved_to_the_notes()
    {
        await using var page = new PageRig();
        page.JSInterop.Setup<string?>("gitberthTerminal.selection", _ => true).SetResult(Key + "\n");
        var view = (await page.Rig.Catalog.GetAsync("gb-orb", "10.1.1.80"))!;
        var cut = page.Show<AppTerminalTab>(p => p.Add(x => x.View, view));
        Assert.DoesNotContain(cut.FindAll("button"), b => PageRig.Text(b) == "Save to Notes");
        using (AuditScope.Begin(AuditActor.User("admin", "10.1.1.5")))
        {
            await PageRig.Button(cut, "Connect").PressAsync();
            await cut.InvokeAsync(() => cut.Instance.Connected());
            var saving = page.PressAsync(() => PageRig.Button(cut, "Save to Notes"));
            page.Layer.WaitForAssertion(() => Assert.StartsWith(Key, page.Layer.Find("#note-value").GetAttribute("value")), Wait);
            await page.Layer.Find("#note-label").InputAsync("Sign-in key");
            await DialogButton(page, "Add").PressAsync();
            await saving;
        }
        page.Layer.WaitForAssertion(() => Assert.Contains(page.Said, m => m.Text == "Saved Sign-in key. It's on the Notes tab."), Wait);
        Assert.Equal(Key, Assert.Single((await Notes(page).ReadAsync(page.Rig.OrbId))!.Details).Value);
    }

    [Fact]
    public async Task An_agent_saves_what_it_made_and_its_answer_never_holds_it()
    {
        await using var page = new PageRig();
        var saved = await page.OkAsync("save_app_notes", new
        {
            app = "orb", details = new object[] { new { name = "Sign-in key", value = Key }, new { name = "User name", value = "admin", hidden = false } }, text = "Another key: `node cli.mjs key admin`",
        });
        Assert.Equal("Saved Sign-in key, User name and the text.", saved.Str("message"));
        Assert.EndsWith("/apps/gb-orb/notes", saved.Str("page"));
        Assert.DoesNotContain(Key, saved.ToJsonString());
        var notes = (await Notes(page).ReadAsync(page.Rig.OrbId))!;
        Assert.Equal([("Sign-in key", true), ("User name", false)], notes.Details.Select(d => (d.Label, d.Secret)));
        Assert.Equal("Another key: `node cli.mjs key admin`", notes.Text);
        Assert.Equal((400, "Give details, text or both."), await page.RefusedAsync("save_app_notes", new { app = "orb" }));
    }

    [Fact]
    public async Task Check_for_updates_is_in_every_rows_menu_and_the_apps_own_but_not_a_viewers()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton(new GitClient(page.Rig.Options, page.Rig.Settings) { Runner = (_, _, _) => Task.FromResult(new ProcessResult(128, "", "fatal: repository not found")) });
        var summary = (await page.Rig.Catalog.GetAsync("gb-orb", "10.1.1.80"))!.Summary;
        var asked = 0;
        var row = page.Show<AppRow>(p => p.Add(x => x.App, summary).Add(x => x.OnCheckUpdates, () => asked++));
        await PickAsync(page, row.Find($"button[aria-label='Actions for {summary.Title}']"), "Check for updates");
        Assert.Equal(1, asked);
        var viewer = page.Show<AppRow>(p => p.Add(x => x.App, summary).Add(x => x.OnCheckUpdates, () => asked++).AddCascadingValue(new Who(5, "vic", UserRole.Viewer)));
        Assert.DoesNotContain("Check for updates", await PickAsync(page, viewer.Find($"button[aria-label='Actions for {summary.Title}']"), "Logs"));

        // The page's own, for an app built from a repo: looked up, and said.
        var cut = Shown(page, null);
        await PickAsync(page, () => cut.Find("button[aria-label='More actions']"), "Check for updates");
        cut.WaitForAssertion(() => Assert.Contains(page.Said, s => s.Text == "Checking orb for updates…"), Wait);
        cut.WaitForAssertion(() => Assert.Contains(page.Said, s => s.Text.StartsWith("Can't look for new commits: ", StringComparison.Ordinal) && s.Severity == Severity.Warning), Wait);
    }
}
