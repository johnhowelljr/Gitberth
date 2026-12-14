using System.Formats.Tar;
using System.Globalization;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Gitberth.Agent;

/// <summary>An archive call that can't be done: Docker's status for it and why.</summary>
internal sealed class ArchiveException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// GET, HEAD and PUT containers/{id}/archive (save and restore's copy of files out and in), in Docker's shapes, for the
/// container the agent runs in: its real paths, links resolved in it. GET gives a tar of the path, its entries under the
/// path's last name (a link is the link itself), with the X-Docker-Container-Path-Stat header. PUT extracts a tar into a
/// folder that's there, safely: no entry with an absolute name or a .. in it, none that lands outside the folder through a
/// link already there, and no link that points outside it; owners, modes and times as the tar has them. The kernel's own
/// file systems (/proc, /sys, /dev) and the agent's folder are never read or written.
/// </summary>
internal sealed class ContainerArchive(string agentDir)
{
    private readonly string[] _off = ["/proc", "/sys", "/dev", agentDir.TrimEnd('/')];

    /// <summary>Whether a resolved path is in one of the places never offered.</summary>
    public bool Off(string resolved) => _off.Any(o => RealPath.Within(resolved, o));

    /// <summary>
    /// The path GET and HEAD archive, as Docker resolves it in the container: its folder's links followed, its last part
    /// not (a link is archived as itself) unless the path ends with / or /.
    /// </summary>
    public string Locate(string path)
    {
        if (path.Length == 0) throw new ArchiveException(400, "path is required");
        var absolute = path.StartsWith('/') ? path : "/" + path;
        string resolved;
        if (absolute.EndsWith('/') || absolute.EndsWith("/.", StringComparison.Ordinal) || absolute.EndsWith("/..", StringComparison.Ordinal))
            resolved = RealPath.Resolve(absolute);
        else
        {
            var (dir, name) = RealPath.Split(absolute);
            var folder = RealPath.Resolve(dir);
            resolved = folder == "/" ? "/" + name : folder + "/" + name;
        }
        if (Off(resolved)) throw new ArchiveException(403, $"{path} isn't offered: it's the kernel's or Gitberth's agent's own.");
        if (FileStat.LinkOf(resolved) is null) throw Missing(path);
        return resolved;
    }

    private static ArchiveException Missing(string path) => new(404, $"Could not find the file {path} in container");

