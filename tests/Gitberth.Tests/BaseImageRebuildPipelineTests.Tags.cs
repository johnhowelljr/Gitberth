using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A build of a commit whose image is still here writes the same tag (gitberth/orb:1111111) its first build did. When the
/// new version doesn't take over, that tag names the image it named before again, so whatever starts from it later (a
/// settings change's recreate, a rollback) starts the image the app ran, never the one that failed. A rebuild that takes
/// over keeps the tag on its new image, and a build that fails changes nothing.
/// </summary>
public sealed partial class BaseImageRebuildPipelineTests
{
    private static ProcessResult Fail(string error) => new(1, "", error);

    /// <summary>
    /// Enough of docker for a build and a swap, with images by their IDs: a build makes a new image and moves its tag to it,
    /// docker tag names an image by its ID, and each container keeps the ID of the image it was made from, as Docker's do.
    /// A container of an image in <see cref="Failing"/> exits as soon as it starts.
    /// </summary>
    private sealed class ImageDocker
    {
        private int _made;
        /// <summary>Each tag, with the ID of the image it names.</summary>
        public Dictionary<string, string> Tags { get; } = new(StringComparer.Ordinal);
        /// <summary>Every image there is, tagged or not, by its ID.</summary>
        public HashSet<string> Images { get; } = new(StringComparer.Ordinal);
        /// <summary>The containers, by name: the ID of the image each was made from, and whether it runs.</summary>
        public Dictionary<string, (string Image, bool Running)> Containers { get; } = new(StringComparer.Ordinal);
        /// <summary>The ID of the image each build made, in order.</summary>
        public List<string> Built { get; } = [];
        /// <summary>The ID of the image each docker run made its container from, in order.</summary>
        public List<string> Runs { get; } = [];
        /// <summary>Images whose containers exit as soon as they start.</summary>
        public HashSet<string> Failing { get; } = new(StringComparer.Ordinal);
        /// <summary>Each build makes an image whose containers exit as soon as they start.</summary>
        public bool BuildsFailingImages { get; set; }
        /// <summary>Each build fails at a step, and makes no image.</summary>
        public bool BuildsFail { get; set; }
        /// <summary>docker tag fails, as it does for an image that's gone.</summary>
        public bool TagFails { get; set; }
        private readonly List<List<string>> _commands = [];

        /// <summary>A new image, under <paramref name="tag"/>.</summary>
        public string Image(string tag)
        {
            var id = "sha256:" + (++_made).ToString("x64", System.Globalization.CultureInfo.InvariantCulture);
            Images.Add(id);
            Tags[tag] = id;
            return id;
        }

        public bool Ran(string command)
        {
            lock (_commands) return _commands.Any(c => c[0] == command);
        }

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> a, ProcessOptions? options, CancellationToken ct)
        {
            lock (_commands)
            {
                _commands.Add([.. a]);
                return Task.FromResult(Run([.. a]));
            }
        }

        private string? IdOf(string reference) => Tags.TryGetValue(reference, out var id) ? id : Images.Contains(reference) ? reference : null;

