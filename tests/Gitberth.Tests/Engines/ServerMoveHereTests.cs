using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Deploy;
using Gitberth.Docker;
using Gitberth.Engines;

namespace Gitberth.Tests.Engines;

/// <summary>
/// This host's side of a move (<see cref="HomeMoveHere"/>), over a stand-in Docker: what it reads, stops, starts, names,
/// removes and fills, and why not in a sentence when Docker says no. A move from a server asks nothing of this host
/// (<see cref="NoHere"/>), and a move's fill says what it couldn't copy.
/// </summary>
public sealed class ServerMoveHereTests
{
    private readonly BackupTestEngine _backup = new();
    private readonly List<string> _cli = [];

    // The docker CLI as this host answers it: gb-shop does what it's asked; the rest say why not.
    private ProcessResult Run(IReadOnlyList<string> a)
    {
        lock (_cli) _cli.Add(string.Join(' ', a));
        return a switch
        {
            ["stop", "-t", _, "gb-shop"] => new ProcessResult(0, "", ""),
            ["stop", "-t", _, _] => new ProcessResult(1, "", "Error response from daemon: cannot stop container\n"),
            ["start", "gb-shop"] => new ProcessResult(0, "", ""),
            ["start", _] => new ProcessResult(1, "", "Error: it exited at once\n"),
            ["tag", _, "gitberth/shop:moved"] => new ProcessResult(0, "", ""),
            ["tag", _, _] => new ProcessResult(1, "", "Error: invalid reference format\n"),
            ["rm", "-f", "gb-shop"] => new ProcessResult(0, "", ""),
            ["rm", "-f", _] => new ProcessResult(1, "", "Error: removal in progress\n"),
            ["container", "inspect", "--format", "{{.Id}}", "gb-stuck"] => new ProcessResult(0, "abc\n", ""),
            ["container", "inspect", ..] => new ProcessResult(1, "", "Error: No such container"),
            ["volume", "rm", "gb-shop-data"] => new ProcessResult(0, "", ""),
            ["volume", "rm", "gb-gone"] => new ProcessResult(1, "", "Error: No such volume: gb-gone"),
            ["volume", "rm", _] => new ProcessResult(1, "", "Error: volume is in use\n"),
            _ => new ProcessResult(1, "", "unknown command " + string.Join(' ', a)),
        };
    }

    private HomeMoveHere Here(GitberthOptions? options = null)
    {
        // Its API: gb-shop and gb-stuck run, gb-down doesn't, nothing else is here.
        var api = new EngineAnswers((_, path, _) => Task.FromResult(path switch
        {
            "/containers/gb-shop/json" or "/containers/gb-stuck/json" => EngineAnswers.Json("""{"Id":"abc","State":{"Running":true}}"""),
            "/containers/gb-down/json" => EngineAnswers.Json("""{"Id":"def","State":{"Running":false}}"""),
            _ => EngineAnswers.Error(HttpStatusCode.NotFound, "No such container"),
        }));
        var cli = new DockerCli(options ?? new GitberthOptions { DataDir = Path.GetTempPath() }) { Runner = (a, _, _) => Task.FromResult(Run(a)) };
        return new HomeMoveHere(TestEngines.Home(api: api.Api(), cli: cli, backup: _backup), options);
    }

