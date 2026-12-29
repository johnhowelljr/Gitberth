using System.Text;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A deploy that brings a volume the running version doesn't have: it's given to the app's user before anything of the new
/// version runs, and what the old version kept in that folder is copied into it between the old one's stop and the new
/// one's start.
/// </summary>
public sealed partial class ZeroDowntimeTests
{
    /// <summary>A pipeline whose volumes are kept, over an engine that has the running container; its copies are on the timeline.</summary>
    private (DeployPipeline Pipeline, BackupTestEngine Engine) KeepingVolumes(string diff)
    {
        var engine = new BackupTestEngine();
        engine.AddContainer("gb-web", "gitberth/web:1", "sha256:1");
        engine.AddImage("sha256:2", "gitberth/web:2")["Config"]!["User"] = "1654:1654";
        engine.Own["/data"] = Encoding.UTF8.GetBytes("the old version's files");
        engine.OnCall = call =>
        {
            if (call.StartsWith("get gb-web_prev ", StringComparison.Ordinal)) lock (_docker) _timeline.Add(call);
        };
        var filled = false;
        engine.Exec = async (_, command, stdin, stdout) =>
        {
            if (command[0] == "tar")
            {
                filled = true;
                await stdin!.CopyToAsync(Stream.Null);
            }
            else if (command[2].Contains("stat -c %u", StringComparison.Ordinal)) await stdout!.WriteAsync(Encoding.UTF8.GetBytes(filled ? "f 0\n" : "e 0\n"));
            else lock (_docker) _timeline.Add($"chown {command[4]}");
            return new ExecResult(0, "");
        };
        _docker.Before = a =>
        {
            if (a is ["diff", _]) return new ProcessResult(0, diff, "");
            if (a is not ["volume", "rm", ..]) return null;
            _timeline.Add($"volume rm {a[^1]}");
            filled = false;
            return new ProcessResult(0, "", "");
        };
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var home = TestEngines.Home(cli: docker, backup: engine);
        var http = new Factory(_cloudflare);
        return (new DeployPipeline(_db, Git(), TestEngines.Of(home), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector, _options, http,
            new RepoVariables(new GitHubApi(http), _settings), _domains, new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance,
            volumeKeeper: new VolumeKeeper(home, new SelfContainer(docker, _options, NullLogger<SelfContainer>.Instance), NullLogger<VolumeKeeper>.Instance))
        {
            StableFor = TimeSpan.FromMilliseconds(40), StatePoll = TimeSpan.FromMilliseconds(5), TunnelWait = Eventually.Limit, ListenWait = TimeSpan.Zero,
        }, engine);
    }

    // The steps that are about its container and its volume (the tunnel's are DownPage's).
    private List<string> Swap() => Timeline().Where(t => !t.StartsWith("PUT ", StringComparison.Ordinal) && !t.StartsWith("cloudflared ", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task A_new_volume_is_given_to_the_apps_user_before_the_old_version_stops()
    {
        await WithVolumeAsync();
        var (pipeline, _) = KeepingVolumes(diff: "C /etc\n");

        var (dep, log) = await RedeployWithAsync(pipeline);

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Equal(["chown 1654:1654", "stop gb-web", "rename gb-web gb-web_prev", "run gb-web 3001", "rm gb-web_prev"], Swap());
        Assert.Contains("The volume gb-web-data, at /data, is new: it's given to the user the app runs as, so the app can write in it.", log);
    }

    [Fact]
    public async Task What_the_old_version_kept_there_is_copied_once_it_has_stopped()
    {
        await WithVolumeAsync();
        var (pipeline, _) = KeepingVolumes(diff: "A /data\nA /data/shop.db\n");

        var (dep, log) = await RedeployWithAsync(pipeline);

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Equal(["stop gb-web", "rename gb-web gb-web_prev", "get gb-web_prev /data", "chown 1654:1654", "run gb-web 3001", "rm gb-web_prev"], Swap());
        Assert.Contains("==> Copying what the old version keeps in /data into its new volume", log);
    }

    [Fact]
    public async Task A_new_version_that_fails_leaves_the_volume_empty_for_the_next_try()
    {
        await WithVolumeAsync();
        var (pipeline, _) = KeepingVolumes(diff: "A /data\nA /data/shop.db\n");
        _docker.Crashes = c => c.Image == "gitberth/web:2";

        var (dep, _) = await RedeployWithAsync(pipeline);

        Assert.Equal(DeployStatus.RolledBack, dep.Status);
        // The old one goes on with its own files, so the copy goes: the next deploy copies them as they are then.
        Assert.Equal(["get gb-web_prev /data", "chown 1654:1654", "run gb-web 3001", "rm gb-web", "volume rm gb-web-data", "rename gb-web_prev gb-web", "start gb-web"], Swap().Skip(2));
    }

    [Fact]
    public async Task Files_that_cant_be_copied_keep_the_old_version()
    {
        await WithVolumeAsync();
        var (pipeline, engine) = KeepingVolumes(diff: "A /data\nA /data/shop.db\n");
        engine.Failing["get gb-web_prev /data"] = "no space left on device";

        var (dep, _) = await RedeployWithAsync(pipeline);

        Assert.Equal(DeployStatus.RolledBack, dep.Status);
        Assert.Equal("What the old version keeps in /data couldn't be copied into its new volume: no space left on device.", dep.Error);
        Assert.DoesNotContain("run gb-web 3001", Swap());
        Assert.Contains("start gb-web", Swap());
    }

    [Fact]
    public async Task A_volume_the_running_version_has_already_is_left_alone()
    {
        await WithVolumeAsync();
        var (pipeline, engine) = KeepingVolumes(diff: "A /data\nA /data/shop.db\n");
        engine.Containers.Remove("gb-web");
        engine.AddContainer("gb-web", "gitberth/web:1", "sha256:1", volumes: ["gb-web-data:/data"]);

        await RedeployWithAsync(pipeline);

        Assert.Equal(["stop gb-web", "rename gb-web gb-web_prev", "run gb-web 3001", "rm gb-web_prev"], Swap());
        Assert.Empty(engine.Made);
    }

    [Fact]
    public async Task Volumes_that_cant_be_readied_are_said_and_the_deploy_goes_on()
    {
        await WithVolumeAsync();
        var (pipeline, engine) = KeepingVolumes(diff: "");
        engine.Failing["start "] = "the helper didn't start";

        var (dep, log) = await RedeployWithAsync(pipeline);

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Contains("warning: its new volumes couldn't be given to the user it runs as: ", log);
    }
}
