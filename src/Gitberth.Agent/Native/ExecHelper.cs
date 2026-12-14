using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Gitberth.Agent;

/// <summary>
/// The agent run again in front of a command, for what posix_spawn can't do: a terminal of its own, or another user.
/// <code>
/// gitberth-agent pty-exec &lt;slave&gt; [--user uid:gid[:g1,g2…]] [--cwd dir] -- &lt;path&gt; &lt;argv0&gt; [args…]
/// gitberth-agent as-user --user uid:gid[:g1,g2…] [--cwd dir] -- &lt;path&gt; &lt;argv0&gt; [args…]
/// </code>
/// In that order: a new session, whose controlling terminal the slave becomes (TIOCSCTTY) and is stdin, stdout and stderr;
/// the supplementary groups, the group and the user (setgroups, setgid, setuid); the folder; every signal's handling back to
/// the default and none blocked; then execv, with the environment it was given. That avoids fork() in a .NET process. What
/// fails is said on stderr (Docker's words where it has some), with Docker's exit code: 127 for a command that isn't there,
/// 126 for anything else.
/// </summary>
internal static unsafe class ExecHelper
{
    public const string PtyExec = "pty-exec", AsUser = "as-user";

    /// <summary>The helper's arguments for a command: its terminal (or none), user (or none), folder (or none), then the command.</summary>
    public static List<string> Arguments(string? slave, UserIds? user, string? cwd, string path, IReadOnlyList<string> argv)
    {
        var args = new List<string> { "gitberth-agent", slave is null ? AsUser : PtyExec };
        if (slave is not null) args.Add(slave);
        if (user is { } u) args.AddRange(["--user", u.ToString()]);
        if (cwd is { Length: > 0 }) args.AddRange(["--cwd", cwd]);
        args.Add("--");
        args.Add(path);
        args.AddRange(argv);
        return args;
    }

    /// <summary>Runs the helper: <paramref name="args"/> start with pty-exec or as-user. Returns only when the command couldn't start.</summary>
    public static int Run(string[] args)
    {
        string? slave = null, cwd = null;
        UserIds? user = null;
        var i = 1;
        if (args[0] == PtyExec)
        {
            if (args.Length < 2) return Fail("pty-exec needs the terminal's slave", 126);
            slave = args[i++];
        }
        for (; i < args.Length && args[i] != "--"; i++)
        {
            switch (args[i])
            {
                case "--user" when i + 1 < args.Length && UserIds.TryParse(args[i + 1], out var parsed):
                    user = parsed;
                    i++;
                    break;
                case "--cwd" when i + 1 < args.Length:
                    cwd = args[++i];
                    break;
                default:
                    return Fail($"{args[0]}: unknown option {args[i]}", 126);
            }
        }
        // After "--": the resolved path, then the command's own argv (its argv[0] first).
        if (i + 1 >= args.Length) return Fail($"{args[0]}: no command", 126);
        var path = args[i + 1];
        var argv = args[(i + 2)..];
        if (argv.Length == 0) argv = [path];

        if (slave is not null)
        {
            if (Libc.SetSid() < 0) return Fail($"setsid: {Words(Marshal.GetLastPInvokeError())}", 126);
            var fd = Libc.Open(slave, Libc.O_RDWR | Libc.O_NOCTTY, 0);
            if (fd < 0) return Fail($"{slave}: {Words(Marshal.GetLastPInvokeError())}", 126);
            if (Libc.Ioctl(fd, Libc.TIOCSCTTY, null) < 0) return Fail($"can't make {slave} the controlling terminal: {Words(Marshal.GetLastPInvokeError())}", 126);
            for (var target = 0; target <= 2; target++)
                if (Libc.Dup2(fd, target) < 0) return Fail($"dup2: {Words(Marshal.GetLastPInvokeError())}", 126);
            if (fd > 2) Libc.Close(fd);
        }
        if (user is { } ids)
        {
            var groups = ids.Groups;
            fixed (uint* list = groups)
            {
                if (Libc.SetGroups((nuint)groups.Length, list) != 0 || Libc.SetGid(ids.Gid) != 0 || Libc.SetUid(ids.Uid) != 0)
                    return Fail($"can't run as user {ids.Uid}:{ids.Gid}: {Words(Marshal.GetLastPInvokeError())}", 126);
            }
        }
        if (cwd is { Length: > 0 } && Libc.Chdir(cwd) != 0)
            return Fail($"chdir to cwd (\"{cwd}\") failed: {Words(Marshal.GetLastPInvokeError())}", 126);

        // Back to the defaults a new program expects: handlers can't survive exec, but ignored signals (SIGPIPE in a .NET
        // process) and the blocked ones would. Only the standard signals: the real-time ones are the runtime's own.
        for (var signal = 1; signal < 32; signal++)
            if (signal is not (Libc.SIGKILL or Libc.SIGSTOP)) Libc.Signal(signal, Libc.SIG_DFL);
        var empty = stackalloc byte[Libc.OpaqueSize];
        Libc.SigEmptySet(empty);
        Libc.SigProcMask(Libc.SIG_SETMASK, empty, null);

        var cPath = Libc.Utf8(path);
        var cArgv = Libc.Utf8Array(argv);
        Libc.Execv(cPath, cArgv);
        var errno = Marshal.GetLastPInvokeError();
        return Fail(ExecFailure(path, errno), errno == Libc.ENOENT ? 127 : 126);
    }

