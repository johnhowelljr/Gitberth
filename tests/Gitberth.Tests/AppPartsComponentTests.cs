using AngleSharp.Dom;
using Bunit;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MudBlazor;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// Parts of an app's tabs as someone uses them: an uploaded app's Source card (a new version picked, sent, refused or
/// taken, cancelled), the Config files section (added, changed, moved, removed; for a Git app at its next deploy, for an
/// image app through the apply bar, for a Compose app's service) and the Databases section (copied, removed, added, and
/// what it says when the database, Docker or the browser fails it).
/// </summary>
public sealed class AppPartsComponentTests
{
    // ---- An uploaded app's Source card ----

    [Fact]
    public async Task A_new_version_is_chosen_sent_and_its_deploy_said_or_why_it_wasnt_taken()
    {
        await using var page = new PageRig();
        var changed = 0;
        var cut = page.Show<UploadCard>(p => p.Add(x => x.View, Uploaded()).Add(x => x.Changed, () => changed++));
        Assert.Contains("site.zip", PageRig.Text(cut.Find("#upload-facts")));
        Assert.Contains("an earlier upload", PageRig.Text(cut.Find("#upload-facts")));

        await PageRig.Button(cut, "Choose a folder").PressAsync();
        await PageRig.Button(cut, "Choose a file").PressAsync();
        Assert.Equal(["gb-upl-folder", "gb-upl-file"], page.JSInterop.Invocations.Where(i => i.Identifier == "gitberthUploads.pick").Select(i => (string)i.Arguments[0]!));

        // Sending: its progress, and Cancel.
        await cut.InvokeAsync(() => cut.Instance.Starting("site-v2.zip", 2048));
        Assert.Equal("Uploading site-v2.zip…", cut.Find("#gb-upl-zone .gb-dropzone-t").TextContent);
        await cut.InvokeAsync(() => cut.Instance.Uploading(1024, 0));
        Assert.Equal("width:50%", cut.Find("#gb-upl-zone .gb-progress i").GetAttribute("style"));
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberthUploads.cancel");

        // How it ends: cancelled, never there, refused by status or in words, then taken (with a deploy, or not said).
        await cut.InvokeAsync(() => cut.Instance.Uploaded(false, true, 0, ""));
        Assert.Empty(cut.FindAll(".gb-banner"));
        await cut.InvokeAsync(() => cut.Instance.Uploaded(false, false, 0, ""));
        Assert.Equal("The upload didn't reach Gitberth. Check the connection and try again.", Refusal(cut));
        await cut.InvokeAsync(() => cut.Instance.Uploaded(false, false, 413, ""));
        Assert.Equal("Gitberth answered 413.", Refusal(cut));
        await cut.InvokeAsync(() => cut.Instance.Uploaded(false, false, 400, "It isn't an archive Gitberth reads."));
        Assert.Equal("It isn't an archive Gitberth reads.", Refusal(cut));
        await cut.InvokeAsync(() => cut.Instance.Refused("Upload a folder or one archive at a time."));
        Assert.Equal("Upload a folder or one archive at a time.", Refusal(cut));
        await cut.InvokeAsync(() => cut.Instance.Starting("site-v2.zip", 2048));
        await cut.InvokeAsync(() => cut.Instance.Uploaded(true, false, 202, """{"deployment_id":7}"""));
        Assert.Equal((Severity.Success, "Uploaded site-v2.zip: deploy #7 is under way."), page.Said[^1]);
        await cut.InvokeAsync(() => cut.Instance.Uploaded(true, false, 202, "not json"));
        Assert.Equal((Severity.Success, "Uploaded site-v2.zip."), page.Said[^1]);
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task A_page_that_went_away_leaves_the_upload_card_quiet()
    {
        await using var page = new PageRig();
        page.JSInterop.SetupVoid("gitberthUploads.bind", _ => true).SetException(new JSDisconnectedException("The circuit is gone."));
        page.JSInterop.SetupVoid("gitberthUploads.pick", _ => true).SetException(new JSDisconnectedException("The circuit is gone."));
        page.JSInterop.SetupVoid("gitberthUploads.cancel", _ => true).SetException(new JSDisconnectedException("The circuit is gone."));
        var cut = page.Show<UploadCard>(p => p.Add(x => x.View, Uploaded(nothingYet: true)));
        Assert.Contains("Nothing yet", PageRig.Text(cut.Find("#upload-facts")));
        await PageRig.Button(cut, "Choose a file").PressAsync();
        await cut.InvokeAsync(() => cut.Instance.Starting("site.zip", 0));
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.Empty(page.Said);
    }

    // ---- Config files ----

    [Fact]
    public async Task A_git_apps_config_file_is_added_changed_restarted_for_and_removed()
    {
        await using var page = new PageRig();
        HostData(page);
        var view = await ViewAsync(page, "gb-orb");
        var cut = page.Show<ConfigFilesSection>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#sec-configs .gb-empty")), Wait);

        // A path that won't do: said in the field. Then added, secret, with its own mode.
        await PageRig.Button(cut, "Add config file").PressAsync();
        await cut.Find("#cfg-path").TypeAsync("relative/path");
        await cut.Find("#cfg-mode").TypeAsync("0640");
        await Switch(cut, "Secret").PressAsync();
        await cut.Find("#cfg-content").TypeAsync("server { listen 80; }");
        await PageRig.Button(cut, "Add config file").PressAsync();
        Assert.NotEmpty(cut.FindAll("#sec-configs .gb-field-error"));
        await cut.Find("#cfg-path").TypeAsync("/etc/nginx/conf.d/site.conf");
        await PageRig.Button(cut, "Add config file").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-cfg[data-path='/etc/nginx/conf.d/site.conf']")), Wait);
        var row = () => cut.Find(".gb-cfg[data-path='/etc/nginx/conf.d/site.conf']");
        Assert.Contains("Secret", PageRig.Text(row()));
        Assert.Contains("At the next deploy", PageRig.Text(row()));

        // Its contents changed: rewritten where the app has it, and a restart offered.
        await row().QuerySelector("button[aria-label^='Change']")!.ClickAsync(new MouseEventArgs());
        await cut.Find("#cfg-content").TypeAsync("server { listen 8080; }");
        await PageRig.Button(cut, "Save config file").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("is saved", PageRig.Text(cut.Find("#sec-configs .gb-banner"))), Wait);
        await PageRig.Button(cut.Find("#sec-configs .gb-banner"), "Restart orb").PressAsync();
        Assert.Equal((Severity.Success, "Restarted orb."), page.Said[^1]);
        Assert.Empty(cut.FindAll("#sec-configs .gb-banner"));

        // Rewritten again, the banner dismissed; an edit cancelled.
        await row().QuerySelector("button[aria-label^='Change']")!.ClickAsync(new MouseEventArgs());
        await cut.Find("#cfg-content").TypeAsync("server { listen 8081; }");
        await PageRig.Button(cut, "Save config file").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#sec-configs .gb-banner")), Wait);
        await cut.Find("#sec-configs .gb-banner button[aria-label=Dismiss]").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("#sec-configs .gb-banner"));
        await row().QuerySelector("button[aria-label^='Change']")!.ClickAsync(new MouseEventArgs());
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.Empty(cut.FindAll("#gb-cfg-editor"));

