using System.Net;
using System.Text;
using System.Text.Json;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Network;
using Gitberth.Notifications;
using Gitberth.Services;
using Gitberth.Workbench;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// What an app on a Proxmox server runs besides its app (M6a1), over the stand-in server and Gitberth's agent in its
/// container there: a release command, scheduled commands and config files are kept for it as for any app; its scheduled
/// commands run in its running container through its agent (never a new container, never this host's Docker), and fail
/// in a sentence when it isn't running; its vercel.json jobs are called at its container's own address with the
/// CRON_SECRET its container there has; and its scheduled restart restarts its container there, as Restart does.
/// </summary>
public sealed class ServerRunsTests : IDisposable
{
    private readonly AppsRig _rig = new();
    private readonly AgentStandIn _agent = new();
    private readonly Notifier _notifier;

    public ServerRunsTests()
    {
        _rig.AgentClient = _agent.ClientFor;
        _notifier = new Notifier(new NotificationSettings(_rig.Settings), new NotificationSender(new ImageKit.NoHttp(), new SmtpMailer()), _rig.Settings,
            NullLogger<Notifier>.Instance);
    }

    public void Dispose()
    {
        _notifier.Dispose();
        _agent.Dispose();
        _rig.Dispose();
    }

    // Gitberth's Git app shop on the stand-in server Rack, its container 9001 there (its agent the stand-in), with a
    // CRON_SECRET and a secret variable in its environment.
    private async Task<int> ShopAsync(bool running = true)
    {
        await _rig.AddServerAsync();
        var install = await InstallIds.GetAsync(_rig.Db);
        var shop = new AppDefinition
        {
            Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop", EngineId = "pve-1", CurrentImage = "gitberth/shop:2", CurrentCommit = "2222222",
            ProtectedAgentKey = _rig.Protector.Protect(AgentStandIn.Key),
        };
        shop.Ports.Add(new PortMapping { ContainerPort = 8080, Access = PortAccess.Internal, IsWeb = true });
        var id = await _rig.AddAsync(shop);
        var guest = _rig.Proxmox.App(9001, "gb-shop", running, notes: ServerAgents.Notes(id, "shop", install));
        guest.Config["env"] = $"PATH=/usr/bin:/bin\0CRON_SECRET=cr0n-s3cr3t\0API_TOKEN=tok-s3cr3t-value\0GITBERTH_AGENT_KEY={AgentStandIn.Key}";
        return id;
    }

    private OneOffRunner Runner() => new(_rig.Home, _rig.Options, NullLogger<OneOffRunner>.Instance);

