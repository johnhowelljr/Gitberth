using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Gitberth.Agent;

namespace Gitberth.Tests.Agent;

/// <summary>
/// The agent's own calls into the C library, in this process where that's safe (Linux): struct stat as both
/// architectures lay it out, children started with posix_spawn (signals back to their defaults, a group of their own) and
/// reaped by their own process ID, pipes and terminals. Its helper (execv), its reaper (waitpid(-1)) and its signals would
/// take this process's place or its children: the contract runs them, in the published file.
/// </summary>
public sealed class AgentNativeTests
{
    [Theory]
    [InlineData(Architecture.X64, 24, 28, 32)]
    [InlineData(Architecture.Arm64, 16, 24, 28)]
    public void Reads_struct_stat_as_each_architecture_lays_it_out(Architecture architecture, int modeAt, int uidAt, int gidAt)
    {
        var s = new byte[256];
        BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(0), 66);
        BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(8), 77);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(modeAt), FileStat.S_IFREG | 0x1A4);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(uidAt), 1000);
        BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(gidAt), 1001);
        if (architecture == Architecture.X64) BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(16), 3);
        else BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(20), 3);
        BinaryPrimitives.WriteInt64LittleEndian(s.AsSpan(48), 12345);
        BinaryPrimitives.WriteInt64LittleEndian(s.AsSpan(88), 1_733_750_000);
        BinaryPrimitives.WriteInt64LittleEndian(s.AsSpan(96), 123_456_789);

        var st = FileStat.Parse(s, architecture);

        Assert.Equal(new FileStat(FileStat.S_IFREG | 0x1A4, 1000, 1001, 12345, 1_733_750_000, 123_456_789, 66, 77, 3), st);
        Assert.Equal((true, false, false, 0x1A4u), (st.IsRegularFile, st.IsDirectory, st.IsLink, st.Permissions));
    }

    [Fact]
    public void Stats_a_real_file_its_link_and_what_isnt_there()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("gbagent-stat-").FullName;
        try
        {
            var file = Path.Combine(dir, "f");
            File.WriteAllText(file, "12345");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            File.CreateSymbolicLink(Path.Combine(dir, "l"), "f");

            var st = FileStat.Of(file)!.Value;
            Assert.Equal((5L, 0x184u, true), (st.Size, st.Permissions, st.IsRegularFile));
            Assert.Equal(File.GetLastWriteTimeUtc(file), DateTime.UnixEpoch.AddSeconds(st.MtimeSeconds).AddTicks(st.MtimeNanos / 100));
            Assert.True(FileStat.LinkOf(Path.Combine(dir, "l"))!.Value.IsLink);
            Assert.Equal(st.Inode, FileStat.Of(Path.Combine(dir, "l"))!.Value.Inode);
            Assert.Equal("f", Libc.LinkTarget(Path.Combine(dir, "l")));
            Assert.Null(Libc.LinkTarget(file));
            Assert.Null(FileStat.Read(Path.Combine(dir, "missing"), follow: true, out var errno));
            Assert.Equal(Libc.ENOENT, errno);
            Assert.True(FileStat.Of(dir)!.Value.IsDirectory);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static extern int WaitPid(int pid, out int status, int options);

    // A child started by the agent's own posix_spawn, its stdout (and stderr) through a pipe, waited for by its ID.
    private static (int Exit, string Output) Run(IReadOnlyList<string> argv, IReadOnlyList<string> env, string? cwd = null, bool newGroup = false, string? path = null)
    {
        var (read, write) = Spawn.Pipe();
        int pid;
        try
        {
            pid = Spawn.Start(path ?? argv[0], argv, env, new ChildIo(-1, write, write), cwd, newGroup);
        }
        finally
        {
            Libc.Close(write);
        }
        using var output = new FdStream(read);
        var text = new StreamReader(output).ReadToEnd();
        Assert.Equal(pid, WaitPid(pid, out var status, 0));
        return (Children.ExitCode(status), text);
    }

    [Fact]
    public void Starts_a_child_with_its_environment_folder_and_every_signal_back_to_its_default()
    {
        if (!OperatingSystem.IsLinux()) return;
        // This process ignores SIGPIPE, as every .NET process does; its child doesn't, and blocks nothing.
        var (exit, output) = Run(["/bin/sh", "-c", "echo \"$WORD\"; pwd; grep -E '^Sig(Ign|Blk)' /proc/self/status; exit 3"],
            ["WORD=hello", "PATH=/usr/bin:/bin"], cwd: "/tmp");

        Assert.Equal(3, exit);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["hello", "/tmp"], lines[..2]);
        Assert.Contains("SigBlk:\t0000000000000000", lines);
        // The standard signals (1 to 31) all at their defaults, SIGPIPE too; the C library's own real-time ones are its business.
        var ignored = Convert.ToUInt64(lines.Single(l => l.StartsWith("SigIgn:", StringComparison.Ordinal))[7..].Trim(), 16);
        Assert.Equal(0UL, ignored & 0x7FFFFFFF);
    }

    [Fact]
    public void Starts_a_child_in_a_process_group_of_its_own_when_asked()
    {
        if (!OperatingSystem.IsLinux()) return;
        var own = Run(["/bin/sh", "-c", "echo $$; cut -d' ' -f5 /proc/self/stat"], ["PATH=/usr/bin:/bin"], newGroup: true).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // The cut's group is the shell's, which is the shell's own process ID.
        Assert.Equal(own[0], own[1]);
        var shared = Run(["/bin/sh", "-c", "echo $$; cut -d' ' -f5 /proc/self/stat"], ["PATH=/usr/bin:/bin"]).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEqual(shared[0], shared[1]);
        // Its end by a signal is 128 and the signal's number.
        Assert.Equal(128 + 15, Run(["/bin/sh", "-c", "kill -TERM $$"], ["PATH=/usr/bin:/bin"]).Exit);
    }

    [Fact]
    public void Says_dockers_words_for_a_command_that_cant_start()
    {
        if (!OperatingSystem.IsLinux()) return;
        var missing = Assert.Throws<SpawnException>(() => Spawn.Start("/bin/nope-gbagent", ["nope"], [], ChildIo.Null, null, false));
        Assert.Equal((Libc.ENOENT, 127), (missing.Errno, missing.ExitCode));
        Assert.Equal(126, new SpawnException(Libc.EACCES, "denied").ExitCode);
        Assert.Equal(126, new SpawnException(Libc.ENOENT, "no folder", 126).ExitCode);

        Assert.Equal("exec: \"/bin/nope\": stat /bin/nope: no such file or directory", ExecHelper.ExecFailure("/bin/nope", Libc.ENOENT));
        Assert.Equal("exec: \"/etc/passwd\": permission denied", ExecHelper.ExecFailure("/etc/passwd", Libc.EACCES));
        Assert.Equal("exec: \"nope\": executable file not found in $PATH", ExecHelper.NotFound("nope"));
        Assert.Equal("no such file or directory", ExecHelper.Words(Libc.ENOENT));
    }

    [Fact]
    public void Finds_a_command_in_the_childs_own_path()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("gbagent-path-").FullName;
        try
        {
            var tool = Path.Combine(dir, "gbtool");
            File.WriteAllText(tool, "#!/bin/sh\n");
            File.WriteAllText(Path.Combine(dir, "notexec"), "");
            Directory.CreateDirectory(Path.Combine(dir, "afolder"));
            Assert.Null(Spawn.Resolve("gbtool", "/nowhere"));
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.Equal(tool, Spawn.Resolve("gbtool", $"/nowhere:{dir}"));
            Assert.Null(Spawn.Resolve("notexec", dir));
            Assert.Null(Spawn.Resolve("afolder", dir));
            Assert.Equal("./x/y", Spawn.Resolve("./x/y", null));
            Assert.Null(Spawn.Resolve("", null));
            Assert.EndsWith("/sh", Spawn.Resolve("sh", null));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Gives_pipes_above_the_standard_three_and_streams_that_stop_when_told()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (read, write) = Spawn.Pipe();
        Assert.True(read > 2 && write > 2);
        Assert.Equal(Libc.FD_CLOEXEC, Libc.Fcntl(read, Libc.F_GETFD, 0) & Libc.FD_CLOEXEC);
        using var reader = new FdStream(read);
        using (var writer = new FdStream(write))
        {
            writer.Write("abc"u8);
            var buffer = new byte[16];
            Assert.Equal(3, reader.Read(buffer));
            Assert.Equal(0, reader.Read(Span<byte>.Empty));
            // Told to stop with nothing there: it ends rather than waiting.
            reader.Stop();
            Assert.Equal(0, reader.Read(buffer));
            Assert.Equal(reader.Fd, read);
            Assert.False(reader.CanSeek);
            Assert.Throws<NotSupportedException>(() => reader.Length);
        }
        // Its writer gone: the end.
        var (r2, w2) = Spawn.Pipe();
        using var second = new FdStream(r2);
        new FdStream(w2).Dispose();
        Assert.Equal(0, second.Read(new byte[4]));
        var ended = new FdStream(Spawn.Pipe().Write);
        ended.Dispose();
        Assert.Throws<ObjectDisposedException>(() => ended.Write("x"u8));
        Assert.Equal(0, ended.Read(new byte[1]));

        // A descriptor among the standard three is moved above them.
        var low = Libc.Open("/dev/null", Libc.O_RDONLY, 0);
        Assert.True(Spawn.Above2(low) > 2);
    }

    [Fact]
    public void Opens_a_terminal_whose_size_a_command_sees_and_follows()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (master, slave) = Pty.Open(rows: 24, cols: 80);
        try
        {
            Assert.Matches(@"^/dev/pts/\d+$", slave);
            Assert.Equal("24 80", SizeOf(slave));
            Assert.True(Pty.Resize(master, 40, 100));
            Assert.Equal("40 100", SizeOf(slave));
            Assert.False(Pty.Resize(-1, 1, 1));
            Assert.True(Pty.ForegroundGroup(master) <= 0);
        }
        finally
        {
            Libc.Close(master);
        }
    }

    // stty size, with the terminal's slave as its stdin.
    private static string SizeOf(string slave)
    {
        var fd = Libc.Open(slave, Libc.O_RDWR | Libc.O_NOCTTY | Libc.O_CLOEXEC, 0);
        Assert.True(fd >= 0);
        try
        {
            var high = Spawn.Above2(fd);
            var (read, write) = Spawn.Pipe();
            var pid = Spawn.Start("/bin/sh", ["sh", "-c", "stty size"], ["PATH=/usr/bin:/bin"], new ChildIo(high, write, write), null, false);
            Libc.Close(write);
            using var output = new FdStream(read);
            var text = new StreamReader(output, Encoding.UTF8).ReadToEnd().Trim();
            WaitPid(pid, out _, 0);
            Libc.Close(high);
            return text;
        }
        catch
        {
            Libc.Close(fd);
            throw;
        }
    }

    [Fact]
    public void Writes_the_helpers_command_line_for_a_terminal_a_user_and_a_folder()
    {
        Assert.Equal(["gitberth-agent", "pty-exec", "/dev/pts/3", "--user", "0:0:1,2", "--cwd", "/srv", "--", "/bin/sh", "sh", "-l"],
            ExecHelper.Arguments("/dev/pts/3", new UserIds(0, 0, [1, 2], "/root"), "/srv", "/bin/sh", ["sh", "-l"]));
        Assert.Equal(["gitberth-agent", "as-user", "--user", "1:2:", "--", "/bin/id", "id"],
            ExecHelper.Arguments(null, new UserIds(1, 2, [], "/"), null, "/bin/id", ["id"]));
        Assert.Equal(143, Children.ExitCode(15));
        Assert.Equal(42, Children.ExitCode(42 << 8));
        Assert.False(Children.SignalGroup(0, Libc.SIGTERM));
    }
}
