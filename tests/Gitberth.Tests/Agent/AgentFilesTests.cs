using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Gitberth.Agent;
using Gitberth.Workbench;

namespace Gitberth.Tests.Agent;

/// <summary>
/// The agent's Files operations in this process, against AppFiles' own helper scripts run by sh on the same tree (Linux:
/// the unit run's image has the GNU tools the helper has): the same stdout bytes, stderr words and exit codes, and the same
/// tree after a change. Plus what the agent refuses that the scripts leave to AppFiles, and its read-only mounts.
/// </summary>
public sealed class AgentFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gbagent-files-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // The test's tree, as the contract's: files (one 0600), folders, a hidden file, links in, out, absolute and dangling.
    private string Tree(string name)
    {
        var vol = Path.Combine(_root, name);
        if (Directory.Exists(vol)) Directory.Delete(vol, recursive: true);
        Directory.CreateDirectory(Path.Combine(vol, "sub", "deeper"));
        Directory.CreateDirectory(Path.Combine(vol, "sp ace"));
        Directory.CreateDirectory(Path.Combine(_root, "outside"));
        File.WriteAllText(Path.Combine(vol, "note.txt"), "hello\n");
        File.SetUnixFileMode(Path.Combine(vol, "note.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(Path.Combine(vol, "big.bin"), "big");
        File.WriteAllBytes(Path.Combine(vol, "zeros.bin"), new byte[2048]);
        File.WriteAllText(Path.Combine(vol, "sub", "a"), "x");
        File.WriteAllText(Path.Combine(vol, "sub", "deeper", "b"), "y");
        File.WriteAllText(Path.Combine(vol, "sp ace", "f"), "z");
        File.WriteAllText(Path.Combine(vol, ".hidden"), "");
        File.WriteAllText(Path.Combine(_root, "outside", "secret"), "secret");
        File.CreateSymbolicLink(Path.Combine(vol, "link-in"), "note.txt");
        File.CreateSymbolicLink(Path.Combine(vol, "link-out"), "../outside");
        File.CreateSymbolicLink(Path.Combine(vol, "link-abs"), "/etc/passwd");
        File.CreateSymbolicLink(Path.Combine(vol, "dangling"), "missing");
        File.CreateSymbolicLink(Path.Combine(vol, "loop-a"), "loop-b");
        File.CreateSymbolicLink(Path.Combine(vol, "loop-b"), "loop-a");
        return vol;
    }

    // The agent's operation, in this process.
    private static (int Exit, byte[] Out, string Err) Agent(string op, string mount, string mode, string[] args, string? input = null)
    {
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        var exit = FilesCommand.Run([op, mount, mode, .. args], new MemoryStream(Encoding.UTF8.GetBytes(input ?? "")), stdout, stderr);
        return (exit, stdout.ToArray(), Encoding.UTF8.GetString(stderr.ToArray()));
    }

    // AppFiles' script, with the volume's path where the helper has /mnt or /w, run by sh.
    private static async Task<(int Exit, byte[] Out, string Err)> ScriptAsync(string script, string vol, string[] args, string? input = null)
    {
        var start = new ProcessStartInfo("sh") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-c", script.Replace("r=/mnt; ", $"r={vol}; ").Replace("r=/w; ", $"r={vol}; "), "sh" }.Concat(args)) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(input ?? ""));
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The script ended before it read its input (a refusal comes before its cat): a broken pipe, and the input goes
            // nowhere, as with Docker's exec.
        }
        using var stdout = new MemoryStream();
        var copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        var err = await process.StandardError.ReadToEndAsync();
        await copy;
        await process.WaitForExitAsync();
        return (process.ExitCode, stdout.ToArray(), err);
    }

    // A tree as text: every entry's type, size, mode, owner, link and contents, by path (not times).
    private static string Snapshot(string vol)
    {
        var lines = new List<string>();
        foreach (var path in Directory.EnumerateFileSystemEntries(vol, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            var st = FileStat.LinkOf(path)!.Value;
            var content = st.IsRegularFile ? File.ReadAllText(path) : st.IsLink ? "-> " + Libc.LinkTarget(path) : "";
            lines.Add($"{Path.GetRelativePath(vol, path)} {FilesCommand.TypeLetter(st.Type)} {Convert.ToString(st.Permissions, 8)} {st.Uid}:{st.Gid} {content}");
        }
        lines.Sort(StringComparer.Ordinal);
        return string.Join('\n', lines);
    }

    public static TheoryData<string, string, string[]> Reads => new()
    {
        { "list", AppFiles.ListScript, [""] }, { "list", AppFiles.ListScript, ["sub"] }, { "list", AppFiles.ListScript, ["sp ace"] },
        { "list", AppFiles.ListScript, ["missing"] }, { "list", AppFiles.ListScript, ["note.txt"] }, { "list", AppFiles.ListScript, ["link-out"] },
        { "list", AppFiles.ListScript, ["sub/../.."] }, { "list", AppFiles.ListScript, ["loop-a"] }, { "list", AppFiles.ListScript, [] },
        { "read", AppFiles.ReadScript, ["note.txt", "1048576"] }, { "read", AppFiles.ReadScript, ["link-in", "-1"] },
        { "read", AppFiles.ReadScript, ["zeros.bin", "1024"] }, { "read", AppFiles.ReadScript, ["zeros.bin", "4096"] },
        { "read", AppFiles.ReadScript, ["link-abs", "-1"] }, { "read", AppFiles.ReadScript, ["dangling", "-1"] },
        { "read", AppFiles.ReadScript, ["sub", "-1"] },
        { "archive", AppFiles.ArchiveScript, ["note.txt"] }, { "archive", AppFiles.ArchiveScript, ["link-out"] }, { "archive", AppFiles.ArchiveScript, ["gone"] },
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Reads_as_the_helper_scripts_read(string op, string script, string[] args)
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");

        var agent = Agent(op, vol, "ro", args);
        var helper = await ScriptAsync(script, vol, args);

        Assert.Equal(helper.Exit, agent.Exit);
        Assert.Equal(helper.Err, agent.Err);
        Assert.Equal(Convert.ToHexString(helper.Out), Convert.ToHexString(agent.Out));
    }

    [Fact]
    public async Task Archives_a_folder_with_the_entries_tar_gives()
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        File.Delete(Path.Combine(vol, "loop-a"));
        File.Delete(Path.Combine(vol, "loop-b"));
        // A socket, which tar leaves out and says so.
        using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Path.Combine(vol, "sock")));
            var agent = Agent("archive", vol, "rw", [""]);
            var helper = await ScriptAsync(AppFiles.ArchiveScript, vol, [""]);
            Assert.Equal((0, 0), (agent.Exit, helper.Exit));
            Assert.Contains("./sock: socket ignored", agent.Err);
            Assert.Equal(Entries(helper.Out), Entries(agent.Out));
        }
    }

    private static List<string> Entries(byte[] gz)
    {
        var entries = new List<string>();
        using var reader = new TarReader(new GZipStream(new MemoryStream(gz), CompressionMode.Decompress));
        while (reader.GetNextEntry(copyData: true) is { } e)
        {
            var type = e.EntryType is TarEntryType.V7RegularFile ? TarEntryType.RegularFile : e.EntryType;
            var content = e.DataStream is { } data ? new StreamReader(data).ReadToEnd() : "";
            entries.Add($"{e.Name} {type} {Convert.ToString((int)e.Mode, 8)} {e.Uid}:{e.Gid} {e.LinkName} {content} {e.ModificationTime.ToUnixTimeSeconds()}");
        }
        entries.Sort(StringComparer.Ordinal);
        return entries;
    }

    private const string Marker = "0123456789abcdef0123456789abcdef";

    public static TheoryData<string, string, string[], string?> Changes => new()
    {
        { "write", AppFiles.WriteScript, ["", "new.txt", Marker], "fresh\n" + Marker },
        { "write", AppFiles.WriteScript, ["", "note.txt", Marker], "edited\n" + Marker },
        { "write", AppFiles.WriteScript, ["", "big.bin", Marker], "cut" },
        { "write", AppFiles.WriteScript, ["", "big.bin", Marker], "half" + Marker[..^1] },
        { "write", AppFiles.WriteScript, ["", "nl.txt", Marker], "line\n" + Marker + "\n\n" },
        { "write", AppFiles.WriteScript, ["", "nomarker.txt", ""], "kept as it is" },
        { "write", AppFiles.WriteScript, ["sub", "a", Marker], "deep\n" + Marker },
        { "write", AppFiles.WriteScript, ["", "sub", Marker], "x" + Marker },
        { "write", AppFiles.WriteScript, ["missing", "x", Marker], "x" + Marker },
        { "write", AppFiles.WriteScript, ["", "link-out", Marker], "x" + Marker },
        { "write", AppFiles.WriteScript, ["link-out", "x", Marker], "x" + Marker },
        { "folder", AppFiles.FolderScript, ["", "made"], null }, { "folder", AppFiles.FolderScript, ["sub", "made"], null },
        { "folder", AppFiles.FolderScript, ["", "sub"], null }, { "folder", AppFiles.FolderScript, ["", "dangling"], null },
        { "folder", AppFiles.FolderScript, ["missing", "x"], null }, { "folder", AppFiles.FolderScript, ["link-out", "x"], null },
        { "rename", AppFiles.RenameScript, ["", "big.bin", "moved.bin"], null }, { "rename", AppFiles.RenameScript, ["", "missing", "y"], null },
        { "rename", AppFiles.RenameScript, ["", "zeros.bin", "sub"], null }, { "rename", AppFiles.RenameScript, ["", "dangling", "still-dangling"], null },
        { "rename", AppFiles.RenameScript, ["missing", "a", "b"], null }, { "rename", AppFiles.RenameScript, ["link-out", "secret", "s"], null },
        { "delete", AppFiles.DeleteScript, ["", "sub"], null }, { "delete", AppFiles.DeleteScript, ["", "link-out"], null },
        { "delete", AppFiles.DeleteScript, ["", "dangling"], null }, { "delete", AppFiles.DeleteScript, ["", "missing"], null },
        { "delete", AppFiles.DeleteScript, ["link-out", "secret"], null },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Changes_as_the_helper_scripts_change(string op, string script, string[] args, string? input)
    {
        if (!OperatingSystem.IsLinux()) return;
        var a = Tree("a");
        var b = Tree("b");

        var agent = Agent(op, a, "rw", args, input);
        var helper = await ScriptAsync(script, b, args, input);

        Assert.Equal(helper.Exit, agent.Exit);
        Assert.Equal(helper.Err, agent.Err);
        Assert.Equal(Snapshot(b), Snapshot(a));
        Assert.Equal("secret", File.ReadAllText(Path.Combine(_root, "outside", "secret")));
    }

    [Theory]
    [InlineData("write", new[] { "", "../escape", Marker })]
    [InlineData("write", new[] { "", "a/b", Marker })]
    [InlineData("folder", new[] { "", ".." })]
    [InlineData("folder", new[] { "", "" })]
    [InlineData("rename", new[] { "", "note.txt", "../note.txt" })]
    [InlineData("rename", new[] { "", ".", "x" })]
    [InlineData("delete", new[] { "", "../outside" })]
    [InlineData("delete", new[] { "", "" })]
    public void Refuses_a_name_that_isnt_one_where_the_scripts_trust_appfiles(string op, string[] args)
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        var before = Snapshot(vol);

        var r = Agent(op, vol, "rw", args, "x" + Marker);

        Assert.Equal((FilesCommand.Outside, "outside the volume\n"), (r.Exit, r.Err));
        Assert.Equal(before, Snapshot(vol));
        Assert.True(Directory.Exists(Path.Combine(_root, "outside")));
    }

    [Theory]
    [InlineData("write", new[] { "", "new.txt", Marker })]
    [InlineData("folder", new[] { "", "made" })]
    [InlineData("rename", new[] { "", "note.txt", "x" })]
    [InlineData("delete", new[] { "", "sub" })]
    public void Changes_nothing_on_a_read_only_mount(string op, string[] args)
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        var before = Snapshot(vol);

        var r = Agent(op, vol, "ro", args, "x" + Marker);

        Assert.Equal((FilesCommand.ReadOnly, "read-only\n"), (r.Exit, r.Err));
        Assert.Equal(before, Snapshot(vol));
    }

    public static TheoryData<string[]> Misuses => new() { Array.Empty<string>(), new[] { "list" }, new[] { "list", "/data" }, new[] { "list", "relative", "rw" },
        new[] { "list", "/data", "rx" }, new[] { "copy", "/data", "rw" } };

    [Theory]
    [MemberData(nameof(Misuses))]
    public void Says_how_its_called_when_it_isnt(string[] args)
    {
        using var stderr = new MemoryStream();
        Assert.Equal(2, FilesCommand.Run(args, Stream.Null, Stream.Null, stderr));
        Assert.Equal(FilesCommand.Usage + "\n", Encoding.UTF8.GetString(stderr.ToArray()));
    }

    [Fact]
    public void Says_an_upload_couldnt_be_written_when_its_temp_file_cant_be_made()
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        // Its temp file's place taken by a folder (this process's ID is the temp file's own).
        Directory.CreateDirectory(Path.Combine(vol, $".gitberth-upload-{Environment.ProcessId}"));

        var r = Agent("write", vol, "rw", ["", "new.txt", Marker], "x" + Marker);

        Assert.Equal(FilesCommand.WriteFailed, r.Exit);
        // "$d/.gitberth-upload-$$" with d="$r/$1" and $1 empty: two slashes, as the script writes it.
        Assert.StartsWith($"cannot create {vol}//.gitberth-upload-{Environment.ProcessId}: ", r.Err);
        Assert.False(File.Exists(Path.Combine(vol, "new.txt")));
    }

    [Fact]
    public void Keeps_an_upload_only_when_its_marker_ends_it()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(_root, "upload");
        (bool, string?) Check(string came, string marker)
        {
            File.WriteAllText(path, came);
            bool whole;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
                whole = FilesCommand.ArrivedWhole(file, marker);
            return (whole, File.ReadAllText(path));
        }

        Assert.Equal((true, "hello\n"), Check("hello\n" + Marker, Marker));
        Assert.Equal((true, ""), Check(Marker, Marker));
        // Newlines after it: the shell's $(…) drops them, but they're among the last bytes it compares.
        Assert.False(Check("x" + Marker + "\n\n", Marker).Item1);
        Assert.Equal((true, "as is"), Check("as is", ""));
        Assert.False(Check("hello\n", Marker).Item1);
        Assert.False(Check("", Marker).Item1);
        Assert.False(Check(Marker + "hello", Marker).Item1);
    }

    // ---- An app's process racing the agent. In the app's container the agent runs as root, and the app's own user often
    // owns the mount (a web server's www-data): whatever it swaps in after the agent's checks must never lead the agent's
    // write, chown or delete out of the mount ----

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int fromDir, string from, int toDir, string to, uint flags);

    [DllImport("libc", EntryPoint = "symlink", SetLastError = true)]
    private static extern int Symlink(string target, string path);

    [DllImport("libc", EntryPoint = "chown", SetLastError = true)]
    private static extern int Chown(string path, uint uid, uint gid);

    // Two names swapped in one step (each becomes what the other was), as renameat2's RENAME_EXCHANGE does; nothing when
    // either isn't there.
    private static void Exchange(string a, string b) => RenameAt2(-100, a, -100, b, 2);

    /// <summary>What an app's process does over and over, on a thread of its own, from its start until it's disposed.</summary>
    private sealed class Racer : IDisposable
    {
        private volatile bool _stop;
        private readonly Thread _thread;

        public Racer(Action move)
        {
            using var running = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                running.Set();
                while (!_stop) move();
            }) { IsBackground = true };
            _thread.Start();
            running.Wait();
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join();
        }
    }

    // ---- M6a3: an upload's owner and mode, read without following a link, never set-ID ----

    [Fact]
    public void An_upload_over_a_link_takes_the_folders_owner_and_its_own_mode_never_what_the_link_points_to()
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        // A setuid file the app made in its volume, and a link to it put in place of the file the admin replaces (the
        // helper's chown/chmod --reference followed it, and gave the upload its setuid bit).
        var suid = Path.Combine(vol, "suid");
        File.WriteAllText(suid, "x");
        File.SetUnixFileMode(suid, (UnixFileMode)0x9ED); // 04755
        File.CreateSymbolicLink(Path.Combine(vol, "app.sh"), "suid");

        var agent = Agent("write", vol, "rw", ["", "app.sh", Marker], "replaced\n" + Marker);

        Assert.Equal(0, agent.Exit);
        var st = FileStat.LinkOf(Path.Combine(vol, "app.sh"))!.Value;
        Assert.True(st.IsRegularFile);
        Assert.Equal(0u, st.Permissions & 0xE00);
        Assert.Equal(FileStat.Of(vol)!.Value.Uid, st.Uid);
        Assert.Equal("replaced\n", File.ReadAllText(Path.Combine(vol, "app.sh")));
        // What the link pointed to is as it was.
        Assert.Equal(0x9EDu, FileStat.Of(suid)!.Value.Permissions);
    }

    [Fact]
    public void An_upload_over_a_setuid_file_keeps_its_owner_and_permissions_but_never_its_set_id_or_sticky_bits()
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        var tool = Path.Combine(vol, "tool");
        File.WriteAllText(tool, "old");
        File.SetUnixFileMode(tool, (UnixFileMode)0xFE8); // 07750

        var agent = Agent("write", vol, "rw", ["", "tool", Marker], "new" + Marker);

        Assert.Equal(0, agent.Exit);
        Assert.Equal(0x1E8u, FileStat.LinkOf(tool)!.Value.Permissions); // 0750
        Assert.Equal("new", File.ReadAllText(tool));
    }

    [Fact]
    public void Never_writes_an_upload_through_a_link_put_where_its_temp_file_goes()
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        var secret = Path.Combine(_root, "outside", "secret");
        // The temp file's name is known (the agent's process ID, in /proc): a link to a file outside, put back the moment it's gone.
        var tmp = Path.Combine(vol, $".gitberth-upload-{Environment.ProcessId}");

        for (var i = 0; i < 300 && File.ReadAllText(secret) == "secret"; i++)
            using (new Racer(() => Symlink(secret, tmp)))
                Agent("write", vol, "rw", ["", "new.txt", Marker], "written through the link\n" + Marker);

        Assert.Equal("secret", File.ReadAllText(secret));
    }

    [Fact]
    public void Never_gives_a_new_folders_owner_to_what_a_link_swapped_in_for_it_points_to()
    {
        if (!OperatingSystem.IsLinux() || Libc.GetUid() != 0) return;
        var vol = Tree("vol");
        // The mount's owner isn't the agent's user, as an app's isn't: an owner given through the link would show.
        Assert.Equal(0, Chown(vol, 1234, 1234));
        var secret = Path.Combine(_root, "outside", "secret");
        var made = Path.Combine(vol, "made");
        var swap = Path.Combine(vol, "swap");

        for (var i = 0; i < 300 && FileStat.Of(secret)!.Value.Uid == 0; i++)
        {
            File.CreateSymbolicLink(swap, secret);
            // The new folder swapped for the link the moment it's there.
            using (new Racer(() => Exchange(made, swap)))
                Agent("folder", vol, "rw", ["", "made"]);
            Remove(made);
            Remove(swap);
        }

        Assert.Equal(0u, FileStat.Of(secret)!.Value.Uid);
    }

    [Fact]
    public void Never_deletes_outside_through_a_link_swapped_in_for_a_folder_being_deleted()
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        var outside = Path.Combine(_root, "outside");
        var secret = Path.Combine(outside, "secret");
        var del = Path.Combine(vol, "del");
        var inner = Path.Combine(del, "d20");
        var swap = Path.Combine(vol, "swap");

        for (var i = 0; i < 100 && File.Exists(secret); i++)
        {
            for (var j = 0; j < 40; j++)
            {
                Directory.CreateDirectory(Path.Combine(del, $"d{j}"));
                File.WriteAllText(Path.Combine(del, $"d{j}", "f"), "x");
            }
            File.CreateSymbolicLink(swap, outside);
            // One of its folders swapped with a link to a folder outside, back and forth, while it's deleted.
            using (new Racer(() => Exchange(inner, swap)))
                Agent("delete", vol, "rw", ["", "del"]);
            Remove(swap);
            Remove(del);
        }

        Assert.True(File.Exists(secret), "A file outside the mount was deleted.");
    }

    // What's at a path goes, without following a link (a folder with what's in it).
    private static void Remove(string path)
    {
        if (FileStat.LinkOf(path) is not { } st) return;
        if (st.IsDirectory) Directory.Delete(path, recursive: true);
        else File.Delete(path);
    }

    [Fact]
    public void Names_types_and_times_as_find_prints_them()
    {
        Assert.Equal(["f", "d", "l", "s", "b", "c", "p", "U"], new[]
        {
            FileStat.S_IFREG, FileStat.S_IFDIR, FileStat.S_IFLNK, FileStat.S_IFSOCK, FileStat.S_IFBLK, FileStat.S_IFCHR, FileStat.S_IFIFO, 0u,
        }.Select(FilesCommand.TypeLetter));
        Assert.Equal("1733750000.0012345670", FilesCommand.FindTime(new FileStat(0, 0, 0, 0, 1733750000, 1234567, 0, 0, 1)));
    }

    [Theory]
    [InlineData("vol/sub/deeper")]
    [InlineData("vol/sub/../note.txt")]
    [InlineData("vol/link-out/secret")]
    [InlineData("vol/link-in")]
    [InlineData("vol/dangling/more")]
    [InlineData("vol/note.txt/below")]
    [InlineData("vol/link-abs")]
    [InlineData("vol/link-out/../../..")]
    [InlineData("vol//sub///./deeper/")]
    [InlineData("vol/missing/../sub")]
    [InlineData("vol/loop-a")]
    [InlineData("vol/loop-b/x")]
    public async Task Resolves_paths_as_realpath_m_does(string relative)
    {
        if (!OperatingSystem.IsLinux()) return;
        Tree("vol");
        var path = $"{_root}/{relative}";
        var start = new ProcessStartInfo("realpath", ["-m", "--", path]) { RedirectStandardOutput = true };
        using var realpath = Process.Start(start)!;
        var expected = (await realpath.StandardOutput.ReadToEndAsync()).TrimEnd('\n');
        await realpath.WaitForExitAsync();

        Assert.Equal(expected, RealPath.Resolve(path));
    }

    [Fact]
    public void Keeps_a_loops_link_as_written_and_resolves_a_relative_path_from_here()
    {
        if (!OperatingSystem.IsLinux()) return;
        var vol = Tree("vol");
        Assert.Equal(Path.Combine(vol, "loop-a"), RealPath.Resolve(Path.Combine(vol, "loop-a")));
        Assert.True(RealPath.Inside(Path.Combine(vol, "loop-a"), vol));
        Assert.True(RealPath.Inside(Path.Combine(vol, "link-in"), vol));
        Assert.False(RealPath.Inside(Path.Combine(vol, "link-out"), vol));
        Assert.Equal(Directory.GetCurrentDirectory().TrimEnd('/') + "/x", RealPath.Resolve("x"));
        Assert.True(RealPath.Within("/data", "/data"));
        Assert.True(RealPath.Within("/data/x", "/data"));
        Assert.False(RealPath.Within("/database", "/data"));
        Assert.False(RealPath.Within(null, "/data"));
        Assert.True(RealPath.Within("/data", "/"));
        Assert.Equal(("/data", "x"), RealPath.Split("/data/x/"));
        Assert.Equal(("/", "data"), RealPath.Split("/data"));
        Assert.Equal((".", "x"), RealPath.Split("x"));
        Assert.Equal(("/", ""), RealPath.Split("/"));
    }
}
