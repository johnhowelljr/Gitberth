using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// A deploy the pipeline is handed that it doesn't run: one that's gone or no longer queued, and one of an app that isn't a
/// Git app (its row changed source meanwhile), which is failed with why.
/// </summary>
public sealed class DeployPipelineLeftoversTests : IDisposable
{
    private readonly AppsRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task A_deploy_thats_gone_or_not_queued_is_left_and_an_app_that_isnt_a_Git_apps_is_failed_with_why()
    {
        await _rig.Pipeline.RunAsync(new DeployRequest(_rig.OrbId, 999, Build: true), default);

        int appId, finished, queued;
        await using (var db = await _rig.Db.CreateDbContextAsync())
        {
            var cache = new AppDefinition { Name = "cache", Slug = "cache", Source = AppSource.Registry, ImageRef = "redis:8", Container = "cache" };
            db.Apps.Add(cache);
            await db.SaveChangesAsync();
            appId = cache.Id;
            var done = new Deployment { AppId = _rig.OrbId, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded };
            var waiting = new Deployment { AppId = appId, Trigger = DeployTrigger.Manual, Status = DeployStatus.Queued };
            db.Deployments.AddRange(done, waiting);
            await db.SaveChangesAsync();
            (finished, queued) = (done.Id, waiting.Id);
        }

        await _rig.Pipeline.RunAsync(new DeployRequest(_rig.OrbId, finished, Build: true), default);
        await _rig.Pipeline.RunAsync(new DeployRequest(appId, queued, Build: true), default);

        await using var after = await _rig.Db.CreateDbContextAsync();
        Assert.Equal(DeployStatus.Succeeded, (await after.Deployments.SingleAsync(d => d.Id == finished)).Status);
        var failed = await after.Deployments.SingleAsync(d => d.Id == queued);
        Assert.Equal((DeployStatus.Failed, "cache isn't a Git app, so it isn't deployed."), (failed.Status, failed.Error));
        Assert.NotNull(failed.FinishedAt);
    }
}
