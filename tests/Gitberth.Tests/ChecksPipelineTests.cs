using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Wait for checks through the deploy pipeline, with git and docker stand-ins: a new commit's deploy is built, then waits
/// for its commit's checks before anything that runs is touched; one whose checks fail ends Failed with why, the running
/// version kept and no container started; one whose checks pass goes on to start (where the test's docker stops it). A
/// manual deploy doesn't ask, unless it's asked to; a preview asks only when its app says previews wait too. While it
/// waits, the deploy's row says where the checks are. The host's answers and the clock are played.
/// </summary>
public sealed class ChecksPipelineTests : IDisposable
{
    private const string Running = "1111111111111111111111111111111111111111";
    private const string Tip = "2222222222222222222222222222222222222222";
    private const string Image = "gitberth/orb:1111111";

    private static ProcessResult Ok(string output) => new(0, output, "");

    /// <summary>git as a deploy uses it: a checkout with a Dockerfile, and the tip's commit.</summary>
    private sealed class FakeGit
    {
        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct) =>
            Task.FromResult(args[0] switch
            {
                "clone" or "init" => Checkout(args[^1]),
                "log" => Ok($"{Tip}\u001fAda\u001f2026-11-12T10:00:00+00:00\u001fA change\u001fA change\n"),
                _ => Ok(""),
            });

