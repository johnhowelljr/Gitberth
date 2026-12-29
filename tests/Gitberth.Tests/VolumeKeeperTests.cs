using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Deploy;
using Gitberth.Docker;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Volumes that are new to an app: an empty one is given to the user its image runs as, and one at a folder where the
/// running version keeps files gets those. On the backup tests' engine, whose volumes here have an owner each.
/// </summary>
public sealed class VolumeKeeperTests : IDisposable
{
    private const string Image = "gitberth/shop:3f9c2a1";
    private const string Passwd = "root:x:0:0:root:/root:/bin/sh\napp:x:1654:1655:App:/home/app:/bin/sh\n";

    private static readonly VolumeAt Data = new("gb-shop-data", "/data");

    private readonly BackupHost _host = new();
    // Each volume's owner; root's when it isn't here.
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);
    private string _diff = "";
    private bool _chownFails;

    public VolumeKeeperTests()
    {
        RunsAs("app");
        _host.Engine.Own["/etc/passwd"] = Archive("passwd", Passwd);
        _host.Engine.Own["/etc/group"] = Archive("group", "root:x:0:\nstaff:x:50:app\n");
        _host.Engine.Exec = Shell;
    }

    public void Dispose() => _host.Dispose();

    private void RunsAs(string? user) => _host.Engine.AddImage("sha256:shop", Image)["Config"]!["User"] = user;

    private VolumeKeeper Keeper(bool podman = false)
    {
        var cli = new DockerCli(_host.Options) { Runner = (a, _, _) => Task.FromResult(a[0] == "diff" ? new ProcessResult(0, _diff, "") : new ProcessResult(1, "", "unknown")) };
        var home = podman ? TestEngines.Home(api: TestEngines.PodmanApi(), cli: cli, backup: _host.Engine) : TestEngines.Home(cli: cli, backup: _host.Engine);
        return new VolumeKeeper(home, new SelfContainer(cli, _host.Options, NullLogger<SelfContainer>.Instance), NullLogger<VolumeKeeper>.Instance);
    }

    private static byte[] Archive(string name, string text)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
        return tar.ToArray();
    }

    // The helper's shell, for the keeper's two scripts: whether each folder is empty and whose it is, and chown.
    private async Task<ExecResult?> Shell(string container, IReadOnlyList<string> command, Stream? stdin, Stream? stdout)
    {
        if (command[0] != "sh") return null;
        string VolumeAt(string folder) => (string)(_host.Engine.Containers[container]["Mounts"] as JsonArray)!.Single(m => (string?)m!["Destination"] == folder)!["Name"]!;
        if (command[2].Contains("stat -c %u", StringComparison.Ordinal))
        {
            var lines = command.Skip(4).Select(VolumeAt).Select(v => $"{(_host.Engine.Files.ContainsKey(v) ? "f" : "e")} {_owners.GetValueOrDefault(v, "0:0").Split(':')[0]}\n");
            await stdout!.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(lines)));
            return new ExecResult(0, "");
        }
        Assert.StartsWith("o=$1; shift;", command[2]);
        if (_chownFails) return new ExecResult(1, "chown: Operation not permitted");
        foreach (var folder in command.Skip(5)) _owners[VolumeAt(folder)] = command[4];
        return new ExecResult(0, "");
    }

    // Whatever helpers it made are gone again.
    private void NoHelpersLeft() => Assert.Equal([BackupHost.Self], _host.Engine.Containers.Keys);

    // ---- Whose they are ----

    [Theory]
    [InlineData("app", "1654:1655")]
    [InlineData("1654", "1654:1655")]
    [InlineData("app:staff", "1654:50")]
    [InlineData("2000", "2000:0")]
    [InlineData("2000:2001", "2000:2001")]
    public async Task A_new_volume_is_given_to_the_user_the_image_runs_as(string user, string owner)
    {
        RunsAs(user);

        var given = await Keeper().HandOverAsync(Image, null, [Data], everything: false);

        Assert.Equal([Data], given);
        Assert.Equal(owner, _owners["gb-shop-data"]);
        NoHelpersLeft();
        // Two are made, and only the helper is started: the one with the volume where the app has it never runs the app.
        Assert.Equal(["gb-shop-data:/v/0", "gb-shop-data:/data"], _host.Engine.Made.SelectMany(m => (m["HostConfig"]!["Binds"] as JsonArray)!).Select(b => (string)b!));
        Assert.Single(_host.Engine.Calls, c => c.StartsWith("start ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("root")]
    [InlineData("0:0")]
    public async Task Root_may_write_anywhere_so_nothing_is_done(string? user)
    {
        RunsAs(user);

        Assert.Empty(await Keeper().HandOverAsync(Image, null, [Data], everything: true));
        Assert.Empty(_host.Engine.Made);
    }

    [Fact]
    public async Task The_apps_own_user_setting_goes_before_its_images()
    {
        await Keeper().HandOverAsync(Image, "1000:1000", [Data], everything: false);
        Assert.Equal("1000:1000", _owners["gb-shop-data"]);

        Assert.Empty(await Keeper().HandOverAsync(Image, "root", [new("gb-shop-other", "/other")], everything: false));
    }

    [Fact]
    public async Task A_volume_with_files_or_with_another_owner_is_left_alone_until_its_asked_for()
    {
        _host.Engine.Files["gb-shop-data"] = Archive("a.txt", "a");
        _owners["gb-shop-mail"] = "33:33";
        var mail = new VolumeAt("gb-shop-mail", "/mail");

        Assert.Empty(await Keeper().HandOverAsync(Image, null, [Data, mail], everything: false));
        Assert.Equal("33:33", _owners["gb-shop-mail"]);

        Assert.Equal([Data, mail], await Keeper().HandOverAsync(Image, null, [Data, mail], everything: true));
        Assert.Equal(["1654:1655", "1654:1655"], [_owners["gb-shop-data"], _owners["gb-shop-mail"]]);
        NoHelpersLeft();
    }

    [Fact]
    public async Task A_user_the_image_doesnt_know_leaves_the_volume_as_it_is()
    {
        RunsAs("nobody-here");

        Assert.Empty(await Keeper().HandOverAsync(Image, null, [Data], everything: false));
        Assert.Empty(_owners);
        NoHelpersLeft();
    }

    [Fact]
    public async Task An_image_without_a_passwd_file_needs_the_users_number()
    {
        _host.Engine.Own.Remove("/etc/passwd");
        RunsAs("app");
        Assert.Empty(await Keeper().HandOverAsync(Image, null, [Data], everything: false));

        RunsAs("65532");
        await Keeper().HandOverAsync(Image, null, [Data], everything: false);
        Assert.Equal("65532:0", _owners["gb-shop-data"]);
    }

    [Fact]
    public async Task One_that_cant_be_given_says_why_and_leaves_no_helper()
    {
        _chownFails = true;

        var ex = await Assert.ThrowsAsync<IOException>(() => Keeper().HandOverAsync(Image, null, [Data], everything: false));

        Assert.Contains("Operation not permitted", ex.Message);
        NoHelpersLeft();
    }

    [Fact]
    public async Task Podman_gives_new_volumes_to_their_user_by_itself()
    {
        Assert.Empty(await Keeper(podman: true).HandOverAsync(Image, null, [Data], everything: false));
        Assert.Empty(_host.Engine.Made);

        Assert.Equal([Data], await Keeper(podman: true).HandOverAsync(Image, null, [Data], everything: true));
    }

    // ---- What the running version kept in itself ----

    [Fact]
    public async Task A_folder_the_running_version_wrote_in_has_files_to_copy()
    {
        _diff = "C /etc\nA /data\nA /data/shop.db\nA /mail\nD /tmp/x\n";
        _host.Engine.AddContainer("gb-shop", Image, "sha256:shop", volumes: ["gb-shop-uploads:/uploads"]);
        VolumeAt mail = new("gb-shop-mail", "/mail"), inside = new("gb-shop-in", "/uploads/in");

        // /mail holds nothing, and /uploads is on a volume already.
        Assert.Equal([Data], await Keeper().LeftBehindAsync("gb-shop", [Data, mail, inside]));
        Assert.Empty(await Keeper().LeftBehindAsync("gb-gone", [Data]));
        Assert.Equal(["/data", "/data/shop.db", "/mail"], await Keeper().WrittenAsync("gb-shop"));
    }

    [Fact]
    public async Task Its_files_are_copied_into_an_empty_volume_and_never_over_others()
    {
        var kept = Archive("data/shop.db", "orders");
        _host.Engine.Own["/data"] = kept;
        _host.Engine.AddContainer("gb-shop_prev", Image, "sha256:shop", running: false);

        Assert.True(await Keeper().CarryAsync("gb-shop_prev", Data, Image));
        Assert.Equal(kept, _host.Engine.Files["gb-shop-data"]);

        _host.Engine.Own["/data"] = Archive("data/shop.db", "newer");
        Assert.False(await Keeper().CarryAsync("gb-shop_prev", Data, Image));
        Assert.Equal(kept, _host.Engine.Files["gb-shop-data"]);
        Assert.Equal([BackupHost.Self, "gb-shop_prev"], _host.Engine.Containers.Keys);
    }

    // ---- A USER, by the image's own files ----

    [Theory]
    [InlineData("app", "1654:1655")]
    [InlineData("app:50", "1654:50")]
    [InlineData("app:staff", "1654:50")]
    [InlineData("app:nogroup", null)]
    [InlineData("web", null)]
    [InlineData("99", "99:0")]
    public void A_user_is_read_from_the_images_files(string user, string? owner) =>
        Assert.Equal(owner, VolumeKeeper.OwnerIn(user, Passwd, "root:x:0:\r\nstaff:x:50:app\r\n"));
}
