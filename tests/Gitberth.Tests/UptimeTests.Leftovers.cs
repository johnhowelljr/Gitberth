using System.Net;
using System.Reflection;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Notifications;
using Gitberth.Services;
using Gitberth.Uptime;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What UptimeTests left: a certificate close to expiring told, and one that can't be kept logged; an app that stops being
/// checked while it's down ends its incident quietly; history that can't be read at start, and a LAN address that can't be
/// told, logged; a pass that fails logged, and one that runs past its interval while Gitberth stops ends the loop; an
/// incident's duration, and a status page's app list that isn't JSON.
/// </summary>
public sealed partial class UptimeTests
{
    private UptimeMonitor MonitorWith(UptimeCertificates certificates, ILogger<UptimeMonitor> log, TimeProvider? time = null, AppService? apps = null)
    {
        var cli = new DockerCli(_options);
        var domains = new DomainService(_db, _settings, new CloudflareApi(new Factory(new Answer(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)))),
            new TunnelLocator(TestEngines.Home(cli: cli)), TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance);
        return new UptimeMonitor(_db, _store, new UptimeChecker(new Factory(new Answer(_ => new HttpResponseMessage(HttpStatusCode.OK)))),
            certificates, _settings, domains, _notifier, new DownStates(), _options, log, apps, time);
    }

    // A table of uptime.db gone after the store made them.
    private async Task DropAsync(string table)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "uptime.db"), Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DROP TABLE {table}";
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task A_certificate_close_to_expiring_is_told_and_one_that_cant_be_kept_is_logged()
    {
        await _settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        await WithDestinationAsync();
        var certificates = new UptimeCertificates();
        var log = new LogLines<UptimeMonitor>();
        var monitor = MonitorWith(certificates, log, new Clock(T0));
        // The check's handshake saw a certificate that expires in two days.
        certificates.Saw("web.example.com", T0.AddDays(2));

        var up = await monitor.CheckNowAsync(_appId);

        Assert.Equal(("https://web.example.com/", UptimeStatus.Up, T0.AddDays(2)), (up.Address, up.Status, up.CertificateExpires));
        var notice = Assert.Single(Published(), n => n.Event == NotifyEvent.CertificateExpiring);
        Assert.Equal(("The certificate of web.example.com expires in 2 days", NoticeLevel.Warning, _appId, "https://web.example.com/"),
            (notice.Title, notice.Level, notice.AppId, notice.Address));
        Assert.StartsWith("web's domain web.example.com has a certificate that expires on Nov 14, 2026 14:05 UTC. Cloudflare renews", notice.Text, StringComparison.Ordinal);
        Assert.Equal(3, (await _store.CertificateAsync("web.example.com"))!.WarnedDays);

        // Its record can't be read any more: the check still counts, and the certificate is only logged.
        await DropAsync("certificates");
        Assert.Equal(UptimeStatus.Up, (await monitor.CheckNowAsync(_appId)).Status);
        Assert.True(log.Has("Debug: Couldn't keep the certificate of web.example.com | SQLite Error 1: 'no such table: certificates'"), string.Join("\n", log.All));
    }

    [Fact]
    public async Task An_app_that_stops_being_checked_while_its_down_ends_its_incident_quietly()
    {
        var monitor = Monitor(clock: new Clock(T0.AddMinutes(5)));
        await monitor.RecordAsync(Target(_appId), Fail(T0), CancellationToken.None);
        await monitor.RecordAsync(Target(_appId), Fail(T0.AddMinutes(1)), CancellationToken.None);
        Assert.Equal(UptimeStatus.Down, monitor.For(_appId).Status);
        Assert.Single(await _store.OpenIncidentsAsync());

        // Stopped on purpose: it isn't checked now, and that isn't an outage.
        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _appId).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
        await monitor.PassAsync(CancellationToken.None);

        Assert.Empty(await _store.OpenIncidentsAsync());
        Assert.Equal(T0.AddMinutes(5), Assert.Single(await _store.IncidentsAsync(_appId, T0.AddDays(-1))).Ended);
        Assert.Equal((UptimeStatus.Paused, (UptimeIncident?)null), (monitor.For(_appId).Status, monitor.For(_appId).Open));
    }

    [Fact]
    public async Task History_that_cant_be_read_at_start_and_a_lan_address_that_cant_be_told_are_logged()
    {
        Assert.Empty(await _store.OpenIncidentsAsync());
        await DropAsync("incidents");
        var log = new LogLines<UptimeMonitor>();

        await MonitorWith(new UptimeCertificates(), log).LoadAsync(CancellationToken.None);

        Assert.True(log.Has("Warning: Couldn't read the uptime history | SQLite Error 1: 'no such table: incidents'"), string.Join("\n", log.All));

        // The app service can't read Gitberth's settings: the address Gitberth was started with is used.
        using var rig = new AppsRig();
        await using (var db = rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Settings\" RENAME TO \"SettingsGone\";");
        var targets = await MonitorWith(new UptimeCertificates(), log, apps: rig.Apps).TargetsAsync(CancellationToken.None);

        Assert.Equal("http://192.168.1.10:3001/", Assert.Single(targets).Address);
        Assert.True(log.Has("Debug: Couldn't tell this host's LAN address | SQLite Error 1: 'no such table: Settings'"), string.Join("\n", log.All));
    }

    // The monitor's clock: the first look starts a pass, and the next one, after it, finds two minutes gone (more than the
    // interval) and Gitberth stopping.
    private sealed class OverrunWhileStopping(CancellationTokenSource stop) : TimeProvider
    {
        private int _looks;
        private DateTimeOffset _now = new(T0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Increment(ref _looks) == 2)
            {
                _now += TimeSpan.FromMinutes(2);
                stop.Cancel();
            }
            return _now;
        }
    }

    [Fact]
    public async Task A_pass_that_fails_is_logged_and_one_past_its_interval_while_gitberth_stops_ends_the_checks()
    {
        using var stop = new CancellationTokenSource();
        var log = new LogLines<UptimeMonitor>();
        var monitor = MonitorWith(new UptimeCertificates(), log, new OverrunWhileStopping(stop));
        monitor.FirstPassAfter = TimeSpan.Zero;
        await using (var db = _db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Apps\" RENAME TO \"AppsGone\";");

        var running = (Task)typeof(UptimeMonitor).GetMethod("ExecuteAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(monitor, [stop.Token])!;
        await running.WaitAsync(TimeSpan.FromMinutes(1));

        Assert.True(log.Has("Warning: An uptime check pass failed | SQLite Error 1: 'no such table: Apps'"), string.Join("\n", log.All));
        Assert.True(stop.IsCancellationRequested);
    }

    [Fact]
    public void An_incidents_duration_runs_until_now_while_its_open_and_a_status_app_list_that_isnt_json_is_none()
    {
        Assert.Equal(TimeSpan.FromMinutes(7), new UptimeIncident(1, _appId, T0, null, "Timed out", null).Duration(T0.AddMinutes(7)));
        Assert.Equal(TimeSpan.FromMinutes(3), new UptimeIncident(1, _appId, T0, T0.AddMinutes(3), "Timed out", null).Duration(T0.AddMinutes(7)));
        Assert.Null(UptimeSettings.ParseApps("{not json"));
        Assert.Equal([2, 5], UptimeSettings.ParseApps("[5, 2, 5]"));
    }
}
