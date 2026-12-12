using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Scheduled commands when something around them fails: a key no app or container answers to, a new container Gitberth
/// can't make from here, Docker not saying the container's variables, a run that can't be written down (started or ended),
/// an Activity line that can't be written, and the start's settling of runs a restart cut short.
/// </summary>
public sealed class CommandJobsLeftoversTests : IDisposable
{
    private readonly AppsRig _rig = new();
    private readonly AuditLog _audit = new();
    private readonly Notifier _notifier;
    private readonly LogLines<CommandJobs> _log = new();
    private Func<IReadOnlyList<string>, ProcessOptions?, Task<ProcessResult>> _exec = (_, _) => Task.FromResult(new ProcessResult(0, "", ""));

    public CommandJobsLeftoversTests()
    {
        _notifier = new Notifier(new NotificationSettings(_rig.Settings), new NotificationSender(new ImageKit.NoHttp(), new SmtpMailer()), _rig.Settings, NullLogger<Notifier>.Instance);
    }

    public void Dispose()
    {
        _notifier.Dispose();
        _audit.Dispose();
        _rig.Dispose();
    }

    // Commands as the app has them; a runner on the rig's engine, or on one that finds no container (a new container is made like the app's).
    private CommandJobs Jobs(bool engine = true)
    {
        var cli = new DockerCli(_rig.Options)
        {
            Runner = async (args, options, ct) => args[0] == "exec" ? await _exec(args, options) : await _rig.Engine.RunAsync(args, options, ct),
        };
        var runner = new OneOffRunner(TestEngines.Home(api: engine ? _rig.Api : null, cli: cli), _rig.Options, NullLogger<OneOffRunner>.Instance);
        return new CommandJobs(_rig.Db, runner, _rig.Home, _rig.Activity, _notifier, _log, new Lazy<AppCatalog>(() => _rig.Catalog), _audit);
    }

    private static JobInput Input(CommandPlace place = CommandPlace.Exec) => new("Nightly cleanup", "0 3 * * *", "npm run cleanup", place, null, 30);

    private async Task RefuseAsync(string table, string on)
    {
        await using var db = await _rig.Db.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync($"CREATE TRIGGER refuse_{table}_{on} BEFORE {on} ON {table} BEGIN SELECT RAISE(ABORT, 'refused'); END;");
    }

    [Fact]
    public async Task A_command_for_a_key_nothing_answers_to_is_refused_with_why()
    {
        var added = await Jobs().AddAsync("gb-nothing-here", Input());

        Assert.False(added.Ok);
        Assert.Contains("gb-nothing-here", added.Message);
    }

    [Fact]
    public async Task A_new_container_like_one_the_engine_cant_find_and_docker_not_saying_its_variables_fail_the_run_with_why()
    {
        var jobs = Jobs(engine: false);
        var added = await jobs.AddAsync("gb-orb", Input(CommandPlace.NewContainer));
        Assert.True(added.Ok, added.Message);
        _rig.Engine.BeforeRequest = path => path.EndsWith("/json", StringComparison.Ordinal) && path.Contains("/containers/", StringComparison.Ordinal)
            ? Task.FromException(new HttpRequestException("Docker isn't answering."))
            : Task.CompletedTask;

        Assert.True((await jobs.RunNowAsync(added.CommandId!.Value)).Ok);
        await jobs.WhenIdleAsync();

        await using var db = await _rig.Db.CreateDbContextAsync();
        var run = await db.CommandRuns.AsNoTracking().SingleAsync();
        Assert.Equal((CommandRunStatus.Failed, "gb-orb has no container now, so there's nothing to run it like."), (run.Status, run.Error));
    }

    [Fact]
    public async Task A_run_that_cant_be_written_down_isnt_started_one_whose_end_cant_be_is_logged_and_a_lost_activity_line_too()
    {
        var jobs = Jobs();
        var added = await jobs.AddAsync("gb-orb", Input());
        var id = added.CommandId!.Value;

        // Its end can't be written: the run ends all the same, and the failure is logged.
        await RefuseAsync("CommandRuns", "UPDATE");
        Assert.True((await jobs.RunNowAsync(id)).Ok);
        await jobs.WhenIdleAsync();
        await Eventually.UntilAsync(() => _log.Has("The scheduled command Nightly cleanup of orb failed to run"), "the failure to be logged");

        // Not even its start: refused before anything runs.
        await RefuseAsync("CommandRuns", "INSERT");
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => jobs.RunNowAsync(id));
    }

    [Fact]
    public async Task A_failed_run_whose_activity_line_cant_be_written_is_still_told()
    {
        var jobs = Jobs();
        var added = await jobs.AddAsync("gb-orb", Input());
        _exec = (_, _) => Task.FromResult(new ProcessResult(3, "", ""));
        await RefuseAsync("ActivityEntries", "INSERT");

        Assert.True((await jobs.RunNowAsync(added.CommandId!.Value)).Ok);
        await jobs.WhenIdleAsync();

        await Eventually.UntilAsync(() => _log.Has("Couldn't write down the run of Nightly cleanup"), "the lost line to be logged");
    }

    [Fact]
    public async Task The_start_logs_runs_it_cant_settle_and_waits_for_its_next_look()
    {
        var log = new LogLines<CommandScheduler>();
        var scheduler = new CommandScheduler(Jobs(), log);
        await using (var db = await _rig.Db.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE CommandRuns RENAME TO CommandRunsGone");

        await scheduler.StartAsync(default);
        await Eventually.UntilAsync(() => log.Has("Settling the scheduled commands' runs cut short by a restart failed"), "the start's failure to be logged");
        await scheduler.StopAsync(default);
    }

    [Fact]
    public async Task A_look_at_whats_due_that_fails_is_logged_and_the_next_look_comes_all_the_same()
    {
        var log = new LogLines<CommandScheduler>();
        var scheduler = new CommandScheduler(Jobs(), log) { Every = TimeSpan.FromMilliseconds(20) };
        await using (var db = await _rig.Db.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE ScheduledCommands RENAME TO ScheduledCommandsGone");

        await scheduler.StartAsync(default);
        await Eventually.UntilAsync(() => log.All.Count(l => l.Contains("Looking for scheduled commands to run failed", StringComparison.Ordinal)) >= 2, "two looks to fail");
        await scheduler.StopAsync(default);
    }
}
