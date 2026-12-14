using System.Globalization;
using Gitberth.Audit;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Domains;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Save and restore's start-up work when things go wrong: Docker not answering yet (it waits, and stops with Gitberth),
/// something it can't get past (logged); and a second phase whose deploy fails, whose image app's row can't be brought in
/// line, and whose domains sync, ending as the audit log records.
/// </summary>
public sealed class RestoreRunnerTests : IDisposable
{
    private readonly AppsRig _rig = new();
    private readonly AuditLog _audit = new();
    private readonly LogLines<RestoreRunner> _log = new();
    private readonly BackupTestEngine _engine = new();

    public void Dispose()
    {
        _audit.Dispose();
        _rig.Dispose();
    }

    private (RestoreRunner Runner, RestoreService Restore) Runner()
    {
        var gate = new RestoreGate();
        var restore = new RestoreService(TestEngines.Home(backup: _engine), _rig.Db, _rig.Options, gate, NullLogger<RestoreService>.Instance);
        // The domains' own gate is closed, so their sync answers at once without Cloudflare.
        var held = new RestoreGate();
        held.Close();
        var domains = new DomainService(_rig.Db, _rig.Settings, new CloudflareApi(new FakeHttp()), new TunnelLocator(_rig.Home), _rig.Home, NullLogger<DomainService>.Instance,
            restoreGate: held);
        var backup = new BackupService(TestEngines.Home(backup: _engine), _rig.Db, _rig.Options, NullLogger<BackupService>.Instance);
        var runner = new RestoreRunner(restore, backup, gate, _rig.Actions, domains, _rig.Db, TestEngines.Home(backup: _engine), _log, _rig.Catalog, _audit) { Poll = TimeSpan.FromMilliseconds(20) };
        return (runner, restore);
    }

    [Fact]
    public async Task Docker_not_answering_yet_is_waited_for_until_Gitberth_stops_and_anything_else_is_logged()
    {
        _engine.ApiFails = () => new HttpRequestException("Connection refused");
        var (waiting, _) = Runner();
        await waiting.StartAsync(default);
        await Eventually.UntilAsync(() => _log.Has("Save and restore waits for Docker to answer (Connection refused)"), "the wait to be logged");
        await waiting.StopAsync(default);
        Assert.False(_log.Has("start-up work failed"));

        _engine.ApiFails = () => new InvalidOperationException("The engine's answer couldn't be read.");
        var (failing, _) = Runner();
        await failing.StartAsync(default);
        await Eventually.UntilAsync(() => _log.Has("Save and restore's start-up work failed"), "the failure to be logged");
        await failing.StopAsync(default);
    }

    [Fact]
    public async Task A_second_phase_whose_deploy_fails_goes_on_syncs_the_domains_and_records_the_restore()
    {
        await using (var db = await _rig.Db.CreateDbContextAsync())
        {
            db.Apps.Add(new AppDefinition { Name = "cache", Slug = "cache", Source = Apps.AppSource.Registry, ImageRef = "redis:8", Container = "cache" });
            await db.SaveChangesAsync();
        }
        await _rig.Settings.SetAsync(SettingKeys.DomainsEnabled, "true");
        var orb = "deploy:" + _rig.OrbId.ToString(CultureInfo.InvariantCulture);
        new RestorePlanState
        {
            PhaseOneDone = true, Host = "homelab", SavedAt = DateTime.UtcNow.AddHours(-1),
            Steps =
            [
                new RestoreStepRecord { Id = "restart", Title = "Restart Gitberth on the saved data", Phase = 2 },
                new RestoreStepRecord { Id = orb, Title = "Deploy orb", Phase = 2 },
                new RestoreStepRecord { Id = "domains", Title = "Domains", Phase = 2 },
                new RestoreStepRecord { Id = "finish", Title = "Finish", Phase = 2 },
            ],
        }.Save(new BackupPaths(_rig.Options));
        // Docker can't say what the image app's container is now.
        _rig.Engine.BeforeRequest = path => path.Contains("/containers/cache", StringComparison.Ordinal)
            ? Task.FromException(new HttpRequestException("Docker isn't answering."))
            : Task.CompletedTask;
        var (runner, restore) = Runner();
        // The deploy it queues fails.
        using var stop = new CancellationTokenSource();
        var builds = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await using (var db = await _rig.Db.CreateDbContextAsync())
                    if (await db.Deployments.FirstOrDefaultAsync(d => d.AppId == _rig.OrbId && d.Status == DeployStatus.Queued) is { } queued)
                    {
                        queued.Status = DeployStatus.Failed;
                        queued.Error = "The build failed.";
                        await db.SaveChangesAsync();
                    }
                await Task.Delay(10);
            }
        });

        await runner.PhaseTwoAsync(default);
        await stop.CancelAsync();
        await builds;

        var status = restore.Status()!;
        Assert.True(status.Finished);
        var deploy = status.Steps.Single(s => s.Id == orb);
        Assert.Equal(RestoreStepState.Failed, deploy.State);
        Assert.Matches(@"^Its deploy #\d+ ended failed: The build failed\.$", deploy.Note);
        var domains = status.Steps.Single(s => s.Id == "domains");
        Assert.Equal((RestoreStepState.Done, "Synced."), (domains.State, domains.Note));
        Assert.Equal(AuditOutcome.Failed, Assert.Single(_audit.Entries, e => e.Action == "backup.restored").Outcome);
        Assert.Contains(restore.LogLines(0), l => l.Contains("1 step(s) that failed", StringComparison.Ordinal));
    }
}
