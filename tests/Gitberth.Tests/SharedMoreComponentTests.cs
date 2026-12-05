using System.Net;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared;
using Gitberth.Components.Shared.Network;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Health;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// More shared pieces as someone uses them: Connect for a database (from the LAN, by either of its addresses, or from
/// inside Docker, its password shown on request, or published on the LAN from there), the tag dialog's cancel and an
/// image name it can't read, an app's own health alerts, a Forgejo or Bitbucket repo's variables edited and refused, and
/// an app's scheduled jobs run by hand with each way a run ends.
/// </summary>
public sealed class SharedMoreComponentTests
{
    // ---- Connect ----

    [Fact]
    public async Task Connect_reaches_a_database_at_either_LAN_address_or_by_name_and_shows_its_password_on_request()
    {
        await using var page = new PageRig();
        var details = await PostgresAsync(page);
        var connect = await ShowDialogAsync(page, new DialogParameters<ConnectDialog>
        {
            { x => x.Name, "postgres" }, { x => x.Details, details }, { x => x.Network, "gitberth" },
            {
                x => x.Addresses,
                [
                    new Address(AddressKind.Lan, "10.1.1.80:5433", null, "10.1.1.80:5433", 5432, "tcp", true, null, HostPort: 5433),
                    new Address(AddressKind.OwnLan, "10.1.1.230", null, "10.1.1.230", null, "tcp", true, null),
                    new Address(AddressKind.Internal, "postgres:5432", null, "postgres:5432", 5432, "tcp", true, null),
                ]
            },
        });
        var dialog = () => page.Layer.Find(".mud-dialog");
        Assert.Equal("Connect to postgres", PageRig.Text(dialog().QuerySelector(".gb-dialog-title")!));
        Assert.Contains("From any device on your network.", PageRig.Text(dialog()));
        Assert.Equal("10.1.1.80", Copied(dialog(), "Host"));

        // Its own address instead: the host follows.
        await SelectAsync(page, dialog(), "Reach it at", "10.1.1.230:5432 (its own address)");
        page.Layer.WaitForAssertion(() => Assert.Equal("10.1.1.230", Copied(dialog(), "Host")), Wait);
        Assert.Equal("5432", Copied(dialog(), "Port"));

        // The password: dots, then itself, then dots again.
        Assert.Equal("••••••••", Copied(dialog(), "Password"));
        await PageRig.Button(dialog(), "Show").PressAsync();
        Assert.Equal("REDACTED", Copied(dialog(), "Password"));
        await PageRig.Button(dialog(), "Hide").PressAsync();
        Assert.Equal("••••••••", Copied(dialog(), "Password"));

        // Inside Docker: by its name.
        await Tab(page, "Internal").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Contains("From containers on gitberth.", PageRig.Text(dialog())), Wait);
        Assert.Equal("postgres", Copied(dialog(), "Host"));

