using System.Net;
using System.Text.Json.Nodes;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;

namespace Gitberth.Tests.Engines.Proxmox;

/// <summary>
/// The Proxmox engine's three faces as Gitberth calls them: the API face's version, routes and answers, the command
/// face's answers as the docker command would give them, and the recreate face; and everything none of them does yet,
/// each saying so.
/// </summary>
public sealed class ProxmoxFacesTests : IDisposable
{
    private const string NotYet = "isn't available on Proxmox LXC yet.";

    private readonly ProxmoxStandIn _server = new();
    private readonly ProxmoxEngine _engine;

    public ProxmoxFacesTests()
    {
        // Time stands still: "Up About an hour" stays so.
        _engine = _server.Engine(new HeldClock());
        _server.App(101, "shop", notes: "```gitberth\n{\"Labels\":{\"gitberth.managed\":\"true\"},\"ExposedPorts\":{\"80/tcp\":{}}}\n```");
        _server.System(102, "files", running: false);
    }

    public void Dispose() => _engine.Dispose();

    private static string Id(int vmid) => vmid == 101
        ? ProxmoxText.ContainerId("pve-1", "pve", 101, "1796797335")
        : ProxmoxText.ContainerId("pve-1", "pve", vmid, $"local-lvm:vm-{vmid}-disk-0");

    [Fact]
    public async Task The_api_face_says_what_it_is()
    {
        var api = _engine.Api;

        Assert.Equal("https://pve.test:8006", api.Endpoint);
        Assert.Equal(DockerApi.NewestApi, await api.ApiVersionAsync());
        Assert.Equal("9.3.1", await api.EngineVersionAsync());
        var answer = JsonNode.Parse(await api.VersionAnswerAsync())!;
        Assert.Equal(("9.3.1", "1.56", "Proxmox VE"), (answer["Version"]!.GetValue<string>(), answer["ApiVersion"]!.GetValue<string>(), answer["Components"]![0]!["Name"]!.GetValue<string>()));
        Assert.Equal("4cbab754a7da645d", answer["Components"]![0]!["Details"]!["RepoId"]!.GetValue<string>());
        Assert.Equal(EngineKind.Docker, HomeEngine.KindOf(answer.ToJsonString()));
    }