    /// <summary>Docker's words for a command that couldn't start: exec: "/bin/nope": stat /bin/nope: no such file or directory.</summary>
    public static string ExecFailure(string path, int errno) =>
        errno == Libc.ENOENT ? $"exec: \"{path}\": stat {path}: {Words(errno)}" : $"exec: \"{path}\": {Words(errno)}";

    /// <summary>Docker's words for a command it didn't find: exec: "nope": executable file not found in $PATH.</summary>
    public static string NotFound(string command) => $"exec: \"{command}\": executable file not found in $PATH";

    /// <summary>An error number's words as Go writes them (lowercase): "no such file or directory".</summary>
    public static string Words(int errno)
    {
        var text = Libc.Error(errno);
        return text.Length > 0 ? char.ToLowerInvariant(text[0]) + text[1..] : $"error {errno.ToString(CultureInfo.InvariantCulture)}";
    }

    // What went wrong, on stderr (whatever it is now: the terminal, a pipe), with the exit code.
    private static int Fail(string message, int exitCode)
    {
        var bytes = Encoding.UTF8.GetBytes(message + "\n");
        fixed (byte* p = bytes) Libc.Write(2, p, bytes.Length);
        return exitCode;
    }
}

/// <summary>A user to run as: user and group IDs and the supplementary groups, as uid:gid[:g1,g2…] on the helper's command line.</summary>
internal sealed record UserIds(uint Uid, uint Gid, uint[] Groups, string Home)
{
    public override string ToString() =>
        $"{Uid.ToString(CultureInfo.InvariantCulture)}:{Gid.ToString(CultureInfo.InvariantCulture)}:{string.Join(',', Groups.Select(g => g.ToString(CultureInfo.InvariantCulture)))}";

    public static bool TryParse(string text, out UserIds ids)
    {
        ids = null!;
        var parts = text.Split(':');
        if (parts.Length is < 2 or > 3
            || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
            || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var gid)) return false;
        var groups = new List<uint>();
        if (parts.Length == 3)
            foreach (var g in parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!uint.TryParse(g, NumberStyles.None, CultureInfo.InvariantCulture, out var group)) return false;
                groups.Add(group);
            }
        ids = new UserIds(uid, gid, [.. groups], "/");
        return true;
    }

    public bool Equals(UserIds? other) =>
        other is not null && Uid == other.Uid && Gid == other.Gid && Groups.AsSpan().SequenceEqual(other.Groups) && Home == other.Home;

    public override int GetHashCode() => HashCode.Combine(Uid, Gid, Groups.Length, Home);
}
