using System.Collections.Concurrent;
using System.Reflection;
using Gitberth.Audit;
using Gitberth.Data;
using Gitberth.Deploy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace Gitberth.Tests;

/// <summary>
/// The deploy queue's edges: a deploy cancelled while it runs, one that crashes, one a newer one replaced before it
/// started (written down, or not when the database is gone), who asked when that can't be read, and a cancel that comes
/// too late.
/// </summary>
public sealed class DeployQueueLeftoversTests
{
    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private static async Task<int> QueuedAsync(AppsRig rig, int appId)
    {
        await using var db = await rig.Db.CreateDbContextAsync();
        var dep = new Deployment { AppId = appId, Status = DeployStatus.Queued, Trigger = DeployTrigger.Manual, RequestedBy = "admin" };
        db.Deployments.Add(dep);
        await db.SaveChangesAsync();
        return dep.Id;
    }

    [Fact]
    public async Task A_running_deploy_is_cancelled_one_replaced_before_it_ran_is_written_down_and_a_crash_is_only_logged()
    {
        using var rig = new AppsRig();
        using var audit = new AuditLog();
        var log = new LogLines<DeployQueue>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<int>();
        var queue = new DeployQueue(null!, new LiveLogHub(), rig.Db, new Lifetime(), log, audit)
        {
            Runner = async (request, ct) =>
            {
                lock (ran) ran.Add(request.DeploymentId);
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
        };
        var first = await QueuedAsync(rig, rig.OrbId);
        var second = await QueuedAsync(rig, rig.OrbId);
        var third = await QueuedAsync(rig, rig.OrbId);

        queue.Enqueue(new DeployRequest(rig.OrbId, first, Build: true));
        await started.Task.WaitAsync(Eventually.Limit);
        Assert.True(queue.IsRunning(rig.OrbId));
        queue.Enqueue(new DeployRequest(rig.OrbId, second, Build: true));
        queue.Enqueue(new DeployRequest(rig.OrbId, third, Build: true));

        var cancelled = await audit.RecordedAsync(e => e.Action == "app.deploy.cancelled");
        Assert.Equal($"deploy #{second}", cancelled.Target);
        await using (var db = await rig.Db.CreateDbContextAsync())
            Assert.Equal((DeployStatus.Cancelled, "Superseded by a newer deploy"), await db.Deployments.Where(d => d.Id == second).Select(d => ValueTuple.Create(d.Status, d.Error)).SingleAsync());

        // Cancelled while it runs: the runner's cancellation is logged as its end, and the newest one runs next.
        Assert.True(queue.Cancel(rig.OrbId));
        await Eventually.UntilAsync(() => log.Has($"Deploy {first} for app {rig.OrbId} crashed"), "the cancelled deploy to end");
        await Eventually.UntilAsync(() => { lock (ran) return ran.Contains(third); }, "the newest deploy to run");
        Assert.True(queue.Cancel(rig.OrbId));
        Assert.False(queue.Cancel(9999));
    }

    [Fact]
    public async Task A_cancel_that_comes_as_the_deploy_ends_is_refused_and_who_asked_falls_back_to_gitberth_when_it_cant_be_read()
    {
        using var rig = new AppsRig();
        var queue = new DeployQueue(null!, new LiveLogHub(), rig.Db, new Lifetime(), new LogLines<DeployQueue>()) { Runner = (_, _) => Task.CompletedTask };
        var running = (ConcurrentDictionary<int, CancellationTokenSource>)typeof(DeployQueue).GetField("_running", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(queue)!;
        var ended = new CancellationTokenSource();
        ended.Dispose();
        running[42] = ended;

        Assert.False(queue.Cancel(42));

        await using (var db = await rig.Db.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Deployments RENAME TO DeploymentsGone");
        Assert.Equal(AuditActor.Gitberth, await queue.ActorOfAsync(1));
    }

    [Fact]
    public async Task A_replaced_deploy_that_cant_be_written_down_is_logged()
    {
        using var rig = new AppsRig();
        var log = new LogLines<DeployQueue>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new DeployQueue(null!, new LiveLogHub(), rig.Db, new Lifetime(), log)
        {
            Runner = async (_, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
        };
        queue.Enqueue(new DeployRequest(rig.KanbanId, 1, Build: true));
        await started.Task.WaitAsync(Eventually.Limit);
        queue.Enqueue(new DeployRequest(rig.KanbanId, 2, Build: true));
        await using (var db = await rig.Db.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Deployments RENAME TO DeploymentsGone");

        queue.Enqueue(new DeployRequest(rig.KanbanId, 3, Build: true));

        await Eventually.UntilAsync(() => log.Has("Couldn't mark deploy 2 as superseded"), "the failure to be logged");
        queue.Cancel(rig.KanbanId);
    }
}
