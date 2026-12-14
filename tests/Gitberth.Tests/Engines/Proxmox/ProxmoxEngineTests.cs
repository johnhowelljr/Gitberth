using System.Net;
using System.Text.Json.Nodes;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;

namespace Gitberth.Tests.Engines.Proxmox;

/// <summary>
/// The Proxmox engine over a stand-in server: what it is and can do, its containers in Docker's shapes (IDs, names,
/// labels, state, addresses, ports), what it keeps of them and when it reads them again, inspects read live, stats from
/// one list for every container, and start, stop and restart as Proxmox's tasks.
/// </summary>
public sealed class ProxmoxEngineTests : IDisposable
{
    private const string Notes = """
        The shop.

        ```gitberth
        {"Image":"ghcr.io/acme/shop:1.4","Labels":{"gitberth.managed":"true","gitberth.app":"shop"},"ExposedPorts":{"8080/tcp":{}}}
        ```
        """;

    private readonly ProxmoxStandIn _server = new();
    private readonly HeldClock _clock = new();
    private readonly ProxmoxEngine _engine;

    public ProxmoxEngineTests() => _engine = _server.Engine(_clock);

    public void Dispose() => _engine.Dispose();

    private static string AppId(int vmid) => ProxmoxText.ContainerId("pve-1", "pve", vmid, "1796797335");

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private int Count(string call) => _server.Calls.Count(c => c == call);

    [Fact]
    public async Task It_is_a_proxmox_lxc_engine_that_claims_only_what_gitberth_does_there()
    {
        Assert.Equal("pve-1", _engine.Id);
        Assert.Equal("Rack", _engine.Name);
        Assert.Equal(EngineKind.ProxmoxLxc, _engine.Kind);
        // Its CPUs and memory can't be changed through it yet, nor snapshots taken: not claimed until they can. Gitberth
        // deploys there, through its deploys face (Docker's own create body isn't taken there).
        Assert.Equal(EngineCan.OwnLanAddress | EngineCan.Creates, _engine.Can);
        await Assert.ThrowsAsync<NotSupportedException>(() => _engine.Recreate.UpdateAsync("x", new System.Text.Json.Nodes.JsonObject(), CancellationToken.None));
        Assert.Equal(_engine.Can, await _engine.ReadCanAsync());
        Assert.NotNull(_engine.Deploys);
        Assert.Same(_engine.Deploys, ((IEngine)_engine).Deploys);
        await Assert.ThrowsAsync<NotSupportedException>(() => _engine.Recreate.CreateAsync("x", new System.Text.Json.Nodes.JsonObject(), CancellationToken.None));
        Assert.Equal("https://pve.test:8006/#v1:0:=lxc%2F101", _engine.ConsoleUrl(101));
        Assert.Equal(new ProxmoxServer("pve-1", "Rack", "pve.test:8006", "pve", "local", "local-lvm", "vmbr0", 9000, 9099), _engine.Server);
        Assert.Same(_engine.Containers, _engine.Api.Containers);

        using var made = ProxmoxEngine.Of(ProxmoxStandIn.Row("pve-7", "Other"), ProxmoxStandIn.Secret, _server);
        Assert.Equal(("pve-7", "Other", "pve.test:8006"), (made.Id, made.Name, made.Client.Address));
        Assert.Equal("9.3.1", await made.Api.EngineVersionAsync());
    }