        // A restart Docker refuses: said.
        await row().QuerySelector("button[aria-label^='Change']")!.ClickAsync(new MouseEventArgs());
        await cut.Find("#cfg-content").TypeAsync("server { listen 8082; }");
        await PageRig.Button(cut, "Save config file").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#sec-configs .gb-banner")), Wait);
        page.Rig.Engine.Failing["restart"] = "Error response from daemon: container is marked for removal";
        await PageRig.Button(cut.Find("#sec-configs .gb-banner"), "Restart orb").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);

        // Removed, after asking.
        await AnswerAsync(page, row().QuerySelector("button[aria-label^='Remove']")!, "Remove /etc/nginx/conf.d/site.conf?", "Remove");
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".gb-cfg")), Wait);
    }

    [Fact]
    public async Task An_image_apps_config_file_goes_into_its_mounts_through_the_apply_bar()
    {
        await using var page = new PageRig();
        HostData(page);
        await page.Rig.AddAsync(new AppDefinition { Name = "sample-index", Slug = "sample-index", Container = "sample-index", Source = AppSource.Existing });
        var view = await ViewAsync(page, "sample-index");
        var draft = ContainerSettingsDraft.From(AppsRig.ReadSettings(view.Inspect!, null));
        var changes = 0;
        var cut = page.Show<ConfigFilesSection>(p => p.Add(x => x.View, view).Add(x => x.Draft, draft).Add(x => x.Changed, () => changes++));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#sec-configs .gb-empty")), Wait);

        await PageRig.Button(cut, "Add config file").PressAsync();
        await cut.Find("#cfg-path").TypeAsync("/etc/nginx/nginx.conf");
        await cut.Find("#cfg-content").TypeAsync("events {}");
        await PageRig.Button(cut, "Add config file").PressAsync();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".gb-cfg")), Wait);
        Assert.Contains("Review and apply", PageRig.Text(cut.Find(".gb-cfg")));
        Assert.Equal(1, changes);
        var mount = Assert.Single(draft.Mounts, m => m.Target == "/etc/nginx/nginx.conf");
        Assert.True(mount.ReadOnly);

        // Moved: the old mount out, the new one in.
        await cut.Find(".gb-cfg button[aria-label^='Change']").ClickAsync(new MouseEventArgs());
        await cut.Find("#cfg-path").TypeAsync("/etc/nginx/conf.d/default.conf");
        await PageRig.Button(cut, "Save config file").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(2, changes), Wait);
        Assert.DoesNotContain(draft.Mounts, m => !m.Removed && m.Target == "/etc/nginx/nginx.conf");
        Assert.Contains(draft.Mounts, m => !m.Removed && m.Target == "/etc/nginx/conf.d/default.conf");

        // Removed: its mount goes too.
        await AnswerAsync(page, cut.Find(".gb-cfg button[aria-label^='Remove']"), "It goes from the app's container with Review and apply", "Remove");
        Assert.Equal(3, changes);
        Assert.DoesNotContain(draft.Mounts, m => !m.Removed && m.Target == "/etc/nginx/conf.d/default.conf");
    }

    [Fact]
    public async Task A_containers_first_config_file_gives_it_its_row_and_the_page_reads_it_again()
    {
        await using var page = new PageRig();
        HostData(page);
        var view = await ViewAsync(page, "sample-index");
        Assert.Null(view.Summary.AppId);
        var saved = 0;
        var cut = page.Show<ConfigFilesSection>(p => p.Add(x => x.View, view).Add(x => x.Saved, () => saved++));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#sec-configs .gb-empty")), Wait);

        await PageRig.Button(cut, "Add config file").PressAsync();
        await cut.Find("#cfg-path").TypeAsync("/etc/app.conf");
        await cut.Find("#cfg-content").TypeAsync("level = info");
        await PageRig.Button(cut, "Add config file").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(1, saved), Wait);
        Assert.Equal((Severity.Success, "Added /etc/app.conf: Review and apply mounts it."), page.Said[^1]);
        Assert.NotNull((await ViewAsync(page, "sample-index")).Summary.AppId);
    }

    [Fact]
    public async Task A_compose_apps_config_file_names_its_service_and_failures_are_said()
    {
        await using var page = new PageRig();
        HostData(page);
        var row = new AppDefinition { Name = "stack", Slug = "stack", Container = "gb-stack", Source = AppSource.Compose, WebService = "web", ComposeFile = "services: {}" };
        var id = await page.Rig.AddAsync(row);
        var deployments = new List<Deployment>
        {
            new() { Id = 1, AppId = id, Status = DeployStatus.Succeeded, Images = """{"images":{"web":"nginx:1.27","worker":"acme/worker:2"},"ids":{}}""" },
        };
        var summary = new AppSummary("gb-stack", id, "stack", "gb-stack", AppSource.Compose, ContainerRole.App, ImageOrigin.Built, "nginx:1.27", null,
            AppState.Running, "Running", null, [], null, null, null, false, false, null);
        var view = new AppView(summary, row, null, null, null, new AppDetail(row, new AppStatusInfo(AppRunState.Running, "Running", ""), deployments, null, null), null, null);
        var cut = page.Show<ConfigFilesSection>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#sec-configs .gb-empty")), Wait);

        // Its services from its last release, the web one first; the file goes to the worker.
        await PageRig.Button(cut, "Add config file").PressAsync();
        Assert.Equal(["web (the web service)", "worker"], cut.FindAll("#cfg-service option").Select(o => o.TextContent));
        await cut.Find("#cfg-service").ChangeToAsync("worker");
        await cut.Find("#cfg-path").TypeAsync("/app/worker.yml");
        await cut.Find("#cfg-content").TypeAsync("queues: [mail]");
        await PageRig.Button(cut, "Add config file").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains("worker", PageRig.Text(cut.Find(".gb-cfg .gb-tag"))), Wait);

        // The database refuses the next save: said, and the editor stays with what was typed.
        await RefuseWritesAsync(page, "ConfigFiles");
        await cut.Find(".gb-cfg button[aria-label^='Change']").ClickAsync(new MouseEventArgs());
        await cut.Find("#cfg-content").TypeAsync("queues: [mail, sms]");
        await PageRig.Button(cut, "Save config file").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.NotEmpty(cut.FindAll("#gb-cfg-editor"));

        // The files can't be read: said, and none listed.
        await LoseAsync(page, "ConfigFiles");
        var lost = page.Show<ConfigFilesSection>(p => p.Add(x => x.View, view with { Summary = view.Summary with { AppId = id } }));
        lost.WaitForAssertion(() => Assert.NotEmpty(lost.FindAll("#sec-configs .gb-empty")), Wait);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
    }

    // ---- Databases ----

    [Fact]
    public async Task An_apps_databases_are_listed_copied_and_removed_and_a_kind_and_server_are_picked()
    {
        await using var page = new PageRig();
        PostgresAnswers(page);
        page.Rig.Engine.SetRunning("postgres", DateTime.UtcNow.AddHours(-1));
        var (pg, redis) = await DatabasesAsync(page);
        var view = await ViewAsync(page, "gb-orb");
        var saved = 0;
        var cut = page.Show<DatabasesSection>(p => p.Add(x => x.View, view).Add(x => x.Saved, () => saved++));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("#sec-databases .gb-db").Count), Wait);
        Assert.Contains("Redis", PageRig.Text(cut.FindAll("#sec-databases .gb-db").Single(d => PageRig.Text(d).Contains("REDIS_URL", StringComparison.Ordinal))));

        // Copied: blocked by the browser, then copied.
        await PageRig.Button(cut.FindAll("#sec-databases .gb-db")[0], "Copy connection string").PressAsync();
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        page.JSInterop.Setup<bool>("gitberth.copy", _ => true).SetResult(true);
        await PageRig.Button(cut.FindAll("#sec-databases .gb-db")[0], "Copy connection string").PressAsync();
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        Assert.StartsWith("Copied ", page.Said[^1].Text);

        // The kind, the server and the variable: picked and typed.
        await cut.FindAll("#sec-databases .gb-seg-btn").Single(b => PageRig.Text(b) == "Redis").PressAsync();
        Assert.Equal("REDIS_URL", cut.Find("#db-variable").GetAttribute("value"));
        await cut.FindAll("#sec-databases .gb-seg-btn").Single(b => PageRig.Text(b) == "Postgres").PressAsync();
        Assert.Equal("DATABASE_URL", cut.Find("#db-variable").GetAttribute("value"));
        await cut.Find("#db-server").ChangeToAsync("postgres");
        await cut.Find("#db-variable").TypeAsync("SHOP_DB");
        await cut.Find("#db-variable").ChangeToAsync("SHOP_DB");

        // Removed, its data kept.
        var remove = cut.Find($"button[aria-label='Remove the database {redis.Name}']").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains($"Remove {redis.Name}?", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await DialogButton(page, "Remove it").PressAsync();
        await remove.WaitAsync(Wait);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("#sec-databases .gb-db")), Wait);
        // Asked, and left: nothing changes.
        remove = cut.Find($"button[aria-label='Remove the database {pg.Name}']").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        await DialogButton(page, "Cancel").PressAsync();
        await remove.WaitAsync(Wait);
        Assert.Single(cut.FindAll("#sec-databases .gb-db"));
    }

    [Fact]
    public async Task What_the_databases_section_says_when_a_database_or_docker_fails_it()
    {
        await using var page = new PageRig();
        var (pg, _) = await DatabasesAsync(page);
        var view = await ViewAsync(page, "gb-orb");
        var cut = page.Show<DatabasesSection>(p => p.Add(x => x.View, view));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("#sec-databases .gb-db").Count), Wait);
        // The server isn't running: each database says so.
        Assert.NotEmpty(cut.FindAll("#sec-databases .gb-db-problem"));
        Assert.Contains("No Postgres server for it yet", PageRig.Text(cut.Find("#sec-databases .gb-banner")));

        // A variable that won't do: said under the field; Redis without a problem in the variable: said in a snackbar.
        await cut.FindAll("#sec-databases .gb-seg-btn").Single(b => PageRig.Text(b) == "Redis").PressAsync();
        await cut.Find("#db-variable").TypeAsync("1BAD");
        await PageRig.Button(cut, "Add database").PressAsync();
        Assert.NotEmpty(cut.FindAll("#sec-databases .gb-field-error"));

        // Gone meanwhile: a copy says so.
        await SqlAsync(page, $"DELETE FROM \"ManagedDatabases\" WHERE \"Id\" = {pg.Id}");
        await PageRig.Button(cut.FindAll("#sec-databases .gb-db").First(d => PageRig.Text(d).Contains("DATABASE_URL", StringComparison.Ordinal)), "Copy connection string").PressAsync();
        Assert.Equal((Severity.Warning, "That database isn't the app's any more."), page.Said[^1]);

        // The apps can't be read: what the variable replaces isn't said, and a copy, an add and a remove say why.
        await LoseAsync(page, "Apps");
        await cut.Find("#db-variable").TypeAsync("CACHE_URL");
        await cut.Find("#db-variable").ChangeToAsync("CACHE_URL");
        await LoseAsync(page, "ManagedDatabases");
        await PageRig.Button(cut.FindAll("#sec-databases .gb-db")[0], "Copy connection string").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        var said = page.Said.Count;
        await PageRig.Button(cut, "Add database").PressAsync();
        Assert.Equal(said + 1, page.Said.Count);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        var remove = cut.Find("button[aria-label^='Remove the database']").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog")), Wait);
        await DialogButton(page, "Remove it").PressAsync();
        await remove.WaitAsync(Wait);
        Assert.Equal(said + 2, page.Said.Count);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);

        // Read again: none, said; and Docker can't list the servers.
        page.Rig.Engine.BeforeCommand = line => line.StartsWith("ps", StringComparison.Ordinal) ? throw new InvalidOperationException("Cannot connect to the Docker daemon.") : Task.CompletedTask;
        var lost = page.Show<DatabasesSection>(p => p.Add(x => x.View, view));
        lost.WaitForAssertion(() => Assert.NotEmpty(lost.FindAll("#sec-databases .gb-empty")), Wait);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
    }

    // ---- helpers ----

    private static IElement Switch<T>(IRenderedComponent<T> cut, string title) where T : IComponent =>
        cut.Find($"button[role=switch][aria-label='{title}']");

    private static string Refusal(IRenderedComponent<UploadCard> cut) => PageRig.Text(cut.Find(".gb-banner .gb-banner-sub"));

    private static async Task<AppView> ViewAsync(PageRig page, string key) =>
        await page.Rig.Catalog.GetAsync(key, "10.1.1.80") ?? throw new InvalidOperationException($"No app {key}.");

    // An uploaded app that runs an earlier upload than its newest (or, with nothingYet, before its first).
    private static AppView Uploaded(bool nothingYet = false)
    {
        var row = new AppDefinition
        {
            Id = 42, Name = "site", Slug = "site", Container = "gb-site", Source = AppSource.Upload,
            UploadName = nothingYet ? null : "site.zip", UploadSize = 2048, UploadedAt = DateTime.UtcNow.AddMinutes(-5), UploadedBy = "admin",
            UploadSha = nothingYet ? null : new string('a', 64), CurrentCommit = nothingYet ? null : new string('b', 64),
        };
        var summary = new AppSummary("gb-site", 42, "site", "gb-site", AppSource.Upload, ContainerRole.App, ImageOrigin.Built, "gitberth/site:bbbbbbb", null,
            AppState.Running, "Running", null, [], null, null, null, false, false, null);
        return new AppView(summary, row, null, null, null, null, null, null);
    }

    // Where Gitberth's /data is on the host, as its own container says.
    private static void HostData(PageRig page) =>
        page.Services.AddSingleton(new SelfContainer(page.Rig.Cli, page.Rig.Options, NullLogger<SelfContainer>.Instance) { DataHostDir = "/var/lib/docker/volumes/gitberth-data/_data" });

    // psql in every Postgres container answers as a superuser of Postgres 18.1.
    private static void PostgresAnswers(PageRig page) =>
        page.Services.AddSingleton(new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args is ["exec", ..] && args.Contains("psql")
                ? Task.FromResult(new ProcessResult(0, "180001|t\n", ""))
                : page.Rig.Engine.RunAsync(args, options, ct),
        });

    // orb's databases: one on postgres, and a Redis of its own.
    private static async Task<(ManagedDatabase Postgres, ManagedDatabase Redis)> DatabasesAsync(PageRig page)
    {
        var pg = new ManagedDatabase
        {
            AppId = page.Rig.OrbId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "orb", Role = "orb", Variable = "DATABASE_URL",
            ProtectedPassword = page.Rig.Protector.Protect("pw-orb"),
        };
        var redis = new ManagedDatabase
        {
            AppId = page.Rig.OrbId, Kind = DatabaseKind.Redis, Server = "gb-orb-redis", Name = "orb-redis", Variable = "REDIS_URL",
            ProtectedPassword = page.Rig.Protector.Protect("pw-redis"),
        };
        await page.Rig.AddAsync(pg);
        await page.Rig.AddAsync(redis);
        return (pg, redis);
    }
}
