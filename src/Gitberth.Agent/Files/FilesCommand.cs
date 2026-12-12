using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Gitberth.Agent;

/// <summary>
/// The Files tab's seven operations, for a container no helper can share a mount with (a Proxmox one), run through exec:
/// <code>
/// gitberth-agent files &lt;list|read|archive|write|folder|rename|delete&gt; &lt;mount path&gt; &lt;ro|rw&gt; &lt;arguments&gt;
/// </code>
/// Each gives what Gitberth's helper scripts give (Workbench/AppFiles.cs: ListScript, ReadScript, ArchiveScript,
/// WriteScript with ArrivedWhole, FolderScript, RenameScript, DeleteScript, and the Guard before them), the mount path in
/// place of the helper's /mnt or /w: the same output, the same words on stderr and the same exit codes, so AppFiles reads
/// them with its own parser and says the same sentences. New files 0644 and folders 0755 (umask 022), and owners and
/// modes as the scripts leave them. A path that resolves outside the mount (links followed) is refused (3), and so is a
/// name with a / in it, or . or .. (the scripts trust AppFiles for those). With ro, nothing is changed: a change is
/// refused (10, "read-only"). Unlike the scripts, which ran in a helper that held only the mount, the agent runs in the
/// app's container, as root, often over a mount the app's own user owns: after its checks, a change is made only through
/// the folder's descriptor (<see cref="HeldFolder"/>) and the new file's own, so no link the app swaps in meanwhile leads
/// its write, owner, mode or delete out of the mount.
/// </summary>
internal sealed class FilesCommand
{
    public const int Outside = 3, Missing = 4, Taken = 5, TooLarge = 6, NotAFolder = 7, WriteFailed = 8, CutShort = 9, ReadOnly = 10;

    /// <summary>The listing's most records (the script's head -z -n 5001: AppFiles shows 5000 and says there were more).</summary>
    public const int MaxRecords = 5001;

    public const string Usage = "usage: gitberth-agent files <list|read|archive|write|folder|rename|delete> <mount path> <ro|rw> <arguments>";

    private readonly Stream _stdin, _stdout, _stderr;
    private readonly string _mount, _root;
    private readonly string[] _args;

    private FilesCommand(string mount, string[] args, Stream stdin, Stream stdout, Stream stderr)
    {
        _mount = mount.Length > 1 ? mount.TrimEnd('/') : mount;
        _root = RealPath.Resolve(_mount);
        _args = args;
        _stdin = stdin;
        _stdout = stdout;
        _stderr = stderr;
    }

    /// <summary>
    /// The command: <paramref name="args"/> are the operation, the mount path, ro or rw, then the operation's own (the
    /// script's $1, $2, $3; a missing one is empty, as in the script). Returns the exit code.
    /// </summary>
    public static int Run(IReadOnlyList<string> args, Stream stdin, Stream stdout, Stream stderr)
    {
        if (args.Count < 3 || args[2] is not ("ro" or "rw") || args[1].Length == 0 || !args[1].StartsWith('/'))
        {
            Say(stderr, Usage);
            return 2;
        }
        var files = new FilesCommand(args[1], [.. args.Skip(3)], stdin, stdout, stderr);
        var changes = args[0] is "write" or "folder" or "rename" or "delete";
        if (changes && args[2] == "ro") return files.Fail("read-only", ReadOnly);
        return args[0] switch
        {
            "list" => files.List(),
            "read" => files.Read(),
            "archive" => files.Archive(),
            "write" => files.Write(),
            "folder" => files.Folder(),
            "rename" => files.Rename(),
            "delete" => files.Delete(),
            _ => Unknown(stderr),
        };
    }

    private static int Unknown(Stream stderr)
    {
        Say(stderr, Usage);
        return 2;
    }

    private string Arg(int i) => i < _args.Length ? _args[i] : "";

    // "$r/$1": the mount's path, then the argument as given.
    private string Under(string relative) => _mount + "/" + relative;