    [Fact]
    public async Task A_server_before_proxmox_ve_9_1_makes_no_app_containers_once_its_version_is_read()
    {
        _server.Version = "8.4.1";
        // Until its version is read it's taken for one that does, as nothing waits on it; what must be right asks.
        Assert.True(_engine.Can.HasFlag(EngineCan.Creates));
        Assert.Equal(EngineCan.OwnLanAddress, await _engine.ReadCanAsync());
        Assert.Equal(EngineCan.OwnLanAddress, _engine.Can);

        foreach (var (version, creates) in new[] { ("9.0.11", false), ("9.1.0", true), ("10.0.2", true) })
        {
            _server.Version = version;
            using var other = _server.Engine(id: "pve-2");
            Assert.Equal(creates, (await other.ReadCanAsync()).HasFlag(EngineCan.Creates));
        }
        // A server that can't say: taken for one that does (what's made there asks again).
        _server.Answer = (_, call) => call.StartsWith("GET version", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;
        using var silent = _server.Engine(id: "pve-3");
        Assert.True((await silent.ReadCanAsync()).HasFlag(EngineCan.Creates));
    }

    [Fact]
    public async Task Its_containers_are_listed_in_dockers_shape()
    {
        _server.App(101, "shop", notes: Notes);
        _server.System(102, "files", running: false, tags: "media;nas");
        _server.Guests[103] = new ProxmoxStandIn.Guest(103) { Type = "qemu", Status = "running", Config = { ["hostname"] = "windows" } };
        _server.App(104, "base", running: false).Template = true;

        var list = await _engine.Api.ListContainersAsync();

        Assert.Equal(["shop", "files"], list.Select(c => c.Name));
        var shop = list[0];
        Assert.Equal(AppId(101), shop.Id);
        Assert.Equal("ghcr.io/acme/shop:1.4", shop.Image);
        Assert.Equal("running", shop.State);
        Assert.Equal("Up About an hour", shop.Status);
        Assert.Equal("/docker-entrypoint.sh", shop.Command);
        Assert.Equal(new Dictionary<string, string>
        {
            ["gitberth.managed"] = "true", ["gitberth.app"] = "shop", ["proxmox.vmid"] = "101", ["proxmox.node"] = "pve", ["proxmox.tags"] = "gitberth",
        }, shop.Labels);
        Assert.Equal(new NetworkPort("10.1.1.121", 8080, 8080, "tcp"), Assert.Single(shop.Ports));
        Assert.Equal("vmbr0", shop.NetworkMode);
        var network = Assert.Single(shop.Networks);
        Assert.Equal(("vmbr0", "10.1.1.121", "BC:24:11:DA:AA:01"), (network.Network, network.IpAddress, network.MacAddress));
        Assert.Equal(["shop"], network.DnsNames);

        var files = list[1];
        // Older than Proxmox's creation times: its root disk makes its ID.
        Assert.Equal(ProxmoxText.ContainerId("pve-1", "pve", 102, "local-lvm:vm-102-disk-0"), files.Id);
        Assert.Equal(("lxc", "exited", "Exited (0)", "/sbin/init"), (files.Image, files.State, files.Status, files.Command));
        Assert.Equal("media;nas", files.Labels["proxmox.tags"]);
        Assert.Empty(files.Ports);
        var fixedCard = Assert.Single(files.Networks);
        Assert.Null(fixedCard.IpAddress);
        Assert.Equal("10.1.2.102", fixedCard.FixedAddress);

        Assert.Equal([AppId(101)], (await _engine.Api.ListRunningAsync()).Select(c => c.Id));
        Assert.Equal(["shop", "files"], (await _engine.Api.ListAllAsync()).Select(c => c.Name));
        Assert.Equal(2, (await ((Gitberth.Images.IImageEngine)_engine.Api).ListContainersAsync(default)).Count);
        Assert.Equal(2, (await _engine.Recreate.ListContainersAsync(default)).Count);
        Assert.Equal(["shop", "files"], (await _engine.Containers.ListAsync(TimeSpan.Zero)).Select(c => c.Name));
        Assert.Equal(["shop", "files"], (await _engine.Containers.ListWithNetworksAsync(TimeSpan.Zero)).Select(c => c.Name));
    }

    [Fact]
    public async Task A_stopped_app_container_shows_its_ports_unpublished()
    {
        _server.App(101, "shop", running: false, notes: Notes);

        var shop = Assert.Single(await _engine.Api.ListContainersAsync());

        Assert.Equal(new NetworkPort(null, 8080, null, "tcp"), Assert.Single(shop.Ports));
        var (listed, error) = await _engine.Cli.ListContainersAsync(managedOnly: false);
        Assert.Null(error);
        Assert.Equal("8080/tcp", Assert.Single(listed).Ports);
    }

    [Fact]
    public async Task Containers_that_share_a_host_name_are_named_by_their_number_too()
    {
        _server.App(101, "web");
        _server.App(102, "web");
        _server.App(103, "db");

        Assert.Equal(["web-101", "web-102", "db"], (await _engine.Api.ListAllAsync()).Select(c => c.Name));
        Assert.Equal(AppId(102), (await _engine.Api.InspectContainerAsync("web-102"))?["Id"]?.GetValue<string>());
        Assert.Null(await _engine.Api.InspectContainerAsync("web"));
    }

    [Fact]
    public async Task A_container_in_a_state_thats_neither_running_nor_stopped_is_created()
    {
        _server.App(105, "odd", running: false).Unread = true;
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc/105/status/current" ? ProxmoxStandIn.Data(new JsonObject { ["status"] = "unknown" }) : null;

        var odd = Assert.Single(await _engine.Api.ListAllAsync());
        Assert.Equal(("created", "Created"), (odd.State, odd.Status));
        Assert.Equal("created", (await _engine.Api.InspectContainerAsync("odd"))?["State"]?["Status"]?.GetValue<string>());
    }

    [Fact]
    public async Task A_container_without_a_creation_time_or_a_root_disk_is_known_by_its_number()
    {
        var bare = _server.System(107, "bare");
        bare.Config.Remove("rootfs");

        Assert.Equal(ProxmoxText.ContainerId("pve-1", "pve", 107, ""), Assert.Single(await _engine.Api.ListAllAsync()).Id);
    }

    [Fact]
    public async Task A_stopped_app_containers_inspect_has_its_ports_unpublished()
    {
        _server.App(101, "shop", running: false, notes: Notes);

        var inspect = (await _engine.Api.InspectContainerAsync("shop"))!;

        Assert.Equal("""{"8080/tcp":null}""", inspect["NetworkSettings"]!["Ports"]!.ToJsonString());
        Assert.Equal("""{"8080/tcp":{}}""", inspect["Config"]!["ExposedPorts"]!.ToJsonString());
    }

    [Fact]
    public async Task A_container_proxmox_hasnt_read_yet_is_read_live()
    {
        _server.App(105, "fresh", running: false).Unread = true;

        var fresh = Assert.Single(await _engine.Api.ListAllAsync());

        Assert.Equal(("fresh", "exited"), (fresh.Name, fresh.State));
        Assert.Contains("GET nodes/pve/lxc/105/status/current", _server.Calls);
    }

    [Fact]
    public async Task A_container_proxmox_knows_little_of_yet_is_named_and_sized_from_its_configuration()
    {
        var guest = _server.App(106, "", running: false);
        guest.Unread = true;
        guest.Config["memory"] = 256;
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc/106/status/current" ? ProxmoxStandIn.Data(new JsonObject { ["status"] = "stopped" }) : null;

        var inspect = (await _engine.Api.InspectContainerAsync("CT106"))!;

        Assert.Equal("/CT106", inspect["Name"]?.GetValue<string>());
        Assert.Equal(256L * 1024 * 1024, inspect["HostConfig"]?["Memory"]?.GetValue<long>());
    }

    [Fact]
    public async Task Whats_kept_of_a_container_is_read_again_when_its_row_says_it_changed_or_its_old()
    {
        var shop = _server.App(101, "shop");
        await _engine.Api.ListAllAsync();
        await _engine.Api.ListAllAsync();
        Assert.Equal(1, Count("GET nodes/pve/lxc/101/config"));
        Assert.Equal(1, Count("GET nodes/pve/lxc/101/interfaces"));
        Assert.Equal(2, Count("GET cluster/resources?type=vm"));

        // Its tags changed: its row says so.
        shop.Config["tags"] = "gitberth;prod";
        await _engine.Api.ListAllAsync();
        Assert.Equal(2, Count("GET nodes/pve/lxc/101/config"));
        Assert.Equal(1, Count("GET nodes/pve/lxc/101/interfaces"));

        // Kept a while, then read again.
        _clock.Advance(ProxmoxEngine.KeepDetails + TimeSpan.FromSeconds(1));
        await _engine.Api.ListAllAsync();
        Assert.Equal(3, Count("GET nodes/pve/lxc/101/config"));
        Assert.Equal(2, Count("GET nodes/pve/lxc/101/interfaces"));
    }

    [Fact]
    public async Task Its_addresses_are_read_again_until_it_has_one_and_after_it_restarted()
    {
        var shop = _server.App(101, "shop");
        shop.Address = null;
        await _engine.Api.ListAllAsync();
        await _engine.Api.ListAllAsync();
        Assert.Equal(2, Count("GET nodes/pve/lxc/101/interfaces"));

        shop.Address = "10.1.1.77";
        Assert.Equal("10.1.1.77", (await _engine.Api.ListContainersAsync()).Single().Networks.Single().IpAddress);
        await _engine.Api.ListAllAsync();
        Assert.Equal(3, Count("GET nodes/pve/lxc/101/interfaces"));

        // It restarted (its uptime went back), and may have a new address.
        shop.Uptime = 5;
        shop.Address = "10.1.1.78";
        Assert.Equal("10.1.1.78", (await _engine.Api.ListContainersAsync()).Single().Networks.Single().IpAddress);
        Assert.Equal(4, Count("GET nodes/pve/lxc/101/interfaces"));
    }

    [Fact]
    public async Task A_container_that_goes_while_its_read_is_left_out()
    {
        _server.App(101, "shop");
        _server.App(102, "gone");
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc/102/config"
            ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "Configuration file 'nodes/pve/lxc/102.conf' does not exist")
            : null;

        Assert.Equal(["shop"], (await _engine.Api.ListAllAsync()).Select(c => c.Name));

        _server.Answer = (_, call) => call == "GET nodes/pve/lxc/102/status/current"
            ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "Configuration file 'nodes/pve/lxc/102.conf' does not exist")
            : null;
        _server.Guests[102].Unread = true;
        Assert.Equal(["shop"], (await _engine.Api.ListAllAsync()).Select(c => c.Name));
    }

    [Fact]
    public async Task A_failure_to_read_the_list_is_proxmoxs_own_words_on_every_face()
    {
        _server.Answer = (_, call) => call.StartsWith("GET cluster/resources", StringComparison.Ordinal)
            ? ProxmoxStandIn.Fail(HttpStatusCode.Forbidden, "Permission check failed (/, Sys.Audit)")
            : null;

        Assert.Equal(403, (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.ListAllAsync())).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<EngineException>(() => _engine.Recreate.ListContainersAsync(default))).Status);
        var (list, error) = await _engine.Cli.ListContainersAsync(managedOnly: false);
        Assert.Empty(list);
        Assert.Equal("Permission check failed (/, Sys.Audit)", error);
    }

    [Fact]
    public async Task An_inspect_finds_a_container_by_its_id_a_start_of_it_or_its_name_and_reads_it_live()
    {
        _server.App(101, "shop", notes: Notes);
        var id = AppId(101);

        foreach (var key in new[] { id, id[..12], id[..1], "shop", "/shop", $" {id} " })
            Assert.Equal(id, (await _engine.Api.InspectContainerAsync(key))?["Id"]?.GetValue<string>());

        // Each read its state, configuration and addresses live.
        Assert.Equal(6, Count("GET nodes/pve/lxc/101/status/current"));
        Assert.Equal(7, Count("GET nodes/pve/lxc/101/config"));
        Assert.Null(await _engine.Api.InspectContainerAsync("nope"));
        Assert.Null(await _engine.Api.InspectContainerAsync(""));
        Assert.Null(await _engine.Api.InspectContainerAsync("zz"));
        Assert.Null(await _engine.Recreate.InspectContainerAsync("nope", default));
    }

    [Fact]
    public void A_start_of_an_id_that_two_share_finds_neither()
    {
        ProxmoxContainer With(string id, string name, int vmid) => new(id, name, "pve", vmid, "running", 0, null, null, null,
            new ProxmoxConfig(null), ProxmoxNotes.None, [], [], 0);
        var all = new[] { With("abc1" + new string('0', 60), "one", 1), With("abc2" + new string('0', 60), "two", 2) };

        Assert.Null(ProxmoxEngine.Match(all, "abc"));
        Assert.Equal("one", ProxmoxEngine.Match(all, "abc1")?.Name);
        Assert.Equal("two", ProxmoxEngine.Match(all, "two")?.Name);
    }

    [Fact]
    public async Task A_container_that_goes_before_its_live_read_isnt_there()
    {
        _server.App(101, "shop");
        await _engine.Api.ListAllAsync();
        _server.Answer = (_, call) => call == "GET nodes/pve/lxc/101/status/current"
            ? ProxmoxStandIn.Fail(HttpStatusCode.InternalServerError, "Configuration file 'nodes/pve/lxc/101.conf' does not exist")
            : null;

        Assert.Null(await _engine.Api.InspectContainerAsync("shop"));
    }

    [Fact]
    public async Task An_inspect_is_dockers_shape()
    {
        _server.App(101, "shop", notes: Notes);
        var started = Now - TimeSpan.FromSeconds(3600);

        var inspect = (await _engine.Api.InspectContainerAsync("shop"))!;

        Assert.Equal(AppId(101), Str(inspect, "Id"));
        Assert.Equal("/shop", Str(inspect, "Name"));
        Assert.Equal("2026-12-09T06:22:15.0000000Z", Str(inspect, "Created"));
        Assert.Equal("/docker-entrypoint.sh nginx -g 'daemon off;'", Str(inspect, "Path"));
        var state = inspect["State"]!;
        Assert.Equal(("running", true, 1_665_714, 0), (Str(state, "Status"), state["Running"]!.GetValue<bool>(), state["Pid"]!.GetValue<int>(), state["ExitCode"]!.GetValue<int>()));
        Assert.Equal(started.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"), Str(state, "StartedAt"));
        Assert.Equal("0001-01-01T00:00:00Z", Str(state, "FinishedAt"));
        var host = inspect["HostConfig"]!;
        Assert.Equal("no", Str(host["RestartPolicy"], "Name"));
        Assert.Equal(536_870_912L, host["Memory"]!.GetValue<long>());
        Assert.Equal(1_000_000_000L, host["NanoCpus"]!.GetValue<long>());
        Assert.Equal("""{"8080/tcp":[{"HostIp":"","HostPort":"8080"}]}""", host["PortBindings"]!.ToJsonString());
        var config = inspect["Config"]!;
        Assert.Equal(("shop", "ghcr.io/acme/shop:1.4", "/srv"), (Str(config, "Hostname"), Str(config, "Image"), Str(config, "WorkingDir")));
        Assert.Equal("""["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin","NGINX_VERSION=1.29.3"]""", config["Env"]!.ToJsonString());
        Assert.Equal(["/docker-entrypoint.sh nginx -g 'daemon off;'"], config["Cmd"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Null(config["Entrypoint"]);
        Assert.Equal("""{"8080/tcp":{}}""", config["ExposedPorts"]!.ToJsonString());
        Assert.Equal("shop", Str(config["Labels"], "gitberth.app"));
        var network = inspect["NetworkSettings"]!;
        Assert.Equal("""{"8080/tcp":[{"HostIp":"10.1.1.121","HostPort":"8080"}]}""", network["Ports"]!.ToJsonString());
        Assert.Equal(("10.1.1.121", "BC:24:11:DA:AA:01"), (Str(network, "IPAddress"), Str(network, "MacAddress")));
        var card = network["Networks"]!["vmbr0"]!;
        Assert.Equal(("10.1.1.121", 24, "fe80::be24:11ff:feda:aa01", ""), (Str(card, "IPAddress"), card["IPPrefixLen"]!.GetValue<int>(), Str(card, "GlobalIPv6Address"), Str(card, "Gateway")));
        Assert.Null(card["IPAMConfig"]);

        // Gitberth's own reading of an inspect reads it right.
        var details = Assert.Single(DockerCli.ParseContainerDetails(new JsonArray(inspect.DeepClone()).ToJsonString()));
        Assert.Equal(("shop", "ghcr.io/acme/shop:1.4", true, "no", 536_870_912L, 1.0), (details.Name, details.Image, details.Running, details.RestartPolicy, details.MemoryLimit, details.Cpus));
        Assert.Equal(new PortBinding(null, 8080, 8080, "tcp"), Assert.Single(details.Ports));
        Assert.Equal(new ExposedPort(8080, "tcp"), Assert.Single(details.Exposed));
        Assert.Equal("10.1.1.121", Assert.Single(details.Networks).IpAddress);
        Assert.Contains(new KeyValuePair<string, string>("NGINX_VERSION", "1.29.3"), details.Env);
    }

    [Fact]
    public async Task A_stopped_system_containers_inspect_has_its_settings_and_no_address()
    {
        var files = _server.System(102, "files", running: false);
        files.Config["net1"] = "name=eth1,bridge=vmbr0,hwaddr=BC:24:11:00:02:02,ip=dhcp";
        files.Config["net2"] = "name=eth2,hwaddr=BC:24:11:00:02:03,ip=manual";
        files.Config["unprivileged"] = 0;

        var inspect = (await _engine.Api.InspectContainerAsync("files"))!;

        Assert.Equal("0001-01-01T00:00:00Z", Str(inspect, "Created"));
        Assert.Equal("/sbin/init", Str(inspect, "Path"));
        Assert.Equal(("exited", false, 0), (Str(inspect["State"], "Status"), inspect["State"]!["Running"]!.GetValue<bool>(), inspect["State"]!["Pid"]!.GetValue<int>()));
        Assert.Equal("0001-01-01T00:00:00Z", Str(inspect["State"], "StartedAt"));
        Assert.Equal("unless-stopped", Str(inspect["HostConfig"]!["RestartPolicy"], "Name"));
        Assert.Equal(2_000_000_000L, inspect["HostConfig"]!["NanoCpus"]!.GetValue<long>());
        Assert.Null(inspect["Config"]!["Cmd"]);
        Assert.Equal("", Str(inspect["Config"], "WorkingDir"));
        Assert.Equal("{}", inspect["NetworkSettings"]!["Ports"]!.ToJsonString());
        var networks = inspect["NetworkSettings"]!["Networks"]!.AsObject();
        Assert.Equal(["vmbr0", "vmbr0-net1", "net2"], networks.Select(n => n.Key));
        Assert.Equal(("", "10.1.0.1", "10.1.2.102"), (Str(networks["vmbr0"], "IPAddress"), Str(networks["vmbr0"], "Gateway"), Str(networks["vmbr0"]!["IPAMConfig"], "IPv4Address")));
        Assert.Equal("BC:24:11:00:01:02", Str(networks["vmbr0"], "MacAddress"));
        Assert.Equal("vmbr0", Str(inspect["HostConfig"], "NetworkMode"));
    }

    [Fact]
    public async Task A_container_without_a_network_card_is_on_none()
    {
        var bare = _server.System(102, "bare", running: false);
        bare.Config.Remove("net0");

        var inspect = (await _engine.Api.InspectContainerAsync("bare"))!;

        Assert.Equal("none", Str(inspect["HostConfig"], "NetworkMode"));
        Assert.Equal("", Str(inspect["NetworkSettings"], "IPAddress"));
        Assert.Equal("", Str(inspect["NetworkSettings"], "MacAddress"));
    }

    [Fact]
    public async Task Its_start_holds_while_it_runs_and_its_stop_shows_once_gitberth_stopped_it()
    {
        var shop = _server.App(101, "shop");
        _server.Lag = true;
        _server.Refresh();
        var first = await StartedAsync();
        Assert.Equal(Now - TimeSpan.FromHours(1), first);

        // Eight seconds on: Proxmox's list still says what it read then, and the live reading is to the second. The same start.
        _clock.Advance(TimeSpan.FromSeconds(8));
        shop.Uptime += 8;
        Assert.Equal(first, (await _engine.ListAsync(default)).Single().StartedAt);
        Assert.Equal(first, await StartedAsync());

        // It restarted.
        shop.Uptime = 10;
        Assert.Equal(Now - TimeSpan.FromSeconds(10), await StartedAsync());
        _server.Lag = false;

        await _engine.Api.StopContainerAsync("shop", 5);
        var stoppedAt = Now;
        _clock.Advance(TimeSpan.FromMinutes(2));
        var inspect = (await _engine.Api.InspectContainerAsync("shop"))!;
        Assert.Equal(stoppedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"), Str(inspect["State"], "FinishedAt"));
        Assert.Equal("Exited (0) 2 minutes ago", (await _engine.Api.ListAllAsync()).Single().Status);
        Assert.Null(await _engine.Cli.StartedAtAsync("shop"));

        async Task<DateTime> StartedAsync() => (await _engine.Cli.StartedAtAsync("shop")) ?? throw new InvalidOperationException("Not running.");
    }

    [Fact]
    public async Task Stats_come_from_one_list_for_every_container()
    {
        var shop = _server.App(101, "shop");
        _server.App(102, "cart");
        await _engine.Api.ListAllAsync();
        var lists = Count("GET cluster/resources?type=vm");

        var first = await _engine.Api.GetStatsAsync(AppId(101));
        var other = await _engine.Api.GetStatsAsync(AppId(102));

        // The list just read is the readings' too.
        Assert.Equal(lists, Count("GET cluster/resources?type=vm"));
        Assert.Equal(new StatsReading(0, 41_943_040, 536_870_912, new NetCounters(1_000, 2_000), Now), first);
        Assert.Equal(first, other);

        // Ten seconds on, at a quarter of its one CPU: two and a half seconds of CPU time.
        _clock.Advance(TimeSpan.FromSeconds(10));
        shop.Uptime += 10;
        Assert.Equal(2_500_000_000UL, (await _engine.Api.GetStatsAsync(AppId(101))).CpuNanos);
        _clock.Advance(TimeSpan.FromSeconds(10));
        shop.Uptime += 10;
        shop.Cpu = -0.0001;
        Assert.Equal(2_500_000_000UL, (await _engine.Api.GetStatsAsync(AppId(101))).CpuNanos);

        // It restarted: its counter starts again, as Docker's do.
        _clock.Advance(TimeSpan.FromSeconds(10));
        shop.Uptime = 3;
        Assert.Equal(0UL, (await _engine.Api.GetStatsAsync(AppId(101))).CpuNanos);
    }

    [Fact]
    public async Task A_stats_reading_by_name_finds_it_and_a_stopped_one_reads_nothing()
    {
        _server.App(101, "shop", running: false);

        var reading = await _engine.Api.GetStatsAsync("shop");

        Assert.Equal(new StatsReading(0, 0, 536_870_912, null), reading);
        Assert.True(Gitberth.Health.ContainerStatsCollector.IsPlaceholder(reading));
        Assert.Null(await _engine.Recreate.MemoryUsageAsync("shop", default));
        Assert.Equal(404, (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.GetStatsAsync("nope"))).Status);
    }

    [Fact]
    public async Task A_stats_reading_of_one_that_went_is_not_found()
    {
        _server.App(101, "shop");
        await _engine.Api.ListAllAsync();
        _server.Guests.Remove(101);
        _clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(404, (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.GetStatsAsync(AppId(101)))).Status);
        Assert.Null(await _engine.Recreate.MemoryUsageAsync(AppId(101), default));
    }

    [Fact]
    public async Task Start_stop_and_restart_are_proxmoxs_tasks()
    {
        var shop = _server.App(101, "shop", running: false);

        await _engine.Api.StartContainerAsync("shop");
        Assert.True(shop.Running);
        // One that runs already counts as started.
        await _engine.Api.StartContainerAsync("shop");
        await _engine.Recreate.StartAsync(AppId(101), default);
        Assert.Equal(1, Count("POST nodes/pve/lxc/101/status/start"));

        await _engine.Api.StopContainerAsync("shop", 5);
        Assert.False(shop.Running);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "5", ["forceStop"] = "1" }, _server.Forms[^1].Form);
        // One not running counts as stopped.
        await _engine.Api.StopContainerAsync("shop", 5);
        Assert.Equal(1, Count("POST nodes/pve/lxc/101/status/shutdown"));

        await _engine.Recreate.StartAsync("shop", default);
        await _engine.Recreate.StopAsync("shop", 0, default);
        Assert.Equal(1, Count("POST nodes/pve/lxc/101/status/stop"));

        await _engine.Recreate.StartAsync("shop", default);
        await _engine.Recreate.StopAsync("shop", -1, default);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "600", ["forceStop"] = "0" }, _server.Forms[^1].Form);

        // A restart of a stopped one starts it; of a running one, reboots it.
        Assert.True((await _engine.Cli.RestartAsync("shop")).Ok);
        Assert.True(shop.Running);
        Assert.True((await _engine.Cli.RestartAsync("shop")).Ok);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "20" }, _server.Forms[^1].Form);
        Assert.Equal(1, Count("POST nodes/pve/lxc/101/status/reboot"));

        Assert.Equal(404, (await Assert.ThrowsAsync<EngineException>(() => _engine.Recreate.StartAsync("nope", default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<EngineException>(() => _engine.Recreate.StopAsync("nope", 1, default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.StartContainerAsync("nope"))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.StopContainerAsync("nope", 1))).Status);
    }

    [Fact]
    public async Task A_restart_that_never_kills_waits_as_long_as_a_stop_would()
    {
        _server.App(101, "shop");
        var shop = await _engine.FindAsync("shop", default);

        await _engine.RestartAsync(shop!, -1, default);

        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "600" }, _server.Forms[^1].Form);
    }

    [Fact]
    public async Task A_container_gitberth_changed_is_read_live_until_proxmox_has_caught_up()
    {
        var shop = _server.App(101, "shop", running: false);
        _server.Lag = true;
        _server.Refresh();
        _engine.Containers.StartedFollowing();
        var mark = _engine.Containers.Mark;

        await _engine.Api.StartContainerAsync("shop");

        // What's kept is stale, and the container reads running though Proxmox's list still says stopped.
        Assert.NotEqual(mark, _engine.Containers.Mark);
        Assert.Equal("running", (await _engine.Api.ListAllAsync()).Single().State);
        Assert.Contains("GET nodes/pve/lxc/101/status/current", _server.Calls);

        // Once Proxmox has caught up, its list is enough.
        _clock.Advance(ProxmoxEngine.LiveAfterChange + TimeSpan.FromSeconds(1));
        _server.Refresh();
        var live = Count("GET nodes/pve/lxc/101/status/current");
        Assert.Equal("running", (await _engine.Api.ListAllAsync()).Single().State);
        Assert.Equal(live, Count("GET nodes/pve/lxc/101/status/current"));
        _engine.Containers.StoppedFollowing();
        Assert.True(shop.Running);
    }

    [Fact]
    public async Task A_change_proxmox_refused_says_why_and_still_reads_the_container_again()
    {
        _server.App(101, "shop", running: false);
        _server.TaskExit = "command 'lxc-start -n 101' failed: exit code 1";
        _engine.Containers.StartedFollowing();
        var mark = _engine.Containers.Mark;

        var refused = await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.StartContainerAsync("shop"));

        Assert.Equal((500, "command 'lxc-start -n 101' failed: exit code 1"), (refused.Status, refused.Message));
        Assert.NotEqual(mark, _engine.Containers.Mark);
        _server.TaskExit = "OK";
        await _engine.Api.StartContainerAsync("shop");
        _server.TaskExit = "it wouldn't stop";
        await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.StopContainerAsync("shop", 1));
        await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.StopContainerAsync("shop", 0));
        Assert.Equal("Up Less than a second", (await _engine.Api.ListAllAsync()).Single().Status);
        _engine.Containers.StoppedFollowing();
    }

    [Fact]
    public async Task The_version_is_asked_once_and_again_after_a_failure()
    {
        var fail = true;
        _server.Answer = (_, call) => call == "GET version" && fail ? ProxmoxStandIn.Fail(HttpStatusCode.ServiceUnavailable, "Service Unavailable") : null;

        Assert.Equal(503, (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.EngineVersionAsync())).Status);
        fail = false;
        Assert.Equal("9.3.1", await _engine.Api.EngineVersionAsync());
        Assert.Equal("9.3.1", (await _engine.Recreate.VersionAsync(default)).Version);
        Assert.Equal(2, Count("GET version"));
    }

    [Fact]
    public async Task Its_host_is_its_node()
    {
        _server.App(101, "shop");
        _server.System(102, "files", running: false);

        var info = await _engine.Api.InfoAsync();

        Assert.Equal(("pve-1", "pve", 20, 33_396_486_144L, "9.3.1"), (Str(info, "ID"), Str(info, "Name"), info["NCPU"]!.GetValue<int>(), info["MemTotal"]!.GetValue<long>(), Str(info, "ServerVersion")));
        Assert.Equal((2, 1, 1), (info["Containers"]!.GetValue<int>(), info["ContainersRunning"]!.GetValue<int>(), info["ContainersStopped"]!.GetValue<int>()));
        Assert.Equal(new DockerHostInfo("pve", 20, 33_396_486_144UL, "9.3.1"), await _engine.Api.GetHostInfoAsync());
        Assert.Equal(new EngineHost(20, 33_396_486_144L), await _engine.Recreate.HostAsync(default));
    }

    [Fact]
    public async Task Its_host_is_the_first_node_when_its_own_isnt_listed_and_none_when_there_are_none()
    {
        _server.Nodes[0]["node"] = "other";
        Assert.Equal("other", (await _engine.Api.GetHostInfoAsync()).Name);

        _server.Nodes[0]["maxcpu"] = 0;
        Assert.Null(await _engine.Recreate.HostAsync(default));

        _server.Nodes.Clear();
        Assert.Equal("Proxmox at pve.test:8006 lists no nodes.", (await Assert.ThrowsAsync<DockerApiException>(() => _engine.Api.InfoAsync())).Message);
        Assert.Null(await _engine.Recreate.HostAsync(default));
    }

    [Fact]
    public async Task Its_memory_use_is_its_readings()
    {
        _server.App(101, "shop");

        Assert.Equal(41_943_040UL, await _engine.Recreate.MemoryUsageAsync("shop", default));
    }

    private static string Str(JsonNode? node, string name) => node?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
}
