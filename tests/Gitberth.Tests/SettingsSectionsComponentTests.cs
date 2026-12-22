using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared;
using Gitberth.Data;
using Gitberth.Health;
using Gitberth.Keeper;
using Gitberth.Notifications;
using Gitberth.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using static Gitberth.Tests.PageSteps;
using AuditLogService = Gitberth.Audit.AuditLog;

namespace Gitberth.Tests;

/// <summary>
/// Settings' sections as someone uses them: GitLab's switches and what GitLab refused, notifications' destinations added,
/// edited and refused and every event switched, the apps Gitberth stopped bringing back started by hand, the status page's
/// apps picked, health alerts' numbers, and the audit log's settings and check; each with what it says when a save or a
/// read fails.
/// </summary>
public sealed class SettingsSectionsComponentTests
{
    // ---- GitLab ----

    [Fact]
    public async Task GitLab_says_what_it_refused_and_its_switches_save_say_and_record_each_change()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetSecretAsync(SettingKeys.GitLabToken, "glpat-saved");
        var state = page.Services.GetRequiredService<GitLabIntegrationState>();
        var now = DateTime.UtcNow;
        state.Report(GitHubFeature.Statuses, "401 Unauthorized", now);
        state.Refused(GitHubFeature.Statuses, "acme/orb", "403 Forbidden", now);
        state.Report(GitHubFeature.Comments, "401 Unauthorized", now);
        state.Refused(GitHubFeature.Comments, "acme/kanban", "403 Forbidden", now);
        state.Report(GitHubFeature.Webhooks, "401 Unauthorized", now);
        var cut = GitLab(page);

        // A token whose user isn't known yet: only where it's saved.
        Assert.Contains("Token saved on gitlab.com", PageRig.Text(cut.Find("#gitlab [aria-live=polite]")));
        Assert.Equal(
        [
            "Commit statuses aren't set: GitLab refused the token", "Merge request comments aren't made: GitLab refused the token",
            "The project hook isn't added to your projects: GitLab refused the token", "Commit statuses aren't set on acme/orb",
            "Merge request comments aren't made on acme/kanban",
        ], cut.FindAll("#gitlab .gb-banner-title").Select(t => t.TextContent.Trim()));

        // Each switch off and on again: saved, said and recorded.
        await Switch(cut, "Commit statuses").PressAsync();
        Assert.Equal("false", await page.Rig.Settings.GetAsync(SettingKeys.GitLabStatuses));
        Assert.Equal((Severity.Info, "Deploys don't set commit statuses on GitLab any more."), page.Said[^1]);
        await Switch(cut, "Commit statuses").PressAsync();
        Assert.Null(await page.Rig.Settings.GetAsync(SettingKeys.GitLabStatuses));
        Assert.Equal((Severity.Info, "Deploys set commit statuses on GitLab again."), page.Said[^1]);
        await Switch(cut, "Comments on merge requests").PressAsync();
        Assert.Equal((Severity.Info, "Previews don't comment on merge requests any more."), page.Said[^1]);
        await Switch(cut, "Comments on merge requests").PressAsync();
        Assert.Equal((Severity.Info, "Previews comment on their merge requests again."), page.Said[^1]);
        Assert.Equal(4, page.Audit.Entries.Count(e => e.Action == "settings.gitlab.changed"));
        var last = page.Audit.Entries.Last(e => e.Action == "settings.gitlab.changed");
        Assert.Equal(new Gitberth.Audit.AuditChange("Comments on merge requests", "off", "on"), last.Changes![0]);

        // The database refuses: said, and the switch shows what's saved again.
        await RefuseWritesAsync(page, "Settings");
        await Switch(cut, "Commit statuses").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("true", Switch(cut, "Commit statuses").GetAttribute("aria-checked"));
        Assert.False(Switch(cut, "Commit statuses").HasAttribute("disabled"));