    // The scripts' inside: realpath -m, then the mount or under it. The path resolved, or null when it's outside.
    private string? Inside(string path) => RealPath.Resolve(path) is var resolved && RealPath.Within(resolved, _root) ? resolved : null;

    // ---- list: find . -mindepth 1 -maxdepth 1 -printf '%y\t%s\t%T@\t%m\t%U\t%G\t%l\t%f\0' | head -z -n 5001 ----

    private int List()
    {
        var p = Under(Arg(0));
        if (Inside(p) is null) return Fail("outside the volume", Outside);
        if (FileStat.Of(p) is not { } st) return Fail("missing", Missing);
        if (!st.IsDirectory) return Fail("not a folder", NotAFolder);
        var written = 0;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(p, "*", Everything))
            {
                if (written == MaxRecords) break;
                var name = Path.GetFileName(entry);
                if (FileStat.Read(entry, follow: false, out var errno) is not { } e)
                {
                    Say(_stderr, $"find: './{name}': {Libc.Error(errno)}");
                    continue;
                }
                var record = string.Join('\t', TypeLetter(e.Type), e.Size.ToString(CultureInfo.InvariantCulture), FindTime(e),
                    Convert.ToString(e.Permissions, 8), e.Uid.ToString(CultureInfo.InvariantCulture), e.Gid.ToString(CultureInfo.InvariantCulture),
                    e.IsLink ? Libc.LinkTarget(entry) ?? "" : "", name);
                _stdout.Write(Encoding.UTF8.GetBytes(record));
                _stdout.WriteByte(0);
                written++;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Say(_stderr, $"find: '.': {ex.Message}");
        }
        return 0;
    }

    /// <summary>Every name in a folder, hidden ones too, in the order the folder gives them (find's).</summary>
    private static readonly EnumerationOptions Everything = new()
    {
        AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false, ReturnSpecialDirectories = false, MatchType = MatchType.Simple,
    };

    /// <summary>find's %y: f, d, l, s, b, c, p, or U.</summary>
    internal static string TypeLetter(uint type) => type switch
    {
        FileStat.S_IFREG => "f",
        FileStat.S_IFDIR => "d",
        FileStat.S_IFLNK => "l",
        FileStat.S_IFSOCK => "s",
        FileStat.S_IFBLK => "b",
        FileStat.S_IFCHR => "c",
        FileStat.S_IFIFO => "p",
        _ => "U",
    };

    /// <summary>find's %T@: the seconds, a point, the nanoseconds in nine digits and a 0 (GNU findutils' own way).</summary>
    internal static string FindTime(FileStat st) =>
        st.MtimeSeconds.ToString(CultureInfo.InvariantCulture) + "." + st.MtimeNanos.ToString("D9", CultureInfo.InvariantCulture) + "0";

    // ---- read: the file, when it's one (links followed), unless it's larger than $2 (stat's size, the link's own) ----

    private int Read()
    {
        var p = Under(Arg(0));
        if (Inside(p) is null) return Fail("outside the volume", Outside);
        if (FileStat.Of(p) is not { IsRegularFile: true }) return Fail("not a file", Missing);
        if (long.TryParse(Arg(1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var most) && most >= 0
            && FileStat.LinkOf(p) is { } own && own.Size > most)
            return Fail("too large", TooLarge);
        try
        {
            using var file = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            file.CopyTo(_stdout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail($"cat: {p}: {ex.Message}", 1);
        }
        return 0;
    }

    // ---- archive: cd "$p" && tar -czf - . ----

    private int Archive()
    {
        var p = Under(Arg(0));
        if (Inside(p) is null) return Fail("outside the volume", Outside);
        if (FileStat.Of(p) is not { IsDirectory: true }) return Fail("not a folder", Missing);
        using (var gzip = new GZipStream(_stdout, CompressionLevel.Optimal, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Gnu, leaveOpen: true))
        {
            tar.WriteEntry(p, "./");
            AddTree(tar, p, "./");
        }
        return 0;
    }

    // A folder's entries, each folder's own right after it, as GNU tar walks them; sockets are left out, as tar leaves them.
    private void AddTree(TarWriter tar, string dir, string prefix)
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(dir, "*", Everything).ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Say(_stderr, $"tar: {prefix}: Cannot open: {ex.Message}");
            return;
        }
        foreach (var entry in entries)
        {
            var name = prefix + Path.GetFileName(entry);
            if (FileStat.LinkOf(entry) is not { } st) continue;
            if (st.Type == FileStat.S_IFSOCK)
            {
                Say(_stderr, $"tar: {name}: socket ignored");
                continue;
            }
            try
            {
                tar.WriteEntry(entry, st.IsDirectory ? name + "/" : name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Say(_stderr, $"tar: {name}: {ex.Message}");
                continue;
            }
            if (st.IsDirectory) AddTree(tar, entry, name + "/");
        }
    }

    // ---- write: $2 in folder $1 from stdin, kept only when it ends with its marker $3 (ArrivedWhole) ----

    private int Write()
    {
        var d = Under(Arg(0));
        if (Inside(d) is not { } real) return Fail("outside the volume", Outside);
        if (FileStat.Of(d) is not { IsDirectory: true }) return Fail("no such folder", Missing);
        if (!PlainName(Arg(1))) return Fail("outside the volume", Outside);
        var name = Arg(1);
        var t = d + "/" + name;
        if (Inside(t) is null) return Fail("outside the volume", Outside);
        if (FileStat.Of(t) is { IsDirectory: true }) return Fail("a folder", Taken);
        using var folder = HeldFolder.Open(real);
        if (folder is null || folder.Self() is not { } own) return Fail("no such folder", Missing);
        var tmpName = $".gitberth-upload-{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}";
        var tmp = $"{d}/{tmpName}";
        // Made new by this call: whatever was left in its place goes first, and one put back meanwhile (a link) is refused,
        // never opened.
        Libc.UnlinkAt(folder.Fd, tmpName, 0);
        var fd = Libc.OpenAt(folder.Fd, tmpName, Libc.O_RDWR | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW | Libc.O_CLOEXEC, 0x1B6);
        if (fd < 0) return Fail($"cannot create {tmp}: {Errno()}", WriteFailed);
        using var file = new FileStream(new SafeFileHandle(fd, ownsHandle: true), FileAccess.ReadWrite, 64 * 1024);
        try
        {
            _stdin.CopyTo(file);
            file.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Libc.UnlinkAt(folder.Fd, tmpName, 0);
            return Fail($"cat: write error: {ex.Message}", WriteFailed);
        }
        if (!ArrivedWhole(file, Arg(2)))
        {
            Libc.UnlinkAt(folder.Fd, tmpName, 0);
            return Fail("cut short", CutShort);
        }
        // chown and chmod --reference, through the file's own descriptor: the file it replaces, read in the held folder
        // without following a link (one the app put in its place never lends the upload another file's owner or mode), its
        // set-ID and sticky bits dropped (an upload is never made setuid or setgid); else, a link or nothing there, the folder's owner.
        if (folder.Stat(name, out _) is { IsRegularFile: true } existing)
        {
            if (Libc.FChown(fd, existing.Uid, existing.Gid) != 0) Say(_stderr, $"chown: changing ownership of '{tmp}': {Errno()}");
            if (Libc.FChmod(fd, existing.Permissions & 0x1FF) != 0) Say(_stderr, $"chmod: changing permissions of '{tmp}': {Errno()}");
        }
        else if (Libc.FChown(fd, own.Uid, own.Gid) != 0)
        {
            Say(_stderr, $"chown: changing ownership of '{tmp}': {Errno()}");
        }
        if (Libc.RenameAt(folder.Fd, tmpName, folder.Fd, name) != 0) return Fail($"mv: cannot move '{tmp}' to '{t}': {Errno()}", 1);
        return 0;
    }

    /// <summary>
    /// ArrivedWhole: the file's last bytes, its trailing newlines dropped as the shell's $(…) drops them, are the marker;
    /// then the marker comes off (truncate -s -N). An empty marker is always there.
    /// </summary>
    internal static bool ArrivedWhole(FileStream file, string marker)
    {
        var expected = Encoding.UTF8.GetBytes(marker);
        var size = file.Length;
        var tail = new byte[(int)Math.Min(size, expected.Length)];
        file.Position = size - tail.Length;
        file.ReadExactly(tail);
        var end = tail.Length;
        while (end > 0 && tail[end - 1] == '\n') end--;
        if (!tail.AsSpan(0, end).SequenceEqual(expected)) return false;
        try
        {
            file.SetLength(Math.Max(0, size - expected.Length));
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // ---- folder: mkdir $2 in folder $1, with the folder's owner ----

    private int Folder()
    {
        var d = Under(Arg(0));
        if (Inside(d) is not { } real) return Fail("outside the volume", Outside);
        if (FileStat.Of(d) is not { IsDirectory: true }) return Fail("no such folder", Missing);
        if (!PlainName(Arg(1))) return Fail("outside the volume", Outside);
        var t = d + "/" + Arg(1);
        if (Exists(t)) return Fail("exists", Taken);
        using var folder = HeldFolder.Open(real);
        if (folder is null || folder.Self() is not { } own) return Fail("no such folder", Missing);
        if (Libc.MkdirAt(folder.Fd, Arg(1), 0x1FF) != 0) return Fail($"mkdir: cannot create directory '{t}': {Errno()}", 1);
        // The owner goes to the name itself: a link swapped in for the new folder meanwhile is never followed.
        if (Libc.FChownAt(folder.Fd, Arg(1), own.Uid, own.Gid, Libc.AT_SYMLINK_NOFOLLOW) != 0) return Fail($"chown: changing ownership of '{t}': {Errno()}", 1);
        return 0;
    }

    // ---- rename: $2 to $3 in folder $1 ----

    private int Rename()
    {
        var d = Under(Arg(0));
        if (Inside(d) is not { } real) return Fail("outside the volume", Outside);
        if (!PlainName(Arg(1)) || !PlainName(Arg(2))) return Fail("outside the volume", Outside);
        var a = d + "/" + Arg(1);
        var b = d + "/" + Arg(2);
        if (!Exists(a)) return Fail("missing", Missing);
        if (Exists(b)) return Fail("exists", Taken);
        using var folder = HeldFolder.Open(real);
        if (folder is null) return Fail("missing", Missing);
        if (Libc.RenameAt(folder.Fd, Arg(1), folder.Fd, Arg(2)) != 0) return Fail($"mv: cannot move '{a}' to '{b}': {Errno()}", 1);
        return 0;
    }

    // ---- delete: rm -rf $2 in folder $1 (a link itself, never what it points to) ----

    private int Delete()
    {
        var d = Under(Arg(0));
        if (Inside(d) is not { } real) return Fail("outside the volume", Outside);
        if (!PlainName(Arg(1))) return Fail("outside the volume", Outside);
        var t = d + "/" + Arg(1);
        if (!Exists(t)) return Fail("missing", Missing);
        using var folder = HeldFolder.Open(real);
        if (folder is null) return Fail("missing", Missing);
        return folder.Remove(Arg(1), t, (path, errno) => Say(_stderr, $"rm: cannot remove '{path}': {Libc.Error(errno)}")) ? 0 : 1;
    }

    // ---- Shared ----

    // [ -e "$t" ] || [ -L "$t" ]: something there, a link to nothing included.
    private static bool Exists(string path) => FileStat.Of(path) is not null || FileStat.LinkOf(path) is { IsLink: true };

    // A single name: no /, not empty, not . or ..
    private static bool PlainName(string name) => name.Length > 0 && name is not ("." or "..") && !name.Contains('/');

    private static string Errno() => Libc.Error(Marshal.GetLastPInvokeError());

    private int Fail(string message, int exitCode)
    {
        Say(_stderr, message);
        return exitCode;
    }

    private static void Say(Stream to, string line)
    {
        to.Write(Encoding.UTF8.GetBytes(line + "\n"));
        to.Flush();
    }
}
