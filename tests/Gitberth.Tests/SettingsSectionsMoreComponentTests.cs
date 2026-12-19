using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Agents;
using Gitberth.Backup;
using Gitberth.Components.Shared;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.Images;
using Gitberth.Logs;
using Gitberth.Notifications;
using Gitberth.Services;
using Gitberth.SharedVariables;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MudBlazor;
using static Gitberth.Tests.PageSteps;

namespace Gitberth.Tests;

/// <summary>
/// More of Settings as someone uses it: automatic backups' schedule, destination and passphrase; logs' limits and
/// destinations (added, edited, tested, failing); shared variables revealed, applied and refused; Postgres servers made the
/// default; Gitberth's own update checked and started; API tokens made and revoked; and the build cache cleared, each
/// with what it says when the database, Docker or the browser fails it.
/// </summary>
public sealed class SettingsSectionsMoreComponentTests
{
    // ---- Automatic backups ----

    [Fact]
    public async Task Automatic_backups_fields_follow_the_schedule_and_the_destination_chosen_and_a_save_that_fails_is_said()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<IBackupService>(new BackupStandIn());
        var auto = page.Services.GetRequiredService<AutoBackups>();
        await auto.SetPassphraseAsync("correct horse battery", "correct horse battery");
        var cut = AutoBackup(page);

        // Every week: the day and the time, in Gitberth's time zone; every N hours: how many.
        await Choose(cut, "Every week");
        await cut.Find("#ab-day").ChangeToAsync("Friday");
        Assert.Equal("Friday", cut.Find("#ab-day").GetAttribute("value"));
        await cut.Find("#ab-at").ChangeToAsync("04:30");
        Assert.Contains("Gitberth's time zone: ", PageRig.Text(cut.Find("#auto-backup")));
        await Choose(cut, "Every N hours");
        Assert.Empty(cut.FindAll("#ab-day"));
        await cut.Find("#ab-hours").ChangeToAsync("lots");
        Assert.Contains("Every 1 to 168 hours.", cut.Find("#ab-problem").TextContent);
        await cut.Find("#ab-hours").ChangeToAsync("12");

        // A share: its domain too; a bucket: path-style addresses switched; then a folder.
        await Choose(cut, "A network share (SMB)");
        await cut.Find("#ab-share").TypeAsync("//nas/backups");
        await cut.Find("#ab-smb-user").TypeAsync("backup");
        await cut.Find("#ab-smb-domain").TypeAsync("WORKGROUP");
        Assert.Equal("WORKGROUP", cut.Find("#ab-smb-domain").GetAttribute("value"));
        await Choose(cut, "An S3 bucket");
        var pathStyle = Switch(cut, "Path-style addresses").GetAttribute("aria-checked");
        await Switch(cut, "Path-style addresses").PressAsync();
        Assert.NotEqual(pathStyle, Switch(cut, "Path-style addresses").GetAttribute("aria-checked"));
        await Choose(cut, "A folder on this host");
        await cut.Find("#ab-folder").TypeAsync("/mnt/backups");
        await Switch(cut, "Stop everything while saving").PressAsync();
        Assert.Equal("true", Switch(cut, "Stop everything while saving").GetAttribute("aria-checked"));

