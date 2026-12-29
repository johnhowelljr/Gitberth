using AngleSharp.Dom;
using Bunit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Security;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using static Gitberth.Tests.PageSteps;
using AppPageView = Gitberth.Components.Pages.AppPage;
using DeploymentPage = Gitberth.Components.Pages.DeploymentView;
using Panel = Gitberth.Components.Shared.FindingsPanel;

namespace Gitberth.Tests.Diagnosis;

/// <summary>
/// The panel that says what's wrong with an app and fixes it: on a deploy that failed and on the app's Overview, used as a
/// person uses it (its buttons and fields).
/// </summary>
public sealed class FindingsPanelTests
{
    private static Task<int> FailedAsync(PageRig page, params string[] output) => FailedAsync(page, "The new container exited (code 1).", output);

    private static async Task<int> FailedAsync(PageRig page, string error, string[] output)
    {
        var dep = new Deployment
        {
            AppId = page.Rig.OrbId, Status = DeployStatus.Failed, Trigger = DeployTrigger.Manual, Error = error,
            QueuedAt = DateTime.UtcNow.AddMinutes(-3), StartedAt = DateTime.UtcNow.AddMinutes(-3), FinishedAt = DateTime.UtcNow.AddMinutes(-2),
        };
        await page.Rig.AddAsync(dep);
        Directory.CreateDirectory(page.Rig.Options.LogsDir);
        await File.WriteAllLinesAsync(DeployPaths.LogFile(page.Rig.Options, dep.Id),
            ["12:00:40 ==> Starting the new container", "12:00:43 ==> Last output from the new container:", .. output.Select(o => "12:00:43   " + o)]);
        return dep.Id;
    }

    private const string CantWrite = "Access to the path '/data' is denied.";

    private static IRenderedComponent<DeploymentPage> Deploy(PageRig page, int id)
    {
        var cut = page.Show<DeploymentPage>(p => p.Add(x => x.AppId, page.Rig.OrbId).Add(x => x.DeploymentId, id));
        cut.WaitForAssertion(() => Assert.Equal($"Deploy #{id}", cut.Find("h1").TextContent.Trim()), Wait);
        return cut;
    }

    private static IElement Finding(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> cut, string id) => cut.Find($".gb-finding[data-finding='{id}']");