    /// <summary>The X-Docker-Container-Path-Stat header's value: base64 of {name, size, mode (Go's FileMode), mtime, linkTarget}.</summary>
    public static string PathStat(string resolved)
    {
        var st = FileStat.LinkOf(resolved) ?? throw Missing(resolved);
        var mtime = DateTime.UnixEpoch.AddSeconds(st.MtimeSeconds).AddTicks(st.MtimeNanos / 100);
        var stat = new PathStatAnswer(resolved == "/" ? "/" : Path.GetFileName(resolved), st.Size, GoMode(st),
            mtime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + "Z", st.IsLink ? Libc.LinkTarget(resolved) ?? "" : "");
        return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(stat, AgentJson.Default.PathStatAnswer));
    }

    /// <summary>A mode as Go's os.FileMode carries it: the permission bits, and the type and special bits up high.</summary>
    internal static uint GoMode(FileStat st)
    {
        var mode = st.Mode & 0x1FF;
        mode |= st.Type switch
        {
            FileStat.S_IFDIR => 1u << 31,
            FileStat.S_IFLNK => 1u << 27,
            FileStat.S_IFBLK => 1u << 26,
            FileStat.S_IFIFO => 1u << 25,
            FileStat.S_IFSOCK => 1u << 24,
            FileStat.S_IFCHR => (1u << 26) | (1u << 21),
            _ => 0u,
        };
        if ((st.Mode & 0x800) != 0) mode |= 1u << 23;
        if ((st.Mode & 0x400) != 0) mode |= 1u << 22;
        if ((st.Mode & 0x200) != 0) mode |= 1u << 20;
        return mode;
    }

    /// <summary>A tar of the resolved path (PAX), its entries under its last name, folders walked without following links.</summary>
    public void Write(Stream to, string resolved)
    {
        using var tar = new TarWriter(to, TarEntryFormat.Pax, leaveOpen: true);
        var name = resolved == "/" ? "." : Path.GetFileName(resolved);
        Add(tar, resolved, name);
    }

    private void Add(TarWriter tar, string path, string name)
    {
        if (FileStat.LinkOf(path) is not { } st || st.Type == FileStat.S_IFSOCK) return;
        tar.WriteEntry(path, st.IsDirectory ? name + "/" : name);
        if (!st.IsDirectory) return;
        List<string> entries;
        try
        {
            entries = [.. Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true })];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var entry in entries)
            if (!Off(entry)) Add(tar, entry, name + "/" + Path.GetFileName(entry));
    }

    /// <summary>
    /// The tar extracted into <paramref name="path"/>, which must be a folder that's there. With
    /// <paramref name="noOverwriteDirNonDir"/>, a folder is never replaced by something else, nor something else by a folder.
    /// Each entry's folder is resolved and checked, then held by its descriptor (<see cref="HeldFolder"/>): what's made,
    /// replaced or given its owner, mode and time is reached only through it and its own descriptor, so a link an app's
    /// process swaps in meanwhile never leads it elsewhere.
    /// </summary>
    public void Extract(Stream tarStream, string path, bool noOverwriteDirNonDir)
    {
        var absolute = path.StartsWith('/') ? path : "/" + path;
        var root = RealPath.Resolve(absolute);
        if (FileStat.Of(root) is not { } st) throw Missing(path);
        if (!st.IsDirectory) throw new ArchiveException(400, "extraction point is not a directory");
        if (Off(root)) throw new ArchiveException(403, $"{path} isn't offered: it's the kernel's or Gitberth's agent's own.");
        var folders = new List<(string Dir, string Name, TarEntry Entry)>();
        using var reader = new TarReader(tarStream, leaveOpen: true);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes) continue;
            var relative = Relative(entry.Name) ?? throw Refused(entry.Name, path);
            if (relative.Length == 0) continue;
            var (dir, name) = Place(root, relative) ?? throw Refused(entry.Name, path);
            var target = Join(dir, name);
            using var folder = HeldFolder.Open(dir) ?? throw Failed(target);
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    if (folder.Stat(name, out _) is not { IsDirectory: true })
                    {
                        Clear(folder, name, target, directory: true, noOverwriteDirNonDir);
                        if (Libc.MkdirAt(folder.Fd, name, 0x1C0) != 0) throw Failed(target);
                    }
                    folders.Add((dir, name, entry));
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    Clear(folder, name, target, directory: false, noOverwriteDirNonDir);
                    var fd = Libc.OpenAt(folder.Fd, name, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW | Libc.O_CLOEXEC, 0x180);
                    if (fd < 0) throw Failed(target);
                    using (var file = new FileStream(new SafeFileHandle(fd, ownsHandle: true), FileAccess.Write, 64 * 1024))
                    {
                        entry.DataStream?.CopyTo(file);
                        file.Flush();
                        Finish(fd, entry);
                    }
                    break;
                case TarEntryType.SymbolicLink:
                    if (!PointsInside(root, target, entry.LinkName)) throw Refused(entry.Name, path);
                    Clear(folder, name, target, directory: false, noOverwriteDirNonDir);
                    if (Libc.SymlinkAt(entry.LinkName, folder.Fd, name) != 0) throw Failed(target);
                    FinishLink(folder, name, entry);
                    break;
                case TarEntryType.HardLink:
                    if ((Relative(entry.LinkName) is { Length: > 0 } from ? Place(root, from) : null) is not { } source) throw Refused(entry.Name, path);
                    using (var sourceFolder = HeldFolder.Open(source.Dir))
                    {
                        if (sourceFolder is null || sourceFolder.Stat(source.Name, out _) is null) throw Refused(entry.Name, path);
                        Clear(folder, name, target, directory: false, noOverwriteDirNonDir);
                        if (Libc.LinkAt(sourceFolder.Fd, source.Name, folder.Fd, name, 0) != 0) throw Failed(target);
                    }
                    break;
                default:
                    // Devices and pipes: a container can't make devices, and a pipe of a saved folder is nobody's data.
                    break;
            }
        }
        // Folders last, deepest first, so their times aren't changed by what went into them; each opened again without
        // following a link (one swapped in for it meanwhile is left as it is).
        for (var i = folders.Count - 1; i >= 0; i--)
        {
            var (dir, name, entry) = folders[i];
            using var parent = HeldFolder.Open(dir);
            if (parent is null) continue;
            var fd = Libc.OpenAt(parent.Fd, name, Libc.O_RDONLY | Libc.O_DIRECTORY | Libc.O_NOFOLLOW | Libc.O_CLOEXEC, 0);
            if (fd < 0) continue;
            Finish(fd, entry);
            Libc.Close(fd);
        }
    }

    private static string Join(string dir, string name) => dir == "/" ? "/" + name : dir + "/" + name;

    /// <summary>An entry's name inside the folder ("a/b", "" for the folder itself); null for an absolute one or one with "..".</summary>
    internal static string? Relative(string name)
    {
        if (name.StartsWith('/')) return null;
        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToList();
        return parts.Contains("..") ? null : string.Join('/', parts);
    }

    /// <summary>
    /// Where an entry goes: its folder resolved in the container (links followed), which must be the root or under it, and
    /// its name there; null when not.
    /// </summary>
    internal (string Dir, string Name)? Place(string root, string relative)
    {
        var (dir, name) = RealPath.Split(root + "/" + relative);
        var folder = RealPath.Resolve(dir);
        if (!RealPath.Within(folder, root) || Off(folder)) return null;
        return (folder, name);
    }

    /// <summary>Whether a link at <paramref name="at"/> with <paramref name="target"/> points to the root or under it (read as written).</summary>
    internal static bool PointsInside(string root, string at, string target)
    {
        if (target.Length == 0) return false;
        var from = target.StartsWith('/') ? target : RealPath.Split(at).Dir + "/" + target;
        var parts = new List<string>();
        foreach (var part in from.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return RealPath.Within("/" + string.Join('/', parts), root);
    }

    // What's at the name makes way: a file or link goes (never written through), a folder only for a folder's place
    // unless noOverwriteDirNonDir refuses; a folder in a file's place, and a file in a folder's, are Docker's 400 then.
    private static void Clear(HeldFolder folder, string name, string target, bool directory, bool noOverwriteDirNonDir)
    {
        if (folder.Stat(name, out _) is not { } st) return;
        if (st.IsDirectory)
        {
            if (directory) return;
            if (noOverwriteDirNonDir) throw new ArchiveException(400, $"cannot overwrite directory \"{target}\" with non-directory");
            string? why = null;
            if (!folder.Remove(name, target, (at, errno) => why ??= $"{at}: {Libc.Error(errno)}")) throw new ArchiveException(500, why ?? target);
            return;
        }
        if (directory && noOverwriteDirNonDir) throw new ArchiveException(400, $"cannot overwrite non-directory \"{target}\" with directory");
        if (Libc.UnlinkAt(folder.Fd, name, 0) != 0) throw Failed(target);
    }

    // The entry's owner, mode and time, through the descriptor of what was made.
    private static unsafe void Finish(int fd, TarEntry entry)
    {
        Libc.FChown(fd, (uint)entry.Uid, (uint)entry.Gid);
        Libc.FChmod(fd, (uint)entry.Mode);
        var times = stackalloc long[4];
        Times(entry, times);
        Libc.FUtimens(fd, times);
    }

    // A link's own owner and time (it has no mode of its own), never what it points to.
    private static unsafe void FinishLink(HeldFolder folder, string name, TarEntry entry)
    {
        Libc.FChownAt(folder.Fd, name, (uint)entry.Uid, (uint)entry.Gid, Libc.AT_SYMLINK_NOFOLLOW);
        var times = stackalloc long[4];
        Times(entry, times);
        Libc.UtimensAt(folder.Fd, name, times, Libc.AT_SYMLINK_NOFOLLOW);
    }

    // utimensat's two times, access and change, both the entry's.
    private static unsafe void Times(TarEntry entry, long* times)
    {
        times[0] = times[2] = entry.ModificationTime.ToUnixTimeSeconds();
        times[1] = times[3] = entry.ModificationTime.UtcTicks % TimeSpan.TicksPerSecond * 100;
    }

    private static ArchiveException Refused(string name, string path) =>
        new(400, $"{name}: refused, it would land outside {path} (an absolute name, a \"..\", or a link that leads out)");

    private static ArchiveException Failed(string target) =>
        new(500, $"{target}: {Libc.Error(System.Runtime.InteropServices.Marshal.GetLastPInvokeError())}");
}
