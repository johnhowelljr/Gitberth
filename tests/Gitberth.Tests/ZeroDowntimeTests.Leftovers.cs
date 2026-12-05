using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Git;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// A deploy's swap when what's around it fails: an old container that can't be moved aside (with and without a new version
/// next to it), cloudflared that doesn't confirm a route, an app stopped while its deploy waited, Docker breaking in a way
/// nothing expects, and an outcome the database won't take with its app.
/// </summary>
public sealed partial class ZeroDowntimeTests
{
    // Something takes the old container's aside name just as it's stopped.
    private void AsideTaken() => _docker.OnChange = change =>
    {
        if (change == "stop gb-web") _docker.Containers.Add(new Container { Name = "gb-web_prev", Image = "someone/else:1", Running = false });
    };

    [Fact]
    public async Task An_old_container_that_cant_be_moved_aside_keeps_running_with_or_without_a_new_version_next_to_it()
    {
        AsideTaken();
        var (bridged, _) = await RedeployAsync();
        Assert.Equal(DeployStatus.Failed, bridged.Status);
        Assert.StartsWith("Couldn't move the old container aside", bridged.Error);
        Assert.True(_docker.Containers.Single(c => c.Name == "gb-web").Running);

        // The usual swap (an app with a volume): the same, without the new version.
        _docker.Containers.RemoveAll(c => c.Name is "gb-web_prev" or "gb-web_next");
        using (var db = _db.CreateDbContext())
        {
            db.Volumes.Add(new VolumeMount { AppId = _appId, Source = "data", Target = "/app/data" });
            db.SaveChanges();
        }
        var (usual, _) = await RedeployAsync();
        Assert.Equal(DeployStatus.Failed, usual.Status);
        Assert.StartsWith("Couldn't move the old container aside", usual.Error);
        Assert.True(_docker.Containers.Single(c => c.Name == "gb-web").Running);
    }

    [Fact]
    public async Task A_route_cloudflared_doesnt_confirm_in_time_is_said_and_the_deploy_carries_on()
    {
        _pipeline.TunnelWait = TimeSpan.FromMilliseconds(50);
        _cloudflare.ConfirmAfter = TimeSpan.FromMinutes(5);

        var (dep, log) = await RedeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Contains("warning: cloudflared didn't confirm the new route within 0 seconds, so Gitberth carried on.", log);
    }

