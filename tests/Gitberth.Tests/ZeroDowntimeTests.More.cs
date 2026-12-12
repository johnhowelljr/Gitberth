using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Git;
using Gitberth.Services;
using Gitberth.SharedVariables;
using Gitberth.Workbench;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// More of a deploy's swap when what's around it gives way: Gitberth stopping in the middle, an image from before its
/// traits were kept, a shared variable a database takes the place of and a build-time one only a build makes live, a
/// preview whose own database or new volumes can't be checked, a promote that fails and can't be forgotten, the app
/// deleted while its deploy reads the repo's variables, Docker unable to make its network or say which ports are free, a
/// route to the last spare port appearing between two checks, a temporary container that can't start or stops right after
/// its checks, an open page that throws as the down page comes and goes, the app's domains unreadable after the swap, a
/// health URL that never answers well, and config files that can't be written.
/// </summary>
public sealed partial class ZeroDowntimeTests
{
    /// <summary>Gitberth stopping: an update or a restart under way.</summary>
    private sealed class Stopping : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public Stopping() => _stopping.Cancel();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    /// <summary>An HTTP server the test answers for, request by request (the first is 1).</summary>
    private sealed class Answers(Func<HttpRequestMessage, int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(answer(request, Interlocked.Increment(ref _calls)));
    }

    // git as these tests have it: no server answers, so nothing here ever reaches GitHub (the default branch is unknown).
    private GitClient Git() => new(_options, _settings)
    {
        Runner = (_, _, _) => Task.FromResult(new ProcessResult(128, "", "fatal: unable to access the repository: the test's git reaches no server")),
    };

    /// <summary>The rig's pipeline (the host-port map included), with what a test gives it.</summary>
    private DeployPipeline Pipeline(IHostApplicationLifetime? lifetime = null, IHttpClientFactory? http = null, DatabaseService? databases = null,
        SharedStore? shared = null, RepoVariables? repoVariables = null, ConfigFiles? configFiles = null, ILogger<DeployPipeline>? logger = null)
    {
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var factory = http ?? new Factory(_cloudflare);
        return new DeployPipeline(_db, Git(), TestEngines.Of(cli: docker), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector, _options, factory,
            repoVariables ?? new RepoVariables(new GitHubApi(factory), _settings), _domains, new WatchState(), lifetime ?? new Lifetime(),
            logger ?? NullLogger<DeployPipeline>.Instance, _hostPorts, databases: databases, configFiles: configFiles, sharedVariables: shared)
        {
            StableFor = TimeSpan.FromMilliseconds(40),
            StatePoll = TimeSpan.FromMilliseconds(5),
            TunnelWait = Eventually.Limit,
            ListenWait = TimeSpan.Zero,
        };
    }

    /// <summary>WithDownPage's pipeline and down states, with git that reaches no server.</summary>
    private (DeployPipeline Pipeline, DownStates States) DownPagePipeline()
    {
        var states = new DownStates();
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var http = new Factory(_cloudflare);
        var domains = new DomainService(_db, _settings, new CloudflareApi(http), new TunnelLocator(TestEngines.Home(cli: docker)), TestEngines.Home(cli: docker), NullLogger<DomainService>.Instance, down: states)
        {
            TunnelPoll = TimeSpan.FromMilliseconds(5),
        };
        var pipeline = new DeployPipeline(_db, Git(), TestEngines.Of(cli: docker), new ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector, _options, http,
            new RepoVariables(new GitHubApi(http), _settings), domains, new WatchState(), new Lifetime(), NullLogger<DeployPipeline>.Instance, downStates: states)
        {
            StableFor = TimeSpan.FromMilliseconds(40),
            StatePoll = TimeSpan.FromMilliseconds(5),
            TunnelWait = Eventually.Limit,
            ListenWait = TimeSpan.Zero,
        };
        return (pipeline, states);
    }

