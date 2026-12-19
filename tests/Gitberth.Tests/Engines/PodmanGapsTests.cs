using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Apps;
using Gitberth.Components.Apps;
using Gitberth.Deploy;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Engines;
using Gitberth.Health;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests.Engines;

/// <summary>
/// What works on rootful Podman as it does on Docker (M5b): the edge's DNS, the stats helper on cgroupfs, buildx's builder
/// (Gitberth's own, on its network, its cache in Settings › Disk), builds FROM an image only this host has, familiar image
/// names. Each as Docker had it where the engine is Docker.
/// </summary>
public sealed class PodmanGapsTests
{
    private static readonly IReadOnlyDictionary<string, string> NoLabels = new Dictionary<string, string>();

    // A docker CLI that answers from the test's table and keeps every command it ran.
    private static (DockerCli Cli, List<string> Ran) Cli(Func<IReadOnlyList<string>, ProcessResult> answer)
    {
        var ran = new List<string>();
        var cli = new DockerCli(new GitberthOptions { DataDir = Path.GetTempPath() })
        {
            Runner = (args, _, _) =>
            {
                lock (ran) ran.Add(string.Join(' ', args));
                return Task.FromResult(answer(args));
            },
        };
        return (cli, ran);
    }

    private static ProcessResult Ok(string output = "") => new(0, output, "");

    private static ProcessResult Failed(string error) => new(1, "", error);

    // ---- 1. The edge's DNS ----

    private static EdgeSite Site() => new("shop.example.com", null, "http://gb-shop:3000",
        VercelRouting.Parse("""{"rewrites":[{"source":"/api/:path*","destination":"https://api.example.com/:path*"}]}"""));

    [Fact]
    public void The_edge_looks_names_up_at_dockers_dns_unless_its_given_its_networks()
    {
        const string Docker = "resolver 127.0.0.11 ipv6=off valid=5s;";
        var asBefore = NginxRouting.EdgeConfig([Site()]);
        // The http block's, for the apps; a rewrite to another site is looked up by Gitberth (RewriteTargets), never by the
        // edge, on either engine.
        Assert.Equal(1, CountOf(asBefore, Docker));
        Assert.Equal(0, CountOf(asBefore, "resolver 1.1.1.1"));

        var podman = NginxRouting.EdgeConfig([Site()], "10.89.0.1");
        Assert.Equal(1, CountOf(podman, "resolver 10.89.0.1 ipv6=off valid=5s;"));
        Assert.Equal(0, CountOf(podman, "resolver 1.1.1.1"));
        Assert.DoesNotContain("127.0.0.11", podman);
        Assert.Equal(asBefore, podman.Replace("10.89.0.1", "127.0.0.11"));
        Assert.Contains("resolver [fd00::1] ipv6=off valid=5s;", NginxRouting.EdgeConfig([Site()], "fd00::1"));
    }

    private static int CountOf(string text, string part) => (text.Length - text.Replace(part, "").Length) / part.Length;

    [Fact]
    public async Task On_podman_the_edges_dns_is_its_networks_gateway_read_once_a_while_and_dockers_otherwise()
    {
        var (cli, ran) = Cli(args => args is ["network", "inspect", ..] ? Ok("fd00:1::1 10.89.0.1 \n") : Failed("not expected"));
        var podman = new EdgeService(TestEngines.PodmanHome(cli), null!, new GitberthOptions { DataDir = Path.GetTempPath() }, NullLogger<EdgeService>.Instance);

        Assert.Equal("10.89.0.1", await podman.DnsAsync());
        Assert.Equal("10.89.0.1", await podman.DnsAsync());
        Assert.Equal(["network inspect --format {{range .IPAM.Config}}{{.Gateway}} {{end}} gitberth"], ran);

        // Docker: its own DNS, and nothing asked.
        var (dockerCli, dockerRan) = Cli(_ => Failed("not expected"));
        var docker = new EdgeService(TestEngines.Home(cli: dockerCli), null!, new GitberthOptions { DataDir = Path.GetTempPath() }, NullLogger<EdgeService>.Instance);
        Assert.Equal(NginxRouting.DockerDns, await docker.DnsAsync());
        Assert.Empty(dockerRan);

        // A network that can't be read: Docker's address, so the configuration still takes; asked again next time.
        var (brokenCli, brokenRan) = Cli(_ => Failed("Error: network gitberth not found"));
        var broken = new EdgeService(TestEngines.PodmanHome(brokenCli), null!, new GitberthOptions { DataDir = Path.GetTempPath() }, NullLogger<EdgeService>.Instance);
        Assert.Equal(NginxRouting.DockerDns, await broken.DnsAsync());
        Assert.Equal(NginxRouting.DockerDns, await broken.DnsAsync());
        Assert.Equal(2, brokenRan.Count);
        Assert.Equal("10.88.0.1", EdgeService.GatewayOf("10.88.0.1"));
        Assert.Equal("fd00::1", EdgeService.GatewayOf(" fd00::1 "));
        Assert.Null(EdgeService.GatewayOf(" \n"));
    }