    [Fact]
    public async Task The_api_face_answers_dockers_reads_by_their_paths()
    {
        var api = _engine.Api;

        Assert.Equal("9.3.1", JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "version"))!["Version"]!.GetValue<string>());
        Assert.Equal("pve", JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "/info"))!["Name"]!.GetValue<string>());
        Assert.Single(JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "containers/json"))!.AsArray());
        Assert.Equal(2, JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "containers/json?all=true"))!.AsArray().Count);
        Assert.Equal(2, JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "containers/json?size=false&all=1"))!.AsArray().Count);
        Assert.Single(JsonNode.Parse(await api.SendAsync(HttpMethod.Get, "containers/json?all=false"))!.AsArray());
        Assert.Equal(Id(101), JsonNode.Parse(await api.SendAsync(HttpMethod.Get, $"containers/{Uri.EscapeDataString("/shop")}/json"))!["Id"]!.GetValue<string>());

        var missing = await Assert.ThrowsAsync<DockerApiException>(() => api.SendAsync(HttpMethod.Get, "containers/nope/json"));
        Assert.Equal((404, "No such container: nope"), (missing.Status, missing.Message));
        foreach (var (method, path) in new[] { (HttpMethod.Get, "containers/a/b/json"), (HttpMethod.Get, "containers//json"), (HttpMethod.Get, "images/json"),
                     (HttpMethod.Post, "containers/shop/start"), (HttpMethod.Get, "containers/json/extra") })
            Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => api.SendAsync(method, path))).Message);
        Assert.Equal("Docker's API call POST containers/shop/start isn't available on Proxmox LXC yet.",
            (await Assert.ThrowsAsync<NotSupportedException>(() => api.SendAsync(HttpMethod.Post, "/containers/shop/start?x=1"))).Message);
    }

    // Every call of the API face it doesn't do yet.
    private static readonly Dictionary<string, Func<IDockerApi, Task>> UnsupportedApiCalls = new()
    {
        ["InspectImage"] = a => a.InspectImageAsync("busybox"),
        ["ListNetworks"] = a => a.ListNetworksAsync(),
        ["InspectNetwork"] = a => a.InspectNetworkAsync("vmbr0"),
        ["CreateNetwork"] = a => a.CreateNetworkAsync(new()),
        ["RemoveNetwork"] = a => a.RemoveNetworkAsync("n"),
        ["ConnectNetwork"] = a => a.ConnectNetworkAsync("n", "shop", new()),
        ["DisconnectNetwork"] = a => a.DisconnectNetworkAsync("n", "shop"),
        ["CreateContainer"] = a => a.CreateContainerAsync("x", new()),
        ["UpdateRestartPolicy"] = a => a.UpdateRestartPolicyAsync("shop", new()),
        ["UpdateContainer"] = a => a.UpdateContainerAsync("shop", new()),
        ["RenameContainer"] = a => a.RenameContainerAsync("shop", "x"),
        ["WaitContainer"] = a => a.WaitContainerAsync("shop"),
        ["ContainerLogs"] = a => a.ContainerLogsAsync("shop", 10),
        ["ContainerChanges"] = a => a.ContainerChangesAsync("shop"),
        ["RemoveContainer"] = a => a.RemoveContainerAsync("shop", true),
        ["ListImages"] = a => a.ListImagesAsync(),
        ["Distribution"] = a => a.DistributionAsync("busybox:1.37"),
        ["Pull"] = a =>
        {
            _ = a.PullAsync("busybox", "1.37");
            return Task.CompletedTask;
        },
        ["Auth"] = a => a.AuthAsync(new()),
        ["RemoveImage"] = a => a.RemoveImageAsync("busybox"),
        ["FollowLogs"] = a => a.FollowLogsAsync("shop", DateTime.UtcNow),
        ["Attach"] = a => a.AttachAsync("shop"),
        ["OpenTerminal"] = a => a.OpenTerminalAsync("shop", ["sh"], null, 80, 24),
        ["ResizeTerminal"] = a => a.ResizeTerminalAsync(new string('a', 64) + "." + new string('b', 64), 80, 24),
        ["ExecExitCode"] = a => a.ExecExitCodeAsync(Id(101) + "." + new string('b', 64)),
        ["BuildCache"] = a => a.BuildCacheAsync(),
        ["BuildCacheRecords"] = a => a.BuildCacheRecordsAsync(),
        ["PruneBuildCache"] = a => a.PruneBuildCacheAsync(),
        ["PruneUnusedBuildCache"] = a => a.PruneUnusedBuildCacheAsync(TimeSpan.FromDays(1)),
        ["ImagesSize"] = a => a.ImagesSizeAsync(),
        ["VolumeSize"] = a => a.VolumeSizeAsync("v"),
        ["ListVolumes"] = a => a.ListVolumesAsync(),
        ["VolumeSizes"] = a => a.VolumeSizesAsync(),
        ["ListNetworksJson"] = a => a.ListNetworksJsonAsync(),
        ["Pause"] = a => a.PauseContainerAsync("shop"),
        ["Unpause"] = a => a.UnpauseContainerAsync("shop"),
        ["CreateVolume"] = a => a.CreateVolumeAsync(new()),
        ["RemoveVolume"] = a => a.RemoveVolumeAsync("v"),
        ["GetArchive"] = a => a.GetArchiveAsync("shop", "/"),
        ["PutArchive"] = a => a.PutArchiveAsync("shop", "/", Stream.Null),
        ["SaveImages"] = a => a.SaveImagesAsync(["busybox"]),
        ["LoadImages"] = a => a.LoadImagesAsync(Stream.Null),
        ["PullImage"] = a => a.PullImageAsync("busybox", "1.37", null),
        ["RegistryDigest"] = a => a.RegistryDigestAsync("busybox:1.37"),
        ["TagImage"] = a => a.TagImageAsync("busybox", "x", "1"),
        ["Exec"] = a => a.ExecAsync("shop", ["true"], null, null, null),
        ["ImageEngine.ListImages"] = a => ((Gitberth.Images.IImageEngine)a).ListImagesAsync(default),
        ["ImageEngine.InspectImage"] = a => ((Gitberth.Images.IImageEngine)a).InspectImageAsync("busybox", default),
    };

    public static TheoryData<string> ApiCalls => [.. UnsupportedApiCalls.Keys];

    [Theory]
    [MemberData(nameof(ApiCalls))]
    public async Task What_the_api_face_doesnt_do_yet_says_so(string call)
    {
        var refused = await Assert.ThrowsAsync<NotSupportedException>(() => UnsupportedApiCalls[call](_engine.Api));

        Assert.EndsWith(NotYet, refused.Message);
        Assert.DoesNotContain(_server.Calls, c => c.StartsWith("POST", StringComparison.Ordinal));
    }

    // Every call of the recreate face it doesn't do yet.
    private static readonly Dictionary<string, Func<IContainerEngine, Task>> UnsupportedRecreateCalls = new()
    {
        ["InspectImage"] = r => r.InspectImageAsync("busybox", default),
        ["ListNetworks"] = r => r.ListNetworksAsync(default),
        ["Create"] = r => r.CreateAsync("x", new(), default),
        ["UpdateRestartPolicy"] = r => r.UpdateRestartPolicyAsync("shop", new(), default),
        ["Update"] = r => r.UpdateAsync("shop", new(), default),
        ["Rename"] = r => r.RenameAsync("shop", "x", default),
        ["Wait"] = r => r.WaitAsync("shop", default),
        ["Logs"] = r => r.LogsAsync("shop", 10, default),
        ["Changes"] = r => r.ChangesAsync("shop", default),
        ["Remove"] = r => r.RemoveAsync("shop", true, default),
        ["CreateNetwork"] = r => r.CreateNetworkAsync(new(), default),
        ["RemoveNetwork"] = r => r.RemoveNetworkAsync("n", default),
    };

    public static TheoryData<string> RecreateCalls => [.. UnsupportedRecreateCalls.Keys];

    [Theory]
    [MemberData(nameof(RecreateCalls))]
    public async Task What_the_recreate_face_doesnt_do_yet_says_so(string call)
    {
        Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => UnsupportedRecreateCalls[call](_engine.Recreate))).Message);
    }

    [Fact]
    public async Task The_recreate_face_reads_and_powers_with_engine_errors()
    {
        var recreate = _engine.Recreate;

        Assert.Equal(new EngineVersion("9.3.1", "1.56"), await recreate.VersionAsync(default));
        Assert.True((await recreate.VersionAsync(default)).AtLeast(1, 44));
        Assert.Equal(Id(102), (await recreate.InspectContainerAsync("files", default))?["Id"]?.GetValue<string>());
        Assert.Null(await recreate.InspectVolumeAsync("v", default));
        await recreate.StartAsync("files", default);
        Assert.True(_server.Guests[102].Running);
        await recreate.StopAsync(Id(102), 3, default);
        Assert.False(_server.Guests[102].Running);
    }

    [Fact]
    public async Task The_command_face_answers_as_the_docker_command_would()
    {
        var cli = _engine.Cli;

        Assert.Equal("vmbr0", cli.Network);
        Assert.Empty(await cli.GetLogOptionsAsync());
        Assert.Equal(new DockerInfo("9.3.1", null, null), await cli.GetInfoAsync());
        Assert.Equal(new DockerInfo("9.3.1", null, null), await cli.GetInfoAsync(TimeSpan.FromMinutes(1)));
        Assert.Equal(DockerApi.NewestApi, await cli.ServerApiVersionAsync());
        Assert.Empty(await cli.NetworkHostsAsync());
        cli.Expect("network", ["create"], "x").Dispose();

        var (all, error) = await cli.ListContainersAsync(managedOnly: false);
        Assert.Null(error);
        Assert.Equal(["shop", "files"], all.Select(c => c.Name));
        var shop = all[0];
        Assert.Equal(("running", "Up About an hour", "lxc", "10.1.1.121:80->80/tcp", "/docker-entrypoint.sh", Id(101)),
            (shop.State, shop.Status, shop.Image, shop.Ports, shop.Command, shop.Id));
        Assert.Equal(["shop"], (await cli.ListContainersAsync(managedOnly: true)).Containers.Select(c => c.Name));
        Assert.Equal([new PublishedPort("10.1.1.121", 80, 80, "tcp")], DockerCli.ParsePortBindings(shop.Ports));

        Assert.Empty(await cli.InspectContainersAsync([]));
        var details = await cli.InspectContainersAsync(["files", "nope", "shop"]);
        Assert.Equal(["files", "shop"], details.Select(d => d.Name));
        Assert.Equal(new ContainerState(true, "running", 0, 0, null, false), await cli.InspectStateAsync("shop"));
        Assert.Equal(new ContainerState(false, "exited", 0, 0, null, false), await cli.InspectStateAsync("files"));
        Assert.Null(await cli.InspectStateAsync("nope"));
        Assert.True(await cli.ContainerExistsAsync("shop"));
        Assert.False(await cli.ContainerExistsAsync("nope"));
        Assert.NotNull(await cli.StartedAtAsync("shop"));
        Assert.Null(await cli.StartedAtAsync("files"));
        Assert.Equal(((int?)null, "lxc"), await cli.StopSettingsAsync("shop"));
        Assert.Equal(((int?)null, ""), await cli.StopSettingsAsync("nope"));

        Assert.False(await cli.ImageExistsAsync("busybox"));
        Assert.Null(await cli.ImageLabelAsync("busybox", "x"));
        Assert.Empty(await cli.ImageLabelsAsync("busybox"));
        Assert.Empty(await cli.ImageVolumesAsync("busybox"));
        Assert.Empty(await cli.ListImageTagsAsync("busybox"));
        Assert.Empty(await cli.ListImageTagsUnderAsync("gitberth/"));
        Assert.Null(await cli.ImageIdAsync("busybox"));
        Assert.Empty(await cli.ContainersOfImageAsync("sha256:x"));
        Assert.Null(await cli.VolumeNamesAsync());
        Assert.Null(await cli.ReadContainerFileAsync("shop", "/etc/hostname"));
    }

    [Fact]
    public async Task The_command_face_starts_stops_and_restarts_as_docker_does()
    {
        var cli = _engine.Cli;
        var shop = _server.Guests[101];

        Assert.Equal(new ProcessResult(0, "shop\n", ""), await cli.StopAsync("shop", 7));
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "7", ["forceStop"] = "1" }, _server.Forms[^1].Form);
        Assert.Equal(new ProcessResult(0, "shop\n", ""), await cli.StartAsync("shop"));
        Assert.True(shop.Running);
        Assert.True((await cli.RestartAsync("shop")).Ok);

        // A container Gitberth didn't deploy: 60 s for a database, else 20.
        Assert.True((await cli.StopStandaloneAsync("shop", image => image == "lxc")).Ok);
        Assert.Equal("60", _server.Forms[^1].Form["timeout"]);
        Assert.True((await cli.StartAsync("shop")).Ok);
        Assert.True((await cli.RestartStandaloneAsync("shop", _ => false)).Ok);
        Assert.Equal("20", _server.Forms[^1].Form["timeout"]);
        Assert.True((await cli.StopStandaloneAsync("shop", _ => false)).Ok);
        Assert.Equal("20", _server.Forms[^1].Form["timeout"]);
        Assert.False(shop.Running);

        Assert.Equal(new ProcessResult(1, "", "Error response from daemon: No such container: nope"), await cli.StartAsync("nope"));
        _server.TaskExit = "command 'lxc-start -n 101' failed: exit code 1";
        Assert.Equal(new ProcessResult(1, "", "command 'lxc-start -n 101' failed: exit code 1"), await cli.StartAsync("shop"));
    }

    [Fact]
    public async Task What_the_command_face_doesnt_do_yet_fails_saying_so()
    {
        var cli = _engine.Cli;

        foreach (var result in new[]
                 {
                     await cli.RunAsync(["run", "-e", "PASSWORD=hunter2", "busybox"]),
                     await cli.ExecAsync("shop", ["true"]),
                     await cli.UpdateRestartPolicyAsync("shop", "always"),
                     await cli.RemoveAsync("shop"),
                     await cli.RenameAsync("shop", "x"),
                     await cli.LogsTailAsync("shop", 10),
                     await cli.RemoveImageAsync("busybox"),
                     await cli.PruneDanglingImagesAsync("shop"),
                     await cli.RemoveVolumeAsync("v"),
                 })
        {
            Assert.False(result.Ok);
            Assert.EndsWith(NotYet, result.StdErr);
            Assert.DoesNotContain("hunter2", result.StdErr);
        }
        Assert.Equal("docker run isn't available on Proxmox LXC yet.", (await cli.RunAsync(["run", "busybox"])).StdErr);
        Assert.Equal("docker isn't available on Proxmox LXC yet.", (await cli.RunAsync([])).StdErr);
        Assert.EndsWith(NotYet, await cli.ConnectToNetworkAsync("shop"));
        Assert.EndsWith(NotYet, await cli.AddNetworkAliasAsync("shop", "web"));
        Assert.EndsWith(NotYet, (await Assert.ThrowsAsync<NotSupportedException>(() => cli.EnsureNetworkAsync())).Message);
        Assert.DoesNotContain(_server.Calls, c => c.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_gitberth_asks_by_name_and_a_server_cant_do_yet_fails_saying_so()
    {
        // The docker commands Gitberth asks for by what they do (IDockerCli's own): a server's face answers each as it
        // answers the docker command, naming the command and never its arguments.
        IDockerCli cli = _engine.Cli;

        foreach (var (result, command) in new[]
                 {
                     (await cli.ContainerInspectAsync(["shop"], "{{.Id}}"), "docker container"),
                     (await cli.ExecLinesAsync("shop", ["sh", "-c", "PASSWORD=hunter2 true"]), "docker exec"),
                     (await cli.RemoveWithVolumesAsync(["shop"]), "docker rm"),
                     (await cli.ContainerIdsAsync(["label=gitberth.helper=ports"]), "docker ps"),
                     (await cli.PortAsync("shop", "80/tcp"), "docker port"),
                     (await cli.PullAsync("busybox", "linux/amd64"), "docker pull"),
                     (await cli.TagAsync("busybox", "x"), "docker tag"),
                     (await cli.ImageInspectAsync("busybox"), "docker image"),
                     (await cli.SaveImageAsync("busybox", "/tmp/x.tar"), "docker save"),
                     (await cli.NetworkInspectAsync("gitberth", "{{.Id}}"), "docker network"),
                     (await cli.NetworkConnectAsync("gitberth", "shop", "web", lowPriority: true), "docker network"),
                     (await cli.NetworkDisconnectAsync("gitberth", "shop"), "docker network"),
                     (await cli.RunContainerAsync(["run", "-e", "PASSWORD=hunter2", "busybox"]), "docker run"),
                     (await cli.BuildAsync(["buildx", "inspect", "gitberth-buildkit"]), "docker buildx"),
                     (await cli.ComposeAsync(["compose", "-p", "shop", "up"]), "docker compose"),
                 })
        {
            Assert.Equal($"{command} {NotYet}", result.StdErr);
            Assert.DoesNotContain("hunter2", result.StdErr);
        }
        // Its logs are its agent's (none here, for a container Gitberth didn't make).
        Assert.EndsWith(NotYet, (await cli.LogsAsync("shop", new LogsQuery(Tail: 5, Timestamps: true))).StdErr);
        Assert.DoesNotContain(_server.Calls, c => c.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_command_face_says_why_when_the_server_cant_be_read()
    {
        _server.Answer = (_, _) => ProxmoxStandIn.Fail(HttpStatusCode.ServiceUnavailable, "Service Unavailable");
        var cli = _engine.Cli;

        Assert.Equal(new DockerInfo(null, null, "Service Unavailable"), await cli.GetInfoAsync());
        Assert.Empty(await cli.InspectContainersAsync(["shop"]));
        Assert.Null(await cli.InspectStateAsync("shop"));
        Assert.False(await cli.ContainerExistsAsync("shop"));
        Assert.Equal(new ProcessResult(1, "", "Service Unavailable"), await cli.StopAsync("shop"));
    }
}