    private static async Task<AppDefinition> OrbAsync(PageRig page)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        return await db.Apps.AsNoTracking().Include(a => a.EnvVars).Include(a => a.Volumes).AsSplitQuery().SingleAsync(a => a.Id == page.Rig.OrbId);
    }

    [Fact]
    public async Task The_reason_says_where_the_log_is_on_this_page()
    {
        await using var page = new PageRig();
        var cut = Deploy(page, await FailedAsync(page, "The image build failed; the log above shows why. The running container wasn't touched.", [CantWrite]));

        cut.WaitForAssertion(() => Assert.Equal("The image build failed; the log below shows why. The running container wasn't touched.",
            cut.Find(".gb-banner.gb-tone-critical .gb-banner-sub").TextContent.Trim()), Wait);
    }

    [Fact]
    public async Task A_failed_deploys_page_says_whats_wrong_how_to_fix_it_and_does_it()
    {
        await using var page = new PageRig();
        var failed = await FailedAsync(page, CantWrite);
        var cut = Deploy(page, failed);

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-finding")), Wait);
        var head = PageRig.Text(cut.Find(".gb-findings .gb-card-head"));
        Assert.StartsWith("What's wrong and how to fix it", head);
        Assert.EndsWith($"Read from deploy #{failed}'s log", head);
        var finding = Assert.Single(cut.FindAll(".gb-finding"));
        Assert.Equal("It can't write to /data", finding.QuerySelector(".gb-finding-title")!.TextContent);
        Assert.Equal(CantWrite, finding.QuerySelector(".gb-finding-line")!.TextContent);
        Assert.StartsWith("How to fix it Add a volume at /data (Settings › Volumes) and deploy it again.", PageRig.Text(finding.QuerySelector(".gb-finding-how")!));
        // The link stands apart from the words before it.
        Assert.Matches(@"\.\s+Open Volumes", finding.QuerySelector(".gb-finding-how")!.TextContent);
        Assert.Equal("apps/gb-orb/settings#sec-volumes", finding.QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal("Gitberth adds the volume data at /data, then builds and deploys orb again.", finding.QuerySelector(".gb-finding-does")!.TextContent);
        // One thing to fix has one button.
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Trim() == "Fix all");

        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-finding"), "Fix it"));

        Assert.Equal((Severity.Success, "Fixed: it can't write to /data. orb is being deployed again."), page.Said[^1]);
        Assert.Equal(["/data"], (await OrbAsync(page)).Volumes.Select(v => v.Target));
        await using var db = page.Rig.Db.CreateDbContext();
        var next = await db.Deployments.SingleAsync(d => d.Id != failed);
        Assert.EndsWith($"/apps/{page.Rig.OrbId}/deployments/{next.Id}", page.Nav.Uri);
    }

    [Fact]
    public async Task What_only_a_person_knows_is_typed_before_the_button_works()
    {
        await using var page = new PageRig();
        var cut = Deploy(page, await FailedAsync(page, "STRIPE_API_KEY is required", "SMTP_HOST is required"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-finding")), Wait);
        IElement Save() => PageRig.Button(Finding(cut, "settings"), "Save and deploy");

        Assert.Equal(["STRIPE_API_KEY", "SMTP_HOST"], cut.FindAll(".gb-finding-asks label").Select(l => l.TextContent));
        // A secret isn't shown as it's typed.
        Assert.Equal(("password", "text"), (cut.Find("#finding-STRIPE_API_KEY").GetAttribute("type"), cut.Find("#finding-SMTP_HOST").GetAttribute("type")));
        Assert.True(Save().HasAttribute("disabled"));
        await page.TypeAsync(() => cut.Find("#finding-STRIPE_API_KEY"), "sk_1");
        Assert.True(Save().HasAttribute("disabled"));
        await page.TypeAsync(() => cut.Find("#finding-SMTP_HOST"), "mail.example.net");
        await page.PressAsync(Save);

        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        Assert.Equal([("SMTP_HOST", "mail.example.net", false), ("STRIPE_API_KEY", "sk_1", true)],
            (await OrbAsync(page)).EnvVars.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => (v.Key, page.Rig.Protector.Unprotect(v.ProtectedValue), v.IsSecret)));
    }

    [Fact]
    public async Task Fix_all_does_everything_with_one_deploy()
    {
        await using var page = new PageRig();
        var failed = await FailedAsync(page, CantWrite, "JWT_SECRET is not set");
        var cut = Deploy(page, failed);
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".gb-finding").Count), Wait);
        // Each can still be fixed on its own; the one button for all of them is the main one.
        Assert.Contains("gb-btn--primary", PageRig.Button(cut, "Fix all").ClassName);
        Assert.All(cut.FindAll(".gb-finding"), f => Assert.DoesNotContain("gb-btn--primary", PageRig.Button(f, "Fix it").ClassName));

        await page.PressAsync(() => PageRig.Button(cut, "Fix all"));

        Assert.Equal((Severity.Success, "Fixed: it can't write to /data and it has no JWT_SECRET. orb is being deployed again."), page.Said[^1]);
        var orb = await OrbAsync(page);
        Assert.Equal((1, "JWT_SECRET"), (orb.Volumes.Count, Assert.Single(orb.EnvVars).Key));
        await using var db = page.Rig.Db.CreateDbContext();
        Assert.Equal(1, await db.Deployments.CountAsync(d => d.Id != failed));
    }

    [Fact]
    public async Task A_fix_that_isnt_saved_says_why_and_can_be_tried_again()
    {
        await using var page = new PageRig();
        var cut = Deploy(page, await FailedAsync(page, CantWrite));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-finding")), Wait);
        var at = page.Nav.Uri;

        await RefuseWritesAsync(page, "Volumes");
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-finding"), "Fix it"));
        Assert.Equal((Severity.Error, "The database refused the change, so it wasn't saved. Gitberth's log says why."), page.Said[^1]);
        Assert.Equal(at, page.Nav.Uri);

        await AllowWritesAsync(page, "Volumes");
        await page.PressAsync(() => PageRig.Button(cut.Find(".gb-finding"), "Fix it"));
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
    }

    [Fact]
    public async Task A_viewer_reads_it_and_cant_press_anything()
    {
        await using var page = new PageRig();
        var failed = await FailedAsync(page, CantWrite, "JWT_SECRET is not set");
        var cut = page.Show<Panel>(p => p.Add(x => x.DeploymentId, failed).AddCascadingValue(new Who(5, "vic", UserRole.Viewer)));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".gb-finding").Count), Wait);

        Assert.Equal(3, cut.FindAll("button[data-no-rights]").Count);
        Assert.All(cut.FindAll("button[data-no-rights]"), b => Assert.True(b.HasAttribute("disabled")));
    }

    [Fact]
    public async Task The_overview_has_it_while_the_last_deploy_failed_and_no_other_tab()
    {
        await using var page = new PageRig();
        var failed = await FailedAsync(page, CantWrite);

        var overview = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb"));
        overview.WaitForAssertion(() => Assert.Equal("It can't write to /data", overview.Find(".gb-finding-title").TextContent), Wait);
        Assert.Contains($"Read from deploy #{failed}'s log", PageRig.Text(overview.Find(".gb-findings")));

        var activity = page.Show<AppPageView>(p => p.Add(x => x.Key, "gb-orb").Add(x => x.Tab, "activity"));
        activity.WaitForAssertion(() => Assert.NotEmpty(activity.FindAll("button[aria-label='More actions']")), Wait);
        Assert.Empty(activity.FindAll(".gb-findings"));
    }

    [Fact]
    public async Task Nothing_shows_while_nothing_is_wrong_or_when_it_cant_be_read()
    {
        await using var page = new PageRig();
        var well = new Deployment { AppId = page.Rig.OrbId, Status = DeployStatus.Succeeded, Trigger = DeployTrigger.Manual, QueuedAt = DateTime.UtcNow, FinishedAt = DateTime.UtcNow };
        await page.Rig.AddAsync(well);
        Assert.Empty(Deploy(page, well.Id).FindAll(".gb-findings"));
        Assert.Equal("", page.Show<Panel>(p => p.Add(x => x.AppKey, "gb-orb")).Markup.Trim());

        var failed = await FailedAsync(page, CantWrite);
        await using (var db = page.Rig.Db.CreateDbContext()) await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Deployments\" RENAME TO \"Gone\"");
        Assert.Equal("", page.Show<Panel>(p => p.Add(x => x.DeploymentId, failed)).Markup.Trim());
    }

    [Fact]
    public async Task Advice_for_an_app_that_runs_can_be_followed_or_put_away()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new CustomDomain { AppId = page.Rig.OrbId, Hostname = "orb.example.net" });
        foreach (var (key, value) in new[] { ("APP_URL", "https://your-address"), ("SMTP_HOST", "changeme") })
            await page.Rig.AddAsync(new EnvVar { AppId = page.Rig.OrbId, Key = key, ProtectedValue = page.Rig.Protector.Protect(value) });
        var cut = page.Show<Panel>(p => p.Add(x => x.AppKey, "gb-orb"));
        cut.WaitForAssertion(() => Assert.Equal(["address:APP_URL", "example:SMTP_HOST"], cut.FindAll(".gb-finding").Select(f => f.GetAttribute("data-finding"))), Wait);
        Assert.StartsWith("Worth a look", PageRig.Text(cut.Find(".gb-findings .gb-card-head")));
        // Only one of them can be followed without an answer, so there's no button for all.
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Trim() == "Fix all");

        await page.PressAsync(() => PageRig.Button(Finding(cut, "example:SMTP_HOST"), "Don't show again"));
        Assert.Equal(["address:APP_URL"], cut.FindAll(".gb-finding").Select(f => f.GetAttribute("data-finding")));

        await page.PressAsync(() => PageRig.Button(Finding(cut, "address:APP_URL"), "Fix it"));
        Assert.Equal("https://orb.example.net", page.Rig.Protector.Unprotect((await OrbAsync(page)).EnvVars.Single(v => v.Key == "APP_URL").ProtectedValue));
    }

    [Fact]
    public async Task The_log_is_read_again_only_when_something_happened()
    {
        await using var page = new PageRig();
        var failed = await FailedAsync(page, CantWrite);
        var cut = page.Show<Panel>(p => p.Add(x => x.DeploymentId, failed).Add(x => x.Stamp, "one"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-finding")), Wait);
        await File.WriteAllLinesAsync(DeployPaths.LogFile(page.Rig.Options, failed), ["12:00:40 ==> Starting the new container", "12:00:43 ==> Last output from the new container:", "12:00:43   JWT_SECRET is not set"]);

        cut.Render(p => p.Add(x => x.DeploymentId, failed).Add(x => x.Stamp, "one"));
        Assert.Equal(["folder:/data"], cut.FindAll(".gb-finding").Select(f => f.GetAttribute("data-finding")));
        cut.Render(p => p.Add(x => x.DeploymentId, failed).Add(x => x.Stamp, "two"));
        cut.WaitForAssertion(() => Assert.Equal(["secrets"], cut.FindAll(".gb-finding").Select(f => f.GetAttribute("data-finding"))), Wait);
    }
}
