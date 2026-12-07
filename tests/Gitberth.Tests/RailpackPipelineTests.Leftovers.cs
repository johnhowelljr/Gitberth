using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Railpack;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// A Railpack build whose finishing build doesn't end in time, and an app whose folder can't be listed as Railpack is chosen
/// (it's gone by then): it counts as having no Dockerfile of its own.
/// </summary>
public sealed partial class RailpackPipelineTests
{
    private static bool IsFinish(IReadOnlyList<string> a) =>
        a is ["build", ..] && a.Any(x => x.EndsWith(Path.Combine("railpack", "finish", "Dockerfile"), StringComparison.Ordinal));

    [Fact]
    public async Task A_finishing_build_that_outlasts_its_time_fails_the_deploy_and_the_running_version_stays()
    {
        Running();
        var app = await AppAsync();
        _pipeline.FinishTimeout = TimeSpan.FromMilliseconds(200);
        // The finishing build hangs (a registry that never answers its FROM, say) until it's stopped.
        _docker.Held = (a, ct) => IsFinish(a) ? HangAsync(ct) : null;

        var (dep, _, log) = await DeployAsync(app);

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Contains("it took longer than 0 minutes.", dep.Error);
        Assert.Contains("==> Failed: Gitberth couldn't add its labels to the image Railpack built", log);
        // Railpack's own tag goes, and the old version is the one that runs.
        Assert.False(_docker.Images.ContainsKey(Tag + "-railpack"));
        Assert.Equal("gitberth/shop:1111111", Assert.Single(_docker.Containers, c => c.Name == "gb-shop").Image);
    }

    private static async Task<ProcessResult> HangAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new ProcessResult(0, "", "");
    }

    [Fact]
    public async Task An_apps_folder_that_cant_be_listed_as_railpack_is_chosen_counts_as_having_no_dockerfile()
    {
        Files["Dockerfile"] = "FROM alpine:3.22\n";
        var app = await AppAsync(DockerfileMode.Railpack);
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        // The clone goes the moment Railpack is chosen, before the folder is looked at for a Dockerfile.
        using var watch = _hub.Open(id).Subscribe(_ => { }, line =>
        {
            if (line.Contains(RailpackText.Chosen, StringComparison.Ordinal)) Directory.Delete(Work(id, "src"), recursive: true);
        }, () => { });

        await _pipeline.RunAsync(new DeployRequest(app.Id, id, Build: true), CancellationToken.None);

        var log = await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id));
        Assert.Contains("==> " + RailpackText.Chosen, log);
        Assert.DoesNotContain(RailpackText.RepoDockerfileUnused, log);
        Assert.Single(_planner.Requests);
    }
}
