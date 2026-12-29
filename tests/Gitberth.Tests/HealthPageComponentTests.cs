using AngleSharp.Dom;
using Bunit;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Uptime;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using HealthPage = Gitberth.Components.Pages.Health;

namespace Gitberth.Tests;

/// <summary>
/// The Health page as someone uses it: every container with its state (healthy, unhealthy, starting, restarting, paused,
/// crashed by its events or its exit code, stopped, not started), its uptime from outside, its events and memory; the
/// busiest dozen first with the rest one click away, the stopped ones folded, found by name or ordered A to Z; a row opened
/// to its charts or its table, over another range; a container renamed (an app's name, or a title of its own), its stats
/// switched off and on again; and what the page says before its first reading, when Docker can't be read, and when a
/// link opens a container whose page can't scroll to it.
/// </summary>
public sealed class HealthPageComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private const string Scroll = "gitberth.scrollToId";

    [Fact]
    public async Task Every_container_shows_its_state_uptime_and_events_the_busiest_dozen_first_and_the_stopped_folded()
    {
        await using var page = new PageRig();
        var now = await SnapshotAsync(page);
        var cut = Shown(page);

        // The busiest dozen running containers first; the rest one click away.
        Assert.Equal("orb", Titles(cut)[0]);
        Assert.Equal(12, Titles(cut).Count);
        Assert.Equal("15 running · 4 stopped in the last 6 hours · 1 without stats", PageRig.Text(cut.Find(".gb-toolbar-right")));
        await PageRig.Button(cut, "Show the other 2").PressAsync();
        Assert.Equal(14, Titles(cut).Count);

        // Each one's state, from its status and events.
        Assert.Equal("Healthy", State(cut, "web-1"));
        Assert.Equal("Unhealthy", State(cut, "web-2"));
        Assert.Equal("Starting", State(cut, "web-3"));
        Assert.Equal("Restarting", State(cut, "web-4"));
        Assert.Equal("Paused", State(cut, "web-5"));
        Assert.Equal("1 deploy · 1 recreated · 2 restarts · 1 crash · 1 stop", PageRig.Text(Row(cut, "web-1").QuerySelector(".gb-c-ev")!));
        Assert.Equal("No restarts", PageRig.Text(Row(cut, "web-6").QuerySelector(".gb-c-ev")!));
        // Its uptime from outside: up, down, or not known yet.
        Assert.NotNull(Row(cut, "orb").QuerySelector(".gb-hc-uptime.gb-tone-good"));
        Assert.StartsWith("Down since ", Row(cut, "Kanban").QuerySelector(".gb-hc-uptime.gb-tone-critical")!.GetAttribute("data-tip-detail"));
        Assert.Equal("Not checked yet", Row(cut, "web").QuerySelector(".gb-hc-uptime.gb-tone-neutral")!.GetAttribute("data-tip-detail"));

        // The stopped ones, folded until asked for.
        Assert.Contains("4 containers with readings or events in the last 6 hours", PageRig.Text(cut.Find(".gb-alist")));
        Assert.Empty(cut.FindAll("#hc-title-old-err"));
        await cut.Find("button[aria-label='Show the stopped ones']").ClickAsync(new MouseEventArgs());
        Assert.Equal("Crashed (out of memory)", State(cut, "old-crash"));
        Assert.Equal("Exited (1)", State(cut, "old-err"));
        Assert.Equal("Stopped", State(cut, "old-stop"));
        Assert.Equal("Not started", State(cut, "new-one"));
        await cut.Find("button[aria-label='Fold the stopped ones']").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("#hc-title-old-err"));

        // Found by name (the stopped one opens with it), and in A to Z order.
        await cut.Find("input[aria-label='Find a container']").TypeAsync("old-");
        Assert.Equal(["old-crash", "old-err", "old-stop"], Titles(cut));
        await cut.Find("input[aria-label='Find a container']").TypeAsync("");
        await PageRig.Button(cut, "A to Z").PressAsync();
        Assert.Equal(["Kanban", "orb", "web", "web-1"], Titles(cut).Take(4).ToList());

        // A row opened: its charts with what it can't count (its network), its table, and back.
        await cut.Find("button[aria-label=\"Show web-1's charts\"]").ClickAsync(new MouseEventArgs());
        Assert.Contains("Uses the host's network, so Docker can't count its traffic separately.", PageRig.Text(Body(cut, "web-1")));
        await PageRig.Button(Body(cut, "web-1"), "As a table").PressAsync();
        Assert.Equal(6, Body(cut, "web-1").QuerySelectorAll(".gb-mini-table--events tbody tr").Length);
        await PageRig.Button(Body(cut, "web-1"), "Charts").PressAsync();
        Assert.Empty(Body(cut, "web-1").QuerySelectorAll("table"));
        await cut.Find("button[aria-label=\"Show web-2's charts\"]").ClickAsync(new MouseEventArgs());
        Assert.Contains("Has no network.", PageRig.Text(Body(cut, "web-2")));
        await cut.Find("button[aria-label=\"Show web-3's charts\"]").ClickAsync(new MouseEventArgs());
        Assert.Contains("Shares another container's network, so its traffic is counted there.", PageRig.Text(Body(cut, "web-3")));
        await cut.Find("button[aria-label=\"Hide web-3's charts\"]").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("#hc-body-web-3"));

        // Over 6 hours, then a stored range: a stopped one with nothing to show says so in its table.
        await PageRig.Button(cut, "6 hours").PressAsync();
        Assert.Contains("Last 6 hours", cut.Find(".gb-arow-head").TextContent);
        await cut.Find("button[aria-label='Show the stopped ones']").ClickAsync(new MouseEventArgs());
        await cut.Find("button[aria-label=\"Show old-stop's charts\"]").ClickAsync(new MouseEventArgs());
        await PageRig.Button(Body(cut, "old-stop"), "As a table").PressAsync();
        Assert.Equal("No readings in the last 6 hours", PageRig.Text(Body(cut, "old-stop").QuerySelector(".gb-chart-empty")!));
        await PageRig.Button(cut, "24 hours").PressAsync();
        Assert.StartsWith("No readings in ", PageRig.Text(Body(cut, "old-stop").QuerySelector(".gb-chart-empty")!));

        // The last minutes: a table of their readings, with the events of the last hour beside each name.
        await PageRig.Button(Body(cut, "web-1"), "As a table").PressAsync();
        int Rows() => Body(cut, "web-1").QuerySelectorAll(".gb-mini-table:not(.gb-mini-table--events) tbody tr").Length;
        await PageRig.Button(cut, "5 min").PressAsync();
        Assert.Equal(6, Rows());
        Assert.Contains("Last hour", cut.Find(".gb-arow-head").TextContent);
        Assert.Equal("No readings in the last 5 minutes", PageRig.Text(Body(cut, "old-stop").QuerySelector(".gb-chart-empty")!));
        await PageRig.Button(cut, "12 hours").PressAsync();
        Assert.Equal("No readings in the last 12 hours", PageRig.Text(Body(cut, "old-stop").QuerySelector(".gb-chart-empty")!));
        Assert.True(now <= DateTime.UtcNow);
    }

    [Fact]
    public async Task A_container_is_renamed_its_stats_are_switched_off_and_on_and_what_cant_be_saved_is_said()
    {
        await using var page = new PageRig();
        await SnapshotAsync(page);
        var cut = Shown(page);

        // An app: its name, everywhere (the same name changes nothing).
        await cut.Find("button[aria-label=\"Show orb's charts\"]").ClickAsync(new MouseEventArgs());
        await RenameAsync(page, PageRig.Button(Body(cut, "gb-orb"), "Rename"), "orb", "Save");
        Assert.Empty(page.Said);
        await RenameAsync(page, PageRig.Button(Body(cut, "gb-orb"), "Rename"), "Orbit", "Save");
        Assert.Equal((Severity.Success, "Renamed orb to Orbit."), page.Said[^1]);
        Assert.Equal("Orbit", (await page.Rig.RowAsync(a => a.Id == page.Rig.OrbId))!.Name);

        // Another container: a title of its own, cancelled first; the same title says nothing; cleared, its own name again.
        await cut.Find("button[aria-label=\"Show web-6's charts\"]").ClickAsync(new MouseEventArgs());
        await RenameAsync(page, PageRig.Button(Body(cut, "web-6"), "Rename"), "Web six", "Cancel");
        Assert.Single(page.Said);
        await RenameAsync(page, PageRig.Button(Body(cut, "web-6"), "Rename"), "Web six", "Save");
        Assert.Equal((Severity.Success, "web-6 is called Web six here now."), page.Said[^1]);
        Assert.Equal("Web six", cut.Find("#hc-title-web-6").TextContent);
        await RenameAsync(page, PageRig.Button(Body(cut, "web-6"), "Rename"), "Web six", "Save");
        Assert.Equal(2, page.Said.Count);
        await RenameAsync(page, PageRig.Button(Body(cut, "web-6"), "Rename"), "", "Save");
        Assert.Equal((Severity.Success, "web-6 shows its own name again."), page.Said[^1]);
        Assert.Contains(page.Audit.Entries, e => e.Action == "app.title.changed" && e.Summary == "web-6 is called Web six here now.");

        // Its stats switched off: it moves to the ones without stats, where they're switched on again.
        await cut.Find("#hc-gather-web-6 button[role=switch]").PressAsync();
        Assert.Equal((Severity.Info, "Stopped gathering stats for web-6. Its last 6 hours are kept."), page.Said[^1]);
        Assert.Equal("false", cut.Find("#hc-gather-web-6 button[role=switch]").GetAttribute("aria-checked"));
        Assert.Contains("web-6", PageRig.Text(cut.Find(".gb-feed-row:has(#hc-gather-web-6)")));
        await cut.Find("#hc-gather-web-6 button[role=switch]").PressAsync();
        Assert.Equal((Severity.Info, "Gathering stats for web-6 again."), page.Said[^1]);
        Assert.True(page.Services.GetRequiredService<HealthSettings>().IsGathered("web-6"));

        // The settings can't be saved: a title and the switch say so. (Back in the list, its charts are still open.)
        await RefuseWritesAsync(page, "Settings");
        Assert.NotNull(cut.Find("button[aria-label=\"Hide web-6's charts\"]"));
        await RenameAsync(page, PageRig.Button(Body(cut, "web-6"), "Rename"), "Web 6", "Save");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await cut.Find("#hc-gather-web-6 button[role=switch]").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.True(page.Services.GetRequiredService<HealthSettings>().IsGathered("web-6"));
    }

    [Fact]
    public async Task Before_the_first_reading_when_Docker_cant_be_read_and_when_a_link_opens_a_container_the_page_says_so()
    {
        await using var page = new PageRig();
        // Before the first reading: a skeleton.
        var waiting = page.Show<HealthPage>();
        Assert.NotEmpty(waiting.FindAll(".gb-skel"));

        // Docker can't be read before any reading: said, with where its socket should be.
        Publish(page, HealthSnapshot.Empty with { Error = "Can't reach the Docker engine at unix:///var/run/docker.sock: connection refused." });
        var broken = page.Show<HealthPage>();
        Assert.Contains("Can't reach the Docker engine at unix:///var/run/docker.sock: connection refused.", PageRig.Text(broken.Find(".gb-banner")));
        Assert.Contains("Is /var/run/docker.sock mounted into the Gitberth container?", PageRig.Text(broken.Find(".gb-banner")));
        Assert.Empty(broken.FindAll(".gb-skel"));

        // A link to one container opens its charts, though the browser can't scroll to it (or has gone).
        await SnapshotAsync(page);
        page.JSInterop.SetupVoid(Scroll, _ => true).SetException(new JSException("No such element"));
        page.Nav.NavigateTo("health#hc-title-web-1");
        var linked = page.Show<HealthPage>();
        Assert.NotEmpty(linked.FindAll("#hc-body-web-1"));
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == Scroll);
        page.JSInterop.SetupVoid(Scroll, _ => true).SetException(new JSDisconnectedException("The circuit went away."));
        page.Nav.NavigateTo("health#hc-title-web-2");
        var gone = page.Show<HealthPage>();
        Assert.NotEmpty(gone.FindAll("#hc-body-web-2"));

        // Gitberth's apps can't be read: the containers show under their own names.
        await LoseAsync(page, "Apps");
        var plain = page.Show<HealthPage>();
        Assert.NotEmpty(plain.FindAll("#hc-title-gb-orb"));
        Assert.Equal("gb-orb", plain.Find("#hc-title-gb-orb").TextContent);
    }

    [Fact]
    public async Task A_row_that_changes_place_is_moved_with_its_open_charts_not_drawn_anew()
    {
        await using var page = new PageRig();
        var now = DateTime.UtcNow;
        IReadOnlyList<StatsPoint> Points(double cpu, DateTime at) => [.. Enumerable.Range(0, 6).Select(i => new StatsPoint(at.AddSeconds(-5 * (5 - i)), cpu, 1000, 2000, 64 << 20))];
        ContainerHealth Running(string name, double cpu, DateTime at) =>
            new(name, $"acme/{name}:1", "running", "Up 3 hours", null, "bridge", true, 64UL << 20, 256UL << 20, Points(cpu, at), Points(cpu, at), [], []);
        // Stopped ten minutes ago, with its readings from before.
        ContainerHealth Stopped(string name) => new(name, $"acme/{name}:1", "exited", "Exited (0) 10 minutes ago", null, "bridge", true, null, null,
            Points(0, now.AddMinutes(-10)), Points(0, now.AddMinutes(-10)), [], []);
        void Sample(DateTime at, double load, params string[] stopped)
        {
            Publish(page, new HealthSnapshot(at, null, new DockerHostInfo("ct101", 4, 8UL << 30, "28.5.1"),
                [Running("calm", 0.2, at), Running("load", load, at), .. stopped.Select(Stopped)]));
            // As the sampler tells an open page.
            ((Action?)typeof(ContainerStatsCollector).GetField(nameof(ContainerStatsCollector.Updated), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(page.Rig.Stats))?.Invoke();
        }

        // Busiest first: calm (0.2%) above load (0.1%), with calm's charts open; the stopped old-b's charts open too.
        Sample(now, 0.1, "old-b");
        var cut = Shown(page);
        Assert.Equal(["calm", "load"], Titles(cut));
        await cut.Find("button[aria-label=\"Show calm's charts\"]").ClickAsync(new MouseEventArgs());
        await cut.Find("button[aria-label='Show the stopped ones']").ClickAsync(new MouseEventArgs());
        await cut.Find("button[aria-label=\"Show old-b's charts\"]").ClickAsync(new MouseEventArgs());
        var calm = ChartsOf(cut, "calm");
        var oldB = ChartsOf(cut, "old-b");
        Assert.Equal(3, calm.Count);
        Assert.Equal(3, oldB.Count);

        // load gets busy and overtakes calm, and another stopped container comes before old-b: both rows change place and
        // keep their charts, the same ones (in a browser: their readings, an open reading and a chart's focus stay).
        Sample(now.AddSeconds(5), 60, "old-a", "old-b");
        cut.WaitForAssertion(() => Assert.Equal(["load", "calm", "old-a", "old-b"], Titles(cut)), Wait);
        Assert.Equal(calm, ChartsOf(cut, "calm"));
        Assert.Equal(oldB, ChartsOf(cut, "old-b"));
        Assert.Contains("open", Row(cut, "calm").ClassList);

        // load rests again: calm is first again, with the same charts still.
        Sample(now.AddSeconds(10), 0, "old-a", "old-b");
        cut.WaitForAssertion(() => Assert.Equal(["calm", "load", "old-a", "old-b"], Titles(cut)), Wait);
        Assert.Equal(calm, ChartsOf(cut, "calm"));
    }

    // A container's charts (the components themselves), by the title they're drawn for.
    private static List<Gitberth.Components.Shared.TimeChart> ChartsOf(IRenderedComponent<HealthPage> cut, string title) =>
        [.. cut.FindComponents<Gitberth.Components.Shared.TimeChart>().Select(c => c.Instance).Where(c => c.Subject == title)];

    // ---- helpers ----

    // The readings: orb (busiest), Kanban and web as apps, eleven more running (healthy, unhealthy, starting, restarting,
    // paused, one with every kind of event), four stopped, and one whose stats aren't gathered; orb's uptime checks pass,
    // Kanban's fail, web hasn't been checked.
    private static async Task<DateTime> SnapshotAsync(PageRig page)
    {
        var now = DateTime.UtcNow;
        if (await page.Rig.RowAsync(a => a.Slug == "web") is null)
            await page.Rig.AddAsync(new AppDefinition { Name = "web", Slug = "web", Owner = "acme", Repo = "web", CurrentImage = "gitberth/web:1", Pinned = false });
        await page.Services.GetRequiredService<HealthSettings>().SetGatheredAsync("quiet", false);
        var uptime = page.Services.GetRequiredService<UptimeMonitor>();
        await uptime.TargetsAsync(CancellationToken.None);
        var orb = new UptimeMonitor.Target(page.Rig.OrbId, "orb", "gb-orb", "http://10.1.1.80:3000");
        await uptime.RecordAsync(orb, new UptimeResult(page.Rig.OrbId, now, true, 200, 12, null, "http://10.1.1.80:3000"), CancellationToken.None);
        var kanban = new UptimeMonitor.Target(page.Rig.KanbanId, "Kanban", "gb-kanban", "http://10.1.1.80:3001");
        for (var i = 0; i < UptimeMonitor.FailuresToDown; i++)
            await uptime.RecordAsync(kanban, new UptimeResult(page.Rig.KanbanId, now.AddSeconds(i - 2), false, 502, 30, "Bad gateway", "http://10.1.1.80:3001"), CancellationToken.None);

        ChartMark Mark(int minutes, MarkKind kind, string label) => new(now.AddMinutes(-minutes), kind, label, $"{label} at {minutes} minutes ago", MarkTone.Neutral);
        IReadOnlyList<StatsPoint> Points(double cpu) => [.. Enumerable.Range(0, 6).Select(i => new StatsPoint(now.AddSeconds(-5 * (5 - i)), cpu, 1000, 2000, 64 << 20))];
        ContainerHealth Running(string name, double cpu, string status = "Up 3 hours", string? slug = null, string? network = "bridge", IReadOnlyList<ChartMark>? marks = null,
            string state = "running") =>
            new(name, $"acme/{name}:1", state, status, slug, network, true, 64UL << 20, 256UL << 20, Points(cpu), Points(cpu), marks ?? [], []);
        ContainerHealth Stopped(string name, string status, IReadOnlyList<ChartMark>? marks = null, string state = "exited") =>
            new(name, $"acme/{name}:1", state, status, null, "bridge", true, null, null, [], [], marks ?? [], []);

        Publish(page, new HealthSnapshot(now, null, new DockerHostInfo("ct101", 4, 8UL << 30, "28.5.1"),
        [
            Running("gb-orb", 50, slug: "orb"),
            Running("gb-kanban", 0.5, slug: "kanban"),
            Running("gb-web", 0.4, slug: "web"),
            Running("web-1", 11, "Up 3 hours (healthy)", network: "host", marks:
                [Mark(50, MarkKind.Deploy, "Deployed"), Mark(40, MarkKind.Recreate, "Recreated"), Mark(30, MarkKind.Restart, "Restarted"),
                 Mark(25, MarkKind.Crash, "Crashed"), Mark(20, MarkKind.Restart, "Restarted"), Mark(10, MarkKind.Stop, "Stopped")]),
            Running("web-2", 10, "Up About a minute (unhealthy)", network: "none"),
            Running("web-3", 9, "Up Less than a second (health: starting)", network: "container:web-1"),
            Running("web-4", 8, "Restarting (1) 5 seconds ago", state: "restarting"),
            Running("web-5", 7, "Up 2 days (Paused)", state: "paused"),
            Running("web-6", 6, "Up forever"),
            Running("web-7", 5), Running("web-8", 4), Running("web-9", 3), Running("web-10", 2), Running("web-11", 1),
            Running("quiet", 0.1),
            Stopped("old-crash", "Exited (0) 2 hours ago", [Mark(120, MarkKind.Crash, "Crashed (out of memory)")]),
            Stopped("old-err", "Exited (1) 5 minutes ago"),
            Stopped("old-stop", "Exited (0) 2 hours ago"),
            Stopped("new-one", "Created", state: "created"),
        ]));
        return now;
    }

    // What the sampler would have published.
    private static void Publish(PageRig page, HealthSnapshot snapshot) =>
        typeof(ContainerStatsCollector).GetProperty(nameof(ContainerStatsCollector.Current))!.SetValue(page.Rig.Stats, snapshot);

    private static IRenderedComponent<HealthPage> Shown(PageRig page)
    {
        var cut = page.Show<HealthPage>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-hitem")), Wait);
        return cut;
    }

    private static List<string> Titles(IRenderedComponent<HealthPage> cut) => cut.FindAll(".gb-hitem .gb-arow-title").Select(a => a.TextContent).ToList();

    private static IElement Row(IRenderedComponent<HealthPage> cut, string title) =>
        cut.FindAll(".gb-hitem").Single(r => r.QuerySelector(".gb-arow-title")!.TextContent == title);

    private static string State(IRenderedComponent<HealthPage> cut, string title) => PageRig.Text(Row(cut, title).QuerySelector(".gb-c-st")!).Split(" Uptime:")[0].Trim()
        is var text && text.Contains(' ') && !text.StartsWith("Exited", StringComparison.Ordinal) && !text.StartsWith("Crashed", StringComparison.Ordinal)
        && !text.StartsWith("Not started", StringComparison.Ordinal) ? text.Split(' ')[0] : text;

    private static IElement Body(IRenderedComponent<HealthPage> cut, string container) => cut.Find($"#hc-body-{container}");

    // Rename: the dialog asks for the name, which is typed and saved (or the dialog cancelled).
    private static async Task RenameAsync(PageRig page, IElement button, string title, string answer)
    {
        var click = button.PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog input")), Wait);
        await page.Layer.Find(".mud-dialog input").TypeAsync(title);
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

    // The table is gone: every read and change of it fails.
    private static Task LoseAsync(PageRig page, string table) => SqlAsync(page, $"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");
}
