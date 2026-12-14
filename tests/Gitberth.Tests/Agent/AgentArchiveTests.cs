using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Agent;

namespace Gitberth.Tests.Agent;

/// <summary>GET and PUT archive's rules in this process (Linux): Docker's shapes, and nothing read or written where it mustn't be.</summary>
public sealed class AgentArchiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gbagent-archive-").FullName;
    private readonly ContainerArchive _archive;

    public AgentArchiveTests() => _archive = new ContainerArchive(Path.Combine(_root, "agent"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Make(string relative, string? content = null)
    {
        var path = Path.Combine(_root, relative);
        if (content is null) Directory.CreateDirectory(path);
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        return path;
    }

    private static MemoryStream Tar(params TarEntry[] entries)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            foreach (var e in entries) writer.WriteEntry(e);
        tar.Position = 0;
        return tar;
    }

    private static PaxTarEntry Entry(string name, string content, int uid = 1234, int gid = 4321) => new(TarEntryType.RegularFile, name)
    {
        DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)), Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
        Uid = uid, Gid = gid, ModificationTime = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
    };

    [Fact]
    public void Gives_a_tar_of_a_path_under_its_last_name_links_as_links()
    {
        if (!OperatingSystem.IsLinux()) return;
        Make("data/a.txt", "a");
        Make("data/sub/b.txt", "b");
        System.IO.File.CreateSymbolicLink(Path.Combine(_root, "data", "link"), "/etc");
        System.IO.File.CreateSymbolicLink(Path.Combine(_root, "to-data"), "data");

        Assert.Equal(["data/", "data/a.txt", "data/link", "data/sub/", "data/sub/b.txt"], Names(Path.Combine(_root, "data")));
        // A link at the end is the link itself; followed when the path ends with / or /.
        Assert.Equal(["to-data"], Names(Path.Combine(_root, "to-data")));
        Assert.Contains("data/a.txt", Names(Path.Combine(_root, "to-data") + "/"));
        Assert.Contains("data/a.txt", Names(Path.Combine(_root, "to-data") + "/."));
        Assert.Equal(["a.txt"], Names(Path.Combine(_root, "data", "a.txt")));
        Assert.Equal(["a.txt"], Names(Path.Combine(_root, "to-data", "a.txt")));

        var stat = JsonNode.Parse(Convert.FromBase64String(ContainerArchive.PathStat(_archive.Locate(Path.Combine(_root, "to-data")))))!;
        Assert.Equal(("to-data", "data", true), ((string?)stat["name"], (string?)stat["linkTarget"], ((uint)stat["mode"]! & (1u << 27)) != 0));
        var dir = JsonNode.Parse(Convert.FromBase64String(ContainerArchive.PathStat(Path.Combine(_root, "data"))))!;
        Assert.True(((uint)dir["mode"]! & (1u << 31)) != 0);
        Assert.EndsWith("Z", (string?)dir["mtime"]);
        Assert.Equal("/", (string?)JsonNode.Parse(Convert.FromBase64String(ContainerArchive.PathStat("/")))!["name"]);
    }

    private List<string> Names(string path)
    {
        using var tar = new MemoryStream();
        _archive.Write(tar, _archive.Locate(path));
        tar.Position = 0;
        using var reader = new TarReader(tar);
        var names = new List<string>();
        while (reader.GetNextEntry() is { } e) names.Add(e.Name);
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    [Fact]
    public void Refuses_what_isnt_there_and_what_isnt_offered()
    {
        if (!OperatingSystem.IsLinux()) return;
        Make("agent/logs/app.log", "the agent's");
        Assert.Equal(404, Assert.Throws<ArchiveException>(() => _archive.Locate(Path.Combine(_root, "missing"))).Status);
        Assert.Equal(400, Assert.Throws<ArchiveException>(() => _archive.Locate("")).Status);
        foreach (var off in new[] { "/proc/self/status", "/sys/kernel", "/dev/null", Path.Combine(_root, "agent", "logs") })
            Assert.Equal(403, Assert.Throws<ArchiveException>(() => _archive.Locate(off)).Status);
        Assert.True(_archive.Off("/proc"));
        Assert.False(_archive.Off("/procedure"));
        // A relative path is the container's root's.
        Assert.Equal("/etc/hostname", _archive.Locate("etc/hostname"));
        Assert.Equal(404, Assert.Throws<ArchiveException>(() => ContainerArchive.PathStat(Path.Combine(_root, "missing"))).Status);
    }

    [Fact]
    public void Extracts_a_tar_with_its_owners_modes_times_folders_and_links()
    {
        if (!OperatingSystem.IsLinux()) return;
        var target = Make("target");
        _archive.Extract(Tar(
            new PaxTarEntry(TarEntryType.Directory, "./app/") { Mode = (UnixFileMode)0x1ED, Uid = 7, Gid = 8, ModificationTime = DateTimeOffset.UnixEpoch.AddDays(1) },
            Entry("app/conf.txt", "conf"),
            new PaxTarEntry(TarEntryType.SymbolicLink, "app/current") { LinkName = "conf.txt" },
            new PaxTarEntry(TarEntryType.SymbolicLink, "app/absolute") { LinkName = target + "/app/conf.txt" },
            new PaxTarEntry(TarEntryType.HardLink, "app/hard") { LinkName = "app/conf.txt" },
            new PaxTarEntry(TarEntryType.Fifo, "app/pipe"),
            new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = "ignored" }),
            new PaxTarEntry(TarEntryType.Directory, "./")), target, noOverwriteDirNonDir: true);

        var conf = Path.Combine(target, "app", "conf.txt");
        Assert.Equal("conf", System.IO.File.ReadAllText(conf));
        var st = FileStat.LinkOf(conf)!.Value;
        Assert.Equal((0x1A0u, 1234u, 4321u), (st.Permissions, st.Uid, st.Gid));
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).ToUnixTimeSeconds(), st.MtimeSeconds);
        var app = FileStat.LinkOf(Path.Combine(target, "app"))!.Value;
        Assert.Equal((0x1EDu, 7u, 8u, 86400L), (app.Permissions, app.Uid, app.Gid, app.MtimeSeconds));
        Assert.Equal("conf.txt", Libc.LinkTarget(Path.Combine(target, "app", "current")));
        Assert.Equal(st.Inode, FileStat.LinkOf(Path.Combine(target, "app", "hard"))!.Value.Inode);
        Assert.False(System.IO.File.Exists(Path.Combine(target, "app", "pipe")));

        // Again over what's there: files replaced (never written through a link), folders kept.
        System.IO.File.Delete(conf);
        System.IO.File.CreateSymbolicLink(conf, "/etc/hostname");
        _archive.Extract(Tar(Entry("app/conf.txt", "new")), target, noOverwriteDirNonDir: true);
        Assert.Equal("new", System.IO.File.ReadAllText(conf));
        Assert.False(FileStat.LinkOf(conf)!.Value.IsLink);
    }

    [Theory]
    [InlineData("../escaped")]
    [InlineData("a/../../escaped")]
    [InlineData("/etc/escaped")]
    public void Refuses_an_entry_that_lands_outside_by_its_name(string name)
    {
        if (!OperatingSystem.IsLinux()) return;
        var target = Make("target");
        var refused = Assert.Throws<ArchiveException>(() => _archive.Extract(Tar(Entry(name, "x")), target, false));
        Assert.Equal(400, refused.Status);
        Assert.False(System.IO.File.Exists(Path.Combine(_root, "escaped")));
    }

    [Fact]
    public void Refuses_links_that_lead_out_and_folders_reached_through_one()
    {
        if (!OperatingSystem.IsLinux()) return;
        var target = Make("target");
        Make("outside");
        System.IO.File.CreateSymbolicLink(Path.Combine(target, "out"), Path.Combine(_root, "outside"));

        foreach (var tar in new[]
                 {
                     Tar(new PaxTarEntry(TarEntryType.SymbolicLink, "evil") { LinkName = "/etc" }),
                     Tar(new PaxTarEntry(TarEntryType.SymbolicLink, "evil") { LinkName = "../outside" }),
                     Tar(Entry("out/written", "x")),
                     Tar(new PaxTarEntry(TarEntryType.HardLink, "hard") { LinkName = "/etc/passwd" }),
                     Tar(new PaxTarEntry(TarEntryType.HardLink, "hard") { LinkName = "missing" }),
                 })
            Assert.Equal(400, Assert.Throws<ArchiveException>(() => _archive.Extract(tar, target, false)).Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "outside")));
        Assert.False(FileStat.LinkOf(Path.Combine(target, "evil")).HasValue);
    }

    [Fact]
    public void Never_gives_a_mode_or_time_through_links_swapped_in_while_it_extracts()
    {
        if (!OperatingSystem.IsLinux()) return;
        var target = Make("target");
        var outside = Make("outside");
        var precious = Make("outside/precious", "keep");
        var before = (Look(outside), Look(precious));
        var tar = Tar(
            new PaxTarEntry(TarEntryType.Directory, "d/") { Mode = (UnixFileMode)0x1FF, ModificationTime = DateTimeOffset.UnixEpoch.AddDays(1) },
            Entry("d/x", "x's own"),
            Entry("f", "f's own")).ToArray();
        // While the last file's content comes, an app's process swaps the folder and the file just made for links out.
        var body = new Hooked(tar, at: tar.AsSpan().IndexOf("f's own"u8), () =>
        {
            Directory.Move(Path.Combine(target, "d"), Path.Combine(target, "d-real"));
            System.IO.File.CreateSymbolicLink(Path.Combine(target, "d"), outside);
            System.IO.File.Move(Path.Combine(target, "f"), Path.Combine(target, "f-real"));
            System.IO.File.CreateSymbolicLink(Path.Combine(target, "f"), precious);
        });

        _archive.Extract(body, target, noOverwriteDirNonDir: false);

        Assert.True(body.Fired);
        Assert.Equal(before, (Look(outside), Look(precious)));
        Assert.Equal("f's own", System.IO.File.ReadAllText(Path.Combine(target, "f-real")));
    }

    // A path's mode, owner and change time (links followed), to see that nothing changed them.
    private static (uint Mode, uint Uid, long Mtime) Look(string path) =>
        FileStat.Of(path) is { } st ? (st.Permissions, st.Uid, st.MtimeSeconds) : throw new FileNotFoundException(path);

    /// <summary>A tar as a request's body brings it (read once, not seekable), that does something once, just before the byte at <paramref name="at"/> is read.</summary>
    private sealed class Hooked(byte[] bytes, int at, Action hook) : Stream
    {
        private int _position;

        public bool Fired { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!Fired && at >= 0 && _position + count > at)
            {
                Fired = true;
                hook();
            }
            var n = Math.Min(count, bytes.Length - _position);
            Array.Copy(bytes, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void Keeps_folders_and_files_in_their_kinds_when_asked_and_swaps_them_when_not()
    {
        if (!OperatingSystem.IsLinux()) return;
        var target = Make("target");
        Make("target/was-folder/inside.txt", "x");
        Make("target/was-file", "y");

        Assert.Equal(400, Assert.Throws<ArchiveException>(() => _archive.Extract(Tar(Entry("was-folder", "now a file")), target, true)).Status);
        Assert.Equal(400, Assert.Throws<ArchiveException>(() =>
            _archive.Extract(Tar(new PaxTarEntry(TarEntryType.Directory, "was-file/")), target, true)).Status);

        _archive.Extract(Tar(Entry("was-folder", "now a file"), new PaxTarEntry(TarEntryType.Directory, "was-file/")), target, false);
        Assert.Equal("now a file", System.IO.File.ReadAllText(Path.Combine(target, "was-folder")));
        Assert.True(Directory.Exists(Path.Combine(target, "was-file")));
    }

    [Fact]
    public void Extracts_only_into_a_folder_that_is_there_and_offered()
    {
        if (!OperatingSystem.IsLinux()) return;
        Make("file", "x");
        Assert.Equal(404, Assert.Throws<ArchiveException>(() => _archive.Extract(Tar(), Path.Combine(_root, "missing"), false)).Status);
        Assert.Equal(400, Assert.Throws<ArchiveException>(() => _archive.Extract(Tar(), Path.Combine(_root, "file"), false)).Status);
        Make("agent");
        Assert.Equal(403, Assert.Throws<ArchiveException>(() => _archive.Extract(Tar(Entry("x", "x")), Path.Combine(_root, "agent"), false)).Status);
        Assert.Equal(403, Assert.Throws<ArchiveException>(() => _archive.Extract(Tar(Entry("x", "x")), "/proc", false)).Status);
    }

    [Fact]
    public void Reads_entry_names_and_link_targets_by_the_rules()
    {
        Assert.Equal("a/b", ContainerArchive.Relative("./a//b/"));
        Assert.Equal("", ContainerArchive.Relative("./"));
        Assert.Null(ContainerArchive.Relative("/a"));
        Assert.Null(ContainerArchive.Relative("a/../b"));
        Assert.True(ContainerArchive.PointsInside("/data", "/data/x/link", "../y"));
        Assert.True(ContainerArchive.PointsInside("/data", "/data/link", "/data/y"));
        Assert.True(ContainerArchive.PointsInside("/data", "/data/link", "./y/./z"));
        Assert.False(ContainerArchive.PointsInside("/data", "/data/link", "../y"));
        Assert.False(ContainerArchive.PointsInside("/data", "/data/link", "/etc"));
        Assert.False(ContainerArchive.PointsInside("/data", "/data/link", ""));
        Assert.True(ContainerArchive.PointsInside("/", "/link", "/etc"));

        Assert.Equal((1u << 31) | 0x1EDu, ContainerArchive.GoMode(new FileStat(FileStat.S_IFDIR | 0x1ED, 0, 0, 0, 0, 0, 0, 0, 1)));
        Assert.Equal((1u << 23) | (1u << 22) | (1u << 20) | 0x1FFu, ContainerArchive.GoMode(new FileStat(FileStat.S_IFREG | 0xFFF, 0, 0, 0, 0, 0, 0, 0, 1)));
        foreach (var (type, bits) in new[]
                 {
                     (FileStat.S_IFLNK, 1u << 27), (FileStat.S_IFBLK, 1u << 26), (FileStat.S_IFIFO, 1u << 25), (FileStat.S_IFSOCK, 1u << 24),
                     (FileStat.S_IFCHR, (1u << 26) | (1u << 21)),
                 })
            Assert.Equal(bits, ContainerArchive.GoMode(new FileStat(type, 0, 0, 0, 0, 0, 0, 0, 1)));
    }
}
