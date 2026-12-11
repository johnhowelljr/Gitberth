using System.Runtime.InteropServices;

namespace Gitberth.Agent;

/// <summary>
/// A pseudo-terminal for an exec with a TTY: the master stays with the agent (close-on-exec), and the child opens the
/// slave by its name (/dev/pts/N) in <see cref="ExecHelper"/>, where it becomes the child's controlling terminal.
/// </summary>
internal static unsafe class Pty
{
    /// <summary>A new terminal of <paramref name="rows"/> by <paramref name="cols"/>: its master descriptor and the slave's path.</summary>
    public static (int Master, string Slave) Open(int rows, int cols)
    {
        var master = Libc.PosixOpenPt(Libc.O_RDWR | Libc.O_NOCTTY | Libc.O_CLOEXEC);
        if (master < 0) throw new IOException($"posix_openpt: {Libc.Error(Marshal.GetLastPInvokeError())}");
        try
        {
            master = Spawn.Above2(master);
            if (Libc.GrantPt(master) != 0) throw new IOException($"grantpt: {Libc.Error(Marshal.GetLastPInvokeError())}");
            if (Libc.UnlockPt(master) != 0) throw new IOException($"unlockpt: {Libc.Error(Marshal.GetLastPInvokeError())}");
            var name = stackalloc byte[256];
            var rc = Libc.PtsNameR(master, name, 256);
            if (rc != 0) throw new IOException($"ptsname: {Libc.Error(rc)}");
            Resize(master, rows, cols);
            return (master, Marshal.PtrToStringUTF8((nint)name)!);
        }
        catch
        {
            Libc.Close(master);
            throw;
        }
    }

    /// <summary>The terminal's size (TIOCSWINSZ): what runs in it gets SIGWINCH, and `stty size` says the new one.</summary>
    public static bool Resize(int master, int rows, int cols)
    {
        var size = new Libc.WinSize { Rows = (ushort)Math.Clamp(rows, 1, 10000), Cols = (ushort)Math.Clamp(cols, 1, 10000) };
        return Libc.Ioctl(master, Libc.TIOCSWINSZ, &size) == 0;
    }

    /// <summary>The terminal's foreground process group (what the shell runs now), or -1.</summary>
    public static int ForegroundGroup(int master) => Libc.TcGetPgrp(master);
}
