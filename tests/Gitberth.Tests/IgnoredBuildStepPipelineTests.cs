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
/// vercel.json's build switches through the deploy pipeline: the ignored build step (vercel.json's ignoreCommand, else the
/// app's setting) asked before an automatic deploy of a new commit, never before one a person or Gitberth started, with
/// the commit's history and Vercel's variables (a fork's preview without the app's secrets); and git.deploymentEnabled,
/// which skips an automatic deploy of a branch it turns off. The step's container is played (IgnoredBuildStep.Runner).
/// </summary>
public sealed class IgnoredBuildStepPipelineTests : IDisposable
{
    private const string Running = "1111111111111111111111111111111111111111";
    private const string Tip = "2222222222222222222222222222222222222222";
    private const string Image = "gitberth/orb:1111111";
    private const string CloneUrl = "https://github.com/acme/orb.git";

    private static ProcessResult Ok(string output) => new(0, output, "");

    /// <summary>git as a deploy uses it: a checkout with a Dockerfile and the files given, the tip's commit, fetches by SHA.</summary>
    private sealed class FakeGit
    {
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
        public List<string> Commands { get; } = [];

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions options, CancellationToken ct)
        {
            lock (Commands) Commands.Add(string.Join(' ', args));
            return Task.FromResult(args[0] switch
            {
                "clone" or "init" => Checkout(args[^1]),
                "log" => Ok($"{Tip}\u001fAda\u001f2026-11-12T10:00:00+00:00\u001fChange the docs\u001fChange the docs\n"),
                _ => Ok(""),
            });
        }

        public bool Ran(string command)
        {
            lock (Commands) return Commands.Contains(command);
        }

