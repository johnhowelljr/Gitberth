using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Images;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A base image update's deploy through the pipeline, with git and docker stand-ins: the commit the app runs is fetched and
/// built again with --pull (its cache kept), its log says which base image has a new build, and the base images its build's
/// output names are kept with the deploy. A deploy of a new commit doesn't pull, and keeps its bases too.
/// </summary>
public sealed partial class BaseImageRebuildPipelineTests : IDisposable
{
    private const string Earlier = "1111111111111111111111111111111111111111";
    private const string Tip = "2222222222222222222222222222222222222222";
    private const string Fork = "9999999999999999999999999999999999999999";
    private const string CloneUrl = "https://github.com/acme/orb.git";
    private static readonly string Digest = "sha256:" + new string('d', 64);

    private static ProcessResult Ok(string output) => new(0, output, "");

    /// <summary>
    /// git as the deploy uses it: the branch's history (a bare clone without files), commits fetched by SHA and checked
    /// out, and the checked-out commit's log. GitHub serves the fork's commit by its SHA, as it does.
    /// </summary>
    private sealed class FakeGit
    {
        /// <summary>main's commits, oldest first.</summary>
        public List<string> Branch { get; } = [Earlier, Tip];
        public HashSet<string> Served { get; } = [Earlier, Tip, Fork];
        public List<string> Commands { get; } = [];
        /// <summary>GIT_NO_LAZY_FETCH as each command that read the branch's history had it.</summary>
        public List<string?> NoLazyFetch { get; } = [];
        private string _checkedOut = Tip;

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct)
        {
            lock (Commands)
            {
                Commands.Add(string.Join(' ', args));
                if (args[0] is "clone" && args.Contains("--bare") || args[0] is "rev-parse" or "merge-base")
                    NoLazyFetch.Add(options.Environment?.GetValueOrDefault("GIT_NO_LAZY_FETCH"));
                return Task.FromResult(args switch
                {
                    ["clone", "--bare", .., var dir] => Made(dir),
                    ["clone", .., var dir] => Checkout(dir, Tip),
                    ["init", "--quiet", var dir] => Made(dir),
                    // Only what the branch's history has: a commit that isn't in it is never fetched to be looked at.
                    ["rev-parse", "--verify", "--quiet", var spec] => Resolve(spec[..^"^{commit}".Length]),
                    ["merge-base", "--is-ancestor", var sha, "HEAD"] => new ProcessResult(Branch.Contains(sha) ? 0 : 1, "", ""),
                    ["fetch", .., var what] when what.StartsWith("refs/", StringComparison.Ordinal) => Ok(""),
                    ["fetch", .., var sha] => Served.Contains(sha) ? Ok("") : new ProcessResult(128, "", $"fatal: remote error: upload-pack: not our ref {sha}"),
                    ["checkout", "--quiet", "--detach", var sha] => Checkout(options.WorkingDirectory!, sha),
                    ["log", ..] => Ok($"{_checkedOut}\u001fAda\u001f2026-11-12T10:00:00+00:00\u001fCommit {_checkedOut[..7]}\u001fCommit {_checkedOut[..7]}\n"),
                    _ => Ok(""),
                });
            }
        }

        public bool Ran(string start)
        {
            lock (Commands) return Commands.Any(c => c.StartsWith(start, StringComparison.Ordinal));
        }