    [Fact]
    public async Task An_app_stopped_while_its_deploy_waited_isnt_started_again()
    {
        await using (var db = _db.CreateDbContext())
            await db.Apps.Where(a => a.Id == _appId).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));

        var (dep, log) = await RedeployAsync();

        Assert.Equal(DeployStatus.Cancelled, dep.Status);
        Assert.Contains("The app was stopped while this deploy waited, so it isn't started again.", log);
        Assert.Empty(Timeline());
    }

    [Fact]
    public async Task Docker_breaking_in_a_way_nothing_expects_fails_the_deploy_with_why()
    {
        _docker.OnChange = change =>
        {
            if (change == "run gb-web_next") throw new InvalidOperationException("The engine went away.");
        };

        var (dep, log) = await RedeployAsync();

        Assert.Equal((DeployStatus.Failed, "The engine went away."), (dep.Status, dep.Error));
        Assert.Contains("Unexpected error: The engine went away.", log);
    }

    [Fact]
    public async Task A_new_version_is_waited_for_until_it_listens_and_visitors_stay_on_the_temporary_one_until_the_app_does()
    {
        // Nothing listens here: each version is given its moment, then the deploy carries on without it.
        _pipeline.ListenWait = TimeSpan.FromMilliseconds(300);
        var (waited, waitedLog) = await RedeployAsync();
        Assert.Contains("gb-web_next didn't open port 3000 within 0 seconds.", waitedLog);
        Assert.Equal(DeployStatus.RolledBack, waited.Status);

        // The temporary container listens; the app's own doesn't yet: visitors stay where they are.
        _docker.Containers.RemoveAll(c => c.Name != "gb-web");
        _pipeline.Accepts = (_, port) => Task.FromResult(port == 8100);
        _pipeline.ListenWait = TimeSpan.FromMilliseconds(100);
        var (stayed, stayedLog) = await RedeployAsync();
        Assert.True(stayedLog.Contains("Visitors stay on gb-web_next for now", StringComparison.Ordinal), stayedLog);
        Assert.Contains("Waiting for gb-web to open port 3000…", stayedLog);
        Assert.NotEqual(DeployStatus.Queued, stayed.Status);
    }

    [Fact]
    public async Task A_tunnel_that_cant_be_moved_back_keeps_the_temporary_container_running_for_a_later_check()
    {
        _docker.OnChange = change =>
        {
            if (change == "stop gb-web") _cloudflare.FailPuts = true;
        };

        var (dep, log) = await RedeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Assert.Contains("keeps running for now", log);
        Assert.Contains(_docker.Containers, c => c.Name == "gb-web_next");
    }

    [Fact]
    public async Task With_domains_off_a_temporary_container_nothing_routes_to_goes()
    {
        await _settings.SetAsync(Services.SettingKeys.DomainsEnabled, null);
        _docker.Containers.Add(new Container { Name = "gb-web_next", Image = "gitberth/web:1", Ports = [("127.0.0.1", 8100, 3000)], Labels = BridgeLabels });

        await _pipeline.TidyBridgesAsync();

        Assert.DoesNotContain(_docker.Containers, c => c.Name == "gb-web_next");
        _docker.Containers.Add(new Container { Name = "gb-web_next", Image = "gitberth/web:1", Ports = [("127.0.0.1", 8100, 3000)], Labels = BridgeLabels });
        var (_, log) = await RedeployAsync();
        Assert.Contains("Removed gb-web_next, left by an earlier deploy", log);
    }

    [Fact]
    public async Task A_health_url_on_a_web_port_that_isnt_published_here_is_skipped_and_said_so()
    {
        await using (var db = _db.CreateDbContext())
        {
            await db.Apps.Where(a => a.Id == _appId).ExecuteUpdateAsync(s => s.SetProperty(a => a.HealthCheckPath, "health"));
            await db.Ports.Where(p => p.AppId == _appId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Access, Network.PortAccess.Internal));
        }

        var (dep, log) = await RedeployAsync();

        Assert.Contains("The web port isn't published, and Gitberth runs outside Docker here, so the health URL check is skipped.", log);
        Assert.NotEqual(DeployStatus.Queued, dep.Status);
    }

    /// <summary>A reporter whose host is down: every report fails.</summary>
    private sealed class Unreachable : Deploy.IDeployReporter
    {
        public Task StartedAsync(Deploy.DeployReport report, CancellationToken ct) => throw new HttpRequestException("GitHub isn't answering.");
        public Task FinishedAsync(Deploy.DeployReport report, CancellationToken ct) => throw new HttpRequestException("GitHub isn't answering.");
    }

    [Fact]
    public async Task Reports_that_fail_and_routes_the_tunnel_wont_take_never_fail_the_deploy()
    {
        await WithVolumeAsync();
        var (downPage, _) = WithDownPage();
        var docker = new DockerCli(_options) { Runner = _docker.RunAsync };
        var http = new Factory(_cloudflare);
        // A pipeline as WithDownPage's, with a reporter that can't be reached.
        var pipeline = new Deploy.DeployPipeline(_db, new Git.GitClient(_options, _settings), docker, new Detection.ProjectAnalyzer(), new AppLocks(), new LiveLogHub(), _protector,
            _options, http, new RepoVariables(new GitHubApi(http), _settings), _domains, new WatchState(), new Lifetime(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Deploy.DeployPipeline>.Instance, reporter: new Unreachable())
        {
            StableFor = TimeSpan.FromMilliseconds(40), StatePoll = TimeSpan.FromMilliseconds(5), TunnelWait = Eventually.Limit, ListenWait = TimeSpan.Zero,
        };
        _cloudflare.FailPuts = true;

        var (reported, _) = await RedeployWithAsync(pipeline);
        var (down, log) = await RedeployWithAsync(downPage);

        Assert.Equal(DeployStatus.Succeeded, reported.Status);
        Assert.Equal(DeployStatus.Succeeded, down.Status);
        Assert.Contains("warning: Cloudflare couldn't change the tunnel's routes: HTTP 500.", log);
    }

    [Fact]
    public void A_port_detection_picked_by_kind_follows_the_app()
    {
        Assert.Equal(8080, Deploy.DeployPipeline.PortToFollow(3000, null, "NextJs", 8080));
        Assert.Equal(5000, Deploy.DeployPipeline.PortToFollow(8080, null, "DotNetWeb", 5000));
        Assert.Null(Deploy.DeployPipeline.PortToFollow(3000, null, "Unknown", 8080));
    }

    [Fact]
    public async Task An_outcome_the_database_wont_take_with_its_app_is_saved_on_its_own_or_logged()
    {
        await using (var db = _db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER refuse_apps BEFORE UPDATE ON Apps BEGIN SELECT RAISE(ABORT, 'refused'); END;");

        var (dep, _) = await RedeployAsync();

        // Its own row is saved; the app's can't be.
        Assert.Equal(DeployStatus.Succeeded, dep.Status);
    }
}