        await DialogButton(page, "Close").PressAsync();
        Assert.False((await connect.Result.WaitAsync(Wait))!.Canceled);
    }

    [Fact]
    public async Task Connect_for_a_database_published_on_the_host_only_offers_publishing_it_on_the_LAN()
    {
        await using var page = new PageRig();
        var details = await PostgresAsync(page);
        var connect = await ShowDialogAsync(page, new DialogParameters<ConnectDialog>
        {
            { x => x.Name, "postgres" }, { x => x.Details, details }, { x => x.CanPublish, true },
            { x => x.Addresses, [new Address(AddressKind.HostOnly, "127.0.0.1:5432", null, "127.0.0.1:5432", 5432, "tcp", true, null, HostPort: 5432)] },
        });
        Assert.Contains("Published on the host only (127.0.0.1:5432): the LAN can't reach it.", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await Tab(page, "Internal").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Contains("postgres isn't on a shared network, so containers can't reach it by name. Join gitberth under Networks on its Network tab first.",
            PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await Tab(page, "LAN").ClickAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog button").Where(b => PageRig.Text(b) == "Publish on LAN")), Wait);
        await DialogButton(page, "Publish on LAN").PressAsync();
        Assert.Equal(true, (await connect.Result.WaitAsync(Wait))!.Data);
    }

    [Fact]
    public async Task Connect_for_a_database_reached_from_nowhere_says_so_even_when_its_users_cant_be_read()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<IContainerUsers>(new NoUsers());
        var details = await PostgresAsync(page);
        await ShowDialogAsync(page, new DialogParameters<ConnectDialog> { { x => x.Name, "postgres" }, { x => x.Details, details }, { x => x.Addresses, [] } });
        Assert.Contains("postgres isn't published on the LAN.", PageRig.Text(page.Layer.Find(".mud-dialog")));
        Assert.DoesNotContain(page.Layer.FindAll(".mud-dialog button"), b => PageRig.Text(b) == "Publish on LAN");
    }

    // ---- The tag dialog ----

    [Fact]
    public async Task The_tag_dialog_takes_a_name_it_cant_read_as_it_is_and_cancels()
    {
        await using var page = new PageRig();
        var dialog = await ShowDialogAsync(page, new DialogParameters<TagPickerDialog>
        {
            { x => x.Image, " not an image! " }, { x => x.AppTitle, "orb" }, { x => x.RunningImage, "sha256:" + new string('a', 64) },
        });
        Assert.Contains("Choose a tag of not an image!", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await DialogButton(page, "Cancel").PressAsync();
        Assert.True((await dialog.Result.WaitAsync(Wait))!.Canceled);
    }

    // ---- An app's own health alerts ----

    [Fact]
    public async Task An_apps_own_alert_numbers_are_checked_as_typed_and_saved()
    {
        await using var page = new PageRig();
        var rules = page.Services.GetRequiredService<HealthRules>();
        var cut = page.Show<AppHealthSettings>(p => p.Add(x => x.Container, "gb-orb"));
        var save = () => PageRig.Button(cut, "Save alerts and restarts");
        Assert.True(save().HasAttribute("disabled"));

        await cut.FindAll(".gb-seg-btn").Single(b => PageRig.Text(b) == "Its own").PressAsync();
        await cut.Find("#aa-cpu").ChangeToAsync("5");
        Assert.Equal("A percentage goes from 10 to 100.", cut.Find(".gb-tone-warning").TextContent);
        Assert.True(save().HasAttribute("disabled"));
        await cut.Find("#aa-cpu").ChangeToAsync("80");
        await cut.Find("#aa-cpu-min").ChangeToAsync("ten");
        await cut.Find("#aa-mem").ChangeToAsync("70");
        await cut.Find("#aa-mem-min").ChangeToAsync("20");
        await Switch(cut, "Restart it when it turns unhealthy").PressAsync();
        Assert.Empty(cut.FindAll(".gb-tone-warning"));
        await save().PressAsync();
        Assert.Equal((Severity.Success, "Saved its health alerts and restarts."), page.Said[^1]);
        var saved = rules.App("gb-orb");
        Assert.Equal((AppAlertMode.Own, 80, 70, 20), (saved.Alerts, saved.CpuPercent, saved.MemoryPercent, saved.MemoryMinutes));
    }

    // ---- A repo's variables on Forgejo and Bitbucket ----

    [Fact]
    public async Task A_forgejo_repos_variable_is_edited_and_a_save_or_delete_the_host_refuses_is_said()
    {
        await using var page = new PageRig();
        await OtherHostsAsync(page);
        page.Http.Answer = request => (request.Method.Method, request.RequestUri!.Host, request.RequestUri.AbsolutePath) switch
        {
            ("GET", "forge-b3.example.net", "/api/v1/repos/acme/web/actions/variables") => FakeHttp.Json("""[{"name":"APP_MODE","data":"demo"}]"""),
            ("GET", "forge-b3.example.net", "/api/v1/repos/acme/web/actions/secrets") => FakeHttp.Json("[]"),
            ("GET", "forge-b3.example.net", _) => FakeHttp.Json("""{"version":"1.24.0"}"""),
            (_, "forge-b3.example.net", _) => FakeHttp.Json("""{"message":"the server is busy"}""", HttpStatusCode.InternalServerError),
            _ => FakeHttp.Json("""{"message":"Not Found"}""", HttpStatusCode.NotFound),
        };
        var cut = Variables(page, "gitea:https://forge-b3.example.net/acme", "web");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-repo-var")), Wait);

        // Edit: its name and value in the fields; saving it again is refused by the host, and said.
        await cut.Find("button[aria-label='Edit APP_MODE']").ClickAsync(new MouseEventArgs());
        Assert.Equal(["APP_MODE", "demo"], cut.FindAll(".gb-repo-var-form input.mud-input-slot, .gb-repo-var-form textarea").Take(2).Select(i => i.GetAttribute("value") ?? i.TextContent));
        await PageRig.Button(cut, "Save to Forgejo").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);

        // Deleting it: asked first, in the repo's own words, then refused and said.
        await AnswerAsync(page, cut.Find("button[aria-label='Delete APP_MODE']"), "'s Actions variables in Forgejo, for every app from the repo.", "Delete");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
    }

    [Fact]
    public async Task A_bitbucket_repos_variable_is_saved_with_what_it_was_and_deleted_after_asking_and_a_host_without_a_token_says_so()
    {
        await using var page = new PageRig();
        await OtherHostsAsync(page);
        page.Http.Answer = request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/2.0/repositories/acme/site/pipelines_config/variables") => FakeHttp.Json("""
                {"pagelen":50,"values":[{"type":"pipeline_variable","uuid":"{11111111-0000-0000-0000-000000000001}","key":"APP_MODE","value":"demo","secured":false}]}
                """),
            ("PUT", _) => FakeHttp.Json("{}"),
            ("DELETE", _) => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => FakeHttp.Json("""{"error":{"message":"Not Found"}}""", HttpStatusCode.NotFound),
        };
        var cut = Variables(page, "bitbucket:acme", "site");
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-repo-var")), Wait);
        await cut.Find("button[aria-label='Edit APP_MODE']").ClickAsync(new MouseEventArgs());
        await cut.FindAll(".gb-repo-var-form input.mud-input-slot, .gb-repo-var-form textarea")[1].InputAsync(new ChangeEventArgs { Value = "live" });
        await PageRig.Button(cut, "Save to Bitbucket").PressAsync();
        Assert.Equal((Severity.Success, "Saved APP_MODE to Bitbucket. Deploy the app to use it."), page.Said[^1]);
        var recorded = page.Audit.Entries.Last(e => e.Action == "app.env.bitbucket.set");
        Assert.Contains(recorded.Changes!, c => c.From == "demo" && c.To == "live" || c.Field == "APP_MODE");
        await AnswerAsync(page, cut.Find("button[aria-label='Delete APP_MODE']"), "It's removed from acme/site's repository variables in Bitbucket", "Delete");
        Assert.Equal((Severity.Success, "Deleted APP_MODE from Bitbucket."), page.Said[^1]);

        // A Forgejo with no token saved here: said above the form.
        var none = Variables(page, "gitea:https://forge-none.example.net/acme", "web");
        none.WaitForAssertion(() => Assert.Contains("No token is saved for", PageRig.Text(none.Find(".mud-alert"))), Wait);
    }

    // ---- Scheduled jobs ----

    [Fact]
    public async Task A_scheduled_job_run_by_hand_says_how_it_ended_each_way()
    {
        await using var page = new PageRig();
        CronLabels(page);
        Func<string, HttpResponseMessage> answer = _ => new HttpResponseMessage(HttpStatusCode.OK);
        page.Http.Answer = request => request.RequestUri!.Host == "gb-kanban" ? answer(request.RequestUri.AbsolutePath) : FakeHttp.Json("{}", HttpStatusCode.NotFound);
        var cut = page.Show<ScheduledJobsCard>(p => p.Add(x => x.AppId, page.Rig.KanbanId));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".gb-feed-row").Count), Wait);
        var row = (string path) => cut.FindAll(".gb-feed-row").Single(r => r.QuerySelector(".gb-mono")!.TextContent == path);
        Assert.Contains("Next run ", PageRig.Text(row("/api/cron/cleanup")));
        Assert.Contains("Hasn't run since Gitberth started", PageRig.Text(row("/api/cron/cleanup")));

        // Redirected: a warning, with where to; its pill says the status.
        answer = _ => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("/login", UriKind.Relative) } };
        await PageRig.Button(row("/api/cron/cleanup"), "Run now").PressAsync();
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        Assert.StartsWith("/api/cron/cleanup answered 302. ", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.Contains("gb-pill--warning", row("/api/cron/cleanup").QuerySelector(".gb-pill")!.ClassList), Wait);
        Assert.Contains("Run by hand", PageRig.Text(row("/api/cron/cleanup")));

        // Its schedule started it a moment ago, before the card heard (held here: the job marked running behind the
        // card's back): Run now is skipped, and says why.
        var crons = page.Services.GetRequiredService<Gitberth.Deploy.CronScheduler>();
        var jobs = typeof(Gitberth.Deploy.CronScheduler).GetField("_jobs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(crons)!;
        var found = new object?[] { (page.Rig.KanbanId, "/api/cron/cleanup", "0 6 * * *"), null };
        Assert.True((bool)jobs.GetType().GetMethod("TryGetValue")!.Invoke(jobs, found)!);
        Assert.True((bool)found[1]!.GetType().GetMethod("TryStart")!.Invoke(found[1], [DateTime.UtcNow])!);
        await PageRig.Button(row("/api/cron/cleanup"), "Run now").PressAsync();
        Assert.Equal((Severity.Warning, "/api/cron/cleanup is still running, so this run was skipped."), page.Said[^1]);
        cut.WaitForAssertion(() => Assert.Equal("Running", PageRig.Text(row("/api/cron/cleanup").QuerySelector(".gb-pill")!)), Wait);

        // A server error: its pill is red.
        answer = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        await PageRig.Button(row("/api/cron/report"), "Run now").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        cut.WaitForAssertion(() => Assert.Equal("500", PageRig.Text(row("/api/cron/report").QuerySelector(".gb-pill")!)), Wait);
        Assert.Contains("gb-pill--danger", row("/api/cron/report").QuerySelector(".gb-pill")!.ClassList);

        // No answer at all: failed.
        answer = _ => throw new HttpRequestException("Connection refused (gb-kanban:3000)");
        await PageRig.Button(row("/api/cron/report"), "Run now").PressAsync();
        Assert.Equal((Severity.Error, "/api/cron/report failed. Connection refused (gb-kanban:3000)"), page.Said[^1]);

        // Its container stopped: not called.
        page.Rig.Engine.SetExited("gb-kanban", 0, DateTime.UtcNow);
        await PageRig.Button(row("/api/cron/report"), "Run now").PressAsync();
        Assert.Equal((Severity.Warning, "/api/cron/report wasn't called. The app's container isn't running."), page.Said[^1]);

        // The app can't be read any more: said, and the card keeps what it showed.
        await LoseAsync(page, "Apps");
        await PageRig.Button(row("/api/cron/report"), "Run now").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal(2, cut.FindAll(".gb-feed-row").Count);
    }

    // ---- helpers ----

    private static IElement Switch<T>(IRenderedComponent<T> cut, string title) where T : IComponent =>
        cut.Find($"button[role=switch][aria-label='{title.Replace("'", "\\'", StringComparison.Ordinal)}']");

    private static IElement Tab(PageRig page, string text) => page.Layer.FindAll(".mud-dialog .mud-tab").Single(t => PageRig.Text(t) == text);

    // The value a Connect row shows, by its label.
    private static string Copied(IElement dialog, string label)
    {
        var terms = dialog.QuerySelectorAll("dl.gb-connect dt").ToList();
        var at = terms.FindIndex(t => PageRig.Text(t) == label);
        return dialog.QuerySelectorAll("dl.gb-connect dd")[at].QuerySelector("code")!.TextContent;
    }

    private static async Task<ContainerDetails> PostgresAsync(PageRig page) => (await page.Rig.Cli.InspectContainersAsync(["postgres"])).Single();

    private static IRenderedComponent<RepoVariablesEditor> Variables(PageRig page, string owner, string repo) =>
        page.Show<RepoVariablesEditor>(p => p.Add(x => x.Owner, owner).Add(x => x.Repo, repo));

    // A Forgejo (forge-b3.example.net) and Bitbucket with their tokens, and the repo variables' service that reaches them.
    private static async Task OtherHostsAsync(PageRig page)
    {
        page.Services.AddSingleton(sp => new RepoVariables(new GitHubApi(sp.GetRequiredService<IHttpClientFactory>()), sp.GetRequiredService<SettingsService>(),
            sp.GetRequiredService<Gitberth.Audit.AuditLog>(), gitea: new GiteaApi(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<GitHostStore>()),
            bitbucket: new BitbucketApi(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<GitHostStore>())));
        var store = page.Services.GetRequiredService<GitHostStore>();
        await store.SaveAsync(new GitHostRecord { Id = "forgeb3abc", Kind = GitHostKind.Gitea, Address = "https://forge-b3.example.net", Flavor = "Forgejo", Login = "acme" }, "tok-b3");
        await store.SaveAsync(new GitHostRecord { Id = "bbbbbbb3b3", Kind = GitHostKind.Bitbucket, Address = BitbucketRepoRef.WebRoot, Username = "acme" }, "s3cr3t-api-key");
    }

    // kanban's image carries two cron jobs (its label, as a Next.js app's vercel.json gives them).
    private static void CronLabels(PageRig page) => page.Services.AddSingleton(new DockerCli(page.Rig.Options)
    {
        Runner = (args, options, ct) => args is ["image", "inspect", "--format", "{{json .Config.Labels}}", "gitberth/kanban:425df8a"]
            ? Task.FromResult(new ProcessResult(0, """{"gitberth.crons":"[{\"path\":\"/api/cron/cleanup\",\"schedule\":\"0 6 * * *\"},{\"path\":\"/api/cron/report\",\"schedule\":\"*/30 * * * *\"}]"}""", ""))
            : page.Rig.Engine.RunAsync(args, options, ct),
    });

    private sealed class NoUsers : IContainerUsers
    {
        public Task<ContainerUsers> UsersOfAsync(string container, IReadOnlyCollection<string> addresses, CancellationToken ct) =>
            throw new HttpRequestException("Docker didn't answer.");
    }
}
