using System.Runtime.InteropServices;

namespace Gitberth.Agent;

/// <summary>
/// A folder held by its descriptor. It's opened from / one name at a time, no link followed, so it's the folder that was
/// at the path then; whatever is done in it after, by a name in it or through a descriptor, stays in it, whatever link an
/// app's process swaps in meanwhile. The agent runs as root in the app's container, often over a mount the app's own user
/// owns: the Files operations and archive PUT resolve and check a path once (RealPath), and from then on change files only
/// this way, never by a path again.
/// </summary>
internal sealed unsafe class HeldFolder : IDisposable
{
    // struct dirent's d_name, alike in musl and glibc on x86-64 and arm64: after d_ino and d_off (8 bytes each), d_reclen (2)
    // and d_type (1).
    private const int DirentName = 19;

    private int _fd;

    private HeldFolder(int fd) => _fd = fd;

    public int Fd => _fd;

    /// <summary>
    /// The folder at <paramref name="resolved"/>, an absolute path without links, . or .. (RealPath's); null when a part of
    /// it isn't a folder now, or is a link now (the last error says why).
    /// </summary>
    public static HeldFolder? Open(string resolved)
    {
        var fd = Libc.Open("/", Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_CLOEXEC, 0);
        if (fd < 0) return null;
        foreach (var name in resolved.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Libc.OpenAt(fd, name, Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW | Libc.O_CLOEXEC, 0);
            var errno = Marshal.GetLastPInvokeError();
            Libc.Close(fd);
            if (next < 0)
            {
                Marshal.SetLastPInvokeError(errno);
                return null;
            }
            fd = next;
        }
        return new HeldFolder(fd);
    }

    /// <summary>The folder's own owner, mode and the rest.</summary>
    public FileStat? Self() => FileStat.OfDescriptor(_fd);

    /// <summary>What a name in it is, itself (a link's own); null when nothing's there (<paramref name="errno"/> says why).</summary>
    public FileStat? Stat(string name, out int errno) => FileStat.At(_fd, name, follow: false, out errno);

    /// <summary>
    /// rm -rf of a name in it, the way rm's fts walks: a folder is opened by its name without following a link, checked to
    /// be the one just looked at, emptied through its own descriptor, then removed; anything else is unlinked itself (a
    /// link, never what it points to). Each failure is told (<paramref name="failed"/>: the path, as
    /// <paramref name="shown"/> names it, and the error) and the rest still removed. True when it's all gone.
    /// </summary>
    public bool Remove(string name, string shown, Action<string, int> failed)
    {
        if (Stat(name, out var errno) is not { } st) return Gone(errno, shown, failed);
        if (!st.IsDirectory) return Libc.UnlinkAt(_fd, name, 0) == 0 || Gone(Marshal.GetLastPInvokeError(), shown, failed);
        var ok = true;
        using (var folder = Child(name, st, out errno))
        {
            var names = folder?.Names(out errno);
            if (folder is null || names is null)
            {
                failed(shown, errno);
                return false;
            }
            foreach (var n in names) ok &= folder.Remove(n, shown + "/" + n, failed);
        }
        return (Libc.UnlinkAt(_fd, name, Libc.AT_REMOVEDIR) == 0 || Gone(Marshal.GetLastPInvokeError(), shown, failed)) && ok;
    }

    // rm -f's way with an error: nothing there is no failure; anything else is told.
    private static bool Gone(int errno, string shown, Action<string, int> failed)
    {
        if (errno == Libc.ENOENT) return true;
        failed(shown, errno);
        return false;
    }

    // The folder of that name in it, if it's still the one stat saw (fts's check: a folder swapped in meanwhile is refused).
    private HeldFolder? Child(string name, FileStat seen, out int errno)
    {
        var fd = Libc.OpenAt(_fd, name, Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_NOFOLLOW | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return null;
        }
        var folder = new HeldFolder(fd);
        if (folder.Self() is { } now && now.Device == seen.Device && now.Inode == seen.Inode)
        {
            errno = 0;
            return folder;
        }
        folder.Dispose();
        errno = Libc.ENOENT;
        return null;
    }

    // Every name in it but . and .., read through its own descriptor.
    private List<string>? Names(out int errno)
    {
        var fd = Libc.OpenAt(_fd, ".", Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            errno = Marshal.GetLastPInvokeError();
            return null;
        }
        var dir = Libc.FdOpenDir(fd);
        if (dir == 0)
        {
            errno = Marshal.GetLastPInvokeError();
            Libc.Close(fd);
            return null;
        }
        try
        {
            var names = new List<string>();
            while (true)
            {
                var entry = Libc.ReadDir(dir);
                if (entry is null)
                {
                    // The end, or an error (readdir's errno; it starts at 0).
                    errno = Marshal.GetLastPInvokeError();
                    return errno == 0 ? names : null;
                }
                if (Marshal.PtrToStringUTF8((nint)(entry + DirentName)) is { } name && name is not ("." or "..")) names.Add(name);
            }
        }
        finally
        {
            Libc.CloseDir(dir);
        }
    }

    public void Dispose()
    {
        var fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0) Libc.Close(fd);
    }
}