        // The database refuses the save: said until dismissed, and nothing is saved.
        await RefuseWritesAsync(page, "Settings");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.StartsWith("Not saved They couldn't be saved: ", PageRig.Text(cut.Find("#auto-backup .gb-banner")));
        await cut.Find("#auto-backup .gb-banner button[aria-label=Dismiss]").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("#auto-backup .gb-banner"));
        Assert.Equal(AutoSchedule.Off, (await auto.ConfigAsync()).Schedule);
    }

    [Fact]
    public async Task A_save_whose_settings_changed_behind_the_page_is_refused_by_its_own_check_and_said()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<IBackupService>(new BackupStandIn());
        var auto = page.Services.GetRequiredService<AutoBackups>();
        await auto.SetPassphraseAsync("correct horse battery", "correct horse battery");
        await auto.SaveAsync((await auto.ConfigAsync()) with
        {
            Schedule = AutoSchedule.Daily, At = "03:00", Where = AutoDestinationKind.Smb, SmbShare = "//nas/backups", SmbUser = "backup",
        }, smbPassword: "pw-for-the-share", s3Secret: null);
        var cut = AutoBackup(page);
        Assert.Contains("Saved, encrypted: leave it empty to keep it.", PageRig.Text(cut.Find("#auto-backup")));

        // The share's saved password went meanwhile (the page hasn't heard yet): the save's own check refuses it, and says why.
        var config = typeof(AutoBackups).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!;
        config.SetValue(auto, ((AutoBackupConfig)config.GetValue(auto)!) with { SmbPassword = null });
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal("Not saved Enter the share's password.", PageRig.Text(cut.Find("#auto-backup .gb-banner")));
    }

    [Fact]
    public async Task Under_the_key_it_says_to_set_the_passphrase_again_when_files_arent_marked_or_the_mark_key_isnt_here()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<IBackupService>(new BackupStandIn());
        var auto = page.Services.GetRequiredService<AutoBackups>();
        await auto.SetPassphraseAsync("correct horse battery", "correct horse battery");
        var cut = AutoBackup(page);
        Assert.NotEmpty(cut.FindAll("#ab-key"));
        Assert.Empty(cut.FindAll("#ab-unmarked, #ab-mark-missing"));

        // Its mark key isn't here (Gitberth's data came back from a backup made by hand): no run until it's set again.
        File.Delete(new BackupPaths(page.Services.GetRequiredService<GitberthOptions>()).MarkKey);
        Assert.Contains(AutoBackupView.MarkMissing, PageRig.Text(AutoBackup(page).Find("#ab-mark-missing")), StringComparison.Ordinal);

        // A key pair from before Gitberth marked its files.
        var config = typeof(AutoBackups).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!;
        config.SetValue(auto, ((AutoBackupConfig)config.GetValue(auto)!) with { Key = MarkedBackupTests.Legacy() });
        var legacy = AutoBackup(page);
        Assert.Contains(AutoBackupView.UnmarkedKey, PageRig.Text(legacy.Find("#ab-unmarked")), StringComparison.Ordinal);
        Assert.Empty(legacy.FindAll("#ab-mark-missing"));
    }

    [Fact]
    public async Task The_passphrase_change_is_offered_and_cancelled_and_a_test_that_cant_run_says_why()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<IBackupService>(new BackupStandIn());
        var auto = page.Services.GetRequiredService<AutoBackups>();
        await auto.SetPassphraseAsync("correct horse battery", "correct horse battery");
        var cut = AutoBackup(page);
        Assert.NotEmpty(cut.FindAll("#ab-key"));

        // Change passphrase…: the fields, and Cancel puts the key's line back.
        await PageRig.Button(cut, "Change passphrase…").PressAsync();
        await cut.Find("#ab-pass").TypeAsync("another one here");
        Assert.Contains("A new key is made for it.", PageRig.Text(cut.Find("#auto-backup")));
        await PageRig.Button(cut, "Cancel").PressAsync();
        Assert.NotEmpty(cut.FindAll("#ab-key"));
        Assert.Empty(cut.FindAll("#ab-pass"));

        // The settings can't be read when the destination is tested: said where the test's result goes.
        await LoseAsync(page, "Settings");
        typeof(AutoBackups).GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(auto, null);
        await PageRig.Button(cut, "Test the destination").PressAsync();
        Assert.StartsWith("The test didn't run: ", PageRig.Text(cut.Find("#ab-test")));
        Assert.Contains("no such table: Settings", PageRig.Text(cut.Find("#ab-test")));
    }

    // ---- Logs ----

    [Fact]
    public async Task Logs_limits_out_of_range_are_said_and_a_save_the_database_refuses_too()
    {
        await using var page = new PageRig();
        var cut = page.Show<LogsSection>();
        cut.WaitForAssertion(() => Assert.DoesNotContain("couldn't be read", cut.Find("#logs-size").TextContent), Wait);

        await cut.Find("#logs-gb").ChangeToAsync("5000");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        await cut.Find("#logs-gb").ChangeToAsync("not a number");
        Assert.Equal("5000", cut.Find("#logs-gb").GetAttribute("value"));
        await cut.Find("#logs-gb").ChangeToAsync("2.5");
        await RefuseWritesAsync(page, "Settings");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("Couldn't save it: ", page.Said[^1].Text);
        Assert.False(PageRig.Button(cut, "Save").HasAttribute("disabled"));
        Assert.Equal("1.0 GB", LogsSection.Bytes(1L << 30));
    }

    [Fact]
    public async Task A_log_destination_is_tested_edited_and_shown_failing_and_a_store_that_cant_be_read_or_kept_is_said()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton(new LogStore(new GitberthOptions { DataDir = Path.Combine(page.Rig.Options.DataDir, "gone", "deeper") }));
        var collector = page.Services.GetRequiredService<LogCollector>();
        typeof(LogCollector).GetProperty(nameof(LogCollector.Problem))!.SetValue(collector, "The log store couldn't be written.");
        var logs = page.Services.GetRequiredService<LogSettings>();
        await logs.SaveDrainAsync(new LogDrain { Id = "d1", Kind = DrainKind.Http, Name = "Collector", Url = "https://logs.example.com/in", Token = "s3cr3t" });
        var refuses = true;
        page.Http.Answer = request => request.RequestUri!.Host == "logs.example.com"
            ? new HttpResponseMessage(refuses ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent("") }
            : FakeHttp.Json("""{"message":"Not Found"}""", HttpStatusCode.NotFound);
        var shipper = page.Services.GetRequiredService<LogShipper>();
        shipper.Gather = TimeSpan.FromMilliseconds(20);
        shipper.FirstWait = TimeSpan.FromMinutes(5);
        var cut = page.Show<LogsSection>();

        Assert.Equal("Logs aren't being kept The log store couldn't be written. Gitberth tries again with each new line.", PageRig.Text(cut.Find("#logs .gb-banner")));
        Assert.Equal("Kept now The log store couldn't be read.", PageRig.Text(cut.Find("#logs-size")));
        var row = () => cut.Find("#logs .gb-notirow");
        Assert.Contains("HTTP · https://logs.example.com/in · Every app", PageRig.Text(row()));

        // Each control is found as it's used (PageRig.PressAsync): the shipper's health renders the list again on its own,
        // and the dialog renders again once it has read the apps.
        // Tested: refused, then taken.
        await page.PressAsync(() => PageRig.Button(row(), "Test"));
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("The test line didn't go: ", page.Said[^1].Text);
        refuses = false;
        await page.PressAsync(() => PageRig.Button(row(), "Test"));
        Assert.Equal((Severity.Success, "A test line went to Collector."), page.Said[^1]);

        // A line that can't be sent: the destination says it's failing.
        refuses = true;
        shipper.Offer(new PendingLine(new LogSource("ctr:gb-orb", "gb-orb", "orb"), "", DateTime.UtcNow, LogStreamKind.Stdout, "GET / 200"));
        cut.WaitForAssertion(() => Assert.Equal("failing", row().QuerySelector("[data-health]")?.GetAttribute("data-health")), Wait);
        Assert.StartsWith("Failing for ", PageRig.Text(row().QuerySelector("[data-health]")!));

        // Edited: its name; saved and said.
        var edit = page.PressAsync(() => PageRig.Button(row(), "Edit"));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#dr-name")), Wait);
        await page.TypeAsync(() => page.Layer.Find("#dr-name"), "Central");
        await page.PressAsync(() => DialogButton(page, "Save"));
        await edit.WaitAsync(Wait);
        Assert.Equal((Severity.Success, "Saved Central."), page.Said[^1]);
    }

    [Fact]
    public async Task The_log_destination_dialog_takes_chosen_apps_a_syslog_transport_and_asks_for_a_token_again_for_a_new_URL()
    {
        await using var page = new PageRig();
        var logs = page.Services.GetRequiredService<LogSettings>();
        await logs.SaveDrainAsync(new LogDrain
        {
            Id = "d1", Kind = DrainKind.Http, Name = "Collector", Url = "https://logs.example.com/in", Token = "s3cr3t", AllApps = false,
            Apps = [new DrainApp("orb", ["app:orb"]), new DrainApp("old-app", ["app:old-app"])],
        });
        var cut = page.Show<LogsSection>();

        // Each control is found as it's used (PageRig.PressAsync): the dialog renders again once it has read the apps, and
        // its segmented choices get new handlers when it does.
        // Edit: its apps chosen, one that's gone still listed; a new URL without the token is refused.
        var edit = page.PressAsync(() => PageRig.Button(cut.Find("#logs .gb-notirow"), "Edit"));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-drain-apps input")), Wait);
        var apps = page.Layer.FindAll(".gb-drain-apps label").Select(PageRig.Text).ToList();
        Assert.Contains("old-app", apps);
        Assert.Contains("orb", apps);
        Assert.Equal("orb", PageRig.Text(page.Layer.FindAll(".gb-drain-apps label").Single(l => l.QuerySelector("input")!.HasAttribute("checked") && PageRig.Text(l) == "orb")));
        await page.TypeAsync(() => page.Layer.Find("#dr-url"), "https://other.example.com/in");
        await page.PressAsync(() => DialogButton(page, "Save"));
        page.Layer.WaitForAssertion(() => Assert.Contains("The URL changed, so enter the password or token again", PageRig.Text(page.Layer.Find(".mud-dialog .gb-banner"))), Wait);
        // Every app unticked: refused too.
        while (page.Layer.FindAll(".gb-drain-apps input").Any(b => b.HasAttribute("checked")))
            await page.Renderer.Dispatcher.InvokeAsync(() => page.Layer.FindAll(".gb-drain-apps input").First(b => b.HasAttribute("checked")).ChangeAsync(new ChangeEventArgs { Value = false }));
        await page.TypeAsync(() => page.Layer.Find("#dr-token"), "n3w");
        await page.PressAsync(() => DialogButton(page, "Save"));
        page.Layer.WaitForAssertion(() => Assert.Contains("Choose at least one app", PageRig.Text(page.Layer.Find(".mud-dialog .gb-banner"))), Wait);
        await page.Renderer.Dispatcher.InvokeAsync(() =>
            page.Layer.FindAll(".gb-drain-apps input").First(i => PageRig.Text(i.ParentElement!) == "orb").ChangeAsync(new ChangeEventArgs { Value = true }));
        await page.PressAsync(() => DialogButton(page, "Cancel"));
        await edit.WaitAsync(Wait);
        Assert.Equal("https://logs.example.com/in", logs.Drains[0].Url);

        // A new one: Loki with a token, then syslog over TLS (its port follows), chosen apps; cancelled.
        var add = page.PressAsync(() => PageRig.Button(cut, "Add a destination"));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#drain-dialog")), Wait);
        await page.PressAsync(() => DialogSeg(page, "Token"));
        Assert.NotEmpty(page.Layer.FindAll("#dr-token"));
        await page.PressAsync(() => DialogSeg(page, "Syslog"));
        Assert.Equal("514", page.Layer.Find("#dr-port").GetAttribute("value"));
        await page.PressAsync(() => DialogSeg(page, "TLS"));
        Assert.Equal("6514", page.Layer.Find("#dr-port").GetAttribute("value"));
        await page.PressAsync(() => DialogSeg(page, "TCP"));
        Assert.Equal("514", page.Layer.Find("#dr-port").GetAttribute("value"));
        await page.PressAsync(() => DialogSeg(page, "Chosen apps"));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".gb-drain-apps input")), Wait);
        await page.PressAsync(() => DialogButton(page, "Cancel"));
        await add.WaitAsync(Wait);

        // The apps can't be read: the dialog says so, and keeps the destination's own.
        await LoseAsync(page, "Apps");
        edit = page.PressAsync(() => PageRig.Button(cut.Find("#logs .gb-notirow"), "Edit"));
        page.Layer.WaitForAssertion(() => Assert.Contains("The apps couldn't be read: ", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        Assert.Equal(["old-app", "orb"], page.Layer.FindAll(".gb-drain-apps label").Select(PageRig.Text).Order(StringComparer.Ordinal));
        await page.PressAsync(() => DialogButton(page, "Cancel"));
        await edit.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_log_destination_past_the_limit_is_refused_when_another_took_the_last_place_meanwhile()
    {
        await using var page = new PageRig();
        var logs = page.Services.GetRequiredService<LogSettings>();
        for (var i = 1; i < LogSettings.MaxDrains; i++)
            await logs.SaveDrainAsync(new LogDrain { Id = $"d{i}", Kind = DrainKind.Http, Name = $"Sink {i}", Url = $"https://logs{i}.example.com/in" });
        var cut = page.Show<LogsSection>();

        // Each control found as it's used: the dialog renders again once it has read the apps (PageRig.PressAsync).
        var add = page.PressAsync(() => PageRig.Button(cut, "Add a destination"));
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#drain-dialog")), Wait);
        await page.PressAsync(() => DialogSeg(page, "HTTP"));
        await page.TypeAsync(() => page.Layer.Find("#dr-url"), "https://late.example.com/in");
        await logs.SaveDrainAsync(new LogDrain { Id = "late", Kind = DrainKind.Http, Name = "Late", Url = "https://other.example.com/in" });
        await page.PressAsync(() => DialogButton(page, "Add and send a test"));
        await add.WaitAsync(Wait);
        // In plain words, without .NET's " (Parameter 'drain')" after them.
        Assert.Equal((Severity.Error, $"Gitberth sends logs to at most {LogSettings.MaxDrains} places."), page.Said[^1]);
    }

    // ---- Shared variables ----

    [Fact]
    public async Task Apps_that_cant_take_shared_variables_are_listed_with_why_and_no_Apply()
    {
        await using var page = new PageRig();
        page.Rig.Engine.AddLike("sample-index", "web-c", new Dictionary<string, string>
        {
            ["com.docker.compose.project"] = "web", ["com.docker.compose.service"] = "web",
            ["com.docker.compose.project.config_files"] = "/opt/web/compose.yml", ["com.docker.compose.project.working_dir"] = "/opt/web",
        });
        await page.Rig.AddAsync(new AppDefinition { Name = "web-c", Slug = "web-c", Container = "web-c", Source = Gitberth.Apps.AppSource.Existing });
        var shared = page.Services.GetRequiredService<SharedVariableService>();
        var tz = await shared.SaveAsync(new SharedEdit(null, "TZ", "UTC", false, false, EnvScope.All, false));
        await shared.PickAsync("web-c", tz.Id, true);
        var cut = Shared(page);

        cut.WaitForAssertion(() => Assert.Equal("Apps that can't take them", PageRig.Text(cut.Find("#shared-pending .gb-label"))), Wait);
        var row = cut.Find("#shared-pending [data-app=web-c]");
        Assert.StartsWith("Compose made its container", PageRig.Text(row.QuerySelector(".gb-regrow-s")!));
        Assert.Empty(row.QuerySelectorAll("button"));
    }

    [Fact]
    public async Task After_an_apply_the_list_is_read_again_until_nothing_waits()
    {
        await using var page = new PageRig();
        var shared = page.Services.GetRequiredService<SharedVariableService>();
        var tz = await shared.SaveAsync(new SharedEdit(null, "TZ", "Europe/Paris", false, false, EnvScope.All, true));
        var cut = Shared(page);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#shared-pending [data-app=gb-orb]")), Wait);
        await page.PressAsync(() => PageRig.Button(cut.Find("#shared-pending [data-app=gb-orb]"), "Apply"));

        // The variable goes behind the page's back (straight from the database, so the page isn't told): only its own
        // follow, every 3 seconds after the apply, reads the list again, and it goes once nothing waits.
        await SqlAsync(page, $"DELETE FROM \"SharedVariables\" WHERE \"Id\" = {tz.Id}");
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#shared-pending")), Wait);
    }

    [Fact]
    public async Task Shared_variables_are_revealed_applied_and_a_name_taken_or_one_gone_is_said()
    {
        await using var page = new PageRig();
        var shared = page.Services.GetRequiredService<SharedVariableService>();
        await shared.SaveAsync(new SharedEdit(null, "SMTP_PASSWORD", "hunter22", true, false, EnvScope.All, true));
        await shared.SaveAsync(new SharedEdit(null, "TZ", "Europe/Paris", false, false, EnvScope.All, true));
        var cut = Shared(page);

        // A secret is masked until shown, and masked again.
        var smtp = () => cut.Find("[data-shared=SMTP_PASSWORD]");
        Assert.Equal("••••••••••", smtp().QuerySelector(".gb-envval")!.TextContent);
        await smtp().QuerySelector("button[aria-label='Show SMTP_PASSWORD']")!.ClickAsync(new MouseEventArgs());
        Assert.Equal("hunter22", smtp().QuerySelector(".gb-envval")!.TextContent);
        await smtp().QuerySelector("button[aria-label='Hide SMTP_PASSWORD']")!.ClickAsync(new MouseEventArgs());
        Assert.Equal("••••••••••", smtp().QuerySelector(".gb-envval")!.TextContent);

        // Not live in the Git apps yet: applied to one (a deploy without a build), with what came of it.
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#shared-pending .gb-notirow")), Wait);
        Assert.StartsWith("Not live in 2 apps yet", PageRig.Text(cut.Find("#shared-pending .gb-label")));
        await PageRig.Button(cut.Find("#shared-pending [data-app=gb-orb]"), "Apply").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains(page.Said, s => s.Text.Contains("orb", StringComparison.Ordinal)), Wait);

        // A second TZ for every deploy: refused, said.
        await AddAsync(page, cut, "TZ", "UTC");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("There's a shared TZ already", page.Said[^1].Text);

        // Edited while someone removed it: said.
        var edit = cut.Find("button[aria-label='Edit TZ']").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#sv-value")), Wait);
        await shared.RemoveAsync((await page.Services.GetRequiredService<SharedStore>().ListAsync()).Single(v => v.Key == "TZ").Id);
        await page.Layer.Find("#sv-value").TypeAsync("Asia/Tokyo");
        await DialogButton(page, "Save").PressAsync();
        await edit.WaitAsync(Wait);
        Assert.Equal((Severity.Error, "That shared variable isn't there any more."), page.Said[^1]);
    }

    [Fact]
    public async Task The_shared_variable_dialog_switches_says_what_wont_do_and_cancels()
    {
        await using var page = new PageRig();
        var cut = Shared(page);
        var add = PageRig.Button(cut, "Add a shared variable").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#sv-name")), Wait);
        var secret = () => page.Layer.Find(".mud-dialog button[role=switch][aria-label=Secret]");
        var buildTime = () => page.Layer.Find(".mud-dialog button[role=switch][aria-label='Build time']");

        await page.Layer.Find("#sv-name").TypeAsync("APP_MODE");
        await secret().PressAsync();
        Assert.Equal("password", page.Layer.Find("#sv-value").GetAttribute("type"));
        await buildTime().PressAsync();
        Assert.Equal("true", buildTime().GetAttribute("aria-checked"));
        // No value: said in the dialog.
        await DialogButton(page, "Add").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog .gb-banner")), Wait);
        await DialogButton(page, "Cancel").PressAsync();
        Assert.True((await add.WaitAsync(Wait).ContinueWith(_ => true)));
        Assert.Empty(await page.Services.GetRequiredService<SharedStore>().ListAsync());
    }

    [Fact]
    public async Task When_the_shared_variables_cant_be_read_the_section_shows_none()
    {
        await using var page = new PageRig();
        await LoseAsync(page, "SharedVariables");
        var cut = Shared(page);
        Assert.Equal("No shared variables yet", cut.Find("#shared-variables .gb-empty-title").TextContent.Trim());
        Assert.Empty(cut.FindAll("#shared-pending"));
    }

    // ---- Postgres servers ----

    [Fact]
    public async Task With_two_usable_servers_one_is_made_the_default_and_a_refusal_or_failure_is_said()
    {
        await using var page = new PageRig();
        PostgresAnswers(page);
        page.Rig.Engine.SetRunning("postgres", DateTime.UtcNow.AddHours(-1));
        page.Rig.Engine.AddLike("postgres", "pg-two");
        page.Rig.Engine.SetRunning("pg-two", DateTime.UtcNow.AddHours(-1));
        var cut = Servers(page);

        Assert.Contains("Choose where new databases go", PageRig.Text(cut.Find("#databases .gb-banner")));
        Assert.Equal(2, cut.FindAll("#databases .gb-db").Count(d => d.QuerySelectorAll("button").Any(b => PageRig.Text(b) == "Make it the default")));

        await PageRig.Button(cut.FindAll("#databases .gb-db").Single(d => PageRig.Text(d).Contains("pg-two", StringComparison.Ordinal)), "Make it the default").PressAsync();
        Assert.Equal((Severity.Success, "New databases go on pg-two now."), page.Said[^1]);
        cut.WaitForAssertion(() => Assert.Contains("Default", PageRig.Text(cut.FindAll("#databases .gb-db").Single(d => PageRig.Text(d).Contains("pg-two", StringComparison.Ordinal)))), Wait);

        // The other one stopped meanwhile: refused, said.
        page.Rig.Engine.SetExited("postgres", 0, DateTime.UtcNow);
        await PageRig.Button(cut.FindAll("#databases .gb-db").Single(d => PageRig.Text(d).Contains("postgres", StringComparison.Ordinal) && !PageRig.Text(d).Contains("pg-two", StringComparison.Ordinal)), "Make it the default").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.StartsWith("Gitberth can't use postgres: ", page.Said[^1].Text);

        // The database refuses the choice: said.
        page.Rig.Engine.SetRunning("postgres", DateTime.UtcNow);
        page.Services.GetRequiredService<DatabaseServers>().Forget();
        var again = Servers(page);
        await RefuseWritesAsync(page, "Settings");
        await PageRig.Button(again.FindAll("#databases .gb-db").First(d => d.QuerySelectorAll("button").Any(b => PageRig.Text(b) == "Make it the default")), "Make it the default").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
    }

    [Fact]
    public async Task When_docker_cant_list_the_servers_or_set_one_up_the_section_says_so()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton(new DatabaseServers(page.Rig.Home, page.Rig.Settings, page.Rig.Options, NullLogger<DatabaseServers>.Instance));
        page.Rig.Engine.BeforeCommand = line => line.StartsWith("ps", StringComparison.Ordinal) ? throw new InvalidOperationException("Cannot connect to the Docker daemon.") : Task.CompletedTask;
        var cut = Servers(page);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.NotEmpty(cut.FindAll("#databases .gb-empty, #databases [class*=empty]"));

        // No way to set one up from here: said.
        page.Rig.Engine.BeforeCommand = null;
        await PageRig.Button(cut, "Create a Postgres server").PressAsync();
        Assert.Equal((Severity.Error, "Gitberth can't set up a server from here."), page.Said[^1]);
    }

    [Fact]
    public async Task A_server_whose_setup_is_ending_says_its_being_set_up()
    {
        await using var page = new PageRig();
        var servers = page.Services.GetRequiredService<DatabaseServers>();
        var creation = new ServerCreation { Completion = new TaskCompletionSource<Gitberth.Sources.CreateResult>().Task };
        creation.Enter("Done");
        typeof(DatabaseServers).GetField("_creation", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(servers, creation);
        var cut = Servers(page);
        Assert.Equal("Setting up the server…", PageRig.Text(cut.Find("#databases .gb-ro-note")));
    }

    // ---- Gitberth's own update ----

    [Fact]
    public async Task A_check_that_fails_and_one_that_finds_nothing_newer_are_said()
    {
        await using var page = new PageRig();
        var fails = true;
        Updates(page, release: () => fails ? throw new HttpRequestException("GitHub answered 503 Service Unavailable") : new GitberthRelease("1.12.0", "v1.12.0", null, null, null, null), ownImage: null);
        var cut = UpdateCard(page);

        // Each control is found as it's pressed: a check raises Changed, and the card then reads its status again and
        // renders on its own, which gives the policy's buttons new handlers.
        await page.PressAsync(() => PageRig.Button(cut, "Check now"));
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        Assert.Equal("The last check didn't work: GitHub answered 503 Service Unavailable. Gitberth asks again in 6 hours.", PageRig.Text(cut.Find("#gu-check-problem")));
        Assert.Equal("Up to date, as far as the last check knows.", cut.Find("#gu-latest").TextContent);

        fails = false;
        await page.PressAsync(() => PageRig.Button(cut, "Check now"));
        Assert.Equal((Severity.Success, "Gitberth is up to date."), page.Said[^1]);

        // Update by itself, here where it can't replace itself: said so.
        await page.PressAsync(() => Policy(cut, "Update by itself"));
        Assert.Equal("This Gitberth can't replace itself, so it tells you instead.", cut.Find("#gu-policy").TextContent);
    }

    [Fact]
    public async Task Update_now_that_doesnt_start_shows_its_failed_step_stops_waiting_for_the_restart_and_says_why()
    {
        await using var page = new PageRig();
        Updates(page, release: () => new GitberthRelease("1.13.0", "v1.13.0", null, "Faster deploys.", "https://github.com/acme/gitberth/releases/1.13.0", null), ownImage: UpdateGitberthRules.PublishedImage + ":1.12.0");
        // Docker answers each call a moment later, as it does: the page hears each step while the update runs.
        page.Rig.Engine.BeforeRequest = async _ => await Task.Yield();
        var cut = UpdateCard(page);
        // Each control is found as it's pressed: the check, the policy and every step of the update raise Changed, and the
        // card then reads its status again (from Docker too, a moment later) and renders on its own, which gives the
        // policy's buttons new handlers.
        await page.PressAsync(() => PageRig.Button(cut, "Check now"));
        Assert.Equal((Severity.Info, "Gitberth 1.13.0 is out."), page.Said[^1]);

        // By itself: in the night window, here where it can.
        await page.PressAsync(() => Policy(cut, "Update by itself"));
        Assert.StartsWith("Between 03:00 and 05:00 (", cut.Find("#gu-policy").TextContent);

        await page.PressAsync(() => PageRig.Button(cut, "Update to 1.13.0"));
        cut.WaitForAssertion(() => Assert.Equal(Severity.Warning, page.Said[^1].Severity), Wait);
        Assert.StartsWith("The update didn't start: ", page.Said[^1].Text);
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.reloadAfterRestart");
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.stopRestartWatch");
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("#gu-steps li"), s => s.GetAttribute("data-state") == "Failed" && s.ClassList.Contains("gb-tone-critical")), Wait);
    }

    [Fact]
    public async Task An_update_that_ends_before_Gitberth_is_replaced_stops_waiting_for_the_restart()
    {
        await using var page = new PageRig();
        Updates(page, release: () => new GitberthRelease("1.13.0", "v1.13.0", null, null, null, null), ownImage: UpdateGitberthRules.PublishedImage + ":1.12.0");
        var pull = new TaskCompletionSource();
        page.Rig.Engine.BeforeRequest = path => path.EndsWith("/images/create", StringComparison.Ordinal) ? pull.Task : Task.CompletedTask;
        await page.Services.GetRequiredService<UpdateGitberth>().CheckAsync();
        var cut = UpdateCard(page);

        // Its pull runs: the page waits for the restart, and shows the step.
        var update = PageRig.Button(cut, "Update to 1.13.0").PressAsync();
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("#gu-steps li"), s => s.GetAttribute("data-state") == "Running"), Wait);
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.reloadAfterRestart");

        // The pull fails: the update ends here, and the page stops waiting as soon as it hears.
        pull.SetResult();
        await update.WaitAsync(Wait);
        Assert.True(page.JSInterop.Invocations.Count(i => i.Identifier == "gitberth.stopRestartWatch") >= 2);
        cut.WaitForAssertion(() => Assert.Equal("Failed", cut.FindAll("#gu-steps li")[^1].GetAttribute("data-state")), Wait);
    }

    [Fact]
    public async Task A_new_version_waits_while_a_deploy_runs()
    {
        await using var page = new PageRig();
        Updates(page, release: () => new GitberthRelease("1.13.0", "v1.13.0", null, null, null, null), ownImage: UpdateGitberthRules.PublishedImage + ":1.12.0");
        await page.Rig.AddAsync(new Deployment { AppId = page.Rig.OrbId, Status = DeployStatus.Building, CommitSha = "1d2948cc693a", StartedAt = DateTime.UtcNow });
        await page.Services.GetRequiredService<UpdateGitberth>().CheckAsync();
        var cut = UpdateCard(page);
        Assert.Equal("A deploy is running: update once it has ended.", cut.Find("#gu-busy").TextContent);
        Assert.True(PageRig.Button(cut, "Update to 1.13.0").HasAttribute("disabled"));
    }

    // ---- API tokens ----

    [Fact]
    public async Task A_token_is_made_its_setup_shown_for_another_client_and_dismissed_and_a_name_in_use_is_refused()
    {
        await using var page = new PageRig();
        var cut = Tokens(page);

        await cut.Find("#token-name").TypeAsync("Claude Code");
        await cut.FindAll("#agents .gb-seg-btn").Single(b => PageRig.Text(b) == "1 year").PressAsync();
        await PageRig.Button(cut, "Create token").PressAsync();
        Assert.Equal((Severity.Success, "Token Claude Code is ready. Copy it now: it isn't shown again."), page.Said[^1]);
        var clients = cut.FindAll(".gb-agent-clients .gb-seg-btn");
        Assert.True(clients.Count > 1);
        var other = PageRig.Text(clients[1]);
        await clients[1].PressAsync();
        Assert.Equal("true", cut.FindAll(".gb-agent-clients .gb-seg-btn").Single(b => PageRig.Text(b) == other).GetAttribute("aria-checked"));
        await cut.Find("#agents .gb-banner button[aria-label=Dismiss]").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll(".gb-agent-token"));

        // The same name again: said under the field.
        await cut.Find("#token-name").TypeAsync("claude code");
        await PageRig.Button(cut, "Create token").PressAsync();
        Assert.Contains("A token in use is called claude code already.", PageRig.Text(cut.Find("#agents .gb-agent-new")));
    }

    [Fact]
    public async Task A_token_that_expires_soon_is_tagged_and_failures_to_list_make_or_revoke_are_said()
    {
        await using var page = new PageRig();
        var tokens = page.Services.GetRequiredService<ApiTokens>();
        await tokens.CreateAsync("Nightly report", Gitberth.Data.ApiAccess.Read, 2);
        var cut = Tokens(page);
        Assert.Contains("expires in 2 days", PageRig.Text(cut.Find("#agents .gb-token")));

        // The database refuses a new one and the revoke: each said.
        await RefuseWritesAsync(page, "ApiTokens");
        await cut.Find("#token-name").TypeAsync("Cursor");
        await PageRig.Button(cut, "Create token").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        await AnswerAsync(page, PageRig.Button(cut.Find("#agents .gb-token"), "Revoke"), "Revoke the token Nightly report?", "Revoke");
        Assert.Equal(Severity.Error, page.Said[^1].Severity);

        // They can't be read: none listed, said.
        await LoseAsync(page, "ApiTokens");
        var lost = Tokens(page);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Empty(lost.FindAll("#agents .gb-token"));
    }

    // ---- The build cache ----

    [Fact]
    public async Task The_build_cache_says_what_the_next_cleanup_takes_and_is_cleared_after_asking()
    {
        await using var page = new PageRig();
        var old = DateTime.UtcNow.AddDays(-30).ToString("O");
        page.Rig.Engine.Answers = request => request.RequestUri!.AbsolutePath.EndsWith("/system/df", StringComparison.Ordinal)
            ? Json($$"""{"BuildCache":[{"ID":"a","Size":104857600,"Shared":false,"InUse":false,"CreatedAt":"{{old}}","LastUsedAt":"{{old}}"}]}""")
            : request.RequestUri!.AbsolutePath.EndsWith("/build/prune", StringComparison.Ordinal) ? Json("""{"SpaceReclaimed":104857600}""") : null;
        page.Services.AddSingleton<Gitberth.Railpack.IRailpackBuildKit>(new BrokenBuildKit());
        var cut = page.Show<BuildCacheRow>(p => p.Add(x => x.KeepDays, 7));
        cut.WaitForAssertion(() => Assert.DoesNotContain("Adding it up…", cut.Find("#build-cache").TextContent), Wait);
        Assert.Equal(2, cut.FindAll("#build-cache .gb-help span").Count + 1);
        Assert.Empty(cut.FindAll("#build-cache-railpack"));

        await AnswerAsync(page, PageRig.Button(cut, "Clear build cache"), "Clear the build cache?", "Clear build cache");
        Assert.Equal(Severity.Success, page.Said[^1].Severity);
        Assert.StartsWith("Cleared the build cache: ", page.Said[^1].Text);
    }

    // ---- helpers ----

    private static IElement Switch<T>(IRenderedComponent<T> cut, string title) where T : IComponent =>
        cut.Find($"button[role=switch][aria-label='{title.Replace("'", "\\'", StringComparison.Ordinal)}']");

    private static Task Choose(IRenderedComponent<AutoBackupSection> cut, string option) =>
        cut.FindAll("#auto-backup .gb-seg-btn").Single(b => PageRig.Text(b) == option).PressAsync();

    private static IElement DialogSeg(PageRig page, string option) =>
        page.Layer.FindAll(".mud-dialog .gb-seg-btn").Single(b => PageRig.Text(b) == option);

    private static IRenderedComponent<AutoBackupSection> AutoBackup(PageRig page)
    {
        var cut = page.Show<AutoBackupSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#auto-backup .gb-skel")), Wait);
        return cut;
    }

    private static IRenderedComponent<SharedVariablesSection> Shared(PageRig page)
    {
        var cut = page.Show<SharedVariablesSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#shared-variables .gb-skel")), Wait);
        return cut;
    }

    private static async Task AddAsync(PageRig page, IRenderedComponent<SharedVariablesSection> cut, string name, string value)
    {
        var add = PageRig.Button(cut, "Add a shared variable").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#sv-name")), Wait);
        await page.Layer.Find("#sv-name").TypeAsync(name);
        await page.Layer.Find("#sv-value").TypeAsync(value);
        await DialogButton(page, "Add").PressAsync();
        await add.WaitAsync(Wait);
    }

    private static IRenderedComponent<DatabaseServersSection> Servers(PageRig page)
    {
        var cut = page.Show<DatabaseServersSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#databases .gb-skel")), Wait);
        return cut;
    }

    // psql in every Postgres container answers as a superuser of Postgres 18.1.
    private static void PostgresAnswers(PageRig page) =>
        page.Services.AddSingleton(new DockerCli(page.Rig.Options)
        {
            Runner = (args, options, ct) => args is ["exec", ..] && args.Contains("psql")
                ? Task.FromResult(new ProcessResult(0, "180001|t\n", ""))
                : page.Rig.Engine.RunAsync(args, options, ct),
        });

    // Gitberth's own update, with the newest release as the test gives it; in its published image when one is given.
    private static void Updates(PageRig page, Func<GitberthRelease?> release, string? ownImage)
    {
        var own = page.Rig.Options;
        if (ownImage is not null) page.Rig.Engine.Inspect("gitberth")["Config"]!["Image"] = ownImage;
        page.Services.AddSingleton(sp => new UpdateGitberth(sp.GetRequiredService<SettingsService>(), sp.GetRequiredService<IHttpClientFactory>(), TestEngines.Home(api: sp.GetRequiredService<DockerApi>()),
            new GitberthOptions { DataDir = own.DataDir, RunningInContainer = true, OwnContainer = ownImage is null ? own.OwnContainer : "gitberth" },
            sp.GetRequiredService<Notifier>(), page.Rig.Db, sp.GetRequiredService<BackupService>(), sp.GetRequiredService<AutoBackups>(), sp.GetRequiredService<RestoreGate>(),
            sp.GetRequiredService<IRestoreService>(), NullLogger<UpdateGitberth>.Instance, page.Audit)
        {
            Latest = _ => Task.FromResult(release()),
            Version = "1.12.0",
        });
    }

    // A choice of "When a new version comes out".
    private static IElement Policy(IRenderedComponent<GitberthUpdateCard> cut, string option) =>
        cut.FindAll("#gitberth-update .gb-seg-btn").Single(b => PageRig.Text(b) == option);

    private static IRenderedComponent<GitberthUpdateCard> UpdateCard(PageRig page)
    {
        var cut = page.Show<GitberthUpdateCard>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#gitberth-update .gb-skel")), Wait);
        return cut;
    }

    private static IRenderedComponent<ApiTokensSection> Tokens(PageRig page)
    {
        var cut = page.Show<ApiTokensSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#agents .gb-skel")), Wait);
        return cut;
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class BrokenBuildKit : Gitberth.Railpack.IRailpackBuildKit
    {
        public Task<Gitberth.Railpack.RailpackBuildKitStatus> StatusAsync(CancellationToken ct) => throw new InvalidOperationException("gitberth-buildkit can't be read.");
    }
}
