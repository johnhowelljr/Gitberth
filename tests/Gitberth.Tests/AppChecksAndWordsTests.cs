using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// An app's words and checks the other tests leave out: a restart choice, a restarting container's state, a deploy's
/// trigger and a port's protocol; the settings form's refusals (a subfolder outside the repo, a scheduled restart too
/// soon, a volume without a name, a restart policy Docker doesn't have); a domain's Internal web port, the docker run
/// preview's variables and a saved volume; Docker not saying which host ports are taken; and a scheduled restart Docker
/// refuses.
/// </summary>
public sealed class AppChecksAndWordsTests
{
    [Fact]
    public void An_apps_restart_choice_state_and_trigger_are_said_in_the_forms_words_and_a_port_is_tcp_or_udp()
    {
        Assert.Equal((RestartChoice.Minutes, 30), RestartChoices.From(new RestartInterval(30, RestartUnit.Minutes)));
        Assert.Equal((RestartChoice.Days, 2), RestartChoices.From(new RestartInterval(2, RestartUnit.Days)));

        var app = new AppDefinition { Name = "orb", Slug = "orb", CurrentImage = "gitberth/orb:1" };
        var restarting = new ContainerSummary("gb-orb", "restarting", "Restarting (1) 5 seconds ago", "gitberth/orb:1", "", new Dictionary<string, string>());
        Assert.Equal(new AppStatusInfo(AppRunState.Restarting, "Restarting", "warning", "Restarting (1) 5 seconds ago"),
            AppStatusResolver.Resolve(app, restarting, active: null, dockerReachable: true));

        // A trigger a newer Gitberth wrote, which this one doesn't know, is said by its number.
        Assert.Equal(["Automatic retry", "99"], new[] { DeployTrigger.Retry, (DeployTrigger)99 }.Select(Format.Trigger));

        var problem = Assert.Single(PortRules.Check([new PortRow { ContainerPort = 80, Protocol = "sctp", Access = PortAccess.Internal }], PortContext.None));
        Assert.Equal(new PortProblem(0, PortField.Protocol, "80 needs a protocol: TCP or UDP."), problem);
    }

    [Fact]
    public async Task The_settings_form_refuses_a_subfolder_outside_the_repo_a_restart_too_soon_a_volume_without_a_name_and_an_unknown_policy()
    {
        using var rig = new AppsRig();
        var errors = await rig.Apps.ValidateAsync(null, new AppSettingsModel
        {
            Name = "shop", Branch = "main", Subdirectory = "../outside", RestartEvery = RestartChoice.Minutes, RestartAmount = 1,
            Volumes = [new VolumeRow { Source = "not a volume!", Target = "/data" }],
        });
        Assert.Equal(
        [
            "The subfolder must be a relative path inside the repo, like src/api.",
            "Scheduled restart: The shortest schedule is every 5 minutes.",
            "'not a volume!' isn't a valid volume. Use a name made of letters, digits, - and _, or an absolute host path like /srv/myapp.",
        ], errors);

        // A Git app's Settings tab: a restart policy Docker doesn't have, and a schedule too soon. Nothing is saved.
        var orb = (await rig.Apps.GetAsync(rig.OrbId))!;
        var loaded = GitAppSettings.ToContainer(orb, rig.Protector);
        var options = GitAppSettings.ToOptions(orb, rig.Health, rig.Restarts);
        var git = GitAppSettings.ToGit(orb);
        var saved = await rig.Apps.SaveSettingsAsync(rig.OrbId, new SettingsEdit(null, loaded, loaded with { Restart = new RestartSetting("sometimes") }, options,
            options with { ScheduledRestart = new RestartInterval(1, RestartUnit.Minutes) }, git, git));
        Assert.Equal(
        [
            new SettingProblem(null, "Scheduled restart: The shortest schedule is every 5 minutes."),
            new SettingProblem(SettingField.RestartPolicy, "Pick a restart policy."),
        ], saved.Problems);
        Assert.Equal("unless-stopped", (await rig.Apps.GetAsync(rig.OrbId))!.RestartPolicy);
        Assert.Null(rig.Restarts.For("gb-orb"));
    }

    [Fact]
    public async Task A_domains_internal_web_port_asks_where_cloudflared_runs_and_the_preview_and_the_form_keep_variables_and_volumes()
    {
        using var rig = new AppsRig();
        await rig.AddAsync(new CustomDomain { AppId = rig.OrbId, Hostname = "orb.example.com" });
        // Domains are off, so no tunnel is found: an Internal web port is fine for its domain.
        Assert.Empty(await rig.Apps.ValidatePortsAsync(rig.OrbId, [new PortRow { ContainerPort = 80, Protocol = "tcp", Access = PortAccess.Internal, IsWeb = true }]));
        // Every host port is free while Internal is chosen, which takes none.
        Assert.Equal(new HostPortCheck(8088, "tcp", null, default), await rig.Apps.CheckHostPortAsync(rig.OrbId, 8088, "TCP", PortAccess.Internal));

        await rig.AddAsync(new EnvVar { AppId = rig.OrbId, Key = "MODE", ProtectedValue = rig.Protector.Protect("live") });
        var orb = (await rig.Apps.GetAsync(rig.OrbId))!;
        Assert.Contains("-e MODE=live ", await rig.Apps.DockerRunPreviewAsync(orb, new VercelView([], [], Off: true)));

        var form = rig.Apps.ToModel(orb);
        form.Volumes = [new VolumeRow { Source = " data ", Target = " /data " }];
        Assert.Equal(new SaveOutcome(NeedsRestart: true, NeedsRebuild: true), await rig.Apps.SaveAsync(rig.OrbId, form));
        var volume = Assert.Single((await rig.Apps.GetAsync(rig.OrbId))!.Volumes);
        Assert.Equal(("data", "/data", false), (volume.Source, volume.Target, volume.ReadOnly));
    }

