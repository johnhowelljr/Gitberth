using System.Diagnostics;
using System.Reflection;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Backup;
using Gitberth.Components.Pages;
using Gitberth.Data;
using Gitberth.Images;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// The smaller pages as someone meets them: the error page naming the request, old container links sent on to the apps,
/// a help page that isn't there and the topics drawer, the help's search from its address, a deploy that doesn't exist or
/// whose addresses Docker can't give, the restoring page when its status can't be read, and the dashboard when Docker,
/// the database, the disk or the restore can't be read, and an app restarted from it.
/// </summary>
public sealed class SmallPagesComponentTests
{
    // Generous: a full run on a busy host can hold a page's reads for seconds; a passing test never waits it out.
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // What ElementReference.FocusAsync asks the browser.
    private const string Focus = "Blazor._internal.domWrapper.focus";

    // ---- Error ----

    [Fact]
    public async Task The_error_page_names_the_request_by_its_trace_or_its_own_id_and_neither_when_it_has_none()
    {
        await using var page = new PageRig();
        var before = Activity.Current;
        Activity.Current = null;
        try
        {
            var bare = page.Show<Error>();
            Assert.Equal("Something went wrong", bare.Find("h1").TextContent);
            Assert.Single(bare.FindAll("p.gb-auth-sub"));
            Assert.Equal("Back to Gitberth", bare.Find("a.gb-btn-primary").TextContent);

            var request = page.Show<Error>(p => p.AddCascadingValue<HttpContext>(new DefaultHttpContext { TraceIdentifier = "0HN8Q:00000001" }));
            Assert.Equal("Request ID: 0HN8Q:00000001", PageRig.Text(request.FindAll("p.gb-auth-sub")[1]));

            // A trace running names it rather than the request.
            using var trace = new Activity("request").Start();
            var traced = page.Show<Error>(p => p.AddCascadingValue<HttpContext>(new DefaultHttpContext { TraceIdentifier = "0HN8Q:00000002" }));
            Assert.Equal($"Request ID: {trace.Id}", PageRig.Text(traced.FindAll("p.gb-auth-sub")[1]));
        }
        finally
        {
            Activity.Current = before;
        }
    }

    // ---- Old container links ----

    [Theory]
    [InlineData(null, null, "http://localhost/apps")]
    [InlineData("postgres", null, "http://localhost/apps/postgres")]
    [InlineData("postgres", "overview", "http://localhost/apps/postgres")]
    [InlineData("postgres", "network", "http://localhost/apps/postgres/network")]
    public async Task An_old_container_link_goes_on_to_its_app_in_place_of_itself(string? name, string? tab, string goesTo)
    {
        await using var page = new PageRig();
        page.Show<ContainerRedirect>(p => p.Add(x => x.Name, name).Add(x => x.Tab, tab));

        Assert.Equal(goesTo, page.Nav.Uri);
        Assert.True(page.Nav.History.First().Options.ReplaceHistoryEntry);
    }

    // ---- Help ----

    [Fact]
    public async Task A_help_page_that_isnt_there_says_so_and_points_at_the_topics()
    {
        await using var page = new PageRig();
        var cut = page.Show<HelpPage>(p => p.Add(x => x.Page, "guides/nothing-here"));

        Assert.Equal("No help page here There's no help page at help/guides/nothing-here. Find what you're after in the topics, or search them. Help topics",
            PageRig.Text(cut.Find(".gb-help-missing")));
        Assert.Equal("help", cut.Find(".gb-help-missing a").GetAttribute("href"));
        // Nothing to draw: help.js isn't asked for.
        Assert.DoesNotContain(page.JSInterop.Invocations, i => i.Identifier == "import");
    }

    [Fact]
    public async Task The_topics_drawer_opens_and_closes_by_its_scrim_or_once_a_link_in_it_is_followed()
    {
        await using var page = new PageRig();
        var cut = page.Show<HelpPage>(p => p.Add(x => x.Page, "guides/audit-log"));
        var opener = () => cut.Find("button.gb-helpnav-open");
        Assert.Equal("false", opener().GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".gb-helpnav-scrim"));

        await opener().PressAsync();
        Assert.Equal("true", opener().GetAttribute("aria-expanded"));
        Assert.Contains("open", cut.Find("#gb-helpnav").ClassList);
        await cut.Find(".gb-helpnav-scrim").ClickAsync(new MouseEventArgs());
        Assert.Equal("false", opener().GetAttribute("aria-expanded"));
        Assert.DoesNotContain("open", cut.Find("#gb-helpnav").ClassList);

