using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;

namespace Gitberth.Tests.Engines;

/// <summary>
/// A restore's deploy of an app on a server (M6d1): with the backup's data handed to the app's next deploy
/// (<see cref="ServerApps.FillNextDeploy"/>), its new container is made held (its agent starts nothing of the app's), its data
/// is put back once its agent answers and before its release command or health checks, and its Redis is held too while its
/// Postgres takes its dump once it answers; a fill that fails fails the deploy. Without one, nothing changes.
/// </summary>
public sealed partial class ServerDeployTests
{
    private sealed class Fill(bool app = true, bool redis = false, string? fails = null) : IServerFill
    {
        public List<(string? Member, int Vmid, string Name, ServerAppRef Ref)> Calls { get; } = [];

        public bool Holds(string? member) => member is null ? app : member == "redis" && redis;

        public Task<string> PutBackAsync(string? member, IEngineDeploys deploys, ServerAppRef r, ServerContainer container, CancellationToken ct)
        {
            lock (Calls) Calls.Add((member, container.Vmid, container.Name, r));
            return fails is not null ? Task.FromException<string>(new InvalidOperationException(fails)) : Task.FromResult($"put back into {container.Name}");
        }
    }

    [Fact]
    public async Task A_restores_deploy_makes_the_apps_container_held_and_puts_its_data_back_once_its_agent_answers()
    {
        var fill = new Fill();
        Deployment dep;
        string log;
        using (_servers.FillNextDeploy(_appId, fill))
            (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        var made = _server.Guests.Values.Single(g => g.Hostname == "gb-shop");
        Assert.Equal($"{ProxmoxDeploys.AgentEntrypoint} --hold", _server.Forms.First(f => f.Call == $"PUT nodes/pve/lxc/{made.Vmid}/config").Form["entrypoint"]);
        var call = Assert.Single(fill.Calls);
        Assert.Equal((null, made.Vmid), (call.Member, call.Vmid));
        Assert.Null(call.Ref.Member);
        // Said in its log, after its agent answered and before its checks.
        var putBack = log.IndexOf("Putting the backup's data back into its volumes", StringComparison.Ordinal);
        Assert.True(putBack > log.IndexOf("Gitberth's agent answers.", StringComparison.Ordinal), log);
        Assert.True(putBack < log.IndexOf("Checking that it stays up", StringComparison.Ordinal), log);
        Assert.Null(_servers.FillOf(_appId));

        // The next deploy has nothing to put back: its container isn't held.
        var (again, _) = await DeployAsync("gitberth/shop:1");
        Assert.Equal(DeployStatus.Succeeded, again.Status);
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, _server.Forms.Last(f => f.Call.EndsWith("/config", StringComparison.Ordinal) && f.Form.ContainsKey("entrypoint")).Form["entrypoint"]);
        Assert.Single(fill.Calls);
    }

    [Fact]
    public async Task A_fill_that_fails_fails_the_deploy_in_a_sentence_and_its_app_never_starts_on_half_its_data()
    {
        using (_servers.FillNextDeploy(_appId, new Fill(fails: "Some of its data isn't in the file.")))
        {
            var (dep, _) = await DeployAsync();
            Assert.Equal(DeployStatus.Failed, dep.Status);
            Assert.Contains("The backup's data couldn't be put back into its volumes: Some of its data isn't in the file.", dep.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Its_redis_is_held_for_its_files_and_its_postgres_takes_its_dump_once_it_answers_before_the_app_is_made()
    {
        await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        var fill = new Fill(redis: true);
        Deployment dep;
        using (_servers.FillNextDeploy(_appId, fill))
            (dep, _) = await DeployAsync();

        Assert.True(dep.Status == DeployStatus.Succeeded, dep.Error);
        var postgres = GuestNamed("gb-shop--postgres");
        var redis = GuestNamed("gb-shop--redis");
        var app = GuestNamed("gb-shop");
        string Entrypoint(int vmid) => _server.Forms.First(f => f.Call == $"PUT nodes/pve/lxc/{vmid}/config" && f.Form.ContainsKey("entrypoint")).Form["entrypoint"];
        Assert.Equal(ProxmoxDeploys.AgentEntrypoint, Entrypoint(postgres.Vmid));
        Assert.Equal($"{ProxmoxDeploys.AgentEntrypoint} --hold", Entrypoint(redis.Vmid));
        Assert.Equal($"{ProxmoxDeploys.AgentEntrypoint} --hold", Entrypoint(app.Vmid));
        // Its databases first (each to its own face), then the app.
        Assert.Equal([("postgres", postgres.Vmid), ("redis", redis.Vmid), (null, app.Vmid)], fill.Calls.Select(c => (c.Member, c.Vmid)).ToList());
        Assert.Equal(["postgres", "redis", null], fill.Calls.Select(c => c.Ref.Member).ToList());
    }
}