        private ProcessResult Checkout(string dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "Dockerfile"), "FROM alpine:3.22\nEXPOSE 8080\nCMD [\"true\"]\n");
            foreach (var (name, text) in Files) File.WriteAllText(Path.Combine(dir, name), text);
            return Ok("");
        }
    }

    /// <summary>The docker CLI: images by name, and every build, which fails (nothing here builds).</summary>
    private sealed class FakeDocker
    {
        public List<List<string>> Builds { get; } = [];

        public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
        {
            lock (Builds)
            {
                return Task.FromResult(args switch
                {
                    ["image", "inspect", .., var image] => image == Image ? Ok("sha256:1\n") : new ProcessResult(1, "", $"Error: No such image: {image}"),
                    ["build", ..] => Build(args),
                    _ => Ok(""),
                });
            }
        }

        private ProcessResult Build(IReadOnlyList<string> args)
        {
            Builds.Add([.. args]);
            return new ProcessResult(1, "", "the test's docker builds nothing");
        }
    }

    private sealed class Reports : IDeployReporter
    {
        public List<DeployReport> Finished { get; } = [];
        public Task StartedAsync(DeployReport report, CancellationToken ct) => Task.CompletedTask;

        public Task FinishedAsync(DeployReport report, CancellationToken ct)
        {
            lock (Finished) Finished.Add(report);
            return Task.CompletedTask;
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
    private readonly GitberthOptions _options = new() { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-ignore-" + Guid.NewGuid().ToString("N")[..8]) };
    private readonly FakeGit _git = new();
    private readonly FakeDocker _docker = new();
    private readonly Reports _reports = new();
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly DeployPipeline _pipeline;
    /// <summary>Each run the step was asked for.</summary>
    private readonly List<IgnoreRun> _runs = [];
    /// <summary>What the next run answers, and what it prints.</summary>
    private IgnoreResult _answer = new(true, 0);
    private string[] _prints = ["No changes in this folder."];

    public IgnoredBuildStepPipelineTests()
    {
        Directory.CreateDirectory(_options.LogsDir);
        Directory.CreateDirectory(_options.WorkDir);
        var settings = new SettingsService(_db, _protector);
        var cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        var http = new NoHttp();
        var home = TestEngines.Home(cli: cli);
        var domains = new DomainService(_db, settings, new CloudflareApi(http), new TunnelLocator(home), home, NullLogger<DomainService>.Instance);
        var step = new IgnoredBuildStep(home, NullLogger<IgnoredBuildStep>.Instance)
        {
            Runner = (run, onLine, _) =>
            {
                lock (_runs) _runs.Add(run);
                foreach (var line in _prints) onLine(line);
                return Task.FromResult(_answer);
            },
        };
        _pipeline = new DeployPipeline(_db, new GitClient(_options, settings) { Runner = _git.RunAsync }, TestEngines.Of(cli: cli), new ProjectAnalyzer(), new AppLocks(),
            new LiveLogHub(), _protector, _options, http, new RepoVariables(new GitHubApi(http), settings), domains, new WatchState(), new Lifetime(),
            NullLogger<DeployPipeline>.Instance, reporter: _reports, ignoreStep: step);
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_options.DataDir, recursive: true); }
        catch (IOException) { }
    }

    private async Task<int> AddAppAsync(string? ignoreCommand = null, string? image = Image, string branch = "main", Action<AppDefinition>? also = null)
    {
        var app = new AppDefinition
        {
            Name = "orb", Slug = "orb", Owner = "acme", Repo = "orb", Branch = branch, CurrentImage = image, CurrentCommit = image is null ? null : Running,
            LastAttemptedCommit = image is null ? null : Running,
            BuildSettings = Apps.BuildSettings.ToJson(new Apps.BuildSettings { IgnoreCommand = ignoreCommand }),
        };
        app.Ports.Add(new PortMapping { ContainerPort = 8080, HostPort = 3000, IsWeb = true });
        app.EnvVars.Add(new EnvVar { Key = "GREETING", ProtectedValue = _protector.Protect("hello"), Scope = EnvScope.All });
        app.EnvVars.Add(new EnvVar { Key = "API_TOKEN", ProtectedValue = _protector.Protect("tok-secret-123"), IsSecret = true, Scope = EnvScope.All });
        also?.Invoke(app);
        return (await _db.AddAsync(app)).Id;
    }

    private async Task<(Deployment Deployment, AppDefinition App, string Log)> DeployAsync(int appId, DeployTrigger trigger)
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = appId, Trigger = trigger };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await _pipeline.RunAsync(new DeployRequest(appId, id, Build: true), CancellationToken.None);
        await using var after = _db.CreateDbContext();
        return (await after.Deployments.AsNoTracking().SingleAsync(d => d.Id == id), await after.Apps.AsNoTracking().SingleAsync(a => a.Id == appId),
            await File.ReadAllTextAsync(DeployPaths.LogFile(_options, id)));
    }

    private static string? Value(IgnoreRun run, string key) => run.Env.LastOrDefault(e => e.Key == key)?.Value;

    [Fact]
    public async Task A_commit_the_step_skips_ends_skipped_with_its_reason_and_the_running_version_stays()
    {
        var appId = await AddAppAsync("git diff --quiet HEAD^ HEAD -- .");

        var (dep, app, log) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.Equal(DeployStatus.Skipped, dep.Status);
        Assert.Equal("The ignored build step said to skip it (exit 0)", dep.SkipReason);
        Assert.Equal((Running, Image, Tip), (app.CurrentCommit, app.CurrentImage, app.LastAttemptedCommit));
        Assert.Empty(_docker.Builds);
        var run = Assert.Single(_runs);
        Assert.Equal(("git diff --quiet HEAD^ HEAD -- .", ""), (run.Command, run.AppDir));
        // Its history: the commit's last 10 commits, and the commit that runs.
        Assert.True(_git.Ran($"fetch --depth 10 --no-tags {CloneUrl} {Tip}"));
        Assert.True(_git.Ran($"fetch --depth 1 --no-tags {CloneUrl} {Running}"));
        Assert.Contains("Running the ignored build step: git diff --quiet HEAD^ HEAD -- .", log);
        Assert.Contains("No changes in this folder.", log);
        Assert.Contains("Skipped: the ignored build step said to skip it (exit 0).", log);
        Assert.Equal((DeployStatus.Skipped, SkipKind.Ignored), (Assert.Single(_reports.Finished).Status, _reports.Finished[0].Skip));
    }

    [Fact]
    public async Task It_gets_vercels_variables_and_the_apps_own_with_secrets_masked_in_the_log()
    {
        var appId = await AddAppAsync("bash ignore.sh");
        _prints = ["token is tok-secret-123"];

        var (_, _, log) = await DeployAsync(appId, DeployTrigger.Webhook);

        var run = Assert.Single(_runs);
        Assert.Equal("1", Value(run, "VERCEL"));
        Assert.Equal("1", Value(run, "CI"));
        Assert.Equal("production", Value(run, "VERCEL_ENV"));
        Assert.Equal("main", Value(run, "VERCEL_GIT_COMMIT_REF"));
        Assert.Equal(Tip, Value(run, "VERCEL_GIT_COMMIT_SHA"));
        Assert.Equal(Running, Value(run, "VERCEL_GIT_PREVIOUS_SHA"));
        Assert.Equal(("acme", "orb", "github"), (Value(run, "VERCEL_GIT_REPO_OWNER"), Value(run, "VERCEL_GIT_REPO_SLUG"), Value(run, "VERCEL_GIT_PROVIDER")));
        Assert.Equal(("hello", "tok-secret-123"), (Value(run, "GREETING"), Value(run, "API_TOKEN")));
        // No framework copies or Auth.js address: Vercel's own names only.
        Assert.DoesNotContain(run.Env, e => e.Key.StartsWith("NEXT_PUBLIC_", StringComparison.Ordinal) || e.Key == "AUTH_URL");
        Assert.DoesNotContain("tok-secret-123", log);
    }

    [Fact]
    public async Task The_steps_command_line_in_the_log_hides_a_secret_it_carries()
    {
        // The security review of phase A (2026-12-20): the deploy log, which a Read token reads, had the command as it is.
        var appId = await AddAppAsync("curl -fsS -H \"Authorization: Bearer ghp_0123456789abcdefABCDEF0123456789abcd\" https://ci.example.com/skip --token=tk-abcdef123456");

        var (_, _, log) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.Single(_runs);
        Assert.DoesNotContain("ghp_0123456789abcdefABCDEF0123456789abcd", log);
        Assert.DoesNotContain("tk-abcdef123456", log);
        Assert.Contains($"Running the ignored build step: curl -fsS -H \"Authorization: Bearer {Security.Masking.Mask}\" https://ci.example.com/skip --token={Security.Masking.Mask}", log);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(128)]
    public async Task Any_other_exit_builds_the_commit(int exit)
    {
        var appId = await AddAppAsync("git diff --quiet HEAD^ HEAD -- .");
        _answer = new IgnoreResult(false, exit);

        var (dep, _, log) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.NotEqual(DeployStatus.Skipped, dep.Status);
        Assert.Single(_docker.Builds);
        Assert.Contains($"The ignored build step said to build it (exit {exit}).", log);
    }

    [Fact]
    public async Task A_step_that_runs_too_long_or_cant_run_builds_and_the_log_says_why()
    {
        var appId = await AddAppAsync("sleep 600");
        _answer = new IgnoreResult(false, null, "it ran longer than 60 seconds, so it was stopped");

        var (dep, _, log) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.NotEqual(DeployStatus.Skipped, dep.Status);
        Assert.Single(_docker.Builds);
        Assert.Contains("The ignored build step didn't decide: it ran longer than 60 seconds, so it was stopped. Building it.", log);
    }

    [Fact]
    public async Task Vercel_jsons_ignore_command_wins_over_the_setting_and_production_keeps_it()
    {
        var appId = await AddAppAsync("exit 1");
        _git.Files["vercel.json"] = """{ "ignoreCommand": "npx turbo-ignore", "git": { "deploymentEnabled": { "staging": false } } }""";

        var (dep, app, log) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.Equal(DeployStatus.Skipped, dep.Status);
        Assert.Equal("npx turbo-ignore", Assert.Single(_runs).Command);
        Assert.Contains("Running the ignored build step from vercel.json: npx turbo-ignore", log);
        var kept = VercelGit.FromJson(app.VercelSwitches);
        Assert.Equal("npx turbo-ignore", kept.IgnoreCommand);
        Assert.False(kept.Deploys("staging"));
        Assert.True(kept.Deploys("main"));
    }

    [Theory]
    [InlineData(DeployTrigger.Manual)]
    [InlineData(DeployTrigger.Created)]
    [InlineData(DeployTrigger.Retry)]
    [InlineData(DeployTrigger.Promote)]
    [InlineData(DeployTrigger.Start)]
    [InlineData(DeployTrigger.Hook)]
    public async Task A_deploy_a_person_or_gitberth_started_never_asks_it_but_keeps_what_vercel_json_says(DeployTrigger trigger)
    {
        var appId = await AddAppAsync("exit 0");
        _git.Files["vercel.json"] = """{ "git": { "deploymentEnabled": false } }""";

        var (dep, app, _) = await DeployAsync(appId, trigger);

        Assert.NotEqual(DeployStatus.Skipped, dep.Status);
        Assert.Empty(_runs);
        Assert.Single(_docker.Builds);
        Assert.Equal(false, VercelGit.FromJson(app.VercelSwitches).AllDeploy);
    }

    [Fact]
    public async Task With_nothing_running_the_commit_is_built_without_asking_it()
    {
        var appId = await AddAppAsync("exit 0", image: null);

        var (dep, _, log) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.NotEqual(DeployStatus.Skipped, dep.Status);
        Assert.Empty(_runs);
        Assert.Contains("The ignored build step isn't run: nothing runs yet, so it's built.", log);
    }

    [Fact]
    public async Task A_branch_vercel_json_turns_off_doesnt_deploy_by_itself_and_the_step_isnt_asked()
    {
        var appId = await AddAppAsync("exit 1", branch: "internal-tools");
        _git.Files["vercel.json"] = """{ "git": { "deploymentEnabled": { "internal-*": false } } }""";

        var (dep, app, log) = await DeployAsync(appId, DeployTrigger.Webhook);

        Assert.Equal(DeployStatus.Skipped, dep.Status);
        Assert.Equal("vercel.json turns off automatic deploys of internal-tools (\"internal-*\": false in git.deploymentEnabled)", dep.SkipReason);
        Assert.Empty(_runs);
        Assert.Empty(_docker.Builds);
        Assert.Equal(SkipKind.TurnedOff, Assert.Single(_reports.Finished).Skip);
        Assert.Contains("Skipped: vercel.json turns off automatic deploys of internal-tools", log);
        Assert.False(VercelGit.FromJson(app.VercelSwitches).Deploys("internal-tools"));
    }

    [Fact]
    public async Task The_older_github_enabled_false_turns_off_automatic_deploys_too()
    {
        var appId = await AddAppAsync();
        _git.Files["vercel.json"] = """{ "github": { "enabled": false } }""";

        var (dep, _, _) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.Equal(DeployStatus.Skipped, dep.Status);
        Assert.Equal("vercel.json turns off automatic deploys of main (\"deploymentEnabled\": false in git.deploymentEnabled)", dep.SkipReason);
    }

    [Fact]
    public async Task A_branch_no_rule_matches_deploys_as_usual()
    {
        var appId = await AddAppAsync();
        _git.Files["vercel.json"] = """{ "git": { "deploymentEnabled": { "dev": false, "internal-*": false } } }""";

        var (dep, _, _) = await DeployAsync(appId, DeployTrigger.Poll);

        Assert.NotEqual(DeployStatus.Skipped, dep.Status);
        Assert.Single(_docker.Builds);
    }

    [Fact]
    public async Task A_forks_preview_asks_it_without_the_apps_secrets()
    {
        // Forks' previews on, without the app's secrets (the default).
        var parentId = await AddAppAsync("bash ignore.sh", also: a => (a.PreviewMode, a.PreviewForks) = (PreviewMode.PullRequests, true));
        int previewId;
        await using (var db = _db.CreateDbContext())
        {
            var preview = new AppDefinition
            {
                Name = "orb (PR #12)", Slug = "orb-pr-12", Owner = "acme", Repo = "orb", Branch = "fix-typo", ParentAppId = parentId, CurrentImage = Image,
                CurrentCommit = Running, LastAttemptedCommit = Running,
            };
            preview.Ports.Add(new PortMapping { ContainerPort = 8080, HostPort = 3001, IsWeb = true });
            db.Apps.Add(preview);
            await db.SaveChangesAsync();
            previewId = preview.Id;
            db.Previews.Add(new PreviewInfo
            {
                AppId = previewId, ParentAppId = parentId, Kind = PreviewKind.PullRequest, Branch = "fix-typo", PullRequest = 12, Ref = "refs/pull/12/head",
                HeadSha = Tip, FromFork = true,
            });
            await db.SaveChangesAsync();
        }

        var (dep, _, _) = await DeployAsync(previewId, DeployTrigger.Poll);

        Assert.Equal(DeployStatus.Skipped, dep.Status);
        var run = Assert.Single(_runs);
        Assert.Equal("preview", Value(run, "VERCEL_ENV"));
        Assert.Equal("fix-typo", Value(run, "VERCEL_GIT_COMMIT_REF"));
        Assert.Equal("12", Value(run, "VERCEL_GIT_PULL_REQUEST_ID"));
        Assert.Equal("hello", Value(run, "GREETING"));
        Assert.Null(Value(run, "API_TOKEN"));
    }
}