        // Open again, and a topic in it followed: it closes by itself.
        await opener().PressAsync();
        page.Nav.NavigateTo("help/guides/backups-and-restore");
        cut.WaitForAssertion(() => Assert.Equal("false", opener().GetAttribute("aria-expanded")), Wait);
        Assert.Empty(cut.FindAll(".gb-helpnav-scrim"));
        // Closed, another page followed leaves it closed.
        page.Nav.NavigateTo("help/faq");
        Assert.Equal("false", opener().GetAttribute("aria-expanded"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_help_page_whose_diagrams_cant_be_drawn_reads_as_it_is(bool browserGone)
    {
        await using var page = new PageRig();
        var help = page.JSInterop.SetupModule(i => i.Arguments.FirstOrDefault()?.ToString()?.EndsWith("/js/help.js", StringComparison.Ordinal) == true);
        help.SetupVoid("show", _ => true)
            .SetException<Exception>(browserGone ? new JSDisconnectedException("The circuit went away.") : new JSException("mermaid didn't load"));
        var cut = page.Show<HelpPage>(p => p.Add(x => x.Page, "guides/audit-log.md"));

        Eventually(() => Assert.Contains(help.Invocations, i => i.Identifier == "show"));
        Assert.NotEmpty(cut.Find(".gb-doc").TextContent.Trim());
        Assert.Equal("help", cut.Find(".gb-helpdoc-head a").GetAttribute("href"));
        // Asked once for the page: rendering it again doesn't ask again.
        cut.Render();
        Assert.Single(help.Invocations, i => i.Identifier == "show");
    }

    [Fact]
    public async Task A_search_in_the_address_is_run_and_one_result_is_counted_as_one()
    {
        await using var page = new PageRig();
        page.Nav.NavigateTo("help?q=axllent");
        var cut = page.Show<HelpIndex>();

        Assert.Equal("axllent", cut.Find("#gb-help-search").GetAttribute("value"));
        Assert.Equal("1 result", cut.Find(".gb-help-count").TextContent);
        var hit = cut.Find(".gb-help-hit");
        Assert.StartsWith("help/guides/paste-docker-run-or-compose", hit.GetAttribute("href"));
        Assert.Equal("axllent", hit.QuerySelector("mark")!.TextContent, ignoreCase: true);
        Assert.Empty(cut.FindAll(".gb-doc--index"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_help_puts_the_cursor_in_the_box_and_a_browser_that_cant_take_it_is_let_be(bool browserGone)
    {
        await using var page = new PageRig();
        var focus = page.JSInterop.SetupVoid(Focus, _ => true);
        focus.SetException<Exception>(browserGone ? new JSDisconnectedException("The circuit went away.") : new JSException("Not focusable"));
        page.Nav.NavigateTo("help?focus=search");
        var cut = page.Show<HelpIndex>();

        Eventually(() => Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == Focus));
        // The page carries on: the docs' own index below the box, and typing searches.
        Assert.NotEmpty(cut.FindAll(".gb-doc--index"));
        cut.Find("#gb-help-search").Input("axllent");
        Assert.Equal("1 result", cut.Find(".gb-help-count").TextContent);
    }

    // ---- A deploy ----

    [Fact]
    public async Task A_deploy_that_doesnt_exist_or_isnt_this_apps_says_so()
    {
        await using var page = new PageRig();
        var other = new Deployment { AppId = page.Rig.KanbanId, Status = DeployStatus.Succeeded, Trigger = DeployTrigger.Manual };
        await page.Rig.AddAsync(other);

        foreach (var id in new[] { 9999, other.Id })
        {
            var cut = page.Show<DeploymentView>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.DeploymentId, id));
            cut.WaitForAssertion(() => Assert.Equal("This deploy doesn't exist It may belong to an app that was removed. All apps",
                PageRig.Text(cut.Find(".gb-card"))), Wait);
            Assert.Equal("apps", cut.Find(".gb-card a").GetAttribute("href"));
        }
    }

    [Fact]
    public async Task A_finished_deploy_whose_addresses_docker_cant_give_still_shows_with_its_log()
    {
        await using var page = new PageRig();
        var deploy = new Deployment
        {
            AppId = page.Rig.OrbId, Status = DeployStatus.Succeeded, Trigger = DeployTrigger.Manual, CommitSha = "1d2948cc693a6d766f2145dc07e52dc2c8f718ae",
            CommitMessage = "Fix the header", QueuedAt = DateTime.UtcNow.AddMinutes(-5), StartedAt = DateTime.UtcNow.AddMinutes(-5), FinishedAt = DateTime.UtcNow.AddMinutes(-4),
        };
        await page.Rig.AddAsync(deploy);
        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Connection refused (/var/run/docker.sock)");
        var cut = page.Show<DeploymentView>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.DeploymentId, deploy.Id));

        cut.WaitForAssertion(() => Assert.Equal($"Deploy #{deploy.Id}", cut.Find("h1").TextContent.Trim()), Wait);
        Assert.Contains("1d2948c", PageRig.Text(cut.Find(".gb-hero-meta")));
        // Nowhere to say it's live, and no Open.
        Assert.DoesNotContain("Live", cut.FindAll(".gb-banner").Select(PageRig.Text));
        Assert.DoesNotContain(cut.FindAll("a"), a => a.TextContent.Trim() == "Open");
        Assert.Equal("apps/gb-orb", cut.FindAll("a").First(a => a.TextContent.Trim() == "Back to the app").GetAttribute("href"));
    }

    // ---- Restoring ----

