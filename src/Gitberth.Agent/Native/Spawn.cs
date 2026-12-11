using System.Runtime.InteropServices;

namespace Gitberth.Agent;

/// <summary>A child couldn't be started: the error number, what it means, and the exit code that stands for it.</summary>
internal sealed class SpawnException(int errno, string message, int? exitCode = null) : Exception(message)
{
    public int Errno { get; } = errno;

    /// <summary>The exit code Docker gives a command that couldn't start: 127 when it isn't there, 126 otherwise.</summary>
    public int ExitCode { get; } = exitCode ?? (errno == Libc.ENOENT ? 127 : 126);
}

/// <summary>What a child gets as its stdin, stdout and stderr: one of the agent's descriptors (each &gt; 2), or -1 for /dev/null.</summary>
internal readonly record struct ChildIo(int Stdin, int Stdout, int Stderr)
{
    public static readonly ChildIo Null = new(-1, -1, -1);
}

/// <summary>
/// Children, started with posix_spawn (no fork in a .NET process, and never System.Diagnostics.Process, which would reap
/// them behind the agent's back): its signal mask cleared and every signal's handling the default again (a .NET process
/// ignores SIGPIPE, which a child would keep), in a process group of its own when asked. Descriptors the agent opens are
/// all close-on-exec, so a child gets only the three it's given.
/// </summary>
internal static unsafe class Spawn
{
    /// <summary>Starts <paramref name="path"/> (a resolved path) with its arguments and environment; returns its process ID.</summary>
    /// <exception cref="SpawnException">It couldn't be started: no such file, not executable, no such folder.</exception>
    public static int Start(string path, IReadOnlyList<string> argv, IReadOnlyList<string> env, ChildIo io, string? cwd, bool newGroup)
    {
        var attr = NativeMemory.AllocZeroed(Libc.OpaqueSize);
        var actions = NativeMemory.AllocZeroed(Libc.OpaqueSize);
        var mask = NativeMemory.AllocZeroed(Libc.OpaqueSize);
        var defaults = NativeMemory.AllocZeroed(Libc.OpaqueSize);
        byte* cPath = null;
        byte** cArgv = null, cEnv = null;
        try
        {
            Check(Libc.SpawnAttrInit(attr), "posix_spawnattr_init");
            Check(Libc.FileActionsInit(actions), "posix_spawn_file_actions_init");
            Libc.SigEmptySet(mask);
            Libc.SigFillSet(defaults);
            Check(Libc.SpawnAttrSetSigMask(attr, mask), "posix_spawnattr_setsigmask");
            Check(Libc.SpawnAttrSetSigDefault(attr, defaults), "posix_spawnattr_setsigdefault");
            var flags = (short)(Libc.POSIX_SPAWN_SETSIGMASK | Libc.POSIX_SPAWN_SETSIGDEF);
            if (newGroup)
            {
                flags |= Libc.POSIX_SPAWN_SETPGROUP;
                Check(Libc.SpawnAttrSetPgroup(attr, 0), "posix_spawnattr_setpgroup");
            }
            Check(Libc.SpawnAttrSetFlags(attr, flags), "posix_spawnattr_setflags");
            Wire(actions, io.Stdin, 0, Libc.O_RDONLY);
            Wire(actions, io.Stdout, 1, Libc.O_WRONLY);
            Wire(actions, io.Stderr, 2, Libc.O_WRONLY);
            if (cwd is { Length: > 0 }) Check(Libc.FileActionsAddChdir(actions, cwd), "posix_spawn_file_actions_addchdir_np");

            cPath = Libc.Utf8(path);
            cArgv = Libc.Utf8Array(argv);
            cEnv = Libc.Utf8Array(env);
            int pid;
            var rc = Libc.PosixSpawn(&pid, cPath, actions, attr, cArgv, cEnv);
            if (rc != 0) throw new SpawnException(rc, Libc.Error(rc));
            return pid;
        }
        finally
        {
            Libc.FileActionsDestroy(actions);
            Libc.SpawnAttrDestroy(attr);
            NativeMemory.Free(attr);
            NativeMemory.Free(actions);
            NativeMemory.Free(mask);
            NativeMemory.Free(defaults);
            NativeMemory.Free(cPath);
            Libc.FreeArray(cArgv);
            Libc.FreeArray(cEnv);
        }
    }

    // The child's descriptor <target>: the agent's <fd>, or /dev/null.
    private static void Wire(void* actions, int fd, int target, int flags)
    {
        if (fd >= 0) Check(Libc.FileActionsAddDup2(actions, fd, target), "posix_spawn_file_actions_adddup2");
        else Check(Libc.FileActionsAddOpen(actions, target, "/dev/null", flags, 0), "posix_spawn_file_actions_addopen");
    }

    private static void Check(int rc, string what)
    {
        if (rc != 0) throw new SpawnException(rc, $"{what}: {Libc.Error(rc)}");
    }

    /// <summary>
    /// A pipe, both ends close-on-exec and above 2 (so a child's dup2 onto 0, 1 or 2 is never a no-op that leaves it to be
    /// closed at exec).
    /// </summary>
    public static (int Read, int Write) Pipe()
    {
        int* fds = stackalloc int[2];
        if (Libc.Pipe2(fds, Libc.O_CLOEXEC) != 0) throw new IOException($"pipe: {Libc.Error(Marshal.GetLastPInvokeError())}");
        return (Above2(fds[0]), Above2(fds[1]));
    }

    /// <summary>The descriptor moved above 2 when it's one of the standard three (closed in the agent, so taken again).</summary>
    public static int Above2(int fd)
    {
        if (fd > 2) return fd;
        var moved = Libc.Fcntl(fd, Libc.F_DUPFD_CLOEXEC, 3);
        Libc.Close(fd);
        if (moved < 0) throw new IOException($"fcntl: {Libc.Error(Marshal.GetLastPInvokeError())}");
        return moved;
    }

    /// <summary>
    /// Where a command is, as a shell finds it: a name with a / as it is, else the first executable file of that name in
    /// <paramref name="pathVariable"/>'s folders (the child's own PATH). Null when there's none.
    /// </summary>
    public static string? Resolve(string command, string? pathVariable)
    {
        if (command.Length == 0) return null;
        if (command.Contains('/')) return command;
        foreach (var dir in (pathVariable ?? DefaultPath).Split(':'))
        {
            var candidate = Path.Join(dir.Length == 0 ? "." : dir, command);
            if (FileStat.Of(candidate) is { IsRegularFile: true } st && (st.Mode & 0b001_001_001) != 0) return candidate;
        }
        return null;
    }

    /// <summary>The PATH a container gets when its image sets none (Docker's).</summary>
    public const string DefaultPath = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
}
