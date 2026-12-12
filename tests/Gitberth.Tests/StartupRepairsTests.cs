using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Audit;
using Gitberth.Compose;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>An engine that answers as another does, but for its version, which the test gives (or fails).</summary>
internal sealed class VersionedEngine(IContainerEngine inner, Func<EngineVersion> version) : IContainerEngine
{
    public Task<EngineVersion> VersionAsync(CancellationToken ct) => Task.FromResult(version());
    public Task<JsonObject?> InspectContainerAsync(string idOrName, CancellationToken ct) => inner.InspectContainerAsync(idOrName, ct);
    public Task<JsonObject?> InspectImageAsync(string nameOrId, CancellationToken ct) => inner.InspectImageAsync(nameOrId, ct);
    public Task<JsonArray> ListContainersAsync(CancellationToken ct) => inner.ListContainersAsync(ct);
    public Task<JsonArray> ListNetworksAsync(CancellationToken ct) => inner.ListNetworksAsync(ct);
    public Task<string> CreateAsync(string name, JsonObject body, CancellationToken ct) => inner.CreateAsync(name, body, ct);
    public Task UpdateRestartPolicyAsync(string id, JsonObject policy, CancellationToken ct) => inner.UpdateRestartPolicyAsync(id, policy, ct);
    public Task<JsonObject> UpdateAsync(string id, JsonObject resources, CancellationToken ct) => inner.UpdateAsync(id, resources, ct);
    public Task StopAsync(string id, int timeoutSeconds, CancellationToken ct) => inner.StopAsync(id, timeoutSeconds, ct);
    public Task RenameAsync(string id, string name, CancellationToken ct) => inner.RenameAsync(id, name, ct);
    public Task StartAsync(string id, CancellationToken ct) => inner.StartAsync(id, ct);
    public Task<int> WaitAsync(string id, CancellationToken ct) => inner.WaitAsync(id, ct);
    public Task<byte[]> LogsAsync(string id, int tail, CancellationToken ct) => inner.LogsAsync(id, tail, ct);
    public Task<JsonArray> ChangesAsync(string id, CancellationToken ct) => inner.ChangesAsync(id, ct);
    public Task RemoveAsync(string id, bool force, CancellationToken ct) => inner.RemoveAsync(id, force, ct);
    public Task<string> CreateNetworkAsync(JsonObject body, CancellationToken ct) => inner.CreateNetworkAsync(body, ct);
    public Task RemoveNetworkAsync(string idOrName, CancellationToken ct) => inner.RemoveNetworkAsync(idOrName, ct);
}

/// <summary>
/// What Gitberth repairs when it starts again, on CT 101's containers: the deploys it cut short failed and recorded against
/// whoever asked, a Compose app missing a service brought back, a swap cut short undone, an app without its container made
/// again from its image (or built again when that's gone too), and every step that fails left to the next start without
/// stopping the others; the port changes it cut short settled once Docker answers, or left when it never does.
/// </summary>
public sealed class StartupRepairsTests
{
    // docker answering its version (it's up), refusing to make the app network, and the rest as CT 101's containers.
    private static DockerCli Cli(AppsRig rig) => new(rig.Options)
    {
        Runner = (args, options, ct) => args switch
        {
            ["version", ..] => Task.FromResult(new ProcessResult(0, """{"Client":{"Version":"28.5.1"},"Server":{"Version":"28.5.1"}}""", "")),
            ["network", "inspect", ..] => Task.FromResult(new ProcessResult(1, "", "Error: No such network: gitberth")),
            ["network", "create", ..] => Task.FromResult(new ProcessResult(1, "", "permission denied while trying to connect to the Docker daemon socket")),
            _ => rig.Engine.RunAsync(args, options, ct),
        },
    };

    // Gitberth's data folder as it starts: its work folder there, with a clone a deploy left.
    private static AppsRig Rig()
    {
        var rig = new AppsRig();
        Directory.CreateDirectory(Path.Combine(rig.Options.WorkDir, "clone-left-behind"));
        return rig;
    }

