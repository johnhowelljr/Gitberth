using AngleSharp.Dom;
using Bunit;
using Gitberth.Data;
using Gitberth.Images;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using AppsPage = Gitberth.Components.Pages.Apps;

namespace Gitberth.Tests;

/// <summary>
/// The Apps page as someone uses it: a big name group folded into stacks by runtime (each foldable, the group too), the
/// list sorted by a column's heading or the picker, either way round, filtered by source, status and search (with no
/// match said and every app shown again); apps in trouble said, shown on asking or put away, a group's stopped apps
/// started together after asking, an app started from its row; an address's filter; and what the page says when Docker,
/// the database or the disk can't be read.
/// </summary>
public sealed class AppsPageComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_big_group_folds_into_stacks_and_the_list_sorts_by_a_heading_or_the_picker_and_filters_by_source_status_and_search()
    {
        await using var page = new PageRig();
        Samples(page);
        page.Nav.NavigateTo("apps");
        var cut = Shown(page);

        // sample-*: twelve apps, in stacks by runtime (the biggest first, the ones without a runtime last).
        Assert.Equal(["Node.js", "Bun", "Python", "Go", "Java and Kotlin", "Static", "Other"], cut.FindAll(".gb-sub-grp b").Select(b => b.TextContent).ToList());
        Assert.Contains("sample-*", cut.FindAll(".gb-grp-title").Select(t => PageRig.Text(t)).First(t => t.StartsWith("sample-*", StringComparison.Ordinal)));
        Assert.Matches(@"^sample-\* Name prefix 12 apps 7 running 5 stopped 1 in trouble", PageRig.Text(Group(cut, "sample-*")));
        var rows = () => cut.FindAll("[aria-label='Apps'] .gb-arow:not(.gb-arow-head)").Count;
        var all = rows();

        // A stack folds and opens; so does the whole group.
        await cut.Find("button[aria-label='Fold Node.js']").ClickAsync(new MouseEventArgs());
        Assert.Equal(all - 4, rows());
        await cut.Find("button[aria-label='Open Node.js']").ClickAsync(new MouseEventArgs());
        Assert.Equal(all, rows());
        await cut.Find("button[aria-label='Fold sample-*']").ClickAsync(new MouseEventArgs());
        Assert.Equal(all - 12, rows());
        Assert.Empty(cut.FindAll(".gb-sub-grp"));
        await cut.Find("button[aria-label='Open sample-*']").ClickAsync(new MouseEventArgs());
        Assert.Equal(all, rows());

        // Sorted by a heading: its own way first, then the other; the order goes in the address.
        await Heading(cut, "Memory").ClickAsync(new MouseEventArgs());
        Assert.EndsWith("/apps?sort=memory&dir=desc", page.Nav.Uri);
        Assert.Equal("descending", Heading(cut, "Memory").ParentElement!.GetAttribute("aria-sort"));
        await Heading(cut, "Memory").ClickAsync(new MouseEventArgs());
        Assert.EndsWith("/apps?sort=memory&dir=asc", page.Nav.Uri);
        Assert.Equal("ascending", Heading(cut, "Memory").ParentElement!.GetAttribute("aria-sort"));
        // The picker, and the button beside it that turns the order round.
        await cut.Find("#gb-sortby").ChangeToAsync("Name");
        Assert.EndsWith("/apps?sort=name&dir=asc", page.Nav.Uri);
        Assert.Equal("Name", cut.Find("#gb-sortby").GetAttribute("value"));
        await cut.Find("button.gb-sortdir").ClickAsync(new MouseEventArgs());
        Assert.EndsWith("/apps?sort=name&dir=desc", page.Nav.Uri);
        Assert.Equal("Name, descending: reverse", cut.Find("button.gb-sortdir").GetAttribute("aria-label"));
        await cut.Find("#gb-sortby").ChangeToAsync("");
        Assert.EndsWith("/apps", page.Nav.Uri);
        Assert.Empty(cut.FindAll("button.gb-sortdir"));

        // By source: each source with its count; only the Git apps, then every source again.
        await cut.Find("button.gb-filterbtn[data-tip='apps.source-filter']").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Contains("Git 2", Items(page)), Wait);
        Assert.True(Item(page, "Upload 0").ClassList.Contains("mud-disabled") || Item(page, "Upload 0").HasAttribute("disabled")
            || Item(page, "Upload 0").GetAttribute("aria-disabled") == "true");
        await Item(page, "Git 2").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal(2, rows()), Wait);
        Assert.Equal("Source: Git", PageRig.Text(cut.Find("button.gb-filterbtn[data-tip='apps.source-filter']")));
        page.Layer.WaitForAssertion(() => Assert.Contains("Every source", Items(page)), Wait);
        await Item(page, "Every source").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal(all, rows()), Wait);

        // By status: the stopped ones.
        var stopped = () => cut.FindAll("[aria-label='Show'] button[role=radio]").Single(b => PageRig.Text(b) == "Stopped 6");
        await stopped().PressAsync();
        Assert.Equal("true", stopped().GetAttribute("aria-checked"));
        Assert.True(rows() < all);

        // A search nothing matches: said, with a way to make an app from it, and every app shown again.
        await cut.Find("#gb-apps-search").TypeAsync("zzz");
        Assert.Contains("No apps match “zzz”", PageRig.Text(cut.Find(".gb-card")));
        Assert.Equal("apps/new?image=zzz", cut.Find(".gb-card a[href^='apps/new']").GetAttribute("href"));
        await PageRig.Button(cut, "Show every app").PressAsync();
        Assert.Equal(all, rows());
        Assert.Equal("", cut.Find("#gb-apps-search").GetAttribute("value") ?? "");
    }

    [Fact]
    public async Task Apps_in_trouble_are_said_and_shown_on_asking_and_a_groups_stopped_apps_start_together_after_asking()
    {
        await using var page = new PageRig();
        Samples(page);
        var cut = Shown(page);

        // In trouble: said until put away.
        var banner = () => cut.FindAll(".gb-banner").Where(b => PageRig.Text(b).Contains("in trouble")).ToList();
        Assert.Single(banner());
        await banner()[0].QuerySelector("button[aria-label=Dismiss]")!.ClickAsync(new MouseEventArgs());
        Assert.Empty(banner());

        // Shown on asking: only those, and the banner goes.
        var again = Shown(page);
        var trouble = again.FindAll(".gb-banner").Single(b => PageRig.Text(b).Contains("in trouble"));
        await PageRig.Button(trouble, PageRig.Text(trouble).Contains("1 app is") ? "Show it" : "Show them").PressAsync();
        Assert.Equal("true", again.FindAll("[aria-label='Show'] button[role=radio]").Single(b => PageRig.Text(b).StartsWith("Needs attention", StringComparison.Ordinal)).GetAttribute("aria-checked"));
        Assert.DoesNotContain(again.FindAll(".gb-banner"), b => PageRig.Text(b).Contains("in trouble"));

        // A group's stopped apps: started only after asking, one after another; one that won't start is said.
        var start = () => Group(cut, "sample-*").QuerySelectorAll("button").Single(b => b.TextContent.Trim().StartsWith("Start ", StringComparison.Ordinal));
        var count = int.Parse(start().TextContent.Trim().Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(count >= 2);
        await AnswerAsync(page, start(), $"Start {count} apps in sample-*?", "Cancel");
        Assert.DoesNotContain(page.Rig.Engine.Writes, w => w.StartsWith("docker start sample-", StringComparison.Ordinal));
        // Gitberth's database goes away while it asks: no app starts, and each says why.
        await AnswerAsync(page, start(), $"Start {count} apps in sample-*?", $"Start {count}", before: () => LoseAsync(page, "Apps"));
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        Assert.StartsWith("0 started. sample-", page.Said[^1].Text);
        Assert.Contains("no such table: Apps", page.Said[^1].Text);
        Assert.DoesNotContain(page.Rig.Engine.Writes, w => w.StartsWith("docker start sample-", StringComparison.Ordinal));
        await using (var db = page.Rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"AppsGone\" RENAME TO \"Apps\";");
        page.Rig.Engine.Failing["start sample-node-jobs"] = "Error response from daemon: port 3005 is taken";
        await AnswerAsync(page, start(), $"Start {count} apps in sample-*?", $"Start {count}");
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        Assert.StartsWith($"{count - 1} started. sample-node-jobs: ", page.Said[^1].Text);
        page.Rig.Engine.Failing.Clear();

        // One app started from its row.
        var row = cut.Find("button[aria-label='Start sample-node-jobs']");
        await row.ClickAsync(new MouseEventArgs());
        Assert.Equal((Severity.Success, "Started sample-node-jobs."), page.Said[^1]);
    }

    [Theory]
    [InlineData("running", "Running")]
    [InlineData("stopped", "Stopped")]
    [InlineData("attention", "Needs attention")]
    [InlineData("updates", "Updates")]
    public async Task The_address_says_which_apps_show(string show, string choice)
    {
        await using var page = new PageRig();
        using var kitDb = new ImageKit.Db();
        Updates(page, kitDb);
        await page.Rig.AddAsync(new ImageCheck { Reference = "docker.io/library/postgres:18", RemoteDigest = ImageKit.Digest('2'), CheckedAt = DateTime.UtcNow });
        page.Nav.NavigateTo($"apps?show={show}");
        var cut = Shown(page);

        Assert.Equal("true", cut.FindAll("[aria-label='Show'] button[role=radio]").Single(b => PageRig.Text(b).StartsWith(choice, StringComparison.Ordinal)).GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task What_Docker_the_database_or_the_disk_cant_say_is_said_and_the_list_shows_what_Gitberth_knows()
    {
        await using var page = new PageRig();
        // The disk can't be read: the strip goes without it.
        page.Services.AddSingleton(sp => new ImageService(sp.GetRequiredService<Gitberth.Docker.DockerApi>(), sp.GetRequiredService<RegistryService>(),
            sp.GetRequiredService<GitberthOptions>(), sp.GetRequiredService<IHttpClientFactory>(), NullLogger<ImageService>.Instance, sp.GetRequiredService<IDbContextFactory<GitberthDb>>())
        {
            ReadDisk = () => throw new UnauthorizedAccessException("The disk can't be read."),
        });
        // Docker doesn't answer.
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/containers/json", StringComparison.Ordinal)
            ? throw new HttpRequestException("Cannot connect to the Docker daemon at unix:///var/run/docker.sock.")
            : Task.CompletedTask;
        var cut = Shown(page);
        Assert.Contains("Docker can't be read", PageRig.Text(cut.Find(".gb-banner")));
        Assert.Contains("The list shows what Gitberth knows without it.", PageRig.Text(cut.Find(".gb-banner")));

        // Nor can Gitberth's own settings or apps be read.
        page.Rig.Engine.BeforeRequest = null;
        await LoseAsync(page, "Settings");
        await LoseAsync(page, "Apps");
        var broken = Shown(page);
        Assert.Contains("Docker can't be read", PageRig.Text(broken.Find(".gb-banner")));
    }

    // ---- helpers ----

    // sample-* grows to twelve: four Node.js apps (one stopped), two Python, one each of Go and Java, and a dead one with
    // no runtime in its name; with sample-index (static) and the two Bun apps already there.
    private static void Samples(PageRig page)
    {
        var engine = page.Rig.Engine;
        foreach (var name in new[] { "sample-node-api", "sample-node-web", "sample-node-cli", "sample-python-api", "sample-python-ml", "sample-go-api", "sample-java-api" })
            engine.AddLike("sample-index", name);
        engine.AddLike("sample-index", "sample-node-jobs", state: "exited");
        engine.AddLike("sample-index", "sample-misc", state: "dead");
    }

    // The update checks found a newer postgres:18 than the image postgres runs.
    private static void Updates(PageRig page, ImageKit.Db kitDb)
    {
        var engine = new ImageKit.Engine();
        engine.Add(ImageKit.Image(Gitberth.Network.ContainerPorts.Str(page.Rig.Engine.Inspect("postgres"), "Image"), ["postgres:18"], ["postgres@" + ImageKit.Digest('1')]));
        page.Rig.Updates = new UpdateService(new ImageKit.UpdateSteps(kitDb),
            new ImageService(engine, new RegistryService(page.Rig.Db, page.Rig.Protector, engine), page.Rig.Options, new ImageKit.NoHttp(), NullLogger<ImageService>.Instance, page.Rig.Db),
            page.Rig.Db, NullLogger<UpdateService>.Instance);
    }

    private static IRenderedComponent<AppsPage> Shown(PageRig page)
    {
        var cut = page.Show<AppsPage>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-alist .gb-skel")), Wait);
        return cut;
    }

    private static IElement Group(IRenderedComponent<AppsPage> cut, string title) =>
        cut.FindAll(".gb-grp").Single(g => PageRig.Text(g.QuerySelector(".gb-grp-title")!).StartsWith(title, StringComparison.Ordinal));

    private static IElement Heading(IRenderedComponent<AppsPage> cut, string label) =>
        cut.FindAll("button.gb-sorth").Single(b => b.TextContent.Trim() == label);

    private static List<string> Items(PageRig page) => page.Layer.FindAll(".mud-popover-open .mud-menu-item").Select(PageRig.Text).ToList();

    private static IElement Item(PageRig page, string text) => page.Layer.FindAll(".mud-popover-open .mud-menu-item").First(i => PageRig.Text(i) == text);

    // A click that asks first (a MudBlazor message box): the question shows, it's answered, and the click finishes.
    private static async Task AnswerAsync(PageRig page, IElement button, string question, string answer, Func<Task>? before = null)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains(question, PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        if (before is not null) await before();
        await PageRig.Button(page.Layer, answer).PressAsync();
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-dialog")), Wait);
    }

    // The table is gone: every read and change of it fails.
    private static async Task LoseAsync(PageRig page, string table)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync($"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");
    }
}