    [Fact]
    public async Task It_reads_stops_starts_names_and_removes_through_docker_and_says_why_not_in_a_sentence()
    {
        var here = Here();
        Assert.Equal("abc", (string?)(await here.InspectAsync("gb-shop", default))?["Id"]);
        Assert.Null(await here.InspectAsync("gb-gone", default));
        Assert.True(await here.RunningAsync("gb-shop", default));
        Assert.False(await here.RunningAsync("gb-down", default));
        Assert.False(await here.RunningAsync("gb-gone", default));
        _backup.AddImage("sha256:" + new string('a', 64), "acme/shop:2");
        Assert.NotNull(await here.InspectImageAsync("acme/shop:2", default));
        Assert.Null(await here.InspectImageAsync("acme/nope:1", default));

        // A stop that fails while it still runs is a failure; one that's down already isn't.
        await here.StopAsync("gb-shop", 20, default);
        var stuck = await Assert.ThrowsAsync<InvalidOperationException>(() => here.StopAsync("gb-stuck", 20, default));
        Assert.Equal("gb-stuck didn't stop here: Error response from daemon: cannot stop container", stuck.Message);
        await here.StopAsync("gb-down", 20, default);
        Assert.Contains("stop -t 20 gb-shop", _cli);

        // Null when done, else why not.
        Assert.Null(await here.StartAsync("gb-shop", default));
        Assert.Equal("gb-down didn't start here: Error: it exited at once", await here.StartAsync("gb-down", default));
        Assert.Null(await here.TagAsync("sha256:aaaa", "gitberth/shop:moved", default));
        Assert.Equal("The image it runs couldn't be named shop:bad here: Error: invalid reference format", await here.TagAsync("sha256:aaaa", "shop:bad", default));
        Assert.Null(await here.RemoveAsync("gb-shop", default));
        Assert.Equal("Docker didn't remove gb-stuck: Error: removal in progress", await here.RemoveAsync("gb-stuck", default));
        // One Docker didn't remove because it isn't there is gone.
        Assert.Null(await here.RemoveAsync("gb-gone", default));
        Assert.Null(await here.RemoveVolumeAsync("gb-shop-data", default));
        Assert.Null(await here.RemoveVolumeAsync("gb-gone", default));
        Assert.Equal("Docker didn't remove the volume gb-used: Error: volume is in use", await here.RemoveVolumeAsync("gb-used", default));
    }

    [Fact]
    public async Task It_reads_files_and_runs_commands_in_containers_here_and_knows_its_volumes_and_the_ones_a_move_made()
    {
        var here = Here();
        _backup.AddContainer("gb-shop", "acme/shop:2", "sha256:" + new string('a', 64), volumes: ["gb-shop-data:/data"]);
        _backup.AddVolume("gb-shop-data", "the shop's files");
        _backup.Volumes["gb-shop-moved"] = new JsonObject
        {
            ["Name"] = "gb-shop-moved", ["Labels"] = new JsonObject { ["gitberth.app"] = "shop", [ServerMove.MovedLabel] = "41" },
        };
        _backup.Volumes["gb-other-moved"] = new JsonObject
        {
            ["Name"] = "gb-other-moved", ["Labels"] = new JsonObject { ["gitberth.app"] = "other", [ServerMove.MovedLabel] = "42" },
        };

        Assert.True(await here.VolumeExistsAsync("gb-shop-data", default));
        Assert.False(await here.VolumeExistsAsync("gb-nope", default));
        Assert.Equal(["gb-shop-moved"], await here.MovedVolumesAsync("shop", default));

        await using (var files = await here.FilesAsync("gb-shop", "/data", default))
        {
            using var copy = new MemoryStream();
            await files.CopyToAsync(copy);
            Assert.Equal(_backup.Files["gb-shop-data"], copy.ToArray());
        }
        using var dump = new MemoryStream();
        var dumped = await here.ExecAsync("gb-shop", ["pg_dump", "-Fc", "-d", "shop"], null, dump, default);
        Assert.True(dumped.Ok);
        // The dump as the engine wrote it, whole: the database's name, then what it holds.
        Assert.StartsWith("PGDMP shop\nholds: shop\nINSERT INTO orders VALUES (1, 'row-7f3a');\n", Encoding.UTF8.GetString(dump.ToArray()), StringComparison.Ordinal);
        Assert.EndsWith("INSERT INTO orders VALUES (301, 'note 0');\n", Encoding.UTF8.GetString(dump.ToArray()), StringComparison.Ordinal);
        var loaded = await here.LoadAsync("gb-shop", ["psql"], null, new MemoryStream("SELECT 1;"u8.ToArray()), default);
        Assert.Contains("role \"postgres\" already exists", loaded.StdErr, StringComparison.Ordinal);
        Assert.Contains(_backup.Calls, c => c == "exec gb-shop psql");
    }

