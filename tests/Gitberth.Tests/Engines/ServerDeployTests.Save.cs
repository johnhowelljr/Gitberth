using System.Net;
using System.Reflection;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;
using Gitberth.Tests.Engines.Proxmox;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// A save with an app on a server (M6d1, <see cref="BackupService"/>): its volumes' files and its Redis's are read there
/// through their agents and its Postgres dumped (pg_dumpall), each a part of the file; with everything stopped, it's stopped
/// there too and its files read held. One whose data can't be read there says why in a sentence (only its settings are
/// saved), and the rest of the save goes on.
/// </summary>
public sealed partial class ServerDeployTests
{
    /// <summary>A server engine whose deploys face is a test's own.</summary>
    private sealed class WithDeploys(IEngine inner, IEngineDeploys deploys) : IEngine
    {
        public string Id => inner.Id;
        public string Name => inner.Name;
        public EngineKind Kind => inner.Kind;
        public EngineCan Can => inner.Can;
        public Task<EngineCan> ReadCanAsync(CancellationToken ct = default) => inner.ReadCanAsync(ct);
        public IDockerApi Api => inner.Api;
        public IDockerCli Cli => inner.Cli;
        public IContainerEngine Recreate => inner.Recreate;
        public ContainerSnapshot Containers => inner.Containers;
        public string? Address => inner.Address;
        public string? ConsoleUrl(IReadOnlyDictionary<string, string> labels) => inner.ConsoleUrl(labels);
        public IReadOnlyList<EngineFact> Facts(System.Text.Json.Nodes.JsonObject inspect) => inner.Facts(inspect);
        public IEngineDeploys? Deploys => deploys;
    }

    // A save of everything, its job's notes after: this host has no containers of its own, the app's server is the fixture's
    // (its deploys face the test's own, when given), or none.
    private async Task<SaveJob> SaveAsync(IEngineDeploys? deploys, bool stopAll = false, bool servers = true, bool withServer = true)
    {
        var home = TestEngines.Home(backup: new BackupTestEngine());
        IEngine server = deploys is null ? _engine : new WithDeploys(_engine, deploys);
        var set = withServer ? new EngineSet(home, server) : new EngineSet(home);
        var save = new BackupService(home, _db, _options, NullLogger<BackupService>.Instance, servers: servers ? new ServerApps(_db, set, _protector, _locks) : null,
            protector: _protector) { Iterations = 1000, ChunkSize = 4096 };
        var items = await save.ItemsAsync();
        var ticket = await save.StartSaveAsync(new BackupChoice(items.Select(i => i.Id).ToHashSet(), stopAll), "correct horse battery staple");
        var job = save.Claim(ticket.Id)!;
        await save.WriteAsync(job, new MemoryStream(), default);
        return job;
    }