    /// <summary>A deploy of <paramref name="image"/> without a build, as a settings change queues it.</summary>
    private async Task<(Deployment Deployment, string Log)> RunWithAsync(DeployPipeline pipeline, string image = "gitberth/web:2",
        DeployTrigger trigger = DeployTrigger.ConfigChange, int? appId = null, CancellationToken ct = default)
    {
        var app = appId ?? _appId;
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = app, Trigger = trigger, ImageTag = image, CommitSha = NewCommit };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await pipeline.RunAsync(new DeployRequest(app, id, Build: false, Image: image), ct);
        await using var after = _db.CreateDbContext();
        // A deploy refused before it starts (a preview that can't be) has no log.
        var log = DeployPaths.LogFile(_options, id);
        return (await after.Deployments.AsNoTracking().SingleAsync(d => d.Id == id), File.Exists(log) ? await File.ReadAllTextAsync(log) : "");
    }

    private async Task<AppDefinition> AppAsync()
    {
        await using var db = _db.CreateDbContext();
        return await db.Apps.AsNoTracking().SingleAsync(a => a.Id == _appId);
    }

    private static ProcessResult Refused(string error) => new(1, "", error);

    [Fact]
    public async Task A_rollback_to_an_image_from_before_gitberth_kept_what_builds_find_gets_what_the_current_one_was_built_for()
    {
        // The current image says what its build found out (traits); the one rolled back to, built by an older Gitberth, doesn't.
        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _appId).ExecuteUpdateAsync(s => s.SetProperty(a => a.CurrentImage, "gitberth/web:2"));

        var (dep, log) = await RunWithAsync(Pipeline(), image: "gitberth/web:1", trigger: DeployTrigger.Rollback);

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains("gitberth/web:1 was built before Gitberth kept what a build finds out about the app, so it gets the variables gitberth/web:2 was built for.", log);
        // web:2's prefix: the old image's front end gets its address under the name it reads.
        Assert.Contains("NEXT_PUBLIC_VERCEL_URL=app.example.com", _docker.Find("gb-web")!.Env);
    }

    [Fact]
    public async Task A_deploy_that_fails_or_is_cancelled_while_gitberth_stops_is_said_to_be_cut_short_by_the_restart()
    {
        var pipeline = Pipeline(lifetime: new Stopping());
        // The new version fails its checks while Gitberth is stopping: not its fault, so it's counted as cut short.
        _docker.Crashes = c => c.Name == "gb-web_next";

        var (failed, log) = await RunWithAsync(pipeline);

        const string restarted = "Gitberth restarted during this deploy, so it didn't finish. Run it again.";
        Assert.Equal((DeployStatus.Failed, restarted), (failed.Status, failed.Error));
        Assert.Contains("==> " + restarted, log);
        Assert.Equal("gitberth/web:1", _docker.Find("gb-web")!.Image);

        // Stopping cancels a deploy that's under way: the same, rather than a cancel by someone.
        _docker.Crashes = _ => false;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var (cut, cutLog) = await RunWithAsync(pipeline, ct: cancelled.Token);

        Assert.Equal((DeployStatus.Failed, restarted), (cut.Status, cut.Error));
        Assert.DoesNotContain("Cancelled. The running container wasn't touched.", cutLog);
        Assert.Equal("gitberth/web:1", _docker.Find("gb-web")!.Image);
    }

    [Fact]
    public async Task A_shared_variable_its_database_takes_the_place_of_is_said_and_a_build_time_one_leaves_a_build_to_do()
    {
        const string password = "Pw3xampleDatabasePasswordAbCdEfGh";
        await using (var db = _db.CreateDbContext())
        {
            db.SharedVariables.AddRange(
                new SharedVariable { Key = "DATABASE_URL", ProtectedValue = _protector.Protect("postgres://shared:sharedpass@elsewhere:5432/shared"), EveryApp = true },
                new SharedVariable { Key = "BUILD_FLAG", ProtectedValue = _protector.Protect("on"), BuildTime = true, EveryApp = true });
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                AppId = _appId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "web", Role = "web", ProtectedPassword = _protector.Protect(password),
                Variable = "DATABASE_URL",
            });
            await db.SaveChangesAsync();
        }
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var databases = new DatabaseService(_db, TestEngines.Home(cli: docker), _protector, new DatabaseServers(TestEngines.Home(cli: docker), _settings, _options, NullLogger<DatabaseServers>.Instance), _options,
            NullLogger<DatabaseService>.Instance);

        var (dep, log) = await RunWithAsync(Pipeline(databases: databases, shared: new SharedStore(_db, _protector)));

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains("Set by Gitberth from its databases: DATABASE_URL (the Postgres database web on postgres)", log);
        Assert.Contains("In place of the shared variable: DATABASE_URL.", log);
        Assert.Contains($"DATABASE_URL=postgres://web:{password}@postgres:5432/web", _docker.Find("gb-web")!.Env);
        Assert.Contains("BUILD_FLAG=on", _docker.Find("gb-web")!.Env);
        // BUILD_FLAG is build-time too, and a deploy without a build doesn't build it in: the app still needs a build.
        Assert.True((await AppAsync()).RebuildPending);
    }

    [Fact]
    public async Task A_preview_whose_new_volumes_docker_cant_list_or_whose_own_database_cant_be_made_isnt_deployed()
    {
        int previewId;
        await using (var db = _db.CreateDbContext())
        {
            var preview = new AppDefinition { Name = "Web · PR #7", Slug = "web-pr-7", Owner = "acme", Repo = "web", Branch = "feature", ParentAppId = _appId };
            db.Apps.Add(preview);
            await db.SaveChangesAsync();
            previewId = preview.Id;
            db.Previews.Add(new PreviewInfo { AppId = previewId, ParentAppId = _appId, Kind = PreviewKind.PullRequest, PullRequest = 7, Branch = "feature", Ref = "refs/pull/7/head" });
            // Production keeps its data in a volume: the preview gets one of its own, which Docker must not have already.
            db.Volumes.Add(new VolumeMount { AppId = _appId, Source = "data", Target = "/data" });
            await db.SaveChangesAsync();
        }
        _docker.Before = a => a is ["volume", "ls", ..] ? Refused("Cannot connect to the Docker daemon at unix:///var/run/docker.sock.") : null;

        var (unlisted, _) = await RunWithAsync(Pipeline(), appId: previewId);

        Assert.Equal((DeployStatus.Failed, "Docker didn't say which volumes it has, so the preview's new volumes can't be checked, and it isn't started. Deploy it again in a moment."),
            (unlisted.Status, unlisted.Error));
        Assert.Null(_docker.Find("gb-web-pr-7"));

        // Docker answers again, and production has a database: the preview's own can't be made on a server that isn't there.
        _docker.Before = null;
        await using (var db = _db.CreateDbContext())
        {
            await db.Volumes.Where(v => v.AppId == _appId).ExecuteDeleteAsync();
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                AppId = _appId, Kind = DatabaseKind.Postgres, Server = "postgres", Name = "web", Role = "web", ProtectedPassword = _protector.Protect("Pw3xampleDatabasePassword"),
                Variable = "DATABASE_URL",
            });
            await db.SaveChangesAsync();
        }
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var databases = new DatabaseService(_db, TestEngines.Home(cli: docker), _protector, new DatabaseServers(TestEngines.Home(cli: docker), _settings, _options, NullLogger<DatabaseServers>.Instance), _options,
            NullLogger<DatabaseService>.Instance);

        var (noDatabase, log) = await RunWithAsync(Pipeline(databases: databases), appId: previewId);

        Assert.Equal((DeployStatus.Failed, "The preview's own database couldn't be made: Gitberth can't use postgres."), (noDatabase.Status, noDatabase.Error));
        Assert.Contains("==> Failed: The preview's own database couldn't be made", log);
        Assert.Null(_docker.Find("gb-web-pr-7"));
    }

    [Fact]
    public async Task A_failed_promote_whose_end_cant_be_saved_leaves_production_on_its_commit_for_the_watcher_to_sort_out()
    {
        const string promoted = "4444444444444444444444444444444444444444";
        await using (var db = _db.CreateDbContext())
        {
            await db.Apps.Where(a => a.Id == _appId).ExecuteUpdateAsync(s => s.SetProperty(a => a.PromotedOverCommit, promoted));
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER refuse_following BEFORE UPDATE OF PromotedOverCommit ON Apps BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;");
        }
        var logger = new LogLines<DeployPipeline>();

        // The promoted preview's image went: the promote fails.
        var (dep, _) = await RunWithAsync(Pipeline(logger: logger), image: "gitberth/web:9", trigger: DeployTrigger.Promote);

        Assert.Equal((DeployStatus.Failed, "Image gitberth/web:9 no longer exists. Deploy to rebuild it."), (dep.Status, dep.Error));
        // Letting production follow its branch again couldn't be saved: said in Gitberth's log, and left to the watcher's next look.
        Assert.True(logger.Has($"Warning: Couldn't let app {_appId} follow its branch again after deploy {dep.Id}"), string.Join("\n", logger.All));
        Assert.Equal(promoted, (await AppAsync()).PromotedOverCommit);
    }

    [Fact]
    public async Task An_app_deleted_while_its_deploy_reads_the_repos_variables_takes_their_kept_copy_with_it()
    {
        await _settings.SetSecretAsync(SettingKeys.GitHubToken, "github_pat_for_the_test");
        // GitHub answers with the repo's variables, and meanwhile the app is deleted.
        var github = new Answers((request, _) =>
        {
            using (var db = _db.CreateDbContext())
                db.Apps.Where(a => a.Id == _appId).ExecuteDelete();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"total_count":1,"variables":[{"name":"FROM_GITHUB","value":"yes"}]}""", Encoding.UTF8, "application/json"),
            };
        });
        var pipeline = Pipeline(repoVariables: new RepoVariables(new GitHubApi(new Factory(github)), _settings));
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = _appId, Trigger = DeployTrigger.ConfigChange, ImageTag = "gitberth/web:2" };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }

        await pipeline.RunAsync(new DeployRequest(_appId, id, Build: false, Image: "gitberth/web:2"), CancellationToken.None);

        Assert.Equal(1, github.Calls);
        // The copy this deploy kept of them went with the app: no app uses the repo any more.
        Assert.Null(await _settings.GetSecretAsync(RepoVariables.SavedKey("acme", "web")));
        await using (var db = _db.CreateDbContext())
            Assert.False(await db.Apps.AnyAsync(a => a.Id == _appId));
        // Nothing of the app was started.
        Assert.Equal("gitberth/web:1", _docker.Find("gb-web")!.Image);
    }

    [Fact]
    public async Task Docker_unable_to_make_gitberths_network_fails_the_swap_with_its_words()
    {
        _docker.Before = a => a switch
        {
            ["network", "inspect", "--format", "{{.Name}}", "gitberth"] => Refused("Error response from daemon: network gitberth not found"),
            ["network", "create", ..] => Refused("Error response from daemon: permission denied"),
            _ => null,
        };

        var (dep, log) = await RunWithAsync(Pipeline());

        Assert.Equal((DeployStatus.Failed, "Couldn't create the Docker network: Error response from daemon: permission denied"), (dep.Status, dep.Error));
        Assert.Contains("==> Failed: Couldn't create the Docker network", log);
        Assert.Empty(Timeline());
    }

    [Fact]
    public async Task An_open_page_that_throws_as_the_down_page_comes_or_goes_never_fails_the_deploy()
    {
        await WithVolumeAsync();
        static void Gone() => throw new InvalidOperationException("A page that follows the app went away.");

        // As the domains go to the down page.
        var (sending, states) = DownPagePipeline();
        states.Changed += Gone;
        var (sent, sentLog) = await RunWithAsync(sending);

        Assert.True(sent.Status == DeployStatus.Succeeded, sent.Error);
        Assert.Contains("warning: the app's domains couldn't be sent to the down page: A page that follows the app went away.", sentLog);
        Assert.Equal("gitberth/web:2", _docker.Find("gb-web")!.Image);

        // As they come back: only once the swap is over. (The same image again: the deploy before pruned web:1.)
        var (back, backStates) = DownPagePipeline();
        backStates.Changed += () =>
        {
            if (!backStates.IsUpdating(_appId)) Gone();
        };
        var (returned, returnedLog) = await RunWithAsync(back);

        Assert.True(returned.Status == DeployStatus.Succeeded, returned.Error);
        Assert.Contains($"Sending {Hostname} to the down page while the container is replaced", returnedLog);
        Assert.Contains("warning: the app's domains couldn't be sent back from the down page yet: A page that follows the app went away.", returnedLog);
        Assert.Equal(("gitberth/web:2", true), (_docker.Find("gb-web")!.Image, _docker.Find("gb-web")!.Running));
    }

    [Fact]
    public async Task Docker_not_saying_which_host_ports_are_free_swaps_the_usual_way()
    {
        _engine.Before = path => path.EndsWith("/containers/json", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"message":"the engine is busy"}""", Encoding.UTF8, "application/json") }
            : null;

        var (dep, log) = await RunWithAsync(Pipeline());

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains("The swap takes a few seconds of downtime: no host port is free for the new version to start on first.", log);
        Assert.DoesNotContain(Timeline(), t => t.StartsWith("run gb-web_next", StringComparison.Ordinal));
        Assert.Equal("gitberth/web:2", _docker.Find("gb-web")!.Image);
    }

    [Fact]
    public async Task The_last_spare_port_routed_elsewhere_between_the_check_and_the_start_swaps_the_usual_way()
    {
        // One spare port: 65535.
        await _settings.SetAsync(SettingKeys.PortRangeStart, "65535");
        // Once the check has read the tunnel (its own read, then the host-port map's), a rule to that port comes: another
        // name the owner routes there in Cloudflare's dashboard.
        _cloudflare.AfterGet = n =>
        {
            if (n != 2) return;
            lock (_docker) _cloudflare.Ingress.Insert(0, new JsonObject { ["hostname"] = "other.example.com", ["service"] = "http://localhost:65535" });
        };

        var (dep, log) = await RunWithAsync(Pipeline());

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        // The check found the port free (nothing said before the swap), the start didn't.
        Assert.Contains("The swap takes a few seconds of downtime: no host port is free for the new version to start on first.", log);
        Assert.DoesNotContain("Starting the new version next to the current one", log);
        Assert.DoesNotContain(Timeline(), t => t.StartsWith("run gb-web_next", StringComparison.Ordinal));
        Assert.Equal("gitberth/web:2", _docker.Find("gb-web")!.Image);
    }

    [Fact]
    public async Task A_temporary_container_docker_wont_start_on_its_spare_port_leaves_the_usual_swap()
    {
        _docker.Before = a => a is ["run", ..] && a.Contains("gb-web_next") ? Refused("Bind for 127.0.0.1:8100 failed: port is already allocated") : null;

        var (dep, log) = await RunWithAsync(Pipeline());

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains("It couldn't start there (Bind for 127.0.0.1:8100 failed: port is already allocated), so the usual swap is used.", log);
        Assert.Equal(["stop gb-web", "rename gb-web gb-web_prev", "run gb-web 3001", "rm gb-web_prev"], Timeline().Where(t => !t.StartsWith("PUT", StringComparison.Ordinal)
            && !t.StartsWith("cloudflared", StringComparison.Ordinal)));
        Assert.Equal("gitberth/web:2", _docker.Find("gb-web")!.Image);
    }

    [Fact]
    public async Task A_temporary_container_that_stops_right_after_its_checks_sends_visitors_back_and_isnt_shipped()
    {
        // It passed its checks and visitors were sent to it; it stops while Gitberth waits for cloudflared to take the route.
        _docker.Before = a =>
        {
            if (a is ["logs", "--since", ..] && TunnelService(Hostname) == "http://127.0.0.1:8100" && _docker.Find("gb-web_next") is { } next) next.Running = false;
            return null;
        };

        var (dep, log) = await RunWithAsync(Pipeline());

        Assert.Equal((DeployStatus.RolledBack, "The new version stopped right after its checks (exit code 1)."), (dep.Status, dep.Error));
        Assert.Contains("the current one kept running throughout", log);
        Assert.Contains("rm gb-web_next", Timeline());
        var web = _docker.Find("gb-web")!;
        Assert.Equal(("gitberth/web:1", true), (web.Image, web.Running));
        Assert.Equal("http://localhost:3001", TunnelService(Hostname));
    }

    [Fact]
    public async Task Gitberths_own_network_among_the_apps_networks_is_kept_as_it_is()
    {
        await using (var db = _db.CreateDbContext())
        {
            db.AppNetworks.Add(new AppNetwork { AppId = _appId, Network = "gitberth" });
            await db.SaveChangesAsync();
        }

        var (dep, log) = await RunWithAsync(Pipeline());

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.DoesNotContain("isn't there any more", log);
        Assert.Contains("gitberth", _docker.Find("gb-web")!.Networks.Keys);
    }

    [Fact]
    public async Task Domains_that_cant_be_read_after_a_swap_are_a_warning_not_a_failure()
    {
        await WithVolumeAsync();
        // The swap's last step: the database loses the domains (renamed away) as the old container goes.
        _docker.Before = a =>
        {
            if (a is ["rm", "-f", "gb-web_prev"])
                using (var db = _db.CreateDbContext())
                    db.Database.ExecuteSqlRaw("ALTER TABLE Domains RENAME TO DomainsGone");
            return null;
        };

        var (dep, log) = await RunWithAsync(Pipeline());

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains("warning: the app's domains couldn't be checked: SQLite Error 1: 'no such table: Domains'.", log);
        Assert.Equal("gitberth/web:2", _docker.Find("gb-web")!.Image);
    }

    [Fact]
    public async Task A_health_url_that_fails_or_answers_an_error_until_its_time_is_up_keeps_the_running_version()
    {
        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _appId).ExecuteUpdateAsync(s => s.SetProperty(a => a.HealthCheckPath, "health"));
        // The new version doesn't take connections at first, then answers 503 until the health check's time is up.
        var health = new Answers((request, n) => n == 1
            ? throw new HttpRequestException($"Connection refused ({request.RequestUri!.Authority})")
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var pipeline = Pipeline(http: new Factory(health));
        // Two looks 2 s apart fit in it with room to spare on a busy machine.
        pipeline.HealthTimeout = TimeSpan.FromSeconds(5);

        var (dep, log) = await RunWithAsync(pipeline);

        Assert.Equal((DeployStatus.RolledBack, "Health check failed for http://localhost:8100/health: HTTP 503"), (dep.Status, dep.Error));
        Assert.True(health.Calls >= 2);
        Assert.Contains("==> Checking http://localhost:8100/health", log);
        Assert.Contains("the current one kept running throughout", log);
        Assert.Equal("gitberth/web:1", _docker.Find("gb-web")!.Image);
    }

    [Fact]
    public async Task An_image_cleanup_that_fails_after_a_deploy_is_only_logged()
    {
        // Listing the app's images breaks as the deploy tidies up after itself.
        _docker.Before = a => a is ["image", "ls", ..] ? throw new IOException("The docker CLI's pipe broke.") : null;
        var logger = new LogLines<DeployPipeline>();

        var (dep, _) = await RunWithAsync(Pipeline(logger: logger));

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.True(logger.Has("Warning: Image cleanup failed for web | The docker CLI's pipe broke."), string.Join("\n", logger.All));
        // Nothing was removed: the old image is still there for a rollback.
        Assert.True(_docker.Images.ContainsKey("gitberth/web:1"));
    }

    [Fact]
    public async Task Config_files_that_cant_be_written_are_said_and_the_app_starts_without_them()
    {
        await using (var db = _db.CreateDbContext())
        {
            db.ConfigFiles.Add(new ConfigFile { AppId = _appId, Path = "/etc/web/web.conf", ContentProtected = _protector.Protect("port = 3000\n") });
            await db.SaveChangesAsync();
        }
        // Where the app's config files go is a file: they can't be written.
        Directory.CreateDirectory(Path.Combine(_options.DataDir, "configs"));
        await File.WriteAllTextAsync(ConfigFiles.FolderOf(_options, _appId), "not a folder");
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var configFiles = new ConfigFiles(_db, _protector, new SelfContainer(docker, _options, NullLogger<SelfContainer>.Instance), _options, NullLogger<ConfigFiles>.Instance);

        var (dep, log) = await RunWithAsync(Pipeline(configFiles: configFiles));

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        Assert.Contains("Its config files couldn't be written to Gitberth's data folder (", log);
        Assert.Contains("), so it starts without them.", log);
        Assert.DoesNotContain(_docker.Runs.Last(), a => a.Contains("/etc/web/web.conf", StringComparison.Ordinal));
    }
}