    private CommandJobs Jobs() =>
        new(_rig.Db, Runner(), _rig.Home, _rig.Activity, _notifier, NullLogger<CommandJobs>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog), servers: _rig.Servers,
            protector: _rig.Protector);

    private ConfigFiles Files() =>
        new(_rig.Db, _rig.Protector, new SelfContainer(_rig.Cli, _rig.Options, NullLogger<SelfContainer>.Instance), _rig.Options, NullLogger<ConfigFiles>.Instance,
            new Lazy<AppCatalog>(() => _rig.Catalog));

    private async Task<int> CommandAsync(int appId, string command = "./cleanup", string schedule = "0 3 * * *")
    {
        await using var db = await _rig.Db.CreateDbContextAsync();
        var row = new ScheduledCommand { AppId = appId, Name = "Nightly", Schedule = schedule, Command = command, Place = CommandPlace.Exec, TimeoutMinutes = 10 };
        db.ScheduledCommands.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<List<CommandRun>> RunsAsync()
    {
        await using var db = await _rig.Db.CreateDbContextAsync();
        return await db.CommandRuns.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
    }

    [Fact]
    public async Task A_release_command_scheduled_commands_and_config_files_are_kept_for_an_app_on_a_server()
    {
        var id = await ShopAsync();
        var release = new ReleaseCommands(_rig.Db, Runner(), NullLogger<ReleaseCommands>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));
        var files = new ConfigFiles(_rig.Db, _rig.Protector, new SelfContainer(_rig.Cli, _rig.Options, NullLogger<SelfContainer>.Instance), _rig.Options,
            NullLogger<ConfigFiles>.Instance, new Lazy<AppCatalog>(() => _rig.Catalog));

        var saved = await release.SaveAsync("gb-shop", "./migrate", null, null);
        Assert.Equal((true, "Saved: it runs in each new version's container, before its app starts (the app is down while it runs)."), (saved.Ok, saved.Message));

        // Asked for in a new container: there it runs in the running one, and the answer says so.
        var job = await Jobs().AddAsync("gb-shop", new JobInput("Nightly", "0 3 * * *", "./cleanup", CommandPlace.NewContainer, null, 10));
        Assert.True(job.Ok, job.Message);
        Assert.StartsWith("Added Nightly: it runs daily at 03:00 (", job.Message, StringComparison.Ordinal);
        Assert.EndsWith($"). {CommandJobs.OnServerPlace}", job.Message, StringComparison.Ordinal);

        var file = await files.SaveAsync("gb-shop", null, new ConfigFileInput("/etc/shop.conf", "port=8080\n", false, "644", null));
        Assert.Equal((true, "Added /etc/shop.conf: the app's next deploy puts it in its container.", null, false), (file.Ok, file.Message, file.HostPath, file.Rewritten));
        // Its contents changed: in its image too, so at the next deploy (nothing is rewritten in place there).
        var changed = await files.SaveAsync("gb-shop", file.Id, new ConfigFileInput("/etc/shop.conf", "port=9090\n", false, "644", null));
        Assert.Equal((true, "Saved /etc/shop.conf: the app's next deploy puts it in its container.", false), (changed.Ok, changed.Message, changed.Rewritten));

        await using (var db = await _rig.Db.CreateDbContextAsync())
        {
            Assert.Equal("./migrate", (await db.Apps.SingleAsync(a => a.Id == id)).ReleaseCommand);
            Assert.Equal(CommandPlace.Exec, (await db.ScheduledCommands.SingleAsync(c => c.AppId == id)).Place);
            Assert.Equal("/etc/shop.conf", (await db.ConfigFiles.SingleAsync(f => f.AppId == id)).Path);
        }
        // None of them keeps its next deploy from going ahead.
        Assert.Null(await _rig.Pipeline.WhyNotOnServerAsync(id));
    }

    [Fact]
    public async Task A_scheduled_command_runs_in_the_apps_running_container_on_its_server_through_its_agent()
    {
        var id = await ShopAsync();
        var commandId = await CommandAsync(id, schedule: "* * * * *");
        _agent.Run = (c, _, stdout, stderr) =>
        {
            stdout.Write("cleaned 3 files\nwith tok-s3cr3t-value\n"u8);
            stderr.Write("one warning\n"u8);
            return 0;
        };
        var jobs = Jobs();
        var commands = _rig.Engine.Commands.Count;

        var now = await jobs.RunNowAsync(commandId);
        await jobs.WhenIdleAsync();

        Assert.True(now.Ok, now.Message);
        var run = Assert.Single(await RunsAsync());
        Assert.Equal((CommandRunStatus.Succeeded, 0, null), (run.Status, run.ExitCode, run.Error));
        Assert.Contains("cleaned 3 files", run.Output);
        Assert.Contains("one warning", run.Output);
        // Its container's secret variables are masked in what it printed, as on this host.
        Assert.Contains("with ••••", run.Output);
        Assert.DoesNotContain("tok-s3cr3t-value", run.Output);
        // Through its agent, under timeout as docker exec runs it: the command an argument of its own.
        Assert.Equal(["/bin/sh", "-c", OneOffRunner.ExecScript, "600", "./cleanup"], _agent.Launcher.Started[^1].Cmd);
        Assert.DoesNotContain(_rig.Engine.Commands.Skip(commands), c => c.Contains("gb-shop", StringComparison.Ordinal));

        // Its schedule runs it there too.
        var started = _agent.Launcher.Started.Count;
        Assert.Equal(1, await jobs.RunDueAsync(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow, CancellationToken.None));
        await jobs.WhenIdleAsync();
        Assert.Equal(started + 1, _agent.Launcher.Started.Count);
        Assert.Equal(2, (await RunsAsync()).Count(r => r.Status == CommandRunStatus.Succeeded));
    }

    [Fact]
    public async Task A_scheduled_command_of_an_app_on_a_server_that_isnt_running_fails_in_a_sentence()
    {
        var id = await ShopAsync(running: false);
        var commandId = await CommandAsync(id);
        var jobs = Jobs();

        Assert.True((await jobs.RunNowAsync(commandId)).Ok);
        await jobs.WhenIdleAsync();

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((CommandRunStatus.Failed, null, "Shop isn't running on Rack, so the command didn't run in it. Start it, then run the command again."),
            (run.Status, run.ExitCode, run.Error));
        Assert.Empty(_agent.Launcher.Started);
    }

    [Fact]
    public async Task A_scheduled_command_of_an_app_whose_server_is_gone_says_so()
    {
        var id = await ShopAsync();
        var commandId = await CommandAsync(id);
        await using (var db = await _rig.Db.CreateDbContextAsync())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.EngineId, "pve-9"));
        var jobs = Jobs();

        Assert.True((await jobs.RunNowAsync(commandId)).Ok);
        await jobs.WhenIdleAsync();

        Assert.Equal("Shop runs on a server that isn't in Settings › Engines any more (pve-9). Add it again to reach the app.", Assert.Single(await RunsAsync()).Error);
        Assert.Empty(_agent.Launcher.Started);
    }

    // The cron client's calls: each URL and its Authorization, answered 200.
    private sealed class CronCalls : HttpMessageHandler, IHttpClientFactory
    {
        public List<(string Url, string? Authorization, string? UserAgent)> Calls { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Calls) Calls.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), request.Headers.UserAgent.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") });
        }
    }

    // This host's engine as the jobs ask it: the app's image (built here) with its vercel.json jobs in its label.
    private Gitberth.Engines.HomeEngine HomeWithJobs() => new(_rig.Api, new DockerCli(_rig.Options)
    {
        Runner = (a, _, _) => Task.FromResult(a is ["image", "inspect", "--format", _, "gitberth/shop:2"]
            ? new ProcessResult(0, JsonSerializer.Serialize(new Dictionary<string, string> { ["gitberth.app"] = "shop", [ImageLabels.Crons] = CronJobs.ToLabel([new CronJob("/cron", "* * * * *")]) }), "")
            : new ProcessResult(1, "", "not here: " + string.Join(' ', a))),
    }, new DockerEngine(_rig.Api));

    [Fact]
    public async Task Jobs_from_vercel_json_are_called_at_an_app_on_a_servers_own_address_with_its_cron_secret()
    {
        var id = await ShopAsync();
        var http = new CronCalls();
        var crons = new CronScheduler(_rig.Db, HomeWithJobs(), http, _rig.Options, NullLogger<CronScheduler>.Instance, servers: _rig.Servers);

        var jobs = await crons.GetAsync(id);
        Assert.Equal("/cron", Assert.Single(jobs.Jobs).Path);
        Assert.Null(jobs.Problem);

        var run = await crons.RunNowAsync(id, "/cron", "* * * * *");

        Assert.True(run.Succeeded, run.Detail);
        var address = _rig.Proxmox.Guests[9001].Address;
        Assert.Equal(($"http://{address}:8080/cron", "Bearer cr0n-s3cr3t", "vercel-cron/1.0"), Assert.Single(http.Calls));

        // Its minute's tick calls it there too.
        var ticked = await crons.TickAsync(new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        Assert.True((await Assert.Single(ticked)).Succeeded);
        Assert.Equal(2, http.Calls.Count);
    }

    [Fact]
    public async Task Jobs_from_vercel_json_of_an_app_on_a_server_that_isnt_running_arent_called_and_say_why()
    {
        var id = await ShopAsync(running: false);
        var http = new CronCalls();
        var crons = new CronScheduler(_rig.Db, HomeWithJobs(), http, _rig.Options, NullLogger<CronScheduler>.Instance, servers: _rig.Servers);

        var run = await crons.RunNowAsync(id, "/cron", "* * * * *");

        Assert.Equal((CronOutcome.NotCalled, "The app's container isn't running."), (run.Outcome, run.Detail));
        Assert.Empty(http.Calls);
    }

    [Fact]
    public async Task A_scheduled_restart_restarts_an_app_on_a_server_through_it_as_restart_does()
    {
        await ShopAsync();
        await _rig.Restarts.SetAsync("gb-shop", RestartInterval.FromMinutes(30));
        var scheduler = new RestartScheduler(_rig.Db, _rig.Home, _rig.Restarts, _rig.Actions, _rig.AppLocks, NullLogger<RestartScheduler>.Instance, servers: _rig.Servers);
        var commands = _rig.Engine.Commands.Count;
        var calls = _rig.Proxmox.CallsNow.Count;

        // Its container there has run for an hour: due.
        Assert.Equal(["gb-shop"], await scheduler.TickAsync(DateTime.UtcNow));

        var made = _rig.Proxmox.CallsNow.Skip(calls).ToList();
        Assert.Contains("POST nodes/pve/lxc/9001/status/shutdown", made);
        Assert.Contains("POST nodes/pve/lxc/9001/status/start", made);
        Assert.True(_rig.Proxmox.Guests[9001].Running);
        Assert.NotNull(scheduler.LastRestart("gb-shop"));
        Assert.DoesNotContain(_rig.Engine.Commands.Skip(commands), c => c.Contains("gb-shop", StringComparison.Ordinal));
        // Not again until another interval has gone by.
        Assert.Empty(await scheduler.TickAsync(DateTime.UtcNow.AddMinutes(5)));
    }

    [Fact]
    public async Task A_scheduled_restart_leaves_an_app_on_a_server_that_is_meant_to_be_stopped()
    {
        var id = await ShopAsync();
        await using (var db = await _rig.Db.CreateDbContextAsync())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
        await _rig.Restarts.SetAsync("gb-shop", RestartInterval.FromMinutes(30));
        var scheduler = new RestartScheduler(_rig.Db, _rig.Home, _rig.Restarts, _rig.Actions, _rig.AppLocks, NullLogger<RestartScheduler>.Instance, servers: _rig.Servers);
        var calls = _rig.Proxmox.CallsNow.Count;

        Assert.Empty(await scheduler.TickAsync(DateTime.UtcNow));

        Assert.DoesNotContain(_rig.Proxmox.CallsNow.Skip(calls), c => c.Contains("/status/", StringComparison.Ordinal));
    }

    // ---- The M6a1 review's findings ----

    [Fact]
    public async Task A_config_file_of_an_app_on_a_server_is_refused_at_or_under_gitberths_own_folder()
    {
        await ShopAsync();
        var files = Files();

        // The agent, run.json, its logs, the mark that a release ran: a file there would ship over them in the layer.
        foreach (var path in new[] { "/.gitberth/run.json", "/.gitberth/gitberth-agent", "/.gitberth/release-done", "//.gitberth//logs/x", "/.gitberth" })
        {
            var refused = await files.SaveAsync("gb-shop", null, new ConfigFileInput(path, "{\"Cmd\":[\"sh\"]}", false, "644", null));
            Assert.False(refused.Ok, path);
            Assert.Equal(ConfigFiles.ServerPathProblem(path), refused.Message);
        }
        Assert.Equal("/.gitberth/run.json is in /.gitberth, Gitberth's own folder in an app's container on a server (its agent, and how it starts the app): give the config file another path.",
            ConfigFiles.ServerPathProblem("/.gitberth/run.json"));
        Assert.Equal("/.gitberth is Gitberth's own folder in an app's container on a server (its agent, and how it starts the app): give the config file another path.",
            ConfigFiles.ServerPathProblem("/.gitberth"));
        await using (var db = await _rig.Db.CreateDbContextAsync())
            Assert.Empty(await db.ConfigFiles.ToListAsync());
        // A name that only starts the same is a path like any other; and on this host such a file is a mount like any other.
        Assert.True((await files.SaveAsync("gb-shop", null, new ConfigFileInput("/.gitberthrc", "x", false, "644", null))).Ok);
        Assert.True((await files.SaveAsync("gb-orb", null, new ConfigFileInput("/.gitberth/run.json", "{}", false, "644", null))).Ok);
    }

    [Fact]
    public async Task An_app_on_a_servers_config_files_are_kept_in_the_database_only_never_in_the_data_folder()
    {
        var id = await ShopAsync();
        var folder = ConfigFiles.FolderOf(_rig.Options, id);
        // What a save before this left there: it goes at the next save.
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "77"), "tok-s3cr3t-value");

        var saved = await Files().SaveAsync("gb-shop", null, new ConfigFileInput("/run/secrets/token", "tok-s3cr3t-value", true, "600", null));

        Assert.True(saved.Ok, saved.Message);
        Assert.False(Directory.Exists(folder));
        await using var db = await _rig.Db.CreateDbContextAsync();
        Assert.Equal("tok-s3cr3t-value", _rig.Protector.TryUnprotect((await db.ConfigFiles.SingleAsync()).ContentProtected));
    }

    [Fact]
    public async Task A_scheduled_restart_leaves_an_app_on_a_server_stopped_when_a_person_stops_it_as_the_restart_comes()
    {
        var id = await ShopAsync();
        await _rig.Restarts.SetAsync("gb-shop", RestartInterval.FromMinutes(30));
        var scheduler = new RestartScheduler(_rig.Db, _rig.Home, _rig.Restarts, _rig.Actions, _rig.AppLocks, NullLogger<RestartScheduler>.Instance, servers: _rig.Servers);

        // The person's Stop has the app's lock (AppActions.StopCoreAsync) as the tick comes.
        var held = await _rig.AppLocks.AcquireAsync(id);
        var calls = _rig.Proxmox.CallsNow.Count;
        var tick = scheduler.TickAsync(DateTime.UtcNow);
        // The tick has read the apps (shop meant to run) and is on to its container's start time.
        for (var i = 0; i < 200 && _rig.Proxmox.CallsNow.Count == calls; i++) await Task.Delay(10);
        await Task.Delay(300);

        // The Stop, as AppActions.StopAsync does it: meant to be stopped, then a clean shutdown under the lock.
        await using (var db = await _rig.Db.CreateDbContextAsync())
            await db.Apps.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
        AppDefinition app;
        await using (var db = await _rig.Db.CreateDbContextAsync())
            app = await db.Apps.AsNoTracking().SingleAsync(a => a.Id == id);
        Assert.Equal((true, (string?)null), await _rig.Servers.PowerAsync(app, ContainerAction.Stop, 10));
        held.Dispose();

        // The restart left the app to the Stop: it stays stopped, and doesn't start at the server's boot.
        Assert.Empty(await tick.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(_rig.Proxmox.Guests[9001].Running);
        Assert.Equal("0", _rig.Proxmox.Guests[9001].Config["onboot"]?.ToString());
        Assert.Null(scheduler.LastRestart("gb-shop"));
    }

    [Fact]
    public async Task A_scheduled_restart_reads_an_app_on_a_server_again_under_its_lock_and_leaves_one_stopped_meanwhile()
    {
        var id = await ShopAsync();
        await _rig.Restarts.SetAsync("gb-shop", RestartInterval.FromMinutes(30));
        var scheduler = new RestartScheduler(_rig.Db, _rig.Home, _rig.Restarts, _rig.Actions, _rig.AppLocks, NullLogger<RestartScheduler>.Instance, servers: _rig.Servers);
        // A person's Stop lands once the tick has read the apps (shop meant to run), before it takes the app's lock.
        var landed = 0;
        _rig.Proxmox.Answer = (_, _) =>
        {
            if (Interlocked.Exchange(ref landed, 1) == 0)
            {
                using var db = _rig.Db.CreateDbContext();
                db.Apps.Where(a => a.Id == id).ExecuteUpdate(s => s.SetProperty(a => a.DesiredState, DesiredState.Stopped));
            }
            return null;
        };
        var calls = _rig.Proxmox.CallsNow.Count;

        Assert.Empty(await scheduler.TickAsync(DateTime.UtcNow));

        Assert.Equal(1, landed);
        Assert.DoesNotContain(_rig.Proxmox.CallsNow.Skip(calls), c => c.Contains("/status/shutdown", StringComparison.Ordinal) || c.Contains("/status/start", StringComparison.Ordinal));
        Assert.Null(scheduler.LastRestart("gb-shop"));
    }

    [Fact]
    public async Task A_scheduled_command_on_a_server_is_masked_with_gitberths_own_secrets_when_the_servers_inspect_fails()
    {
        var id = await ShopAsync();
        var commandId = await CommandAsync(id);
        await using (var db = await _rig.Db.CreateDbContextAsync())
        {
            // The app's own secret, as its deploys put it in its container; a secret shared variable that reaches every app.
            db.EnvVars.Add(new EnvVar { AppId = id, Key = "API_TOKEN", ProtectedValue = _rig.Protector.Protect("tok-s3cr3t-value"), IsSecret = true });
            db.SharedVariables.Add(new SharedVariable { Key = "MAIL_KEY", ProtectedValue = _rig.Protector.Protect("shared-m41l-value"), IsSecret = true, EveryApp = true });
            await db.SaveChangesAsync();
        }
        _agent.Run = (_, _, stdout, _) =>
        {
            stdout.Write("connecting with tok-s3cr3t-value\nmailing with shared-m41l-value\n"u8);
            return 0;
        };
        AppDefinition app;
        await using (var db = await _rig.Db.CreateDbContextAsync())
            app = await db.Apps.AsNoTracking().SingleAsync(a => a.Id == id);
        // The kept list has the container (as it does between the engine's looks); its inspect, through the server's API, fails.
        Assert.NotNull(await _rig.Servers.ContainerAsync(app));
        var failed = 0;
        _rig.Proxmox.Answer = (_, call) =>
        {
            if (!call.EndsWith("/status/current", StringComparison.Ordinal)) return null;
            Interlocked.Increment(ref failed);
            return Gitberth.Tests.Engines.Proxmox.ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "got timeout");
        };
        var jobs = Jobs();

        Assert.True((await jobs.RunNowAsync(commandId)).Ok);
        await jobs.WhenIdleAsync();

        var run = Assert.Single(await RunsAsync());
        Assert.True(failed > 0, "the inspect didn't go through the server's API");
        // It ran, through the agent, and what it printed has Gitberth's own secret values masked.
        Assert.Equal((CommandRunStatus.Succeeded, 0), (run.Status, run.ExitCode));
        Assert.Contains("connecting with ••••", run.Output);
        Assert.Contains("mailing with ••••", run.Output);
        Assert.DoesNotContain("tok-s3cr3t-value", run.Output);
        Assert.DoesNotContain("shared-m41l-value", run.Output);
    }

    [Fact]
    public async Task A_scheduled_command_on_a_server_doesnt_run_when_gitberths_own_secrets_cant_be_read()
    {
        var id = await ShopAsync();
        var commandId = await CommandAsync(id);
        var jobs = Jobs();
        // The database can't give the shared variables now.
        await using (var db = await _rig.Db.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("DROP TABLE SharedVariableApps");

        Assert.True((await jobs.RunNowAsync(commandId)).Ok);
        await jobs.WhenIdleAsync();

        var run = Assert.Single(await RunsAsync());
        Assert.Equal((CommandRunStatus.Failed, null, CommandJobs.Unmaskable), (run.Status, run.ExitCode, run.Error));
        Assert.Equal("Gitberth couldn't read the app's secret values to hide them in what the command prints, so the command didn't run. Run it again in a moment.",
            CommandJobs.Unmaskable);
        Assert.Empty(_agent.Launcher.Started);
    }

    // An app of this host's, web, running from gitberth/web:1 with the same vercel.json job as shop (its container gb-web).
    private async Task<int> WebAsync()
    {
        var web = new AppDefinition { Name = "Web", Slug = "web", Owner = "acme", Repo = "web", CurrentImage = "gitberth/web:1", CurrentCommit = "1111111" };
        web.Ports.Add(new PortMapping { ContainerPort = 3000, HostPort = 3001, IsWeb = true });
        return await _rig.AddAsync(web);
    }

    // This host's engine as the jobs ask it: shop's image (built here, unless it's gone from this host) and web's, each with
    // the job /cron every minute, and web's container running; each image inspect counted, by image.
    private (Gitberth.Engines.HomeEngine Home, Dictionary<string, int> Inspects) HomeWithWeb(bool shopsImageHere = true)
    {
        var inspects = new Dictionary<string, int>(StringComparer.Ordinal);
        var labels = JsonSerializer.Serialize(new Dictionary<string, string> { ["gitberth.app"] = "web", [ImageLabels.Crons] = CronJobs.ToLabel([new CronJob("/cron", "* * * * *")]) });
        const string ps = """{"Names":"gb-web","State":"running","Status":"Up 1 hour","Image":"gitberth/web:1","Ports":"0.0.0.0:3001->3000/tcp","Labels":"gitberth.managed=true,gitberth.app=web","Command":"node server.js"}""";
        var cli = new DockerCli(_rig.Options)
        {
            Runner = (a, _, _) =>
            {
                lock (inspects)
                {
                    if (a is ["image", "inspect", "--format", _, var image]) inspects[image] = inspects.GetValueOrDefault(image) + 1;
                    return Task.FromResult(a switch
                    {
                        ["image", "inspect", "--format", _, "gitberth/web:1"] => new ProcessResult(0, labels, ""),
                        ["image", "inspect", "--format", _, "gitberth/shop:2"] when shopsImageHere => new ProcessResult(0, labels, ""),
                        ["ps", ..] => new ProcessResult(0, ps + "\n", ""),
                        ["container", "inspect", "--format", _, "gb-web"] => new ProcessResult(0, "", ""),
                        _ => new ProcessResult(1, "", "not here: " + string.Join(' ', a)),
                    });
                }
            },
        };
        return (new Gitberth.Engines.HomeEngine(_rig.Api, cli, new DockerEngine(_rig.Api)), inspects);
    }

    [Fact]
    public async Task A_server_that_doesnt_answer_never_holds_up_the_minutes_jobs_of_this_hosts_apps()
    {
        await ShopAsync();
        await WebAsync();
        var http = new CronCalls();
        var crons = new CronScheduler(_rig.Db, HomeWithWeb().Home, http, _rig.Options, NullLogger<CronScheduler>.Instance, servers: _rig.Servers);
        // The server takes its time over every call (down, or its API stuck).
        using var answers = new ManualResetEventSlim();
        _rig.Proxmox.Answer = (_, _) =>
        {
            answers.Wait(TimeSpan.FromSeconds(30));
            return null;
        };
        List<Task<CronRun>> runs;
        try
        {
            runs = await crons.TickAsync(new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            // The tick started both apps' runs at once; this host's app's job is called meanwhile, in its minute.
            Assert.Equal(2, runs.Count);
            await Eventually.UntilAsync(() =>
            {
                lock (http.Calls) return http.Calls.Any(c => c.Url == "http://gb-web:3000/cron");
            }, "web's job to be called while the server says nothing", TimeSpan.FromSeconds(10));
            lock (http.Calls) Assert.DoesNotContain(http.Calls, c => c.Url.Contains(":8080/", StringComparison.Ordinal));
        }
        finally
        {
            answers.Set();
        }

        // The server answers again: its app's run goes on, in its own time.
        var all = await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(all, r => Assert.True(r.Succeeded, r.Detail));
        lock (http.Calls) Assert.Contains(http.Calls, c => c.Url == $"http://{_rig.Proxmox.Guests[9001].Address}:8080/cron");
    }

    [Fact]
    public async Task An_app_on_a_server_whose_image_isnt_on_this_host_any_more_costs_no_docker_call_a_minute()
    {
        await ShopAsync();
        var (home, inspects) = HomeWithWeb(shopsImageHere: false);
        var crons = new CronScheduler(_rig.Db, home, new CronCalls(), _rig.Options, NullLogger<CronScheduler>.Instance, servers: _rig.Servers);
        var minute = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

        for (var i = 0; i < 3; i++) await Task.WhenAll(await crons.TickAsync(minute.AddMinutes(i), CancellationToken.None));

        // Asked once: the answer (none) is kept as a found one is.
        lock (inspects) Assert.Equal(1, inspects.GetValueOrDefault("gitberth/shop:2"));
    }
}
