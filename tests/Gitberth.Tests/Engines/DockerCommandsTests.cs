using Gitberth.Docker;

namespace Gitberth.Tests.Engines;

/// <summary>
/// What Gitberth asks of an engine's command face by name (IDockerCli's calls by what they do): on Docker and Podman, each
/// is the docker command line it names, run as every docker command is (counted, and its changes Gitberth's own); and
/// the three families of command lines whose arguments are their features' own take only their own family's.
/// </summary>
public sealed class DockerCommandsTests
{
    private readonly List<string> _ran = [];

    private IDockerCli Cli() => new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
    {
        Runner = (args, _, _) =>
        {
            _ran.Add(string.Join(' ', args));
            return Task.FromResult(new ProcessResult(0, "", ""));
        },
    };

    [Fact]
    public async Task Each_call_by_name_is_the_docker_command_line_it_names()
    {
        var cli = Cli();

        await cli.LogsAsync("web", new LogsQuery(Tail: 40, Since: "2026-12-11T10:00:00Z", Timestamps: true, Follow: true));
        await cli.LogsAsync("web", new LogsQuery());
        await cli.ContainerInspectAsync(["web", "db"], "{{.Id}}");
        await cli.ContainerInspectAsync(["web"]);
        await cli.ExecLinesAsync("web", ["/bin/sh", "-c", "true"]);
        await cli.RemoveWithVolumesAsync(["a", "b"]);
        await cli.ContainerIdsAsync(["label=gitberth.helper=ports", "status=exited"]);
        await cli.PortAsync("gitberth-edge", "80/tcp");
        await cli.PullAsync("nginx:stable-alpine");
        await cli.PullAsync("shop:1", "linux/amd64");
        await cli.TagAsync("sha256:abc", "gitberth/shop/web:pin-abc");
        await cli.ImageInspectAsync("shop:1");
        await cli.SaveImageAsync("shop:1", "/data/work/ship.tar", "linux/amd64");
        await cli.SaveImageAsync("shop:1", "/data/work/ship.tar");
        await cli.NetworkInspectAsync("MediaNet", "{{.Id}}");
        await cli.NetworkConnectAsync("gitberth", "shop-web-1", "shop", lowPriority: true);
        await cli.NetworkConnectAsync("gitberth", "shop-db-1");
        await cli.NetworkDisconnectAsync("gitberth", "shop-db-1");
        await cli.RunContainerAsync(["run", "--rm", "busybox"]);
        await cli.BuildAsync(["build", "-t", "x", "."]);
        await cli.BuildAsync(["buildx", "prune", "--force"]);
        await cli.ComposeAsync(["compose", "-p", "shop", "ps"]);

        Assert.Equal(
        [
            "logs -f --timestamps --since 2026-12-11T10:00:00Z --tail 40 web",
            "logs web",
            "container inspect --format {{.Id}} web db",
            "container inspect web",
            "exec web /bin/sh -c true",
            "rm -f -v a b",
            "ps -aq --filter label=gitberth.helper=ports --filter status=exited",
            "port gitberth-edge 80/tcp",
            "pull nginx:stable-alpine",
            "pull --platform linux/amd64 shop:1",
            "tag sha256:abc gitberth/shop/web:pin-abc",
            "image inspect shop:1",
            "save --platform linux/amd64 -o /data/work/ship.tar shop:1",
            "save -o /data/work/ship.tar shop:1",
            "network inspect --format {{.Id}} MediaNet",
            "network connect --alias shop --gw-priority -1 gitberth shop-web-1",
            "network connect gitberth shop-db-1",
            "network disconnect gitberth shop-db-1",
            "run --rm busybox",
            "build -t x .",
            "buildx prune --force",
            "compose -p shop ps",
        ], _ran);
        // The ports helpers' leftovers, as HostScanner asks for them, are the line it always ran.
        Assert.Equal(HostScanHelper.LeftoverArgs, ["ps", "-aq", .. HostScanHelper.LeftoverFilters.SelectMany(f => new[] { "--filter", f })]);
    }

    [Fact]
    public async Task A_family_takes_only_its_own_command_lines()
    {
        var cli = Cli();

        Assert.Equal("run", (await Assert.ThrowsAsync<ArgumentException>(() => cli.RunContainerAsync(["rm", "-f", "web"]))).ParamName);
        Assert.Equal("build", (await Assert.ThrowsAsync<ArgumentException>(() => cli.BuildAsync(["run", "busybox"]))).ParamName);
        Assert.Equal("compose", (await Assert.ThrowsAsync<ArgumentException>(() => cli.ComposeAsync(["build", "."]))).ParamName);
        await Assert.ThrowsAsync<ArgumentException>(() => cli.RunContainerAsync([]));
        Assert.Empty(_ran);
    }
}