    [Fact]
    public async Task The_restoring_page_whose_status_cant_be_read_and_whose_browser_went_away_says_no_restore_ran()
    {
        await using var page = new PageRig();
        var restore = new RestoreStandIn { Says = () => throw new IOException("restore.json is being swapped") };
        page.Services.AddSingleton<IRestoreService>(restore);
        page.JSInterop.SetupVoid("gitberth.reloadAfterRestart", _ => true).SetException(new JSDisconnectedException("The circuit went away."));
        var cut = page.Show<RestoringPage>();

        Assert.Equal("Restore", cut.Find("h1").TextContent.Trim());
        Assert.Contains("No restore has run on this Gitberth", PageRig.Text(cut.Find(".gb-card")));
        cut.WaitForAssertion(() => Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.reloadAfterRestart"), Wait);
        // It reads again every second: once it can, the restore shows.
        restore.Says = () => new RestoreStatus(true, false, 1, [new RestoreStepView("volume", "Volume gb-orb-data", RestoreStepState.Running, null)], 0, DateTime.UtcNow);
        cut.WaitForAssertion(() => Assert.Contains("Volume gb-orb-data", PageRig.Text(cut.Find("#restore-steps"))), Wait);
    }

    // ---- The dashboard ----

    [Fact]
    public async Task The_dashboard_says_docker_cant_be_read()
    {
        await using var page = new PageRig();
        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Connection refused (/var/run/docker.sock)");
        var cut = Dashboard(page);

        Assert.Equal("Docker can't be read Connection refused (/var/run/docker.sock). Is /var/run/docker.sock mounted into the Gitberth container?",
            PageRig.Text(cut.FindAll(".gb-banner").First(b => b.TextContent.Contains("Docker can't be read", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task A_dashboard_whose_figures_cant_be_read_keeps_them_and_says_its_not_updating()
    {
        await using var page = new PageRig();
        await LoseAsync(page, "Deployments");
        var cut = Dashboard(page);

        var pill = cut.Find(".gb-pill2");
        Assert.Contains("gb-tone-warn", pill.ClassList);
        Assert.StartsWith("Not updating · ", PageRig.Text(pill));
        Assert.Contains("no such table", pill.GetAttribute("data-tip-detail"));
    }

    [Fact]
    public async Task A_dashboard_whose_lan_address_disk_and_restore_cant_be_read_shows_the_rest()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton(sp => new ImageService(page.Rig.Api, sp.GetRequiredService<RegistryService>(), page.Rig.Options, page.Http,
            NullLogger<ImageService>.Instance, page.Rig.Db, page.Audit) { ReadDisk = () => throw new IOException("df failed") });
        page.Services.AddSingleton<IRestoreService>(new RestoreStandIn { Says = () => throw new IOException("restore.json is being swapped") });
        await LoseAsync(page, "Settings");
        var cut = Dashboard(page);

        // No disk figure and no restore banner, the apps as Docker has them.
        Assert.DoesNotContain("Disk", PageRig.Text(cut.FindAll(".gb-card").First(c => c.TextContent.Contains("This host", StringComparison.Ordinal))));
        Assert.Empty(cut.FindAll(".gb-restore-banner"));
        Assert.Contains("Pinned", cut.Markup);
    }

    [Fact]
    public async Task An_app_restarted_from_the_dashboard_says_so()
    {
        await using var page = new PageRig();
        var cut = Dashboard(page);

        var restart = cut.Find("button[aria-label='Restart orb']");
        await restart.PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("Restarted orb.", page.Snacks), Wait);
        Assert.Contains(page.Rig.Engine.Writes, w => w.Contains("restart", StringComparison.Ordinal) && w.Contains("gb-orb", StringComparison.Ordinal));

        // Gitberth won't stop itself: refused with the reason, nothing done.
        var writes = page.Rig.Engine.Writes.Count;
        page.Rig.Engine.Failing["restart"] = "Error response from daemon: container is marked for removal";
        await cut.Find("button[aria-label='Restart Kanban']").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(Severity.Error, page.Said[^1].Severity), Wait);
        Assert.True(page.Rig.Engine.Writes.Count > writes);
    }

    // ---- helpers ----

    // What happens without a render (a call to the browser after a delay): asked again until it holds.
    private static void Eventually(Action holds)
    {
        var until = DateTime.UtcNow + Wait;
        while (true)
        {
            try
            {
                holds();
                return;
            }
            catch (Exception) when (DateTime.UtcNow < until)
            {
                Thread.Sleep(20);
            }
        }
    }

    // The dashboard once it has read everything, with its own 5-second refresh stopped (a re-render between finding a
    // button and clicking it fails the click).
    private static IRenderedComponent<Home> Dashboard(PageRig page)
    {
        var cut = page.Show<Home>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-pill2")), Wait);
        ((Timer?)typeof(Home).GetField("timer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cut.Instance))?.Change(Timeout.Infinite, Timeout.Infinite);
        return cut;
    }

    // The table is gone: every read and change of it fails.
    private static async Task LoseAsync(PageRig page, string table)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync($"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");
    }
}