    [Fact]
    public async Task An_image_is_pulled_only_when_it_isnt_here_and_what_it_cant_do_from_here_is_said()
    {
        var here = Here();
        _backup.AddImage("sha256:" + new string('b', 64), "acme/shop:2");

        Assert.Null(await here.PullAsync("acme/shop:2", default));
        Assert.Equal("acme/shop:3 isn't on this host, and Gitberth can't pull it from here.", await here.PullAsync("acme/shop:3", default));
        Assert.Equal("Gitberth can't make containers on this host from here.", await here.CreateAsync(new Gitberth.Apps.NewContainerRequest { Name = "gb-shop", Settings = null!, Networks = [] }, default));
    }

    [Fact]
    public async Task A_volume_is_filled_by_a_helper_of_gitberths_own_image_labelled_as_the_moves_and_the_helper_goes_even_when_the_fill_fails()
    {
        // Not running in a container here: there's no image of its own to fill it with.
        var outside = Here();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            outside.FillVolumeAsync("gb-shop-data", "shop", "/data", new MemoryStream(), 41, default));
        Assert.Equal("Volumes are read and filled by a helper of Gitberth's own image, and Gitberth isn't running in a container here.", refused.Message);

        var self = _backup.AddContainer("gitberth", "gitberth:local", "sha256:own");
        var here = Here(new GitberthOptions { DataDir = Path.GetTempPath(), RunningInContainer = true, OwnContainer = ((string)self["Id"]!)[..12] });
        // The stand-in's helper has no folder to take the files at /move: its put fails, and the helper still goes.
        await Assert.ThrowsAsync<DockerApiException>(() => here.FillVolumeAsync("gb-shop-data", "shop", "/data/", new MemoryStream(new byte[512]), 41, default));