    private static async Task RunAsync(StartupTasks startup)
    {
        await startup.StartAsync(CancellationToken.None);
        await startup.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        await startup.Settled.WaitAsync(TimeSpan.FromSeconds(30));
        await startup.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_restart_fails_the_deploys_it_cut_short_and_brings_back_each_app_left_without_its_container()
    {
        using var rig = Rig();
        var audit = new AuditLog();
        var building = new Deployment { AppId = rig.OrbId, Status = DeployStatus.Building, Trigger = DeployTrigger.Webhook, QueuedAt = DateTime.UtcNow.AddMinutes(-3) };
        await rig.AddAsync(building);
        // web's swap was cut short, its old container moved aside; kept has no container but its image; gone has neither.
        await rig.AddAsync(new AppDefinition { Name = "web", Slug = "web", Owner = "acme", Repo = "web", CurrentImage = "gitberth/web:1" });
        rig.Engine.AddLike("gb-kanban", "gb-web" + DeployPipeline.PreviousSuffix);
        var kept = await rig.AddAsync(new AppDefinition { Name = "kept", Slug = "kept", Owner = "acme", Repo = "kept", CurrentImage = "gitberth/kept:1" });
        var gone = await rig.AddAsync(new AppDefinition { Name = "gone", Slug = "gone", Owner = "acme", Repo = "gone", CurrentImage = "gitberth/gone:1" });
        rig.Engine.Failing["image inspect --format {{.Id}} gitberth/gone:1"] = "Error: No such image: gitberth/gone:1";
        // shop, a Compose app, has a service without its container.
        var shop = await rig.AddAsync(new AppDefinition
        {
            Name = "shop", Slug = "shop", Source = AppSource.Compose, WebService = "web", Container = ComposeNames.Member("shop", "web"), CurrentImage = "nginx:1.27",
            ComposeYamlProtected = rig.Protector.Protect("services:\n  web:\n    image: nginx:1.27\n  worker:\n    image: acme/worker:1\n"),
        });
        await rig.AddAsync(new Deployment
        {
            AppId = shop, Trigger = DeployTrigger.Manual, Status = DeployStatus.Succeeded, QueuedAt = DateTime.UtcNow.AddHours(-1), FinishedAt = DateTime.UtcNow.AddHours(-1),
            Images = new ComposeImages(new Dictionary<string, string> { ["web"] = "nginx:1.27", ["worker"] = "acme/worker:1" }, new Dictionary<string, string>()).ToJson(),
        });

        // far runs on a server: its container is there, never this host's, so a restart leaves it alone.
        var far = await rig.AddAsync(new AppDefinition { Name = "far", Slug = "far", Owner = "acme", Repo = "far", CurrentImage = "gitberth/far:1", EngineId = "pve-1" });

        await RunAsync(new StartupTasks(rig.Db, TestEngines.Home(cli: Cli(rig)), rig.AppLocks, rig.Actions, rig.Pipeline, rig.Options, NullLogger<StartupTasks>.Instance, audit: audit));

        await using var db = rig.Db.CreateDbContext();
        var cut = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == building.Id);
        Assert.Equal((DeployStatus.Failed, "Gitberth restarted during this deploy."), (cut.Status, cut.Error));
        Assert.Contains(audit.Entries, e => e.AppId == rig.OrbId && e.Target == $"deploy #{building.Id}");
        Assert.Contains("docker rename gb-web" + DeployPipeline.PreviousSuffix + " gb-web", rig.Engine.Writes);
        var started = await db.Deployments.AsNoTracking().Where(d => d.Trigger == DeployTrigger.Start).Select(d => d.AppId).ToListAsync();
        Assert.Contains(kept, started);
        Assert.Contains(gone, started);
        Assert.Contains(shop, started);
        Assert.DoesNotContain(far, started);
    }

    [Fact]
    public async Task Settling_waits_for_docker_and_any_step_that_fails_is_left_to_the_next_start()
    {
        using var rig = Rig();
        var docker = new DockerEngine(rig.Api);
        var host = new FakeHost(new FakeEngine(new FakeClock()));
        var changer = new PortChanger(TestEngines.Home(recreate: docker), rig.Journal, rig.ContainerLocks, host, host, host, host, rig.Containers, rig.Options, NullLogger<PortChanger>.Instance);
        StartupTasks Startup(Func<EngineVersion> version) => new(rig.Db, TestEngines.Home(cli: Cli(rig), recreate: new VersionedEngine(docker, version)), rig.AppLocks,
            rig.Actions, rig.Pipeline, rig.Options, NullLogger<StartupTasks>.Instance, changer);

        // Docker doesn't answer: the changes wait (10 s at a time) until Gitberth stops.
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = Startup(() => { asked.TrySetResult(); throw new EngineException(0, "connection refused"); });
        await waiting.StartAsync(CancellationToken.None);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await waiting.StopAsync(CancellationToken.None);
        await waiting.Settled.WaitAsync(TimeSpan.FromSeconds(30));

        // Docker answers with something nobody expects: the settling ends, said.
        await RunAsync(Startup(() => throw new InvalidOperationException("The engine said something odd.")));

        // Docker answers, but the change journal and the apps can't be read: each step fails on its own.
        var renamed = 0;
        rig.Engine.AddLike("gb-orb", "gb-orb-bridge", new Dictionary<string, string> { [ContainerSpecFactory.BridgeLabel] = "true", ["gitberth.app"] = "orb", ["gitberth.managed"] = "true" });
        rig.Engine.BeforeCommand = line =>
        {
            if (line.StartsWith("ps", StringComparison.Ordinal) && line.Contains("label=gitberth.managed=true", StringComparison.Ordinal) && Interlocked.Exchange(ref renamed, 1) == 0)
            {
                using var db = rig.Db.CreateDbContext();
                db.Database.ExecuteSqlRaw("ALTER TABLE Apps RENAME TO AppsGone");
            }
            return Task.CompletedTask;
        };
        await using (var db = rig.Db.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE ContainerChanges RENAME TO ContainerChangesGone");
        await RunAsync(Startup(() => new EngineVersion("28.5.1", "1.51")));
        Assert.Equal(1, renamed);

        // The engine's optional answers, for one that doesn't give them.
        IContainerEngine plain = new VersionedEngine(docker, () => new EngineVersion("28.5.1", "1.51"));
        Assert.Null(await plain.MemoryUsageAsync("gb-orb", default));
        Assert.Null(await plain.HostAsync(default));
        Assert.Null(await plain.InspectVolumeAsync("data", default));
    }
}