    // ---- 2. The stats helper on cgroupfs ----

    [Fact]
    public async Task The_stats_helper_reads_podmans_cgroupfs_containers_and_never_its_monitors()
    {
        // The helper's own shell, find and awk, as the Linux runner has them (Gitberth's image is Debian's).
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("gitberth-cgroups-").FullName;
        try
        {
            string Id(char c) => new(c, 64);
            void Cgroup(string path, long usage)
            {
                var dir = Path.Combine(root, path);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "cpu.stat"), $"usage_usec {usage}\nuser_usec 1\n");
                File.WriteAllText(Path.Combine(dir, "memory.current"), "2048\n");
                File.WriteAllText(Path.Combine(dir, "memory.stat"), "anon 1\ninactive_file 512\n");
                File.WriteAllText(Path.Combine(dir, "memory.max"), "max\n");
                File.WriteAllText(Path.Combine(dir, "cgroup.procs"), "");
            }
            File.WriteAllText(Path.Combine(root, "cgroup.controllers"), "cpu memory\n");
            Cgroup($"system.slice/docker-{Id('a')}.scope", 100);
            Cgroup($"docker/{Id('b')}", 200);
            Cgroup($"libpod_parent/libpod-{Id('c')}", 300);
            Cgroup($"machine.slice/libpod-{Id('d')}.scope", 400);
            Cgroup($"machine.slice/libpod-conmon-{Id('d')}.scope", 9);
            Cgroup("libpod_parent/conmon", 9);

            var script = StatsHelper.Script.Replace("/sys/fs/cgroup", root, StringComparison.Ordinal);
            var r = await ProcessRunner.RunAsync("sh", ["-c", script, "sh", "1", "0", "5000", StatsHelper.Hex, StatsHelper.Awk]);