        private ProcessResult Resolve(string prefix)
        {
            var found = Branch.Where(c => c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            return found.Count == 1 ? Ok(found[0] + "\n") : new ProcessResult(1, "", "");
        }

        private static ProcessResult Made(string dir)
        {
            Directory.CreateDirectory(dir);
            return Ok("");
        }

        private ProcessResult Checkout(string dir, string sha)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "Dockerfile"), "FROM alpine:3.22\nEXPOSE 8080\nCMD [\"true\"]\n");
            _checkedOut = sha;
            return Ok("");
        }
    }

    /// <summary>
    /// The docker CLI: a build names the base image it used (as BuildKit's output does) and works; anything after it fails,
    /// so the deploy ends there, its build's record kept.
    /// </summary>
    private sealed class FakeDocker
    {
        public List<List<string>> Builds { get; } = [];
        private bool _built;

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
        {
            lock (Builds)
            {
                if (args is ["build", ..])
                {
                    Builds.Add([.. args]);
                    options?.OnLine?.Invoke("#2 [internal] load metadata for docker.io/library/alpine:3.22");
                    options?.OnLine?.Invoke($"#5 [1/1] FROM docker.io/library/alpine:3.22@{Digest}");
                    _built = true;
                    return Task.FromResult(Ok(""));
                }
                if (_built) return Task.FromResult(new ProcessResult(1, "", "the test's docker stops after the build"));
                return Task.FromResult(args is ["image", "inspect", ..] ? new ProcessResult(1, "", "Error: No such image") : Ok(""));
            }
        }
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("Nothing here talks to GitHub or Cloudflare.");
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private readonly ImageKit.Db _db = new();
    private readonly GitberthOptions _options = new() { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-rebuild-" + Guid.NewGuid().ToString("N")[..8]) };
    private readonly FakeGit _git = new();
    private readonly FakeDocker _docker = new();
    private readonly DeployPipeline _pipeline;

    public BaseImageRebuildPipelineTests()
    {
        Directory.CreateDirectory(_options.LogsDir);
        Directory.CreateDirectory(_options.WorkDir);
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var settings = new SettingsService(_db, protector);
        var cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        var http = new NoHttp();
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(TestEngines.Home(cli: cli)), TestEngines.Home(cli: cli), NullLogger<DomainService>.Instance);
        _pipeline = new DeployPipeline(_db, new GitClient(_options, settings) { Runner = _git.RunAsync }, TestEngines.Of(cli: cli), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(),
            protector, _options, http, new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_options.DataDir, recursive: true); }
        catch (IOException) { }
    }

    private async Task<AppDefinition> AddAppAsync()
    {
        var app = new AppDefinition
        {
            Name = "orb", Slug = "orb", Owner = "acme", Repo = "orb", Branch = "main", CurrentImage = "gitberth/orb:1111111", CurrentCommit = Earlier, LastAttemptedCommit = Tip,
        };
        app.Ports.Add(new PortMapping { ContainerPort = 8080, HostPort = 3000, IsWeb = true });
        app = await _db.AddAsync(app);
        // Production ran the commit it runs now.
        await using var db = _db.CreateDbContext();
        db.Deployments.Add(new Deployment { AppId = app.Id, Trigger = DeployTrigger.Poll, Status = DeployStatus.Succeeded, CommitSha = Earlier, FinishedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return app;
    }

    private async Task<(Deployment Deployment, string Log)> RunAsync(Deployment dep, DeployRequest request)
    {
        await _pipeline.RunAsync(request, CancellationToken.None);
        await using var after = _db.CreateDbContext();
        return (await after.Deployments.AsNoTracking().SingleAsync(d => d.Id == dep.Id), await File.ReadAllTextAsync(DeployPaths.LogFile(_options, dep.Id)));
    }

    [Fact]
    public async Task A_base_image_update_builds_the_commit_the_app_runs_with_pull_and_keeps_its_bases()
    {
        var app = await AddAppAsync();
        Deployment queued;
        await using (var db = _db.CreateDbContext())
        {
            // As AppActions.RebuildForBaseImagesAsync queues it: the app's own branch and the commit it runs.
            queued = new Deployment { AppId = app.Id, Trigger = DeployTrigger.BaseImage, CommitSha = Earlier, RebuiltFor = "alpine:3.22" };
            db.Deployments.Add(queued);
            await db.SaveChangesAsync();
        }

        var (dep, log) = await RunAsync(queued, new DeployRequest(app.Id, queued.Id, Build: true, GitRef: DeployPipeline.OwnBranchRef(app), Commit: Earlier));

        Assert.Equal(Earlier, dep.CommitSha);
        Assert.True(_git.Ran($"checkout --quiet --detach {Earlier}"), string.Join("\n", _git.Commands));
        var build = Assert.Single(_docker.Builds);
        Assert.Contains("--pull", build);
        Assert.DoesNotContain("--no-cache", build);
        Assert.Contains("alpine:3.22 has a new build: the commit orb runs is built again, with its base images pulled", log);
        Assert.Contains($"Base images: alpine:3.22 ({UpdateService.Abbrev(Digest)}).", log);
        Assert.Equal([new BaseImage("docker.io/library/alpine:3.22", Digest)], BaseImages.Read(dep.BaseImages));
        // What the watcher knows about the branch stays: a rebuild isn't a new commit.
        await using var after = _db.CreateDbContext();
        Assert.Equal(Tip, (await after.Apps.SingleAsync(a => a.Id == app.Id)).LastAttemptedCommit);
    }

    [Fact]
    public async Task A_new_commits_build_doesnt_pull_and_keeps_its_bases_too()
    {
        var app = await AddAppAsync();
        Deployment queued;
        await using (var db = _db.CreateDbContext())
        {
            queued = new Deployment { AppId = app.Id, Trigger = DeployTrigger.Manual };
            db.Deployments.Add(queued);
            await db.SaveChangesAsync();
        }

        var (dep, _) = await RunAsync(queued, new DeployRequest(app.Id, queued.Id, Build: true));

        Assert.DoesNotContain("--pull", Assert.Single(_docker.Builds));
        Assert.Equal(Digest, Assert.Single(BaseImages.Read(dep.BaseImages)).Digest);
    }
}