        private ProcessResult Run(List<string> a)
        {
            switch (a)
            {
                case ["build", ..]:
                    if (BuildsFail) return Fail("ERROR: failed to solve: process \"/bin/sh -c npm run build\" did not complete successfully: exit code: 1");
                    var made = Image(a[a.IndexOf("-t") + 1]);
                    Built.Add(made);
                    if (BuildsFailingImages) Failing.Add(made);
                    return Ok("");
                case ["tag", var source, var target]:
                    if (TagFails || IdOf(source) is not { } tagged) return Fail($"Error response from daemon: No such image: {source}");
                    Tags[target] = tagged;
                    return Ok("");
                case ["image", "inspect", "--format", var format, var reference]:
                    if (IdOf(reference) is not { } inspected) return Fail($"Error: No such image: {reference}");
                    return Ok(format switch { "{{.Id}}" => inspected + "\n", "{{json .Config.Volumes}}" => "null\n", _ => "{}\n" });
                case ["image", "inspect", ..]:
                    return Fail("Error: No such image");
                case ["image", "ls", var repository, ..]:
                    return Ok(string.Join('\n', Tags.Keys.Where(t => t.StartsWith(repository + ":", StringComparison.Ordinal))));
                case ["image", "rm", var untagged]:
                    return Tags.Remove(untagged) ? Ok("") : Fail($"Error: No such image: {untagged}");
                case ["run", ..]:
                    var name = a[a.IndexOf("--name") + 1];
                    if (Containers.ContainsKey(name)) return Fail($"Conflict. The container name \"/{name}\" is already in use.");
                    if (IdOf(a[^1]) is not { } image) return Fail($"Unable to find image '{a[^1]}' locally");
                    Runs.Add(image);
                    Containers[name] = (image, !Failing.Contains(image));
                    return Ok("0123456789ab\n");
                case ["container", "inspect", "--format", "{{.Id}}", var exists]:
                    return Containers.ContainsKey(exists) ? Ok("0123456789ab\n") : Fail($"Error: No such container: {exists}");
                case ["container", "inspect", "--format", ..]:
                    return Fail("Error: No such container");
                case ["container", "inspect", var looked]:
                    return Containers.TryGetValue(looked, out var c) ? Ok(ComposeDeployTests.State(running: c.Running, exit: c.Running ? 0 : 1))
                        : Fail($"Error: No such container: {looked}");
                case ["stop", .., var stopped]:
                    if (!Containers.TryGetValue(stopped, out var s)) return Fail($"Error: No such container: {stopped}");
                    Containers[stopped] = s with { Running = false };
                    return Ok("");
                case ["start", var started]:
                    if (!Containers.TryGetValue(started, out var t)) return Fail($"Error: No such container: {started}");
                    Containers[started] = t with { Running = !Failing.Contains(t.Image) };
                    return Ok("");
                case ["rename", var from, var to]:
                    if (Containers.ContainsKey(to) || !Containers.Remove(from, out var renamed)) return Fail("Error response from daemon: rename failed");
                    Containers[to] = renamed;
                    return Ok("");
                case ["rm", "-f", var removed]:
                    return Containers.Remove(removed) ? Ok("") : Fail($"Error: No such container: {removed}");
                case ["info", ..]:
                    return Ok("json-file\n");
                case ["version", ..]:
                    return Ok("1.52\n");
                default:
                    return Ok("");
            }
        }
    }

    /// <summary>The deploy pipeline over <paramref name="docker"/>, with git as the other tests have it, and quick checks.</summary>
    private DeployPipeline PipelineOver(ImageDocker docker)
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var settings = new SettingsService(_db, protector);
        var cli = new DockerCli(_options) { Runner = docker.RunAsync };
        var http = new NoHttp();
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(TestEngines.Home(cli: cli)), TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance);
        return new DeployPipeline(_db, new GitClient(_options, settings) { Runner = _git.RunAsync }, TestEngines.Of(cli: cli), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(),
            protector, _options, http, new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance)
        {
            StableFor = TimeSpan.FromMilliseconds(30),
            StatePoll = TimeSpan.FromMilliseconds(5),
            ListenWait = TimeSpan.Zero,
        };
    }

    // A deploy as AppActions queues it (its row, then its run), and how it ended.
    private async Task<(Deployment Deployment, string Log)> DeployOnAsync(DeployPipeline pipeline, AppDefinition app, DeployTrigger trigger, Func<int, DeployRequest> request,
        string? commit = null)
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app.Id, Trigger = trigger, CommitSha = commit, RebuiltFor = trigger == DeployTrigger.BaseImage ? "alpine:3.22" : null };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await pipeline.RunAsync(request(id), CancellationToken.None);
        await using var after = _db.CreateDbContext();
        return (await after.Deployments.AsNoTracking().SingleAsync(d => d.Id == id), await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id)));
    }

    /// <summary>A rebuild of the commit the app runs, and its tag.</summary>
    private sealed record Rebuild(AppDefinition App, string Tag, DeployTrigger Trigger, string? Commit, Func<int, DeployRequest> Request);

    /// <summary>
    /// The app, running a commit a rebuild builds again: a base image update's (the commit it runs, 1111111), or a deploy
    /// without the build cache (its branch's newest, 2222222, which it runs then).
    /// </summary>
    private async Task<Rebuild> RebuildOfWhatItRunsAsync(string how)
    {
        var app = await AddAppAsync();
        if (how == "base image")
            return new(app, "gitberth/orb:1111111", DeployTrigger.BaseImage, Earlier,
                id => new DeployRequest(app.Id, id, Build: true, GitRef: DeployPipeline.OwnBranchRef(app), Commit: Earlier));
        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.CurrentImage, "gitberth/orb:2222222").SetProperty(a => a.CurrentCommit, Tip));
        return new(app, "gitberth/orb:2222222", DeployTrigger.Manual, null, id => new DeployRequest(app.Id, id, Build: true, NoCache: true));
    }

    [Theory]
    [InlineData("base image")]
    [InlineData("without the build cache")]
    public async Task A_rebuild_of_the_commit_the_app_runs_that_fails_its_checks_leaves_the_tag_on_the_image_it_runs(string how)
    {
        // The new build went under the same tag as the image the app runs, and stayed there once its container failed its
        // checks: the app ran its image still, but a settings change's recreate started the one that failed.
        var rebuild = await RebuildOfWhatItRunsAsync(how);
        var docker = new ImageDocker { BuildsFailingImages = true };
        var running = docker.Image(rebuild.Tag);
        docker.Containers["gb-orb"] = (running, true);
        var pipeline = PipelineOver(docker);

        var (dep, log) = await DeployOnAsync(pipeline, rebuild.App, rebuild.Trigger, rebuild.Request, rebuild.Commit);

        Assert.Equal(DeployStatus.RolledBack, dep.Status);
        var built = Assert.Single(docker.Built);
        Assert.Equal(built, Assert.Single(docker.Runs));
        Assert.Equal((running, true), docker.Containers["gb-orb"]);
        // The tag names the image the app runs again, and the log says so.
        Assert.Equal(running, docker.Tags[rebuild.Tag]);
        Assert.Contains($"{rebuild.Tag} names the image the app runs again.", log);

        // A settings change recreates the container from the tag: the image the app ran.
        var (recreated, _) = await DeployOnAsync(pipeline, rebuild.App, DeployTrigger.ConfigChange, id => new DeployRequest(rebuild.App.Id, id, Build: false));

        Assert.True(recreated.Status == DeployStatus.Succeeded, recreated.Error);
        Assert.Equal(running, docker.Runs[^1]);
        Assert.Equal((running, true), docker.Containers["gb-orb"]);
    }

    [Fact]
    public async Task A_tag_that_cant_go_back_is_a_warning_and_the_deploy_ends_as_it_did()
    {
        var rebuild = await RebuildOfWhatItRunsAsync("base image");
        var docker = new ImageDocker { BuildsFailingImages = true, TagFails = true };
        var running = docker.Image(rebuild.Tag);
        docker.Containers["gb-orb"] = (running, true);

        var (dep, log) = await DeployOnAsync(PipelineOver(docker), rebuild.App, rebuild.Trigger, rebuild.Request, rebuild.Commit);

        Assert.Equal(DeployStatus.RolledBack, dep.Status);
        Assert.Equal((running, true), docker.Containers["gb-orb"]);
        Assert.Contains("warning: gitberth/orb:1111111 still names the image this deploy built, so a settings change or a restart would start that one: "
            + $"the image it named before couldn't be tagged with it again (Error response from daemon: No such image: {running}).", log);
        Assert.DoesNotContain("names the image the app runs again.", log);
    }

    [Fact]
    public async Task A_rebuild_that_takes_over_leaves_the_tag_on_its_new_image()
    {
        var rebuild = await RebuildOfWhatItRunsAsync("base image");
        var docker = new ImageDocker();
        var running = docker.Image(rebuild.Tag);
        docker.Containers["gb-orb"] = (running, true);

        var (dep, log) = await DeployOnAsync(PipelineOver(docker), rebuild.App, rebuild.Trigger, rebuild.Request, rebuild.Commit);

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        var built = Assert.Single(docker.Built);
        Assert.Equal(built, docker.Tags[rebuild.Tag]);
        Assert.Equal((built, true), docker.Containers["gb-orb"]);
        Assert.False(docker.Ran("tag"));
        Assert.DoesNotContain("names the image", log);
    }

    [Fact]
    public async Task A_build_that_fails_changes_no_tag()
    {
        var rebuild = await RebuildOfWhatItRunsAsync("without the build cache");
        var docker = new ImageDocker { BuildsFail = true };
        var running = docker.Image(rebuild.Tag);
        docker.Containers["gb-orb"] = (running, true);

        var (dep, log) = await DeployOnAsync(PipelineOver(docker), rebuild.App, rebuild.Trigger, rebuild.Request, rebuild.Commit);

        Assert.Equal((DeployStatus.Failed, "The image build failed; the log above shows why. The running container wasn't touched."), (dep.Status, dep.Error));
        Assert.Empty(docker.Built);
        Assert.Empty(docker.Runs);
        Assert.Equal(running, docker.Tags[rebuild.Tag]);
        Assert.Equal((running, true), docker.Containers["gb-orb"]);
        Assert.False(docker.Ran("tag"));
        Assert.DoesNotContain("names the image", log);
    }

    [Fact]
    public async Task A_build_of_an_earlier_commit_that_fails_its_checks_leaves_its_tag_on_the_image_a_rollback_goes_back_to()
    {
        // The app runs 2222222; 1111111's image is kept for a rollback to the deploy that ran it. Asked for by name, 1111111
        // is built again under its tag, and fails its checks.
        var app = await AddAppAsync();
        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == app.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.CurrentImage, "gitberth/orb:2222222").SetProperty(a => a.CurrentCommit, Tip));
        var docker = new ImageDocker { BuildsFailingImages = true };
        var earlier = docker.Image("gitberth/orb:1111111");
        var running = docker.Image("gitberth/orb:2222222");
        docker.Containers["gb-orb"] = (running, true);
        var pipeline = PipelineOver(docker);

        var (dep, log) = await DeployOnAsync(pipeline, app, DeployTrigger.Manual,
            id => new DeployRequest(app.Id, id, Build: true, GitRef: DeployPipeline.OwnBranchRef(app), Commit: "1111111"));

        Assert.Equal(DeployStatus.RolledBack, dep.Status);
        Assert.Contains("1111111 ran in production before, so it can be built again.", log);
        Assert.Equal((running, true), docker.Containers["gb-orb"]);
        Assert.Equal(earlier, docker.Tags["gitberth/orb:1111111"]);
        Assert.Equal(running, docker.Tags["gitberth/orb:2222222"]);
        Assert.Contains("gitberth/orb:1111111 names the image it named before this deploy again.", log);

        // The rollback to the deploy that ran 1111111 starts the image that deploy ran.
        var (rolledBack, _) = await DeployOnAsync(pipeline, app, DeployTrigger.Rollback, id => new DeployRequest(app.Id, id, Build: false, Image: "gitberth/orb:1111111"));

        Assert.True(rolledBack.Status == DeployStatus.Succeeded, rolledBack.Error);
        Assert.Equal(earlier, docker.Runs[^1]);
        Assert.Equal((earlier, true), docker.Containers["gb-orb"]);
    }
}