            Assert.True(r.Ok, r.StdErr);
            var lines = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.StartsWith("C ", StringComparison.Ordinal)).Order().ToList();
            Assert.Equal(
            [
                $"C {Id('a')} 100 2048 512 max -", $"C {Id('b')} 200 2048 512 max -", $"C {Id('c')} 300 2048 512 max -", $"C {Id('d')} 400 2048 512 max -",
            ], lines);
            Assert.EndsWith("Z", r.StdOut.Trim());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- 3. buildx's builder ----

    [Fact]
    public void Buildxs_builder_is_gitberths_own_by_its_name_and_says_what_it_is()
    {
        Assert.True(HostScanHelper.IsHelper(NoLabels, EngineBuilds.BuildxBuilder));
        Assert.True(HostScanHelper.IsHelper(NoLabels, "/" + EngineBuilds.BuildxBuilder));
        Assert.False(HostScanHelper.IsHelper(NoLabels, "buildx_buildkit_shop0"));
        Assert.False(HostScanHelper.IsHelper(NoLabels, null));
        Assert.True(HostScanHelper.IsHelper(new Dictionary<string, string> { [HostScanHelper.Label] = "ports" }, "anything"));
        Assert.Equal(HostScanHelper.BuildxBuilderWhat, HostScanHelper.What(NoLabels, EngineBuilds.BuildxBuilder));
        Assert.Equal(StatsHelper.What, HostScanHelper.What(new Dictionary<string, string> { [HostScanHelper.Label] = StatsHelper.Kind }, EngineBuilds.BuildxBuilder));
        Assert.Equal(Services.ContainerRole.Helper, Services.ContainerService.RoleOf(
            new ContainerSummary(EngineBuilds.BuildxBuilder, "running", "Up 2 hours", "moby/buildkit:buildx-stable-1", "", NoLabels), new Dictionary<string, Services.NavApp>(), self: null));
        Assert.Equal("buildx_buildkit_default_state", EngineBuilds.BuildxBuilderVolume);
    }

    [Fact]
    public async Task On_podman_buildxs_builder_is_made_when_its_missing_and_joins_gitberths_network_once()
    {
        var made = false;
        var joined = false;
        var (cli, ran) = Cli(args => args switch
        {
            ["container", "inspect", ..] or ["inspect", ..] when !made => Failed("Error: no such object: \"buildx_buildkit_default\""),
            ["container", "inspect", ..] or ["inspect", ..] => Ok(joined ? """{"podman":{},"gitberth":{}}""" : """{"podman":{"IPAddress":"10.88.0.2"}}"""),
            ["buildx", "inspect", "--bootstrap"] => Ok(Made()),
            ["network", "connect", "gitberth", "buildx_buildkit_default"] => Ok(Joined()),
            _ => Failed("not expected: " + string.Join(' ', args)),
        });
        string Made()
        {
            made = true;
            return "Name: default\nDriver: docker-container\n";
        }
        string Joined()
        {
            joined = true;
            return "";
        }

        Assert.Null(await EngineBuilds.JoinBuilderAsync(cli, "gitberth", CancellationToken.None));
        Assert.Equal(4, ran.Count);
        Assert.Contains("buildx inspect --bootstrap", ran);
        Assert.Contains("network connect gitberth buildx_buildkit_default", ran);
        // On it already: looked at, nothing changed.
        ran.Clear();
        Assert.Null(await EngineBuilds.JoinBuilderAsync(cli, "gitberth", CancellationToken.None));
        Assert.Single(ran);

        // Podman's words when it can't, for the deploy's log.
        var (refusing, _) = Cli(args => args is ["network", ..] ? Failed("Error response from daemon: network gitberth not found") : Ok("""{"podman":{}}"""));
        Assert.Equal("Error response from daemon: network gitberth not found", await EngineBuilds.JoinBuilderAsync(refusing, "gitberth", CancellationToken.None));
        Assert.False(EngineBuilds.OnNetwork("not json", "gitberth"));
    }

    [Fact]
    public async Task Buildxs_builders_cache_is_shown_pruned_by_age_and_cleared_on_podman_and_never_asked_for_on_docker()
    {
        var removed = false;
        var (cli, ran) = Cli(args => args switch
        {
            ["container", "inspect", ..] or ["inspect", ..] => removed ? Failed("no such container") : Ok("true\n"),
            ["rm", "-f", "-v", "buildx_buildkit_default"] => Ok(Remove()),
            ["volume", "rm", ..] => Ok(),
            ["buildx", "prune", ..] => Ok("Total: 1.2GB"),
            _ => Failed("not expected: " + string.Join(' ', args)),
        });
        string Remove()
        {
            removed = true;
            return "";
        }
        var podman = new BuildxBuilderCache(TestEngines.PodmanHome(cli), NullLogger<BuildxBuilderCache>.Instance);

        // Its volume's size comes from the engine's API, which this one doesn't answer: unknown, not an error.
        Assert.Equal(new BuildxBuilderStatus(true, true, null), await podman.StatusAsync(CancellationToken.None));
        Assert.NotNull(await podman.CleanAsync(TimeSpan.FromDays(7), CancellationToken.None));
        Assert.Contains("buildx prune --force --filter until=168h", ran);
        Assert.Equal(["buildx", "prune", "--force"], BuildxBuilderCache.PruneArgs(null));
        var cleared = await podman.ClearAsync(CancellationToken.None);
        Assert.True(cleared!.Removed);
        Assert.Contains("rm -f -v buildx_buildkit_default", ran);
        Assert.Contains("volume rm buildx_buildkit_default_state", ran);
        // Gone: nothing to prune, nothing more to clear.
        Assert.Null(await podman.CleanAsync(null, CancellationToken.None));
        Assert.Null(await podman.ClearAsync(CancellationToken.None));

        var (dockerCli, dockerRan) = Cli(_ => Failed("not expected"));
        var docker = new BuildxBuilderCache(TestEngines.Home(cli: dockerCli), NullLogger<BuildxBuilderCache>.Instance);
        Assert.Null(await docker.StatusAsync(CancellationToken.None));
        Assert.Null(await docker.CleanAsync(null, CancellationToken.None));
        Assert.Null(await docker.ClearAsync(CancellationToken.None));
        Assert.Empty(dockerRan);
    }

    // ---- 7. FROM an image only this host has ----

    [Fact]
    public void A_base_no_registry_has_is_read_from_buildkits_words_and_named_as_the_frontend_looks_it_up()
    {
        // Podman 6.2.1 with buildx 0.39.1, FROM m5b/a1 (built on the host).
        const string Said = "#2 ERROR: pull access denied, repository does not exist or may require authorization\n"
            + "ERROR: failed to build: failed to solve: m5b/a1: failed to resolve source metadata for docker.io/m5b/a1:latest: pull access denied, repository does not exist or may require authorization: server message: insufficient_scope: authorization failed";
        Assert.Equal("docker.io/m5b/a1:latest", EngineBuilds.MissingBase(Said));
        Assert.Null(EngineBuilds.MissingBase("ERROR: failed to solve: process \"/bin/sh -c npm ci\" did not complete successfully: exit code: 1"));
        Assert.Equal("localhost:5000/x:1", EngineBuilds.MissingBase("failed to resolve source metadata for localhost:5000/x:1: not found"));

        Assert.Equal("m5b/a1", EngineBuilds.BaseContextName("docker.io/m5b/a1:latest"));
        Assert.Equal("busybox:1.37", EngineBuilds.BaseContextName("docker.io/library/busybox:1.37"));
        Assert.Equal("gitberth/shop:1a2b3c4", EngineBuilds.BaseContextName("docker.io/gitberth/shop:1a2b3c4"));
        Assert.Equal(["--build-context", "m5b/a1=oci-layout:///data/work/dep-3/build/bases/0/layout"],
            EngineBuilds.BaseContext("m5b/a1", "/data/work/dep-3/build/bases/0/layout"));
    }

    [Fact]
    public async Task An_image_saved_with_docker_save_becomes_an_oci_layout_with_its_own_layers_and_config()
    {
        var work = Directory.CreateTempSubdirectory("gitberth-layout-").FullName;
        try
        {
            // docker save's archive as Podman writes it: manifest.json, the config, each layer an uncompressed tar.
            var source = Path.Combine(work, "source");
            Directory.CreateDirectory(source);
            var config = """{"architecture":"amd64","os":"linux","rootfs":{"type":"layers","diff_ids":[]}}"""u8.ToArray();
            byte[] one = [.. "layer one"u8], two = [0x1f, 0x8b, 8, 0, 1, 2, 3];
            File.WriteAllBytes(Path.Combine(source, "f900.json"), config);
            File.WriteAllBytes(Path.Combine(source, "5a9b.tar"), one);
            File.WriteAllBytes(Path.Combine(source, "2523.tar"), two);
            File.WriteAllText(Path.Combine(source, "manifest.json"), """[{"Config":"f900.json","RepoTags":["docker.io/m5b/a1:latest"],"Layers":["5a9b.tar","2523.tar"]}]""");
            var (cli, ran) = Cli(args =>
            {
                if (args is not ["save", "-o", var file, "docker.io/m5b/a1:latest"]) return Failed("not expected");
                TarFile.CreateFromDirectory(source, file, includeBaseDirectory: false);
                return Ok();
            });

            var layout = await OciLayout.SaveAsync(cli, "docker.io/m5b/a1:latest", Path.Combine(work, "bases", "0"), CancellationToken.None);

            string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert.Equal("""{"imageLayoutVersion":"1.0.0"}""", File.ReadAllText(Path.Combine(layout, "oci-layout")));
            var index = JsonNode.Parse(File.ReadAllText(Path.Combine(layout, "index.json")))!;
            var entry = index["manifests"]![0]!;
            Assert.Equal("docker.io/m5b/a1:latest", (string)entry["annotations"]!["org.opencontainers.image.ref.name"]!);
            var manifestBytes = File.ReadAllBytes(Path.Combine(layout, "blobs", "sha256", ((string)entry["digest"]!)[7..]));
            Assert.Equal((string)entry["digest"]!, Digest(manifestBytes));
            var manifest = JsonNode.Parse(manifestBytes)!;
            Assert.Equal((Digest(config), "application/vnd.oci.image.config.v1+json"), ((string)manifest["config"]!["digest"]!, (string)manifest["config"]!["mediaType"]!));
            Assert.Equal(
                [(Digest(one), "application/vnd.oci.image.layer.v1.tar", 9L), (Digest(two), "application/vnd.oci.image.layer.v1.tar+gzip", 7L)],
                manifest["layers"]!.AsArray().Select(l => ((string)l!["digest"]!, (string)l["mediaType"]!, (long)l["size"]!)));
            foreach (var blob in new[] { config, one, two })
                Assert.Equal(blob, File.ReadAllBytes(Path.Combine(layout, "blobs", "sha256", Digest(blob)[7..])));
            // Only the layout is left: the archive and its unpacked copy went.
            Assert.Equal(["layout"], Directory.GetFileSystemEntries(Path.Combine(work, "bases", "0")).Select(Path.GetFileName));
            Assert.Single(ran);

            var (failing, _) = Cli(_ => Failed("Error: docker.io/m5b/a2:latest: image not known"));
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => OciLayout.SaveAsync(failing, "docker.io/m5b/a2:latest", Path.Combine(work, "bases", "1"), CancellationToken.None));
            Assert.Equal("docker save docker.io/m5b/a2:latest failed: Error: docker.io/m5b/a2:latest: image not known", refused.Message);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public async Task Dockers_older_archive_is_made_an_oci_image_archive_for_a_server_and_an_oci_one_is_left_as_it_is()
    {
        var work = Directory.CreateTempSubdirectory("gitberth-oci-").FullName;
        try
        {
            // docker save through Podman 6.2.1's Docker API: Docker's older archive, each layer a folder with its layer.tar, a
            // config, manifest.json and repositories, and no OCI layout, which a Proxmox server can't start a container from.
            var source = Path.Combine(work, "podman");
            Directory.CreateDirectory(Path.Combine(source, "aa11"));
            var config = """{"architecture":"amd64","os":"linux","rootfs":{"type":"layers","diff_ids":[]}}"""u8.ToArray();
            var layer = "layer one"u8.ToArray();
            File.WriteAllBytes(Path.Combine(source, "f900.json"), config);
            File.WriteAllBytes(Path.Combine(source, "aa11", "layer.tar"), layer);
            File.WriteAllText(Path.Combine(source, "aa11", "VERSION"), "1.0");
            File.WriteAllText(Path.Combine(source, "manifest.json"), """[{"Config":"f900.json","RepoTags":["gitberth/shop:7"],"Layers":["aa11/layer.tar"]}]""");
            File.WriteAllText(Path.Combine(source, "repositories"), "{}");
            var file = Path.Combine(work, "ship-7.tar");
            TarFile.CreateFromDirectory(source, file, includeBaseDirectory: false);

            Assert.True(await OciLayout.MakeOciArchiveAsync(file, "gitberth/shop:7", CancellationToken.None));

            string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
            var names = new List<string>();
            using (var reader = new TarReader(File.OpenRead(file)))
                while (reader.GetNextEntry() is { } entry)
                    names.Add(entry.Name.TrimEnd('/'));
            Assert.Contains("oci-layout", names);
            Assert.Contains("index.json", names);
            Assert.Contains("blobs/sha256/" + Digest(config), names);
            Assert.Contains("blobs/sha256/" + Digest(layer), names);
            Assert.DoesNotContain(names, n => n.EndsWith("layer.tar", StringComparison.Ordinal) || n is "manifest.json" or "repositories");
            Assert.False(Directory.Exists(file + ".oci"));

            // One that's an OCI layout already (Docker 25 and later save one) is shipped as it is.
            var oci = File.ReadAllBytes(file);
            Assert.False(await OciLayout.MakeOciArchiveAsync(file, "gitberth/shop:7", CancellationToken.None));
            Assert.Equal(oci, File.ReadAllBytes(file));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public async Task A_layer_listed_twice_in_docker_saves_manifest_still_makes_a_layout()
    {
        var work = Directory.CreateTempSubdirectory("gitberth-layout-").FullName;
        try
        {
            // Podman's docker save names each layer's file by its digest, so a layer an image has twice is listed twice (seen
            // on Podman 6.2.1); an older archive gives each layer a folder, and the second of two the same a link to the first's.
            var archive = Path.Combine(work, "archive");
            Directory.CreateDirectory(Path.Combine(archive, "b2"));
            File.WriteAllBytes(Path.Combine(archive, "f900.json"), """{"architecture":"amd64","os":"linux","rootfs":{"type":"layers","diff_ids":[]}}"""u8.ToArray());
            File.WriteAllBytes(Path.Combine(archive, "5a9b.tar"), "layer one"u8.ToArray());
            File.WriteAllBytes(Path.Combine(archive, "77aa.tar"), "layer two"u8.ToArray());
            File.CreateSymbolicLink(Path.Combine(archive, "b2", "layer.tar"), "../5a9b.tar");
            File.WriteAllText(Path.Combine(archive, "manifest.json"),
                """[{"Config":"f900.json","RepoTags":["docker.io/m5b/a1:latest"],"Layers":["5a9b.tar","77aa.tar","5a9b.tar","b2/layer.tar"]}]""");
            var layout = Path.Combine(work, "layout");

            await OciLayout.FromArchiveAsync(archive, layout, "docker.io/m5b/a1:latest", CancellationToken.None);

            string Digest(string text) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            var index = JsonNode.Parse(File.ReadAllText(Path.Combine(layout, "index.json")))!;
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(layout, "blobs", "sha256", ((string)index["manifests"]![0]!["digest"]!)[7..])))!;
            Assert.Equal([(Digest("layer one"), 9L), (Digest("layer two"), 9L), (Digest("layer one"), 9L), (Digest("layer one"), 9L)],
                manifest["layers"]!.AsArray().Select(l => ((string)l!["digest"]!, (long)l["size"]!)));
            Assert.Equal("layer one", File.ReadAllText(Path.Combine(layout, "blobs", "sha256", Digest("layer one")[7..])));

            // A file the manifest names that isn't in the archive is still a broken archive.
            var broken = Path.Combine(work, "broken");
            Directory.CreateDirectory(broken);
            File.WriteAllText(Path.Combine(broken, "c.json"), "{}");
            File.WriteAllText(Path.Combine(broken, "manifest.json"), """[{"Config":"c.json","Layers":["0000.tar"]}]""");
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => OciLayout.FromArchiveAsync(broken, Path.Combine(work, "broken-layout"), "x", CancellationToken.None));
            Assert.Equal("docker save's archive has no 0000.tar", refused.Message);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void Podmans_own_name_for_a_base_asked_for_by_a_short_name_is_under_localhost()
    {
        // podman build and podman tag name m5b/base:1 localhost/m5b/base:1, and so does docker load an archive that names it so.
        Assert.Equal("localhost/m5b/base:1", EngineBuilds.PodmansLocalName("docker.io/m5b/base:1"));
        Assert.Equal("localhost/base:latest", EngineBuilds.PodmansLocalName("docker.io/library/base"));
        Assert.Equal("localhost/busybox:1.37", EngineBuilds.PodmansLocalName("docker.io/library/busybox:1.37"));
        // Another registry's keeps its own name, and a digest names one image wherever it is.
        Assert.Null(EngineBuilds.PodmansLocalName("ghcr.io/acme/base:1"));
        Assert.Null(EngineBuilds.PodmansLocalName("localhost:5000/base:1"));
        Assert.Null(EngineBuilds.PodmansLocalName("docker.io/m5b/base@sha256:" + new string('a', 64)));
    }

    // ---- 4. Familiar image names ----

    [Fact]
    public void The_settings_show_an_image_as_docker_writes_it_and_keep_what_was_stored_unless_its_changed()
    {
        var loaded = new ContainerSettings { Image = "docker.io/library/redis:8" };
        var draft = ContainerSettingsDraft.From(loaded);

        Assert.Equal("redis:8", draft.Image);
        Assert.Equal("docker.io/library/redis:8", draft.ToSettings().Image);
        draft.Image = "redis:8.2";
        Assert.Equal("redis:8.2", draft.ToSettings().Image);
        draft.UndoImage();
        Assert.Equal(("redis:8", "docker.io/library/redis:8"), (draft.Image, draft.ToSettings().Image));
        Assert.Equal("nginx:1.27", ContainerSettingsDraft.From(new ContainerSettings { Image = "nginx:1.27" }).Image);
    }
}