        private static ProcessResult Checkout(string dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "Dockerfile"), "FROM alpine:3.22\nEXPOSE 8080\nCMD [\"true\"]\n");
            return Ok("");
        }
    }

    /// <summary>The docker CLI: a build works; anything after it fails, so a deploy that gets past the wait ends there.</summary>
    private sealed class FakeDocker
    {
        public List<string> After { get; } = [];
        public int Builds { get; private set; }
        private bool _built;

        /// <summary>Ready for the next deploy: docker answers again until its build.</summary>
        public void Reset()
        {
            lock (After)
            {
                _built = false;
                After.Clear();
            }
        }

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
        {
            lock (After)
            {
                if (args is ["build", ..])
                {
                    Builds++;
                    _built = true;
                    return Task.FromResult(Ok(""));
                }
                if (_built)
                {
                    After.Add(string.Join(' ', args));
                    return Task.FromResult(new ProcessResult(1, "", "the test's docker stops after the build"));
                }
                return Task.FromResult(args is ["image", "inspect", .., var image] && image == Image ? Ok("sha256:1\n") : args is ["image", "inspect", ..]
                    ? new ProcessResult(1, "", "Error: No such image") : Ok(""));
            }
        }
    }

    /// <summary>The commit's checks as the test says they are, each look counted; what the deploy's row said at each look.</summary>
    private sealed class Host(ChecksPipelineTests rig) : ICommitChecks
    {
        public Queue<CommitCheck[]> Answers { get; } = new();
        public List<string?> RowSaid { get; } = [];
        public int Looks { get; private set; }
        private CommitCheck[] _last = [];

        public async Task<IReadOnlyList<CommitCheck>> ReadAsync(string owner, string repo, string sha, CancellationToken ct)
        {
            Looks++;
            Assert.Equal(("acme", "orb", Tip), (owner, repo, sha));
            await using (var db = rig._db.CreateDbContext())
                RowSaid.Add(await db.Deployments.AsNoTracking().OrderByDescending(d => d.Id).Select(d => d.WaitingFor).FirstAsync(ct));
            if (Answers.Count > 0) _last = Answers.Dequeue();
            return _last;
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
    private readonly GitberthOptions _options = new() { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-checks-" + Guid.NewGuid().ToString("N")[..8]) };
    private readonly FakeDocker _docker = new();
    private readonly Host _host;
    private readonly DeployPipeline _pipeline;
    private DateTime _now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);

    public ChecksPipelineTests()
    {
        Directory.CreateDirectory(_options.LogsDir);
        Directory.CreateDirectory(_options.WorkDir);
        _host = new Host(this);
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var settings = new SettingsService(_db, protector);
        var cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        var http = new NoHttp();
        var home = TestEngines.Home(cli: cli);
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(home), home, NullLogger<DomainService>.Instance);
        var waiter = new ChecksWaiter(_host)
        {
            Now = () => _now,
            Delay = (pause, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                _now += pause;
                return Task.CompletedTask;
            },
        };
        _pipeline = new DeployPipeline(_db, new GitClient(_options, settings) { Runner = new FakeGit().RunAsync }, TestEngines.Of(cli: cli), new ProjectAnalyzer(),
            new AppLocks(), new LiveLogHub(), protector, _options, http, new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(),
            NullLogger<DeployPipeline>.Instance, checksWaiter: waiter);
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_options.DataDir, recursive: true); }
        catch (IOException) { }
    }

    private async Task<int> AddAppAsync(ChecksGate gate, int? parentId = null)
    {
        var app = new AppDefinition
        {
            Name = parentId is null ? "orb" : "orb · PR #3", Slug = parentId is null ? "orb" : "orb-pr-3", Owner = "acme", Repo = "orb", Branch = "main",
            CurrentImage = Image, CurrentCommit = Running, LastAttemptedCommit = Tip, ChecksGate = ChecksGate.ToJson(gate), ParentAppId = parentId,
        };
        app.Ports.Add(new PortMapping { ContainerPort = 8080, HostPort = parentId is null ? 3000 : 3001, IsWeb = true });
        return (await _db.AddAsync(app)).Id;
    }

    private async Task<(Deployment Deployment, AppDefinition App, string Log)> DeployAsync(int appId, DeployTrigger trigger, bool waitForChecks = false)
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = appId, Trigger = trigger };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await _pipeline.RunAsync(new DeployRequest(appId, id, Build: true, WaitForChecks: waitForChecks), CancellationToken.None);
        await using var after = _db.CreateDbContext();
        return (await after.Deployments.AsNoTracking().SingleAsync(d => d.Id == id), await after.Apps.AsNoTracking().SingleAsync(a => a.Id == appId),
            await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id)));
    }

    private static ChecksGate All => new() { Mode = ChecksMode.All };

    [Fact]
    public async Task A_new_commit_whose_check_fails_ends_failed_after_its_build_and_nothing_that_runs_changes()
    {
        var appId = await AddAppAsync(All);
        _host.Answers.Enqueue([new CommitCheck("build", CheckState.Pending, "in progress")]);
        _host.Answers.Enqueue([new CommitCheck("build", CheckState.Failed, "failure")]);

        var (dep, app, log) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Equal("CI didn't pass: build (failure)", dep.Error);
        Assert.Equal(1, _docker.Builds);
        Assert.Equal(2, _host.Looks);
        // Nothing was started, stopped or swapped: the running version stays.
        Assert.DoesNotContain(_docker.After, c => c.StartsWith("run ", StringComparison.Ordinal) || c.StartsWith("create ", StringComparison.Ordinal)
            || c.StartsWith("stop ", StringComparison.Ordinal) || c.StartsWith("rm ", StringComparison.Ordinal));
        Assert.Equal((Running, Image), (app.CurrentCommit, app.CurrentImage));
        Assert.Contains("Waiting for every check on 2222222 to pass before orb goes live (up to 60 minutes).", log);
        Assert.Contains("Waiting for checks: build (in progress)", log);
        Assert.Contains("Failed: CI didn't pass: build (failure)", log);
        // The row said where the checks were while it waited, and nothing once it ended.
        Assert.Equal([null, "Waiting for checks: build (in progress)"], _host.RowSaid);
        Assert.Null(dep.WaitingFor);
    }

    [Fact]
    public async Task A_new_commit_whose_checks_pass_goes_on_to_start()
    {
        var appId = await AddAppAsync(All);
        _host.Answers.Enqueue([new CommitCheck("build", CheckState.Passed, "success"), new CommitCheck("test", CheckState.Passed, "success")]);

        var (dep, _, log) = await DeployAsync(appId, DeployTrigger.Webhook);

        Assert.Equal(1, _host.Looks);
        Assert.Contains("Checks passed: build, test", log);
        // Past the wait: the test's docker stops it where the new container would start.
        Assert.NotEmpty(_docker.After);
        Assert.DoesNotContain("CI didn't", dep.Error ?? "");
        Assert.Null(dep.WaitingFor);
    }

    [Fact]
    public async Task Checks_that_dont_finish_in_time_end_it_failed()
    {
        var appId = await AddAppAsync(All with { Minutes = 5 });
        _host.Answers.Enqueue([new CommitCheck("e2e", CheckState.Pending, "queued")]);

        var (dep, _, _) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.Equal(DeployStatus.Failed, dep.Status);
        Assert.Equal("CI didn't finish in 5 minutes: e2e (queued)", dep.Error);
        Assert.Empty(_docker.After.Where(c => c.StartsWith("run ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_manual_deploy_goes_live_without_asking_unless_asked()
    {
        var appId = await AddAppAsync(All);
        _host.Answers.Enqueue([new CommitCheck("build", CheckState.Failed, "failure")]);

        var (manual, _, _) = await DeployAsync(appId, DeployTrigger.Manual);
        Assert.Equal(0, _host.Looks);
        Assert.DoesNotContain("CI didn't", manual.Error ?? "");
        _docker.Reset();

        var (asked, _, _) = await DeployAsync(appId, DeployTrigger.Manual, waitForChecks: true);
        Assert.Equal(1, _host.Looks);
        Assert.Equal("CI didn't pass: build (failure)", asked.Error);
    }

    [Fact]
    public async Task An_app_that_doesnt_wait_never_asks()
    {
        var appId = await AddAppAsync(ChecksGate.Off);

        await DeployAsync(appId, DeployTrigger.Poll);

        Assert.Equal(0, _host.Looks);
    }

    [Fact]
    public async Task A_preview_waits_only_when_its_app_says_previews_wait_too()
    {
        var parentId = await AddAppAsync(All);
        var previewId = await AddAppAsync(All, parentId);
        await using (var db = _db.CreateDbContext())
        {
            db.Previews.Add(new PreviewInfo { AppId = previewId, ParentAppId = parentId, Kind = PreviewKind.PullRequest, PullRequest = 3, Branch = "feature",
                Ref = "refs/pull/3/head", HeadSha = Tip });
            await db.SaveChangesAsync();
        }
        _host.Answers.Enqueue([new CommitCheck("build", CheckState.Failed, "failure")]);

        await DeployAsync(previewId, DeployTrigger.Poll);
        Assert.Equal(0, _host.Looks);
        _docker.Reset();

        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == parentId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ChecksGate, ChecksGate.ToJson(All with { Previews = true })));
        var (dep, _, _) = await DeployAsync(previewId, DeployTrigger.Poll);

        Assert.Equal(1, _host.Looks);
        Assert.Equal("CI didn't pass: build (failure)", dep.Error);
    }
}