    [Fact]
    public async Task A_save_reads_a_server_apps_files_and_redis_there_and_dumps_its_postgres_and_with_everything_stopped_reads_them_held()
    {
        await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var agents = new Answering(_engine.Deploys!);

        var job = await SaveAsync(agents);

        Assert.Empty(job.Notes);
        Assert.Equal(["read app /data paused", "read redis /data paused", "exec postgres pg_dumpall"], agents.Reads);

        // With everything stopped: stopped there first and its files read held; it runs its app again after.
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        var held = new Answering(_engine.Deploys!) { State = () => guest.Config["entrypoint"]!.GetValue<string>() };
        var all = await SaveAsync(held, stopAll: true);
        Assert.Empty(all.Notes);
        Assert.Contains(held.Reads, r => r.StartsWith("read app /data paused: ", StringComparison.Ordinal) && r.EndsWith("--hold", StringComparison.Ordinal));
        Assert.True(guest.Running);
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, guest.Config["entrypoint"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_server_app_whose_data_cant_be_read_there_is_saved_with_its_settings_alone_and_says_why()
    {
        // Never deployed there: no container yet.
        Assert.Equal(["Shop has no container on Rack yet, so it has no data there: only its settings are saved."], (await SaveAsync(null)).Notes);
        // This Gitberth can't reach servers; its server isn't in Settings › Engines.
        Assert.Equal(["Shop's data on pve-1 can't be read by this Gitberth: only its settings are saved."], (await SaveAsync(null, servers: false)).Notes);
        Assert.Equal(["Shop runs on pve-1, which isn't in Settings › Engines any more: only its settings are saved."], (await SaveAsync(null, withServer: false)).Notes);

        await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        // Its Redis is stopped there.
        var redis = _server.Guests.Values.Single(g => g.Hostname == "gb-shop--redis");
        redis.Status = "stopped";
        Assert.Equal(["Shop's Redis on Rack is stopped, so its data can't be read: only its settings are saved."], (await SaveAsync(null)).Notes);
        // The app is stopped there.
        var app = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        app.Status = "stopped";
        Assert.StartsWith("Shop is stopped on Rack, and a stopped container's files can't be read there: only its settings are saved.",
            Assert.Single((await SaveAsync(null)).Notes), StringComparison.Ordinal);
        // Its server doesn't answer.
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc" ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "the node is busy") : null;
        Assert.StartsWith("Rack didn't answer, so Shop's data there isn't in this backup, only its settings: ", Assert.Single((await SaveAsync(null)).Notes),
            StringComparison.Ordinal);
        _server.Answer = null;
    }

    [Fact]
    public async Task A_replace_on_its_server_sets_what_it_had_there_aside_and_brings_it_back_when_its_restore_fails_or_lets_it_go_once_it_works()
    {
        var (first, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, first.Status);
        var restore = new RestoreService(TestEngines.Home(backup: new BackupTestEngine()), _db, _options, new RestoreGate(), NullLogger<RestoreService>.Instance,
            servers: _servers);
        // Its steps' own: the app's containers there stopped and set aside, then settled once its deploy is over.
        Task<string> StopAsync(PickPlan plan) => (Task<string>)typeof(RestoreService).GetMethod("StopReplacedAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(restore, [plan, new List<string>(), CancellationToken.None])!;
        Task<string> SettleAsync(PickPlan plan, bool failed, bool deployed) => (Task<string>)typeof(RestoreService)
            .GetMethod("SettleAsideAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(restore, [plan, failed, deployed, CancellationToken.None])!;
        var app = await AppAsync();
        PickPlan Plan() => new()
        {
            Pick = new RestorePick("app:" + app.Id, RestoreAction.Replace),
            Item = new BackupItem("app:" + app.Id, BackupItemKind.App, "Shop", null, null, false, true, null),
            Saved = new SavedAppRows { App = app }, Containers = [], Volumes = [], Name = "Shop", Slug = "shop", Current = app,
            OnServer = new SavedServerApp { AppId = app.Id, Engine = "pve-1", Server = "Rack" },
        };
        var guest = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");

        // Its restore failed: back as it was, running.
        var failed = Plan();
        Assert.StartsWith("Stopped and set aside on Rack until it works: ", await StopAsync(failed), StringComparison.Ordinal);
        Assert.False(guest.Running);
        Assert.StartsWith("Its restore failed, so what it had on Rack is back as it was: ", await SettleAsync(failed, failed: true, deployed: true), StringComparison.Ordinal);
        Assert.Equal(("gb-shop", true), (guest.Hostname, guest.Running));
        failed.KeptAside?.Dispose();

        // Saved stopped (nothing deployed to work): back, stopped.
        var stopped = Plan();
        await StopAsync(stopped);
        Assert.StartsWith("It was saved stopped, so nothing of it was deployed to work: what it had on Rack stays with it, stopped: ",
            await SettleAsync(stopped, failed: false, deployed: false), StringComparison.Ordinal);
        Assert.Equal(("gb-shop", false), (guest.Hostname, guest.Running));
        stopped.KeptAside?.Dispose();

        // It works: what it had there before goes.
        var works = Plan();
        await StopAsync(works);
        Assert.StartsWith("It works, so what it had on Rack before goes: ", await SettleAsync(works, failed: false, deployed: true), StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname.StartsWith("gb-shop", StringComparison.Ordinal));
        works.KeptAside?.Dispose();
    }
}
