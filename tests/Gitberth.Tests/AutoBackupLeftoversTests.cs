using Gitberth.Backup;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// Automatic backups around the edges: a due backup waiting for a restore, a destination that fails in the ways the owner
/// is told about (too slow, out of reach, anything else, Gitberth stopping), old files that can't be removed, a record that
/// can't be written, the schedule's own look failing, Back up now after Gitberth stopped, and a fetch's progress.
/// </summary>
public sealed class AutoBackupLeftoversTests
{
    private const string Passphrase = "correct horse battery staple";
    private static readonly DateTime Day = new(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc);

    // Daily at 03:00, set two days ago: a backup is due at once (Gitberth "restarted" so nothing is cached but the settings).
    private static async Task<AutoRig> DueAsync(AutoRig rig, LogLines<AutoBackups>? log = null)
    {
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Schedule = AutoSchedule.Daily, At = "03:00", Folder = "/mnt/backups" }, null, null);
        var config = await rig.Auto.ConfigAsync();
        await rig.Settings.SetAsync(AutoBackups.ConfigKey, (config with { SetAt = Day.AddDays(-2) }).ToJson());
        rig.Clock.Now = Day.AddHours(10);
        return new AutoRig(rig, log);
    }

    private static async Task SettingsGoneAsync(AutoRig rig)
    {
        await using var db = await rig.Host.Db.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE Settings RENAME TO SettingsGone");
    }

    [Fact]
    public async Task A_due_backup_waits_while_a_restore_runs_and_says_why_then_runs()
    {
        using var first = new AutoRig();
        using var rig = await DueAsync(first);
        var changes = 0;
        rig.Auto.Changed += () => Interlocked.Increment(ref changes);
        rig.Host.Gate.Close();

        await rig.Auto.LookAsync(default);

        Assert.Equal("A restore is running: the backup that's due waits for it to end.", (await rig.Auto.StatusAsync()).Waiting);
        Assert.Empty(rig.Destination.Files);
        Assert.Equal(1, changes);
        rig.Host.Gate.Open();
        await rig.Auto.LookAsync(default);
        Assert.Null((await rig.Auto.StatusAsync()).Waiting);
        Assert.Single(rig.Destination.Files);
    }

    [Theory]
    [InlineData("timeout", "It took too long: The share took too long to answer.")]
    [InlineData("unreachable", "The destination couldn't be reached: No route to host.")]
    [InlineData("other", "It failed: The share's driver isn't loaded.")]
    public async Task A_destination_that_fails_after_taking_the_backup_is_told_in_the_owners_words(string how, string told)
    {
        using var rig = new AutoRig();
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups" }, null, null);
        rig.Destination.AfterRead = () => throw (how switch
        {
            "timeout" => new TimeoutException("The share took too long to answer"),
            "unreachable" => new HttpRequestException("No route to host"),
            _ => (Exception)new NotSupportedException("The share's driver isn't loaded."),
        });

        var run = await rig.Auto.RunAsync(manual: true, default);

        Assert.False(run.Ok);
        Assert.Equal(told, run.Problem);
        Assert.Empty(rig.Destination.Files);
    }

    [Fact]
    public async Task Gitberth_stopping_once_the_backup_was_sent_is_what_the_run_says()
    {
        using var rig = new AutoRig();
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups" }, null, null);
        using var stopping = new CancellationTokenSource();
        rig.Destination.AfterRead = async () =>
        {
            await stopping.CancelAsync();
            stopping.Token.ThrowIfCancellationRequested();
        };

        var run = await rig.Auto.RunAsync(manual: false, stopping.Token);

        Assert.Equal((false, "Gitberth stopped in the middle of it."), (run.Ok, run.Problem));
    }

    [Fact]
    public async Task Old_files_that_cant_be_removed_leave_the_backup_good_and_are_noted()
    {
        using var rig = new AutoRig();
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups", Keep = 1 }, null, null);
        rig.Destination.ListFails = new DestinationException("Listing /mnt/backups failed: Permission denied.");

        var run = await rig.Auto.RunAsync(manual: true, default);

        Assert.True(run.Ok, run.Problem);
        Assert.Single(rig.Destination.Files);
        var entry = await rig.Audit.RecordedAsync(e => e.Action == "backup.auto.saved");
        Assert.Contains(entry.Changes, c => c.Field == "Old files" && c.To == "not removed: Listing /mnt/backups failed: Permission denied.");
    }

    [Fact]
    public async Task A_record_that_cant_be_written_leaves_the_backup_made_and_is_logged()
    {
        var log = new LogLines<AutoBackups>();
        using var rig = new AutoRig(log);
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups" }, null, null);
        await rig.Auto.StatusAsync();
        await SettingsGoneAsync(rig);

        var run = await rig.Auto.RunAsync(manual: true, default);

        Assert.True(run.Ok, run.Problem);
        Assert.Single(rig.Destination.Files);
        Assert.True(log.Has("The automatic backups' record couldn't be saved"));
    }

    [Fact]
    public async Task The_schedules_look_failing_is_logged_and_the_schedule_goes_on()
    {
        var log = new LogLines<AutoBackups>();
        using var first = new AutoRig();
        using var rig = await DueAsync(first, log);
        rig.Auto.FirstLook = TimeSpan.Zero;
        rig.Auto.Tick = TimeSpan.FromMilliseconds(20);
        // The backup fails, and telling about it needs a setting that can no longer be read.
        rig.Destination.Failure = "Writing to /mnt/backups failed: no space left on device.";
        using var stop = new CancellationTokenSource();

        await rig.Auto.StartAsync(stop.Token);
        try
        {
            // Started: the missed run is due five minutes after the start.
            await Eventually.UntilAsync(async () => (await rig.Auto.StatusAsync()).Next == Day.AddHours(10).AddMinutes(5), "the missed run to be planned");
            await SettingsGoneAsync(rig);
            rig.Clock.Now = Day.AddHours(10).AddMinutes(6);
            await Eventually.UntilAsync(() => log.Has("The automatic backups' look at the schedule failed"), "the look's failure to be logged");
        }
        finally
        {
            await rig.Auto.StopAsync(default);
        }
    }

    [Fact]
    public async Task Back_up_now_after_gitberth_stopped_only_logs_that_it_failed()
    {
        var log = new LogLines<AutoBackups>();
        using var rig = new AutoRig(log);
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups" }, null, null);
        rig.Auto.FirstLook = TimeSpan.FromHours(1);
        await rig.Auto.StartAsync(default);
        // .NET runs ExecuteAsync on its own: stopped before it began, it never would. It has begun once it holds its token.
        var stopping = typeof(AutoBackups).GetField("_stopping", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await Eventually.UntilAsync(() => ((CancellationToken)stopping.GetValue(rig.Auto)!).CanBeCanceled, "the schedule to start");
        await rig.Auto.StopAsync(default);

        Assert.Null(await rig.Auto.BackUpNowAsync());

        await Eventually.UntilAsync(() => log.Has("Back up now failed"), "Back up now's failure to be logged");
        Assert.Empty(rig.Destination.Files);
    }

    [Fact]
    public async Task A_fetch_that_takes_a_while_shows_how_far_it_got()
    {
        using var rig = new AutoRig();
        await rig.Auto.SetPassphraseAsync(Passphrase, Passphrase);
        await rig.Auto.SaveAsync(new AutoBackupConfig { Folder = "/mnt/backups" }, null, null);
        var run = await rig.Auto.RunAsync(manual: true, default);
        var size = rig.Destination.Files[run.File!].LongLength;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Destination.ReadHold = hold.Task;
        var seen = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Auto.Changed += () =>
        {
            if (rig.Auto.Fetching is { Bytes: > 0 } now) seen.TrySetResult(now.Bytes);
        };

        var fetching = rig.Auto.FetchAsync(run.File!, size);
        // The page's progress, every second: half of it is through.
        var bytes = await seen.Task.WaitAsync(Eventually.Limit);
        hold.SetResult();

        Assert.Equal(size, await fetching);
        Assert.InRange(bytes, 1, size);
        Assert.Null(rig.Auto.Fetching);
    }

    [Fact]
    public void A_weekly_and_an_hourly_schedule_are_said_in_words()
    {
        Assert.Equal("every Friday at 04:30", AutoBackupText.Schedule(new AutoBackupConfig { Schedule = AutoSchedule.Weekly, Day = DayOfWeek.Friday, At = "04:30" }));
        Assert.Equal("every hour", AutoBackupText.Schedule(new AutoBackupConfig { Schedule = AutoSchedule.Hours, EveryHours = 1 }));
        Assert.Equal("every 6 hours", AutoBackupText.Schedule(new AutoBackupConfig { Schedule = AutoSchedule.Hours, EveryHours = 6 }));
    }
}