        // A new address can't be saved either: said, and the field keeps what was typed.
        await cut.Find("#gl-url").TypeAsync("https://gitlab.example.com");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("https://gitlab.example.com", cut.Find("#gl-url").GetAttribute("value"));
    }

    [Fact]
    public async Task Checking_the_GitLab_token_when_the_settings_cant_be_read_says_why()
    {
        await using var page = new PageRig();
        await page.Rig.Settings.SetSecretAsync(SettingKeys.GitLabToken, "glpat-saved");
        await page.Rig.Settings.SetAsync(SettingKeys.GitLabLogin, "acme-bot");
        var cut = GitLab(page);
        Assert.Contains("for acme-bot on gitlab.com", PageRig.Text(cut.Find("#gitlab [aria-live=polite]")));

        await LoseAsync(page, "Settings");
        await PageRig.Button(cut, "Check the token").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("no such table: Settings", page.Said[^1].Text);
        Assert.False(PageRig.Button(cut, "Check the token").HasAttribute("disabled"));
    }

    // ---- Notifications ----

    [Fact]
    public async Task A_destination_is_edited_its_token_asked_for_again_when_its_address_changes_and_saved()
    {
        await using var page = new PageRig();
        var notify = page.Services.GetRequiredService<NotificationSettings>();
        await notify.SaveDestinationAsync(new Destination { Id = "d1", Kind = DestinationKind.Webhook, Name = "Ops hook", Url = "https://hooks.example.com/gb", Token = "s3cr3t" });
        var cut = Notifications(page);

        // Opened and cancelled: nothing changes.
        var edit = PageRig.Button(cut.Find(".gb-notirow"), "Edit").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("Edit Ops hook", PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await DialogButton(page, "Cancel").PressAsync();
        await edit.WaitAsync(Wait);

        // A new address without the token: refused in the dialog; with it typed again, saved.
        edit = PageRig.Button(cut.Find(".gb-notirow"), "Edit").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#nd-url")), Wait);
        Assert.Equal("Ops hook", page.Layer.Find("#nd-name").GetAttribute("value"));
        Assert.Contains("Leave empty to keep the saved one", PageRig.Text(page.Layer.Find(".mud-dialog")));
        await page.Layer.Find("#nd-url").TypeAsync("https://other.example.com/gb");
        await DialogButton(page, "Save").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Contains("The address changed, so enter the token again", PageRig.Text(page.Layer.Find(".mud-dialog .gb-banner"))), Wait);
        await page.Layer.Find("#nd-token").TypeAsync("n3w");
        await DialogButton(page, "Save").PressAsync();
        await edit.WaitAsync(Wait);
        Assert.Equal((Severity.Success, "Saved Ops hook."), page.Said[^1]);
        Assert.Equal(("https://other.example.com/gb", "n3w"), (notify.Destinations[0].Url, notify.Destinations[0].Token));
    }

    [Fact]
    public async Task A_destination_that_wont_do_is_said_in_the_dialog_and_one_past_the_limit_is_refused()
    {
        await using var page = new PageRig();
        var notify = page.Services.GetRequiredService<NotificationSettings>();
        for (var i = 1; i < NotificationSettings.MaxDestinations; i++)
            await notify.SaveDestinationAsync(new Destination { Id = $"d{i}", Kind = DestinationKind.Discord, Name = $"Channel {i}", Url = $"https://discord.com/api/webhooks/{i}/x" });
        var cut = Notifications(page);

        var add = PageRig.Button(cut, "Add a destination").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll("#nd-url")), Wait);
        // No URL: said in the dialog.
        await DialogButton(page, "Add and send a test").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog .gb-banner")), Wait);
        Assert.StartsWith("Not saved", PageRig.Text(page.Layer.Find(".mud-dialog .gb-banner")));

        // Meanwhile another one took the last place: the save is refused, and said.
        await notify.SaveDestinationAsync(new Destination { Id = "late", Kind = DestinationKind.Discord, Name = "Late", Url = "https://discord.com/api/webhooks/99/x" });
        await page.Layer.Find("#nd-url").TypeAsync("https://discord.com/api/webhooks/42/y");
        await DialogButton(page, "Add and send a test").PressAsync();
        await add.WaitAsync(Wait);
        // In plain words, without .NET's " (Parameter 'channel')" after them.
        Assert.Equal((Severity.Error, $"Gitberth sends to at most {NotificationSettings.MaxDestinations} places."), page.Said[^1]);
        cut.WaitForAssertion(() => Assert.True(PageRig.Button(cut, "Add a destination").HasAttribute("disabled")), Wait);
    }

    [Fact]
    public async Task Picking_TLS_for_a_mail_server_moves_its_port_to_465_and_STARTTLS_back_to_587()
    {
        await using var page = new PageRig();
        var cut = Notifications(page);
        _ = PageRig.Button(cut, "Add a destination").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.NotEmpty(page.Layer.FindAll(".mud-dialog [role=radio]")), Wait);
        await Radio(page, "Email").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Equal("587", page.Layer.Find("#nd-port").GetAttribute("value")), Wait);

        await Radio(page, "TLS").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Equal("465", page.Layer.Find("#nd-port").GetAttribute("value")), Wait);
        await Radio(page, "STARTTLS").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Equal("587", page.Layer.Find("#nd-port").GetAttribute("value")), Wait);
        // A port typed by hand stays as it is.
        page.Layer.Find("#nd-port").Change("2525");
        await Radio(page, "TLS").PressAsync();
        page.Layer.WaitForAssertion(() => Assert.Equal("true", Radio(page, "TLS").GetAttribute("aria-checked")), Wait);
        Assert.Equal("2525", page.Layer.Find("#nd-port").GetAttribute("value"));
    }

    private static AngleSharp.Dom.IElement Radio(PageRig page, string text) =>
        page.Layer.FindAll(".mud-dialog [role=radio]").Single(b => PageRig.Text(b) == text);

    [Fact]
    public async Task Every_event_is_switched_off_and_on_and_a_switch_the_database_refuses_goes_back()
    {
        await using var page = new PageRig();
        var notify = page.Services.GetRequiredService<NotificationSettings>();
        var cut = Notifications(page);
        var titles = cut.FindAll("#notifications button[role=switch]").Select(s => s.GetAttribute("aria-label")!).ToList();
        // The 15 kinds, Previews too, and (C2) Errors jump after a deploy.
        Assert.Equal(17, titles.Count);
        Assert.Contains("Errors jump after a deploy", titles);

        foreach (var title in titles)
        {
            var before = Switch(cut, title).GetAttribute("aria-checked");
            await Switch(cut, title).PressAsync();
            cut.WaitForAssertion(() => Assert.NotEqual(before, Switch(cut, title).GetAttribute("aria-checked")), Wait);
        }
        Assert.True(notify.Previews);
        Assert.False(notify.IsOn(NotifyEvent.DeployFailed));
        Assert.True(notify.IsOn(NotifyEvent.DeploySucceeded));

        // The database refuses an event and the previews: each said, each switch back to what's saved.
        await RefuseWritesAsync(page, "Settings");
        await Switch(cut, "A deploy fails").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        cut.WaitForAssertion(() => Assert.Equal("false", Switch(cut, "A deploy fails").GetAttribute("aria-checked")), Wait);
        await Switch(cut, "Previews too").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        cut.WaitForAssertion(() => Assert.Equal("true", Switch(cut, "Previews too").GetAttribute("aria-checked")), Wait);
        Assert.Empty(cut.FindAll("#notifications button[role=switch][disabled]"));
    }

    // ---- Keep apps running ----

    [Fact]
    public async Task Apps_Gitberth_stopped_bringing_back_are_listed_and_started_by_hand_and_its_switches_save_or_go_back()
    {
        await using var page = new PageRig();
        var gaveUpAt = DateTime.UtcNow.AddMinutes(-5);
        typeof(AppKeeper).GetField("_gaveUp", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(page.Services.GetRequiredService<AppKeeper>(),
            ImmutableList.Create(new KeepGaveUp(page.Rig.OrbId, "gb-orb", "orb", new KeepReason(KeepCause.Crashed, ExitCode: 3), 4, TimeSpan.FromMinutes(6), gaveUpAt, null)));
        UnhealthyGaveUp(page, "gb-kanban");
        page.Rig.Engine.SetExited("gb-orb", 3, gaveUpAt);
        var cut = page.Show<KeepRunningSection>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("#keep .gb-notirow")), Wait);

        Assert.Equal("Gitberth stopped restarting gb-kanban: each stays unhealthy after 3 restarts in an hour.", cut.Find("#keep-unhealthy").TextContent);
        var row = cut.Find("#keep .gb-notirow");
        Assert.Equal("apps/gb-orb", row.QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal(KeepText.GaveUpLine(new KeepReason(KeepCause.Crashed, ExitCode: 3), 4, TimeSpan.FromMinutes(6), gaveUpAt, DateTime.UtcNow), PageRig.Text(row.QuerySelector(".gb-regrow-s")!));

        // Started by hand: said; and a start Docker refuses says why.
        await PageRig.Button(row, "Start").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal((Severity.Success, "Started orb."), page.Said[^1]), Wait);
        page.Rig.Engine.SetExited("gb-orb", 3, gaveUpAt);
        page.Rig.Engine.Failing["start"] = "Error response from daemon: driver failed programming external connectivity";
        await PageRig.Button(cut.Find("#keep .gb-notirow"), "Start").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal(Severity.Error, page.Said[^1].Severity), Wait);
        Assert.StartsWith("Couldn't start orb: ", page.Said[^1].Text);
        Assert.False(PageRig.Button(cut.Find("#keep .gb-notirow"), "Start").HasAttribute("disabled"));

        // Both switches off and on again.
        await Switch(cut, "Bring apps back by themselves").PressAsync();
        Assert.Equal((Severity.Success, "Gitberth no longer brings apps back by themselves."), page.Said[^1]);
        await Switch(cut, "Bring apps back by themselves").PressAsync();
        Assert.Equal((Severity.Success, "Gitberth brings apps back by themselves now."), page.Said[^1]);
        var unhealthyOn = Switch(cut, "Restart apps that turn unhealthy").GetAttribute("aria-checked") == "true";
        await Switch(cut, "Restart apps that turn unhealthy").PressAsync();
        Assert.Equal((Severity.Success, unhealthyOn ? "Gitberth no longer restarts apps that turn unhealthy." : "Gitberth restarts apps that turn unhealthy now."), page.Said[^1]);
        await Switch(cut, "Restart apps that turn unhealthy").PressAsync();
        Assert.Equal((Severity.Success, unhealthyOn ? "Gitberth restarts apps that turn unhealthy now." : "Gitberth no longer restarts apps that turn unhealthy."), page.Said[^1]);

        // The database refuses both: said, and the switches show what's saved.
        await RefuseWritesAsync(page, "Settings");
        await Switch(cut, "Bring apps back by themselves").PressAsync();
        Assert.StartsWith("Couldn't save it: ", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.Equal("true", Switch(cut, "Bring apps back by themselves").GetAttribute("aria-checked")), Wait);
        await Switch(cut, "Restart apps that turn unhealthy").PressAsync();
        Assert.StartsWith("Couldn't save it: ", page.Said[^1].Text);
        cut.WaitForAssertion(() => Assert.Equal(unhealthyOn ? "true" : "false", Switch(cut, "Restart apps that turn unhealthy").GetAttribute("aria-checked")), Wait);
    }

    // ---- Uptime and status page ----

    [Fact]
    public async Task The_status_pages_apps_are_picked_one_by_one_and_a_host_name_that_cant_be_had_is_said()
    {
        await using var page = new PageRig();
        await page.Rig.AddAsync(new AppDefinition { Name = "ghost", Slug = "ghost", Container = "ghost", Source = Gitberth.Apps.AppSource.Existing, UptimeCheck = false });
        var cut = Uptime(page);

        // Too short an interval: said.
        await cut.Find("#uptime-interval").ChangeToAsync("10");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal((Severity.Error, "Check every 30 to 900 seconds."), page.Said[^1]);

        // On, with a description, only the apps picked (from those with checks), one taken off, then every app, then picked again.
        await Switch(cut, "Status page").PressAsync();
        await cut.Find("#status-description").TypeAsync("Our home lab's apps");
        var only = cut.FindAll("#uptime .gb-choice")[1];
        await only.PressAsync();
        var apps = cut.FindAll("#uptime .gb-up-app");
        Assert.Equal(["ghost checks off", "Kanban", "orb"], apps.Select(PageRig.Text));
        Assert.Equal(["false", "true", "true"], apps.Select(a => a.GetAttribute("aria-checked")));
        await cut.FindAll("#uptime .gb-up-app")[2].PressAsync();
        await cut.FindAll("#uptime .gb-up-app")[0].PressAsync();
        Assert.Equal(["true", "true", "false"], cut.FindAll("#uptime .gb-up-app").Select(a => a.GetAttribute("aria-checked")));
        await cut.FindAll("#uptime .gb-choice")[0].PressAsync();
        Assert.Empty(cut.FindAll("#uptime .gb-up-app"));
        await cut.FindAll("#uptime .gb-choice")[1].PressAsync();
        await cut.FindAll("#uptime .gb-choice")[1].PressAsync();
        Assert.Equal(3, cut.FindAll("#uptime .gb-up-app").Count);
        await Switch(cut, "Show response times").PressAsync();

        // A host name while domains are off: the rest saved, the host said.
        Assert.True(cut.Find("#status-host").HasAttribute("disabled"));
        await cut.Find("#status-host").TypeAsync("status.example.com");
        await PageRig.Button(cut, "Save status page").PressAsync();
        Assert.Equal(Severity.Warning, page.Said[^1].Severity);
        Assert.StartsWith("Saved, but not the host name: ", page.Said[^1].Text);
        Assert.NotEmpty(cut.FindAll("#uptime .gb-field-error"));
        var saved = await page.Services.GetRequiredService<Gitberth.Uptime.UptimeSettings>().StatusAsync();
        Assert.Equal((true, "Our home lab's apps", true, null), (saved.Enabled, saved.Description, saved.ResponseTimes, saved.Host));

        // The database refuses the next save: said.
        await RefuseWritesAsync(page, "Settings");
        await cut.Find("#status-description").TypeAsync("Changed");
        await PageRig.Button(cut, "Save status page").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
    }

    [Fact]
    public async Task When_the_uptime_settings_cant_be_read_the_section_says_so_and_has_no_apps_to_pick()
    {
        await using var page = new PageRig();
        await LoseAsync(page, "Settings");
        var cut = page.Show<UptimeSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#uptime .gb-skel")), Wait);
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Contains("no such table: Settings", page.Said[^1].Text);

        await Switch(cut, "Status page").PressAsync();
        await cut.FindAll("#uptime .gb-choice")[1].PressAsync();
        Assert.Equal("There are no apps yet.", cut.Find("#uptime .gb-up-applist .gb-help").TextContent);
    }

    // ---- Health alerts ----

    [Fact]
    public async Task Health_alerts_numbers_are_checked_as_typed_and_saved_and_turned_off_whatever_the_hidden_numbers_say()
    {
        await using var page = new PageRig();
        var rules = page.Services.GetRequiredService<HealthRules>();
        var cut = page.Show<HealthAlertsSection>();
        var save = () => PageRig.Button(cut, "Save");
        Assert.True(save().HasAttribute("disabled"));

        // A percentage out of range: said, and Save is off; minutes too.
        await cut.Find("#ha-cpu").ChangeToAsync("500");
        Assert.Equal("A percentage goes from 10 to 100.", cut.Find("#health-alerts .gb-tone-warning").TextContent);
        Assert.True(save().HasAttribute("disabled"));
        await cut.Find("#ha-cpu").ChangeToAsync("80");
        await cut.Find("#ha-cpu-min").ChangeToAsync("0");
        Assert.Equal("Minutes go from 1 to 60.", cut.Find("#health-alerts .gb-tone-warning").TextContent);
        await cut.Find("#ha-cpu-min").ChangeToAsync("lots");
        Assert.Equal("0", cut.Find("#ha-cpu-min").GetAttribute("value"));

        // Off, the numbers hidden: saved as off, whatever they say (they're used only while it's on).
        await Switch(cut, "Alert on high CPU and memory").PressAsync();
        Assert.Empty(cut.FindAll("#ha-cpu"));
        await save().PressAsync();
        Assert.Equal((Severity.Success, "Saved. Health alerts are off."), page.Said[^1]);
        Assert.False(rules.Current.Alerts.On);
        Assert.False(rules.For("gb-orb").On);
        Assert.True(save().HasAttribute("disabled"));

        // On again: the numbers as they were typed, the wrong one said, and Save off until it's right.
        await Switch(cut, "Alert on high CPU and memory").PressAsync();
        Assert.Equal(("80", "0"), (cut.Find("#ha-cpu").GetAttribute("value"), cut.Find("#ha-cpu-min").GetAttribute("value")));
        Assert.Equal("Minutes go from 1 to 60.", cut.Find("#health-alerts .gb-tone-warning").TextContent);
        Assert.True(save().HasAttribute("disabled"));

        // Every number right: saved.
        await cut.Find("#ha-cpu-min").ChangeToAsync("10");
        await cut.Find("#ha-mem").ChangeToAsync("85");
        await cut.Find("#ha-mem-min").ChangeToAsync("15");
        await save().PressAsync();
        Assert.Equal((Severity.Success, "Saved. Health alerts use these numbers now."), page.Said[^1]);
        Assert.Equal((true, 80, 10, 85, 15), (rules.Current.Alerts.On, rules.Current.Alerts.CpuPercent, rules.Current.Alerts.CpuMinutes, rules.Current.Alerts.MemoryPercent, rules.Current.Alerts.MemoryMinutes));
        Assert.True(save().HasAttribute("disabled"));
    }

    [Fact]
    public async Task Save_tapped_as_a_wrong_number_is_typed_says_why_and_saves_nothing()
    {
        await using var page = new PageRig();
        var rules = page.Services.GetRequiredService<HealthRules>();
        var cut = page.Show<HealthAlertsSection>();
        await cut.Find("#ha-cpu-min").ChangeToAsync("15");
        var save = PageRig.Button(cut, "Save");

        // 500 typed and Save tapped with the keyboard still up: the field's change (on blur) and the tap reach Gitberth
        // together, before the page with Save off reaches the browser, so the tap on Save as it was comes after the change.
        await cut.Find("#ha-cpu").ChangeToAsync("500");
        await save.PressAsync();

        Assert.Equal((Severity.Warning, "A percentage goes from 10 to 100."), page.Said[^1]);
        Assert.Equal(new AlertRules(), rules.Current.Alerts);
        Assert.Equal("500", cut.Find("#ha-cpu").GetAttribute("value"));
        Assert.Equal("A percentage goes from 10 to 100.", cut.Find("#health-alerts .gb-tone-warning").TextContent);
        Assert.True(PageRig.Button(cut, "Save").HasAttribute("disabled"));
    }

    // ---- Audit log ----

    [Fact]
    public async Task The_audit_logs_settings_are_saved_its_check_says_its_intact_and_failures_are_said()
    {
        await using var page = new PageRig();
        var settings = page.Services.GetRequiredService<Gitberth.Audit.AuditSettings>();
        page.Audit.Record(new Gitberth.Audit.AuditEntry("settings.changed", "Changed a setting."));
        var cut = page.Show<AuditLogSection>();
        cut.WaitForAssertion(() => Assert.DoesNotContain("…", cut.Find("#audit .gb-kv").TextContent), Wait);

        // Checked: intact, until dismissed.
        await PageRig.Button(cut, "Check its integrity").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal("The audit log is intact", cut.Find("#audit .gb-banner-title").TextContent.Trim()), Wait);
        await cut.Find("#audit .gb-banner button[aria-label=Dismiss]").ClickAsync(new MouseEventArgs());
        Assert.Empty(cut.FindAll("#audit .gb-banner"));

        // Outside changes off, and 30 days: saved.
        await Switch(cut, "Record changes made outside Gitberth").PressAsync();
        await cut.Find("#audit-days").ChangeToAsync("30");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal((Severity.Success, "Saved. The audit log keeps entries for 30 days, and leaves out changes made outside Gitberth."), page.Said[^1]);
        Assert.Equal((30, false), (settings.RetentionDays, settings.RecordOutside));

        // The database refuses the next: said, and the form shows what's saved.
        await RefuseWritesAsync(page, "Settings");
        await Switch(cut, "Record changes made outside Gitberth").PressAsync();
        await cut.Find("#audit-days").ChangeToAsync("60");
        await PageRig.Button(cut, "Save").PressAsync();
        Assert.Equal(Severity.Error, page.Said[^1].Severity);
        Assert.Equal("30", cut.Find("#audit-days").GetAttribute("value"));
        Assert.Equal("false", Switch(cut, "Record changes made outside Gitberth").GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task An_audit_log_file_that_cant_be_read_shows_no_entries_and_its_check_says_why()
    {
        await using var page = new PageRig();
        using var log = new AuditLogService(page.Rig.Options, NullLogger<AuditLogService>.Instance);
        page.Services.AddSingleton(log);
        log.Record(new Gitberth.Audit.AuditEntry("settings.changed", "Changed a setting."));
        Assert.True(await log.FlushAsync(Wait));
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = log.FilePath, Pooling = false }.ToString()))
        {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "ALTER TABLE entries RENAME TO entries_gone";
            await cmd.ExecuteNonQueryAsync();
        }

        var cut = page.Show<AuditLogSection>();
        cut.WaitForAssertion(() => Assert.Contains("None yet", cut.Find("#audit .gb-kv").TextContent), Wait);
        Assert.Equal(log.FilePath, cut.Find("#audit .gb-kv code").TextContent);
        await PageRig.Button(cut, "Check its integrity").PressAsync();
        Assert.Equal((Severity.Error, "The log couldn't be checked: SQLite Error 1: 'no such table: entries'."), page.Said[^1]);
        Assert.False(PageRig.Button(cut, "Check its integrity").HasAttribute("disabled"));
    }

    // ---- helpers ----

    private static IElement Switch<T>(IRenderedComponent<T> cut, string title) where T : IComponent =>
        cut.Find($"button[role=switch][aria-label='{title.Replace("'", "\\'", StringComparison.Ordinal)}']");

    private static IRenderedComponent<GitLabSection> GitLab(PageRig page)
    {
        var cut = page.Show<GitLabSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#gitlab .gb-skel")), Wait);
        return cut;
    }

    private static IRenderedComponent<NotificationsSection> Notifications(PageRig page) => page.Show<NotificationsSection>();

    private static IRenderedComponent<UptimeSection> Uptime(PageRig page)
    {
        var cut = page.Show<UptimeSection>();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("#uptime .gb-skel")), Wait);
        return cut;
    }

    // Gitberth gave up restarting the container: it stayed unhealthy after its restarts.
    private static void UnhealthyGaveUp(PageRig page, string container)
    {
        var restarts = page.Services.GetRequiredService<UnhealthyRestarts>();
        var tracks = (IDictionary)typeof(UnhealthyRestarts).GetField("_tracks", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(restarts)!;
        var type = typeof(UnhealthyRestarts).GetNestedType("Track", BindingFlags.NonPublic)!;
        var track = Activator.CreateInstance(type, nonPublic: true)!;
        type.GetField("GaveUpAt")!.SetValue(track, DateTime.UtcNow);
        type.GetField("Name")!.SetValue(track, container);
        tracks[container] = track;
    }
}
