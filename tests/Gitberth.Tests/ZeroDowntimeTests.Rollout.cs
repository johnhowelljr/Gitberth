using Gitberth.Data;
using Gitberth.Deploy;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// Rolling releases in the swap that keeps visitors on the old version: an app with them on whose domains don't go through
/// Gitberth's edge (this fixture has no edge) goes live for everyone at once, as before, and its log says why; a settings
/// change never rolls out, and says nothing about it.
/// </summary>
public sealed partial class ZeroDowntimeTests
{
    private async Task RollingOnAsync()
    {
        await using var db = _db.CreateDbContext();
        await db.Apps.Where(a => a.Id == _appId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.RollingRelease, RollingRelease.ToJson(RollingRelease.Standard)));
    }

    private async Task<(Deployment Deployment, string Log)> DeployByHandAsync(string image = "gitberth/web:2")
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = _appId, Trigger = DeployTrigger.Manual, ImageTag = image, CommitSha = NewCommit, CommitMessage = "New footer", CommitAuthor = "Ada" };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await _pipeline.RunAsync(new DeployRequest(_appId, id, Build: false, Image: image), CancellationToken.None);
        await using var after = _db.CreateDbContext();
        return (await after.Deployments.SingleAsync(d => d.Id == id), File.ReadAllText(DeployPaths.LogFile(_options, id)));
    }

    [Fact]
    public async Task A_rolling_release_its_domains_cant_have_goes_live_at_once_and_says_why()
    {
        await RollingOnAsync();
        var (dep, log) = await DeployByHandAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Null(dep.Rollout);
        Assert.Contains("This deploy goes live for everyone at once, not as a rolling release: its domains don't go through Gitberth's edge right now.", log);
        // The swap that keeps visitors on the old version, as without rolling releases.
        Assert.Contains("run gb-web_next 127.0.0.1:8100", Timeline());
        Assert.Contains("so visitors are served throughout", log);
    }

    [Fact]
    public async Task A_settings_change_never_rolls_out_and_says_nothing_about_it()
    {
        await RollingOnAsync();
        var (dep, log) = await RedeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Null(dep.Rollout);
        Assert.DoesNotContain("rolling release", log, StringComparison.OrdinalIgnoreCase);
    }
}
