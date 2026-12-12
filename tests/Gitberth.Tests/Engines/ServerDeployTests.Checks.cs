using System.Globalization;
using System.Net;
using System.Reflection;
using Gitberth.Data;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Tests.Engines.Proxmox;

namespace Gitberth.Tests.Engines;

/// <summary>
/// A server deploy's checks of what it made (M5b, M6b): the new container's and its database's ports are waited for, and one
/// that never opens, or gets no address on the LAN, fails the deploy in a sentence; its release command's end is read from
/// its agent (one that ran at an earlier start, or none); and the deploy's own checks ask the new container's agent itself,
/// with the app's key.
/// </summary>
public sealed partial class ServerDeployTests
{
    [Fact]
    public async Task A_new_container_and_its_database_are_waited_for_until_they_open_their_ports()
    {
        await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        // Each port is closed the first time it's tried.
        var tried = new HashSet<int>();
        _pipeline.Accepts = (_, port) =>
        {
            lock (tried) return Task.FromResult(!tried.Add(port));
        };

        var (dep, log) = await DeployAsync();

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Says(log, "Waiting for its Redis to open port 6379 at ");
        Says(log, "Waiting for it to open port 8080…");
    }

    [Fact]
    public async Task A_new_container_that_never_opens_its_port_or_gets_no_address_fails_its_deploy_in_a_sentence()
    {
        _pipeline.ListenWait = TimeSpan.FromMilliseconds(50);
        _pipeline.Accepts = (_, _) => Task.FromResult(false);
        var (closed, log) = await DeployAsync();
        Assert.Equal(DeployStatus.Failed, closed.Status);
        Says(closed.Error + log, "The new container didn't open port 8080 within 0 seconds.");

        // No address on the LAN: the app's container's, then its database's.
        _pipeline.Accepts = (_, _) => Task.FromResult(true);
        _pipeline.AgentWait = TimeSpan.FromMilliseconds(50);
        _pipeline.DatabaseWait = TimeSpan.FromMilliseconds(50);
        _server.Answer = (_, call) => call.EndsWith("/interfaces", StringComparison.Ordinal) ? ProxmoxStandIn.Data(null) : null;
        var (noAddress, noAddressLog) = await DeployAsync();
        Assert.Equal(DeployStatus.Failed, noAddress.Status);
        Says(noAddress.Error + noAddressLog, "The new container got no address on the LAN within 0 seconds.");

        await AddDatabaseAsync(DatabaseKind.Redis, "REDIS_URL");
        var (noDatabase, noDatabaseLog) = await DeployAsync();
        _server.Answer = null;
        Assert.Equal(DeployStatus.Failed, noDatabase.Status);
        Says(noDatabase.Error + noDatabaseLog, "got no address on the LAN within 0 seconds.");
        Says(noDatabaseLog, "went again, with its volume: the next deploy makes it anew.");
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname == "gb-shop--redis");
    }

    [Fact]
    public async Task A_release_command_that_ran_at_an_earlier_start_is_said_and_one_the_agent_ran_none_of_fails_the_deploy()
    {
        await ChangeAppAsync(a => (a.ReleaseCommand, a.ReleaseTimeoutMinutes) = ("./migrate", 5));
        // It ran at an earlier start: what it printed last, without a newline, is said too.
        _release = from => new DeployPipeline.ReleaseState("ran", 0, null, from + 9, "migrated."u8.ToArray());
        var (ran, log) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, ran.Status);
        Says(log, "migrated.");
        Says(log, "Its release command ran at an earlier start of the new container.");

        _release = from => new DeployPipeline.ReleaseState("none", null, null, from, []);
        var (none, noneLog) = await DeployAsync("gitberth/shop:1");
        // It went back to the one that ran.
        Assert.Equal(DeployStatus.RolledBack, none.Status);
        Says(none.Error + noneLog, "Gitberth's agent in the new container ran no release command, so its app wasn't checked.");
    }

    [Fact]
    public async Task The_deploys_own_checks_ask_the_new_containers_agent_with_the_apps_key()
    {
        static T Of<T>(string name) where T : Delegate =>
            (T)Delegate.CreateDelegate(typeof(T), typeof(DeployPipeline).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!);
        var ask = Of<Func<string, string, CancellationToken, Task<DeployPipeline.AgentAnswer>>>("AskAgentAsync");
        var release = Of<Func<string, string, long, CancellationToken, Task<DeployPipeline.ReleaseState?>>>("AskReleaseAsync");
        // The agent at an address of the loopback's own, on the agents' port, as a container's is on the LAN.
        var address = "127.0.0." + Random.Shared.Next(20, 250).ToString(CultureInfo.InvariantCulture);
        using var agent = new AgentStandIn(at: new IPEndPoint(IPAddress.Parse(address), DockerApi.AgentPort));

        Assert.True((await ask(address, AgentStandIn.Key, default)).Answers);
        var state = await release(address, AgentStandIn.Key, 0, default);
        Assert.Equal(("none", 0L), (state!.State, state.Next));

        // Another key isn't answered.
        Assert.False((await ask(address, new string('f', 64), default)).Answers);
        Assert.Null(await release(address, new string('f', 64), 0, default));
    }

    [Fact]
    public async Task A_volume_another_app_has_too_keeps_an_app_off_its_server_and_a_server_that_doesnt_answer_says_nothing_yet()
    {
        // Its volume, as Docker names it, is another app's too.
        await ChangeAppAsync(a => a.Volumes.Single().Source = "files-data");
        await using (var db = _db.CreateDbContext())
        {
            db.Apps.Add(new AppDefinition { Name = "Shop files", Slug = "shop-files", Owner = "acme", Repo = "files", Volumes = [new VolumeMount { Source = "data", Target = "/data" }] });
            await db.SaveChangesAsync();
        }
        Assert.Equal("The volume gb-shop-files-data is Shop files's too, and two apps can't share a volume on Rack: give Shop one of its own.",
            await _pipeline.WhyNotOnServerAsync(_appId));

        // Its own again; its server doesn't list its containers now: nothing to say yet (its deploy reads them again).
        await ChangeAppAsync(a => a.Volumes.Single().Source = "data");
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc" ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "the node is busy") : null;
        Assert.Null(await _pipeline.WhyNotOnServerAsync(_appId));
        _server.Answer = null;
    }

    [Fact]
    public async Task An_app_from_a_local_image_ships_the_one_this_host_has_and_fails_when_its_gone()
    {
        await ChangeAppAsync(a =>
        {
            a.Source = Gitberth.Apps.AppSource.Local;
            a.ImageRef = "gitberth/shop:2";
        });
        var (dep, log) = await DeployAsync(build: true);
        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        Says(log, "==> Using gitberth/shop:2, from this host");

        await ChangeAppAsync(a => a.ImageRef = "gitberth/gone:1");
        var (gone, goneLog) = await DeployAsync(build: true);
        Assert.NotEqual(DeployStatus.Succeeded, gone.Status);
        Says(gone.Error + goneLog, "gitberth/gone:1 isn't on this host any more.");
    }
}