    [Fact]
    public async Task Docker_not_saying_which_host_ports_are_taken_is_said_and_a_port_is_checked_once_it_answers()
    {
        await using var page = new PageRig();
        // The app service as Program.cs builds it: with the host-port map, which asks Docker for every container.
        page.Services.AddSingleton<AppService>();
        var apps = page.Services.GetRequiredService<AppService>();
        PortRow[] lan = [new PortRow { ContainerPort = 80, Protocol = "tcp", Access = PortAccess.Lan, HostPort = 8088 }];

        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Connection refused");
        var problem = Assert.Single(await apps.ValidatePortsAsync(null, lan));
        Assert.Equal(new PortProblem(null, PortField.Table, "Docker didn't say which host ports are in use (Connection refused). Try again in a moment."), problem);

        page.Rig.Engine.BeforeRequest = null;
        Assert.Empty(await apps.ValidatePortsAsync(null, lan));
        var check = await apps.CheckHostPortAsync(page.Rig.OrbId, 8088, "tcp", PortAccess.Lan);
        Assert.Equal((8088, "tcp", null), (check.Port, check.Protocol, check.Owner));
    }

    [Fact]
    public async Task A_scheduled_restart_docker_refuses_is_recorded_and_tried_again_at_its_next_time()
    {
        using var rig = new AppsRig();
        using var audit = new AuditLog();
        var scheduler = new RestartScheduler(rig.Db, rig.Home, rig.Restarts, rig.Actions, rig.AppLocks, NullLogger<RestartScheduler>.Instance, rig.ContainerLocks,
            audit: audit);
        await rig.Restarts.SetAsync("cloudflare-tunnel", new RestartInterval(1, RestartUnit.Hours));
        await rig.Restarts.SetAsync("gb-orb", new RestartInterval(1, RestartUnit.Hours));
        // orb has saved settings that aren't live yet: it restarts as it is, not through a deploy.
        await using (var db = rig.Db.CreateDbContext())
            await db.Apps.Where(a => a.Id == rig.OrbId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ConfigChangePending, true));
        rig.Engine.Failing["restart"] = "Error response from daemon: cannot restart";
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(["cloudflare-tunnel", "gb-orb"], await scheduler.TickAsync(now));
        Assert.Equal(
        [
            ("Couldn't restart cloudflare-tunnel on its schedule: Error response from daemon: cannot restart.", AuditOutcome.Failed),
            ("Couldn't restart orb on its schedule: Error response from daemon: cannot restart.", AuditOutcome.Failed),
        ], audit.Entries.Where(e => e.Action == "app.restarted").Select(e => (e.Summary, e.Outcome)));

        // Not again a minute later, only once its interval has gone by since.
        Assert.Empty(await scheduler.TickAsync(now.AddMinutes(1)));
        rig.Engine.Failing.Clear();
        Assert.Equal(["cloudflare-tunnel", "gb-orb"], await scheduler.TickAsync(now.AddHours(1)));
        Assert.Equal(2, audit.Entries.Count(e => e.Action == "app.restarted" && e.Outcome == AuditOutcome.Succeeded));
    }

    /// <summary>What a service logged, by its message.</summary>
    private sealed class Lines<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        private readonly List<string> _lines = [];

        public bool Has(string text)
        {
            lock (_lines) return _lines.Any(l => l.Contains(text, StringComparison.Ordinal));
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task A_tick_of_the_schedules_that_fails_as_a_whole_is_logged_and_the_next_one_comes_as_ever()
    {
        using var rig = new AppsRig();
        var log = new Lines<RestartScheduler>();
        var scheduler = new RestartScheduler(rig.Db, rig.Home, rig.Restarts, rig.Actions, rig.AppLocks, log, rig.ContainerLocks)
        {
            FirstTickAfter = TimeSpan.Zero, TickEvery = TimeSpan.FromMilliseconds(20),
        };
        await rig.Restarts.SetAsync("gb-orb", new RestartInterval(1, RestartUnit.Hours));
        // The apps can't be read.
        await using (var db = rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{db.Model.FindEntityType(typeof(AppDefinition))!.GetTableName()}\" RENAME TO AppsGone");

        await scheduler.StartAsync(default);
        await Eventually.UntilAsync(() => log.Has("Scheduled restarts failed"), "the failed tick is logged");
        await scheduler.StopAsync(default);
        Assert.True(scheduler.ExecuteTask!.IsCompletedSuccessfully);
    }
}
