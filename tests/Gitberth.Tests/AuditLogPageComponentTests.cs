using AngleSharp.Dom;
using Bunit;
using Gitberth.Audit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using AuditLogService = Gitberth.Audit.AuditLog;
using AuditPage = Gitberth.Components.Pages.AuditLog;

namespace Gitberth.Tests;

/// <summary>
/// The audit log page as someone uses it: searched as they type (once they pause), filtered by time, who, app, area and
/// outcome from its menus, with no match said and everything shown again; an entry opened beside the list with who, from
/// where, what changed and what it follows, and closed by Escape, its scrim or a link to its app's changes; and a log
/// on file: its skeleton while it writes, a page more of it, its integrity checked (intact, then changed, with the entry
/// shown), and what the page says when the file can't be read.
/// </summary>
public sealed class AuditLogPageComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly AuditActor Admin = AuditActor.User("admin", "10.1.1.20");

    [Fact]
    public async Task The_log_is_searched_as_one_types_and_filtered_by_time_who_app_area_and_outcome_and_shown_whole_again()
    {
        await using var page = new PageRig();
        Seed(page.Audit);
        var cut = Shown(page);
        Assert.Equal(6, Rows(cut).Count);
        Assert.StartsWith("6 entries in the last 7 days", PageRig.Text(cut.Find(".audit-meta")));

        // Typing searches once it pauses: what was typed before the pause isn't searched on its own.
        var early = cut.Find("input[type=search]").TypeAsync("kanb");
        await cut.Find("input[type=search]").TypeAsync("kanban");
        await early.WaitAsync(Wait);
        Assert.EndsWith("/audit?q=kanban", page.Nav.Uri);
        Assert.DoesNotContain(page.Nav.History, h => h.Uri.EndsWith("q=kanb", StringComparison.Ordinal));
        cut.WaitForAssertion(() => Assert.Equal(["admin changed Kanban's ports."], Summaries(cut)), Wait);
        Assert.Equal("kanban", cut.Find("input[type=search]").GetAttribute("value"));
        Assert.StartsWith("1 entry in the last 7 days that match", PageRig.Text(cut.Find(".audit-meta")));
        await PageRig.Button(cut, "Clear").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(6, Rows(cut).Count), Wait);
        Assert.Empty(cut.FindAll(".audit-filters button")
            .Where(b => b.TextContent.Trim() == "Clear"));

        // The whole log, by its time range.
        await PageRig.Button(cut, "All").PressAsync();
        Assert.EndsWith("/audit?range=all", page.Nav.Uri);
        cut.WaitForAssertion(() => Assert.StartsWith("6 entries in the whole log", PageRig.Text(cut.Find(".audit-meta"))), Wait);

        // Who: everyone in the log is offered (Docker as outside Gitberth); one person's changes, then anyone's again.
        await cut.Find("button.gb-filterbtn[data-tip='audit.filter.who']").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Contains("Outside Gitberth Docker", Items(page)), Wait);
        Assert.Equal(["Anyone", "admin Person", "root Person"], Items(page).Where(i => i is "Anyone" or "admin Person" or "root Person").ToList());
        await Item(page, "admin Person").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal(3, Rows(cut).Count), Wait);
        Assert.Equal("Who: admin", Filter(cut, "audit.filter.who"));
        await PickAsync(page, cut, "audit.filter.who", "Anyone");
        cut.WaitForAssertion(() => Assert.Equal(6, Rows(cut).Count), Wait);
        Assert.Equal("Who", Filter(cut, "audit.filter.who"));

        // App: one app's changes, then every app's.
        await PickAsync(page, cut, "audit.filter.app", "Kanban kanban");
        cut.WaitForAssertion(() => Assert.Equal(["admin changed Kanban's ports."], Summaries(cut)), Wait);
        Assert.Equal("App: Kanban", Filter(cut, "audit.filter.app"));
        await PickAsync(page, cut, "audit.filter.app", "Every app");
        cut.WaitForAssertion(() => Assert.Equal(6, Rows(cut).Count), Wait);

        // Area: the sign-ins, then everything.
        await PickAsync(page, cut, "audit.filter.area", "Sign-ins");
        cut.WaitForAssertion(() => Assert.Equal(["A sign-in as root was refused."], Summaries(cut)), Wait);
        Assert.Equal("Area: Sign-ins", Filter(cut, "audit.filter.area"));
        await PickAsync(page, cut, "audit.filter.area", "Everything");
        cut.WaitForAssertion(() => Assert.Equal(6, Rows(cut).Count), Wait);

        // Outcome: each is offered by its name; the failed ones, then any.
        await PickAsync(page, cut, "audit.filter.outcome", "Failed");
        cut.WaitForAssertion(() => Assert.Equal(["orb's deploy failed: the build broke."], Summaries(cut)), Wait);
        Assert.Equal("Outcome: Failed", Filter(cut, "audit.filter.outcome"));
        await cut.Find("button.gb-filterbtn[data-tip='audit.filter.outcome']").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Equal(["Any outcome", "Done", "Failed", "Refused"], Items(page)), Wait);
        await Item(page, "Any outcome").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal(6, Rows(cut).Count), Wait);

        // Filters nothing matches: said, and everything shown again from there.
        await PickAsync(page, cut, "audit.filter.outcome", "Refused");
        await PickAsync(page, cut, "audit.filter.area", "Deploys");
        cut.WaitForAssertion(() => Assert.Contains("No entries match", PageRig.Text(cut.Find(".gb-card"))), Wait);
        Assert.Contains("Nothing in the whole log matches these filters.", PageRig.Text(cut.Find(".gb-card")));
        await PageRig.Button(cut, "Show everything").PressAsync();
        Assert.EndsWith("/audit?range=all", page.Nav.Uri);
        cut.WaitForAssertion(() => Assert.Equal(6, Rows(cut).Count), Wait);
    }

    [Fact]
    public async Task An_entry_opens_beside_the_list_with_who_where_what_changed_and_what_it_follows_and_closes_by_Escape_or_its_scrim()
    {
        await using var page = new PageRig();
        Seed(page.Audit);
        var cut = Shown(page);
        var panel = () => cut.Find("aside.audit-panel");

        // The failed deploy: its outcome, Gitberth through the repo watcher, its app, and its deploy.
        await Row(cut, "orb's deploy failed: the build broke.").ClickAsync(new MouseEventArgs());
        Assert.Equal("app.deploy.failed", cut.Find(".audit-panel-kicker").TextContent);
        Assert.Equal("Failed", PageRig.Text(cut.Find(".audit-panel .gb-pill2")));
        Assert.Contains("Through the repo watcher", PageRig.Text(panel()));
        Assert.Equal("Deploy #7 and its log", PageRig.Text(cut.Find(".audit-panel a[href='apps/1/deployments/7']")));

        // Another key leaves it open; Escape closes it.
        await panel().KeyDownAsync(new KeyboardEventArgs { Key = "Tab" });
        Assert.Single(cut.FindAll("aside.audit-panel"));
        await panel().KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll("aside.audit-panel"));

        // A person's change to an app: from where, what changed, and a link to all the app's changes, which closes it.
        await Row(cut, "admin changed Kanban's ports.").ClickAsync(new MouseEventArgs());
        Assert.Contains("From 10.1.1.20", PageRig.Text(panel()));
        Assert.Equal(["Port 3000 3001"], cut.FindAll(".audit-changes-row").Select(PageRig.Text).ToList());
        Assert.Equal("Done", PageRig.Text(cut.Find(".audit-panel .gb-pill2")));
        await cut.Find(".audit-panel a[href='audit?range=all&app=kanban']").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("aside.audit-panel"));

        // An app named without its container: its name alone. Closed by its scrim.
        await Row(cut, "Renamed the app web.").ClickAsync(new MouseEventArgs());
        Assert.Contains("App web", PageRig.Text(panel()));
        Assert.Empty(cut.FindAll(".audit-panel a[href^='apps/']"));
        await cut.Find(".audit-scrim").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("aside.audit-panel"));

        // A change that follows something other than a deploy: what it follows; a refused one says so.
        await Row(cut, "Added Forgejo at git.example.com.").ClickAsync(new MouseEventArgs());
        Assert.Contains("Follows token-check-1", PageRig.Text(panel()));
        Assert.Contains("Target Forgejo at git.example.com", PageRig.Text(panel()));
        await Row(cut, "A sign-in as root was refused.").ClickAsync(new MouseEventArgs());
        Assert.Equal("Refused", PageRig.Text(cut.Find(".audit-panel .gb-pill2")));
        Assert.Contains("on", Row(cut, "A sign-in as root was refused.").ClassList);
    }

    [Fact]
    public async Task A_log_on_file_shows_its_skeleton_while_it_writes_a_page_more_its_integrity_and_says_when_it_cant_be_read()
    {
        await using var page = new PageRig();
        TaskCompletionSource? hold = null;
        using var log = new AuditLogService(page.Rig.Options, NullLogger<AuditLogService>.Instance) { BeforeBatch = () => hold?.Task ?? Task.CompletedTask };
        page.Services.AddSingleton(log);
        for (var i = 1; i <= 204; i++)
            log.Record(new AuditEntry("settings.changed", $"Changed setting {i}.") { Actor = Admin, Target = $"setting {i}" });
        Assert.True(await log.FlushAsync(Wait));

        // An entry still being written when the page opens: its skeleton shows until it's in.
        hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log.Record(new AuditEntry("auth.signin", "admin signed in from 10.1.1.20.") { Actor = Admin, Target = "admin" });
        var cut = page.Show<AuditPage>();
        Assert.Equal(6, cut.FindAll(".audit-row--skel").Count);
        hold.SetResult();
        cut.WaitForAssertion(() => Assert.Equal(100, Rows(cut).Count), Wait);
        Assert.Equal("admin signed in from 10.1.1.20.", Summaries(cut)[0]);
        Assert.Equal("Showing 100 entries of 205, newest first.", PageRig.Text(cut.Find(".audit-foot > span")));

        // A page more.
        await PageRig.Button(cut, "Load more").PressAsync();
        Assert.Equal(200, Rows(cut).Count);
        Assert.Equal("Showing 200 entries of 205, newest first.", PageRig.Text(cut.Find(".audit-foot > span")));

        // Its integrity: intact, said until dismissed.
        await PageRig.Button(cut, "Check the log's integrity").PressAsync();
        Assert.Equal("The audit log is intact All 205 entries are as they were recorded, and none is missing. Each entry's hash covers the one before it, so any change or gap would show.",
            PageRig.Text(cut.Find(".gb-banner")));
        await cut.Find(".gb-banner button[aria-label=Dismiss]").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll(".gb-banner"));

        // An entry changed in the file: said, and the entry shown from the banner.
        await SqlAsync(log, "UPDATE entries SET summary = 'Changed nothing.' WHERE id = 150");
        await PageRig.Button(cut, "Check the log's integrity").PressAsync();
        Assert.Equal("The audit log was changed Entry 150 was changed after it was recorded. Entries from there on can't be trusted as recorded.",
            PageRig.Text(cut.Find(".gb-banner .gb-grow")));
        await PageRig.Button(cut.Find(".gb-banner"), "Show entry 150").PressAsync();
        Assert.Equal("Changed setting 150.", cut.Find("#audit-panel-t").TextContent);

        // The file can't be read: a page more, the check, the list and an entry linked to say so.
        await SqlAsync(log, "ALTER TABLE entries RENAME TO entries_gone");
        await PageRig.Button(cut, "Load more").PressAsync();
        Assert.Equal((Severity.Error, "The audit log couldn't be read: SQLite Error 1: 'no such table: entries'."), page.Said[^1]);
        Assert.Equal(200, Rows(cut).Count);
        Assert.False(PageRig.Button(cut, "Load more").HasAttribute("disabled"));
        await PageRig.Button(cut, "Check the log's integrity").PressAsync();
        Assert.Equal((Severity.Error, "The log couldn't be checked: SQLite Error 1: 'no such table: entries'."), page.Said[^1]);
        var said = page.Said.Count;
        page.Nav.NavigateTo("audit?range=all&entry=3");
        cut.WaitForAssertion(() => Assert.Equal(said + 2, page.Said.Count), Wait);
        Assert.All(page.Said.Skip(said), s => Assert.Equal((Severity.Error, "The audit log couldn't be read: SQLite Error 1: 'no such table: entries'."), s));
        Assert.Equal(200, Rows(cut).Count);
    }

    [Fact]
    public async Task An_entry_stored_while_the_page_reads_the_log_is_listed_once_and_only_later_ones_are_new()
    {
        await using var page = new PageRig();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var log = new AuditLogService(page.Rig.Options, NullLogger<AuditLogService>.Instance) { BeforeBatch = () => hold.Task };
        page.Services.AddSingleton(log);

        // Recorded as the page opens, and stored while it reads the log (its query waits for the writer): in the list,
        // and not counted as new on top of it.
        log.Record(new AuditEntry("auth.signin", "admin signed in from 10.1.1.20.") { Actor = Admin, Target = "admin" });
        var cut = page.Show<AuditPage>();
        Assert.Equal(6, cut.FindAll(".audit-row--skel").Count);
        hold.SetResult();
        cut.WaitForAssertion(() => Assert.Equal(["admin signed in from 10.1.1.20."], Summaries(cut)), Wait);
        Assert.Empty(cut.FindAll(".audit-fresh"));

        // One recorded after: counted as new, and listed once asked; then nothing is new.
        log.Record(new AuditEntry("settings.changed", "Changed setting 1.") { Actor = Admin, Target = "setting 1" });
        cut.WaitForAssertion(() => Assert.Equal("1 new entry: show", PageRig.Text(cut.Find(".audit-fresh"))), Wait);
        await cut.Find(".audit-fresh").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal(["Changed setting 1.", "admin signed in from 10.1.1.20."], Summaries(cut)), Wait);
        Assert.Empty(cut.FindAll(".audit-fresh"));
    }

    // ---- helpers ----

    // Six changes of the week, oldest first: a person's to an app, Docker's outside Gitberth, a failed deploy, a refused
    // sign-in, a Git host added (following a token check), and an app named without its container.
    private static void Seed(AuditLogService log)
    {
        log.Record(new AuditEntry("app.settings.changed", "admin changed Kanban's ports.")
        {
            Actor = Admin, AppId = 2, AppName = "Kanban", Container = "kanban", Changes = [new AuditChange("Port", "3000", "3001")],
        });
        log.Record(new AuditEntry("docker.container.started", "sample-index was started outside Gitberth.") { Actor = AuditActor.Outside, Container = "sample-index" });
        log.Record(new AuditEntry("app.deploy.failed", "orb's deploy failed: the build broke.")
        {
            Actor = AuditActor.System(AuditVia.Watcher), Outcome = AuditOutcome.Failed, AppId = 1, AppName = "orb", Container = "orb", Correlation = "deployment:7",
        });
        log.Record(new AuditEntry("auth.signin.refused", "A sign-in as root was refused.") { Actor = AuditActor.User("root", "10.1.1.99"), Outcome = AuditOutcome.Denied, Target = "root" });
        log.Record(new AuditEntry("settings.githosts.saved", "Added Forgejo at git.example.com.") { Actor = Admin, Target = "Forgejo at git.example.com", Correlation = "token-check-1" });
        log.Record(new AuditEntry("app.renamed", "Renamed the app web.") { Actor = Admin, AppName = "web" });
    }

    private static IRenderedComponent<AuditPage> Shown(PageRig page)
    {
        var cut = page.Show<AuditPage>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".audit-row--skel")), Wait);
        return cut;
    }

    private static List<IElement> Rows(IRenderedComponent<AuditPage> cut) => [.. cut.FindAll("button.audit-row")];

    private static List<string> Summaries(IRenderedComponent<AuditPage> cut) => cut.FindAll("button.audit-row .audit-sentence").Select(s => s.TextContent).ToList();

    private static IElement Row(IRenderedComponent<AuditPage> cut, string summary) =>
        cut.FindAll("button.audit-row").Single(r => r.QuerySelector(".audit-sentence")!.TextContent == summary);

    private static string Filter(IRenderedComponent<AuditPage> cut, string tip) => PageRig.Text(cut.Find($"button.gb-filterbtn[data-tip='{tip}']"));

    // The open menu's items, as they read.
    private static List<string> Items(PageRig page) => page.Layer.FindAll(".mud-popover-open .mud-menu-item").Select(PageRig.Text).ToList();

    private static IElement Item(PageRig page, string text) => page.Layer.FindAll(".mud-popover-open .mud-menu-item").First(i => PageRig.Text(i) == text);

    // A filter's menu opened from its button, and one of its items picked.
    private static async Task PickAsync(PageRig page, IRenderedComponent<AuditPage> cut, string tip, string item)
    {
        await cut.Find($"button.gb-filterbtn[data-tip='{tip}']").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Contains(item, Items(page)), Wait);
        await Item(page, item).ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-popover-open .mud-menu-item")), Wait);
    }

    // The log's file changed behind its back.
    private static async Task SqlAsync(AuditLogService log, string sql)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = log.FilePath, Pooling = false }.ToString());
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