        var labels = (JsonObject)_backup.Volumes["gb-shop-data"]["Labels"]!;
        Assert.Equal(("true", "shop", "41"), ((string?)labels["gitberth.managed"], (string?)labels["gitberth.app"], (string?)labels[ServerMove.MovedLabel]));
        var helper = Assert.Single(_backup.Calls, c => c.StartsWith("create " + HostScanHelper.NamePrefix + "move-", StringComparison.Ordinal))["create ".Length..];
        Assert.Contains("rm " + helper, _backup.Calls);
        Assert.DoesNotContain(helper, _backup.Containers.Keys);
    }

    [Fact]
    public async Task On_Podman_a_moves_files_are_read_and_written_by_tar_in_a_helper_of_its_own_started_for_it_and_the_helpers_go()
    {
        // Podman's archive gives every file root's and writes beside the mount of a helper that isn't running: tar in a
        // helper started with the mount (read-only for a read) does both, its entries as Docker's archive names them.
        _backup.Podman = true;
        var self = _backup.AddContainer("gitberth", "gitberth:local", "sha256:own");
        var options = new GitberthOptions { DataDir = Path.GetTempPath(), RunningInContainer = true, OwnContainer = ((string)self["Id"]!)[..12] };
        var here = new HomeMoveHere(TestEngines.Home(api: TestEngines.PodmanApi(), backup: _backup), options);
        _backup.AddContainer("gb-shop", "acme/shop:2", "sha256:" + new string('a', 64), running: false, volumes: ["gb-shop-data:/data"]);
        var tar = new MemoryStream();
        using (var writer = new System.Formats.Tar.TarWriter(tar, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.Directory, "data/") { Uid = 999, Gid = 999 });
            writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "data/shop.db") { DataStream = new MemoryStream("orders"u8.ToArray()), Uid = 999 });
        }
        _backup.Files["gb-shop-data"] = tar.ToArray();

        string reader;
        await using (var files = await here.FilesAsync("gb-shop", "/data/", default))
        {
            using var copy = new MemoryStream();
            await files.CopyToAsync(copy);
            Assert.Equal(tar.ToArray(), copy.ToArray());
            reader = Assert.Single(_backup.Calls, c => c.StartsWith("create " + HostScanHelper.NamePrefix + "move-", StringComparison.Ordinal))["create ".Length..];
            var made = (JsonObject)_backup.Containers[reader]["Body"]!;
            Assert.Equal(("sleep", "gb-shop-data:/data:ro"), ((string?)made["Entrypoint"]![0], (string?)made["HostConfig"]!["Binds"]![0]));
        }
        Assert.Equal(["create " + reader, "start " + reader, "exec " + reader + " tar", "rm " + reader], _backup.Calls.Where(c => c.Contains(reader, StringComparison.Ordinal)));
        Assert.DoesNotContain(_backup.Calls, c => c.StartsWith("get ", StringComparison.Ordinal));

        await here.FillVolumeAsync("gb-shop-moved", "shop", "/data", new MemoryStream(tar.ToArray()), 41, default);
        Assert.Equal(tar.ToArray(), _backup.Files["gb-shop-moved"]);
        var writerHelper = _backup.Calls.Last(c => c.StartsWith("create " + HostScanHelper.NamePrefix + "move-", StringComparison.Ordinal))["create ".Length..];
        Assert.Equal(["create " + writerHelper, "start " + writerHelper, "exec " + writerHelper + " tar", "rm " + writerHelper], _backup.Calls.Where(c => c.Contains(writerHelper, StringComparison.Ordinal)));
        Assert.DoesNotContain(_backup.Calls, c => c.StartsWith("put ", StringComparison.Ordinal));
        Assert.DoesNotContain(_backup.Containers.Keys, n => n.StartsWith(HostScanHelper.NamePrefix, StringComparison.Ordinal));

        // A path that's no mount of the container can't be read on this engine: said, and no helper is made for it.
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => here.FilesAsync("gb-shop", "/srv", default));
        Assert.Equal("gb-shop has no volume or host folder at /srv, so its files there can't be read on this engine.", none.Message);
    }

    [Fact]
    public async Task A_move_from_a_server_asks_nothing_of_this_host()
    {
        IMoveHere none = new NoHere();
        Assert.Null(await none.InspectAsync("gb-shop", default));
        Assert.Null(await none.InspectImageAsync("acme/shop:2", default));
        Assert.False(await none.RunningAsync("gb-shop", default));
        Assert.False(await none.VolumeExistsAsync("gb-shop-data", default));
        Assert.Empty(await none.MovedVolumesAsync("shop", default));
        const string Not = "A move from a server reads nothing of this host's.";
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.StopAsync("gb-shop", 20, default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.StartAsync("gb-shop", default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.TagAsync("sha256:a", "shop:moved", default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.FilesAsync("gb-shop", "/data", default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.ExecAsync("gb-shop", ["pg_dump"], null, Stream.Null, default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.RemoveAsync("gb-shop", default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.RemoveVolumeAsync("gb-shop-data", default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.FillVolumeAsync("v", "shop", "/data", Stream.Null, 1, default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.LoadAsync("gb-shop", ["psql"], null, Stream.Null, default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.PullAsync("acme/shop:2", default))).Message);
        Assert.Equal(Not, (await Assert.ThrowsAsync<InvalidOperationException>(() => none.CreateAsync(new Gitberth.Apps.NewContainerRequest { Name = "gb-shop", Settings = null!, Networks = [] }, default))).Message);
    }

    [Fact]
    public async Task A_moves_fill_says_where_its_data_comes_from_when_it_fails_and_has_nothing_to_copy_for_a_member_it_doesnt_hold()
    {
        var fill = new MoveFill(new NoHere(), "gb-shop", ["/data"], null, null);
        Assert.Equal("Its data from this host couldn't be copied into its container", fill.FailedFor("its container"));
        Assert.False(fill.Holds("redis"));
        var made = new ServerContainer(9000, "gb-shop", false, "BC:24:11:00:00:01", [], new Dictionary<string, string>());
        Assert.Equal("It has nothing of it to copy.", await fill.PutBackAsync("postgres", null!, new ServerAppRef(1, "shop", "install"), made, default));
    }
}
