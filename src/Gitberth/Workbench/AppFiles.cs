using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Docker;

namespace Gitberth.Workbench;

/// <summary>A volume or host folder of an app's container, as the Files tab offers it.</summary>
/// <param name="Volume">Its volume's name; null for a host folder.</param>
/// <param name="Source">Where it is on the Docker host (a volume's folder there, or the host folder).</param>
/// <param name="Target">Where the container has it.</param>
/// <param name="EngineId">The engine the container runs on when it isn't this host's (a Proxmox server); null for this host's.</param>
public sealed record FileMount(string? Volume, string Source, string Target, bool ReadOnly, string? EngineId = null)
{
    /// <summary>"data (volume)", "/srv/media (host folder)".</summary>
    public string Title => Volume is { } v ? v : Source;
}

public enum FileType { File, Folder, Link, Other }

/// <summary>One entry of a folder: its name, type, size, when it changed, its mode (0644) and owner, and a link's target.</summary>
public sealed record FileEntry(string Name, FileType Type, long Size, DateTime? Modified, string Mode, int Uid, int Gid, string? LinkTarget);

/// <summary>A folder's entries (folders first, then by name), whether there were more than shown, or why it can't be read.</summary>
public sealed record FileListing(IReadOnlyList<FileEntry> Entries, bool Truncated, string? Problem);

/// <summary>What a change did: why it was refused, or what it says now.</summary>
public sealed record FileOutcome(bool Ok, string Message);

/// <summary>Who and what a change is about, for the audit log.</summary>
/// <param name="Container">The container, by its name (what the audit log and the page say).</param>
/// <param name="Target">
/// What the container is asked by when it isn't its name: an app on a server's container's ID, as its app found it by its
/// labels (another container there may have its name). Null for its name.
/// </param>
public sealed record FilesOf(string AppName, int? AppId, string Container, FileMount Mount, string? Target = null)
{
    /// <summary>What its engine is asked by: <see cref="Target"/>, else its name.</summary>
    public string Reach => Target ?? Container;
}

/// <summary>
/// An open Files tab's hold on the helpers it used (<see cref="AppFiles.Hold"/>): they stay for it, and go when it's let
/// go, as the tab closes or its circuit ends, unless another open tab holds them too; one a script still runs in goes
/// once that's done.
/// </summary>
public sealed class FilesHold : IAsyncDisposable
{
    private readonly AppFiles _files;

    internal FilesHold(AppFiles files) => _files = files;

    /// <summary>Let go of: it holds nothing from then on.</summary>
    internal bool Closed { get; set; }

    public ValueTask DisposeAsync() => _files.LetGoAsync(this);
}

/// <summary>
/// An app's files (B3): each of its container's volumes and host folders, browsed and changed through a helper container
/// of Gitberth's own image (nothing is pulled, and nothing runs in the app's container, whose image may have no tools).
/// The helper has that one volume or folder and nothing else: at /mnt read-only, where listings, reads and downloads go,
/// so they can't change anything; and, only when the app can write it, at /w read-write, where changes go. No network,
/// root with only the capabilities it needs to read and give files their owners. Every path is one Gitberth made from
/// names it checked, and the helper's script resolves it (links followed) and refuses one that ends outside its own
/// root. Docker's socket and Gitberth's own data are never offered. Uploads, new folders, renames, deletes, edits and
/// downloads go in the audit log (paths and sizes, never contents).
/// One helper serves one mount of one app's container, never another's: made by the first look and kept while it's used,
/// each listing, read or change run in it by docker exec, so only the first look waits for a container to start. It
/// goes when the last Files tab that used it closes (or its circuit ends), after <see cref="IdleAfter"/> unused, or when
/// Gitberth stops; one a Gitberth that stopped left behind goes when Gitberth starts again, and by itself after
/// <see cref="OwnIdle"/> unused in any case. One that died or was removed meanwhile is replaced at its next use.
/// <para>
/// A container on another engine that runs commands but has no volumes a helper could share (a Proxmox server's, whose
/// volumes are its own disks) has no helper: there Gitberth's agent, the container's first process, runs the same seven
/// operations itself (<see cref="AgentFiles"/>: gitberth-agent files &lt;operation&gt; &lt;mount path&gt; &lt;ro|rw&gt;), as
/// root, through its engine, with the scripts' own outputs and exit codes, so what's read and said here is the same.
/// </para>
/// </summary>
/// <param name="engines">
/// The engines: this host's containers' files come through helpers on the home engine, another engine's from its agents
/// (<see cref="FileMount.EngineId"/>).
/// </param>
public sealed class AppFiles(Engines.IEngines engines, SelfContainer self, GitberthOptions options, ILogger<AppFiles> logger, Audit.AuditLog? audit = null,
    TimeProvider? clock = null) : IHostedService, IAsyncDisposable
{
    // The helpers run on this host's engine, beside the containers whose volumes they share.
    private readonly IDockerApi _api = engines.Home.Api;

    public const string HelperKind = "files";
    public const long MaxEdit = 1024 * 1024;
    public const int MaxEntries = 5000;

    // ---- What's offered ----

    /// <summary>
    /// The container's volumes and host folders as Docker lists its mounts, but Docker's socket, Gitberth's own data
    /// (<paramref name="dataHostDir"/>, where Gitberth's /data is on the host) and the host's system files; each on
    /// <paramref name="engineId"/>'s engine, for a container on another engine than this host's.
    /// </summary>
    public static IReadOnlyList<FileMount> MountsOf(JsonObject? inspect, string? dataHostDir, string? engineId = null)
    {
        var list = new List<FileMount>();
        foreach (var m in inspect?["Mounts"] as JsonArray ?? [])
        {
            if (m is not JsonObject o) continue;
            var type = Str(o, "Type");
            var source = Str(o, "Source") ?? "";
            var target = Str(o, "Destination") ?? "";
            if (type is not ("volume" or "bind") || source.Length == 0 || !target.StartsWith('/')) continue;
            if (Hidden(source, dataHostDir) || Hidden(target, null)) continue;
            var rw = o["RW"] is JsonValue v && v.TryGetValue<bool>(out var w) ? w : true;
            list.Add(new FileMount(type == "volume" ? Str(o, "Name") : null, source, target, !rw, engineId));
        }
        return list.OrderBy(f => f.Target, StringComparer.Ordinal).ToList();
    }

    // Docker's socket, Gitberth's own data, and the host's system files: never offered.
    private static bool Hidden(string path, string? dataHostDir)
    {
        var p = path.TrimEnd('/');
        if (p.EndsWith("docker.sock", StringComparison.Ordinal)) return true;
        if (dataHostDir is { Length: > 0 } data && (p == data.TrimEnd('/') || p.StartsWith(data.TrimEnd('/') + "/", StringComparison.Ordinal))) return true;
        if (p.Length == 0) return true;
        foreach (var system in new[] { "/proc", "/sys", "/dev", "/etc/localtime", "/etc/timezone", "/var/lib/docker/containers", "/run/docker", "/var/run/docker" })
            if (p == system || p.StartsWith(system + "/", StringComparison.Ordinal)) return true;
        return p == "/var/lib/docker";
    }

    /// <summary>Where Gitberth's own data is on the Docker host, which is never offered.</summary>
    public Task<string?> DataHostDirAsync(CancellationToken ct = default) => self.HostPathAsync(options.DataDir, ct);

    // ---- Paths ----

    /// <summary>
    /// A path under a mount as Gitberth uses it: its names joined by /, no empty, . or .. name, no NUL; "" for the mount
    /// itself. Null when it can't be one.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (path.Length > 4096 || path.Contains('\0')) return null;
        var names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var n in names)
            if (n is "." or ".." || Encoding.UTF8.GetByteCount(n) > 255) return null;
        return string.Join('/', names);
    }

    /// <summary>Why a name can't be a file's or folder's (new, renamed or uploaded); null when it can.</summary>
    public static string? NameProblem(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Give it a name.";
        if (name.Contains('/') || name.Contains('\0')) return "A name has no / in it.";
        if (name is "." or "..") return $"{name} can't be a name.";
        if (Encoding.UTF8.GetByteCount(name) > 255) return "Keep the name to 255 bytes.";
        if (name.StartsWith(".gitberth-upload-", StringComparison.Ordinal)) return "That name is Gitberth's own, for an upload on its way.";
        return null;
    }

    /// <summary>The parent of a path ("" for a name in the mount's root) and its last name.</summary>
    public static (string Dir, string Name) Split(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? ("", path) : (path[..slash], path[(slash + 1)..]);
    }

    // ---- The helper's scripts: $1, $2, $3 are a path under the script's root, and names; never put into the script ----

    // Refuses a path that resolves (links followed) outside the script's root ($r); new files and folders get the usual
    // modes (0644, 0755). Each script marks the helper used as it starts (its own life: Life).
    private const string Guard = "umask 022; touch /tmp/.gitberth-used 2>/dev/null; " +
        "inside() { case \"$(realpath -m -- \"$1\")\" in \"$r\"|\"$r\"/*) return 0;; esac; echo 'outside the volume' >&2; exit 3; }; ";

    // Listings, reads and downloads go to /mnt, the mount read-only: they can't change anything. Changes go to /w, which
    // only a mount the app can write has.
    private const string Reads = "r=/mnt; " + Guard;
    private const string Changes = "r=/w; " + Guard;

    internal const string ListScript = Reads +
        "p=\"$r/$1\"; inside \"$p\"; [ -e \"$p\" ] || { echo missing >&2; exit 4; }; [ -d \"$p\" ] || { echo 'not a folder' >&2; exit 7; }; " +
        "cd \"$p\" && find . -mindepth 1 -maxdepth 1 -printf '%y\\t%s\\t%T@\\t%m\\t%U\\t%G\\t%l\\t%f\\0' | head -z -n " + "5001";

    internal const string ReadScript = Reads +
        "p=\"$r/$1\"; inside \"$p\"; [ -f \"$p\" ] || { echo 'not a file' >&2; exit 4; }; " +
        "if [ \"$2\" -ge 0 ] && [ \"$(stat -c %s -- \"$p\")\" -gt \"$2\" ]; then echo 'too large' >&2; exit 6; fi; cat -- \"$p\"";

    internal const string ArchiveScript = Reads +
        "p=\"$r/$1\"; inside \"$p\"; [ -d \"$p\" ] || { echo 'not a folder' >&2; exit 4; }; cd \"$p\" && tar -czf - .";

    // An upload arrived whole only when it ends with its call's marker ($3, which WriteAsync sends after the last byte), which
    // comes off then. Docker turns any end of the input, a browser gone or a request cut off included, into a plain end of
    // file: an upload without it was cut short, so its temp file goes, and the file it was to replace stays as it was.
    internal const string ArrivedWhole =
        "[ \"$(tail -c ${#3} -- \"$tmp\")\" = \"$3\" ] && truncate -s -${#3} -- \"$tmp\" || { rm -f -- \"$tmp\"; echo 'cut short' >&2; exit 9; }; ";

    internal const string WriteScript = Changes +
        "d=\"$r/$1\"; inside \"$d\"; [ -d \"$d\" ] || { echo 'no such folder' >&2; exit 4; }; t=\"$d/$2\"; inside \"$t\"; " +
        "[ ! -d \"$t\" ] || { echo 'a folder' >&2; exit 5; }; tmp=\"$d/.gitberth-upload-$$\"; " +
        "cat > \"$tmp\" || { rm -f -- \"$tmp\"; exit 8; }; " + ArrivedWhole +
        "if [ -e \"$t\" ]; then chown --reference=\"$t\" -- \"$tmp\"; chmod --reference=\"$t\" -- \"$tmp\"; else chown --reference=\"$d\" -- \"$tmp\"; fi; " +
        "mv -f -- \"$tmp\" \"$t\"";

    internal const string FolderScript = Changes +
        "d=\"$r/$1\"; inside \"$d\"; [ -d \"$d\" ] || { echo 'no such folder' >&2; exit 4; }; t=\"$d/$2\"; " +
        "if [ -e \"$t\" ] || [ -L \"$t\" ]; then echo exists >&2; exit 5; fi; mkdir -- \"$t\" && chown --reference=\"$d\" -- \"$t\"";

    internal const string RenameScript = Changes +
        "d=\"$r/$1\"; inside \"$d\"; a=\"$d/$2\"; b=\"$d/$3\"; [ -e \"$a\" ] || [ -L \"$a\" ] || { echo missing >&2; exit 4; }; " +
        "if [ -e \"$b\" ] || [ -L \"$b\" ]; then echo exists >&2; exit 5; fi; mv -- \"$a\" \"$b\"";

    internal const string DeleteScript = Changes +
        "d=\"$r/$1\"; inside \"$d\"; t=\"$d/$2\"; [ -e \"$t\" ] || [ -L \"$t\" ] || { echo missing >&2; exit 4; }; rm -rf -- \"$t\"";

    /// <summary>
    /// The helper's main process: it waits while Gitberth uses the helper, and ends by itself once nothing ran in it for
    /// <paramref name="idle"/> (Docker then removes it), so none is left behind for long even when Gitberth is gone. Each
    /// script marks it used as it starts, and one still running counts as use: a long download keeps it.
    /// </summary>
    internal static string Life(TimeSpan idle) =>
        "touch /tmp/.gitberth-used; while sleep 5; do set -- /proc/[0-9]*; [ $# -le 1 ] || touch /tmp/.gitberth-used; " +
        $"[ $(( $(date +%s) - $(stat -c %Y /tmp/.gitberth-used) )) -lt {((int)idle.TotalSeconds).ToString(CultureInfo.InvariantCulture)} ] || exit 0; done";

    // ---- Listing and reading ----

    /// <summary>A Files tab's hold on the helpers it uses, let go as it closes.</summary>
    public FilesHold Hold() => new(this);

    public async Task<FileListing> ListAsync(string container, FileMount mount, string path, FilesHold? hold = null, CancellationToken ct = default)
    {
        if (Normalize(path) is not { } p) return new FileListing([], false, "That path can't be in the volume.");
        using var stdout = new MemoryStream();
        var (exit, said) = await RunAsync(container, mount, ListScript, [p], null, stdout, hold, ct);
        if (exit != 0) return new FileListing([], false, Sentence(exit, said, p, mount));
        var entries = Parse(stdout.ToArray());
        var truncated = entries.Count > MaxEntries;
        return new FileListing(entries.Take(MaxEntries).ToList(), truncated, null);
    }

    /// <summary>find's -printf records ("%y\t%s\t%T@\t%m\t%U\t%G\t%l\t%f\0"), folders first, then by name.</summary>
    internal static List<FileEntry> Parse(byte[] output)
    {
        var list = new List<FileEntry>();
        foreach (var record in Encoding.UTF8.GetString(output).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = record.Split('\t', 8);
            if (f.Length < 8) continue;
            var type = f[0] switch { "f" => FileType.File, "d" => FileType.Folder, "l" => FileType.Link, _ => FileType.Other };
            long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size);
            DateTime? modified = double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch)
                ? DateTime.UnixEpoch.AddSeconds(epoch) : null;
            int.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out var uid);
            int.TryParse(f[5], NumberStyles.None, CultureInfo.InvariantCulture, out var gid);
            var mode = f[3].Length > 0 ? f[3].PadLeft(4, '0') : "";
            list.Add(new FileEntry(f[7], type, size, modified, mode, uid, gid, f[6].Length > 0 ? f[6] : null));
        }
        return list.OrderBy(e => e.Type == FileType.Folder ? 0 : 1).ThenBy(e => e.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>A small text file's contents (≤ 1 MiB, UTF-8 without NUL bytes) for the editor; or why it can't be edited here.</summary>
    public async Task<(string? Text, string? Problem)> ReadTextAsync(string container, FileMount mount, string path, FilesHold? hold = null, CancellationToken ct = default)
    {
        if (Normalize(path) is not { Length: > 0 } p) return (null, "That path can't be in the volume.");
        using var stdout = new MemoryStream();
        var (exit, said) = await RunAsync(container, mount, ReadScript, [p, MaxEdit.ToString(CultureInfo.InvariantCulture)], null, stdout, hold, ct);
        if (exit == 6) return (null, "It's larger than 1 MiB, the most the editor takes: download it instead.");
        if (exit != 0) return (null, Sentence(exit, said, p, mount));
        var bytes = stdout.ToArray();
        if (bytes.Contains((byte)0)) return (null, "It isn't a text file: download it instead.");
        try
        {
            return (new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes), null);
        }
        catch (DecoderFallbackException)
        {
            return (null, "It isn't UTF-8 text: download it instead.");
        }
    }

    /// <summary>A file, or a folder as a .tar.gz of what's in it, written to <paramref name="into"/> as it's read.</summary>
    public async Task<string?> DownloadAsync(FilesOf of, string path, bool folder, Stream into, FilesHold? hold = null, CancellationToken ct = default)
    {
        if (Normalize(path) is not { } p || !folder && p.Length == 0) return "That path can't be in the volume.";
        var counting = new CountingStream(into);
        var (exit, said) = await RunAsync(of.Reach, of.Mount, folder ? ArchiveScript : ReadScript, folder ? [p] : [p, "-1"], null, counting, hold, ct);
        if (exit != 0) return Sentence(exit, said, p, of.Mount);
        Record("app.files.downloaded", $"Downloaded {Shown(of, p)}{(folder ? " as a .tar.gz" : "")} from {of.AppName} ({Size(counting.Count)}).", of, p,
            [new("Size", null, Size(counting.Count))]);
        return null;
    }

    // ---- Changes ----

    /// <summary>Writes a file in <paramref name="dir"/> from <paramref name="content"/>: a new one gets the folder's owner, one that's there keeps its owner and mode.</summary>
    public async Task<FileOutcome> WriteAsync(FilesOf of, string dir, string name, Stream content, bool edit = false, FilesHold? hold = null, CancellationToken ct = default)
    {
        if (Normalize(dir) is not { } d) return new FileOutcome(false, "That folder can't be in the volume.");
        if (NameProblem(name) is { } problem) return new FileOutcome(false, problem);
        if (of.Mount.ReadOnly) return new FileOutcome(false, ReadOnlyMount(of.Mount));
        var counting = new CountingReadStream(content);
        // This call's own marker, after the upload's last byte: the script writes the file only when it's there (ArrivedWhole).
        var marker = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        var (exit, said) = await RunAsync(of.Reach, of.Mount, WriteScript, [d, name, marker],
            new EndMarkedStream(counting, Encoding.ASCII.GetBytes(marker)), null, hold, ct);
        var path = d.Length == 0 ? name : $"{d}/{name}";
        if (exit != 0)
            return new FileOutcome(false, exit switch
            {
                5 => $"{name} is a folder there: a file can't take its place.",
                9 => $"The upload of {name} didn't arrive whole, so the file there wasn't changed.",
                _ => Sentence(exit, said, path, of.Mount),
            });
        Record(edit ? "app.files.edited" : "app.files.uploaded", $"{(edit ? "Edited" : "Uploaded")} {Shown(of, path)} in {of.AppName} ({Size(counting.Count)}).", of, path,
            [new("Size", null, Size(counting.Count))]);
        return new FileOutcome(true, edit ? $"Saved {name}." : $"Uploaded {name} ({Size(counting.Count)}).");
    }

    public async Task<FileOutcome> MakeFolderAsync(FilesOf of, string dir, string name, FilesHold? hold = null, CancellationToken ct = default)
    {
        if (Normalize(dir) is not { } d) return new FileOutcome(false, "That folder can't be in the volume.");
        if (NameProblem(name) is { } problem) return new FileOutcome(false, problem);
        if (of.Mount.ReadOnly) return new FileOutcome(false, ReadOnlyMount(of.Mount));
        var (exit, said) = await RunAsync(of.Reach, of.Mount, FolderScript, [d, name], null, null, hold, ct);
        var path = d.Length == 0 ? name : $"{d}/{name}";
        if (exit != 0) return new FileOutcome(false, exit == 5 ? $"There's something called {name} there already." : Sentence(exit, said, path, of.Mount));
        Record("app.files.folder", $"Made the folder {Shown(of, path)} in {of.AppName}.", of, path, []);
        return new FileOutcome(true, $"Made the folder {name}.");
    }

    public async Task<FileOutcome> RenameAsync(FilesOf of, string dir, string name, string newName, FilesHold? hold = null, CancellationToken ct = default)
    {
        if (Normalize(dir) is not { } d) return new FileOutcome(false, "That folder can't be in the volume.");
        if ((NameProblem(name) ?? NameProblem(newName)) is { } bad) return new FileOutcome(false, bad);
        if (name == newName) return new FileOutcome(true, "Nothing changed.");
        if (of.Mount.ReadOnly) return new FileOutcome(false, ReadOnlyMount(of.Mount));
        var (exit, said) = await RunAsync(of.Reach, of.Mount, RenameScript, [d, name, newName], null, null, hold, ct);
        var path = d.Length == 0 ? name : $"{d}/{name}";
        if (exit != 0) return new FileOutcome(false, exit == 5 ? $"There's something called {newName} there already." : Sentence(exit, said, path, of.Mount));
        var to = d.Length == 0 ? newName : $"{d}/{newName}";
        Record("app.files.renamed", $"Renamed {Shown(of, path)} to {newName} in {of.AppName}.", of, path, [new("Name", name, newName)]);
        return new FileOutcome(true, $"Renamed {name} to {newName}.");
    }

    public async Task<FileOutcome> DeleteAsync(FilesOf of, string dir, string name, FilesHold? hold = null, CancellationToken ct = default)
    {
        if (Normalize(dir) is not { } d) return new FileOutcome(false, "That folder can't be in the volume.");
        if (NameProblem(name) is { } problem) return new FileOutcome(false, problem);
        if (of.Mount.ReadOnly) return new FileOutcome(false, ReadOnlyMount(of.Mount));
        var (exit, said) = await RunAsync(of.Reach, of.Mount, DeleteScript, [d, name], null, null, hold, ct);
        var path = d.Length == 0 ? name : $"{d}/{name}";
        if (exit != 0) return new FileOutcome(false, Sentence(exit, said, path, of.Mount));
        Record("app.files.deleted", $"Deleted {Shown(of, path)} from {of.AppName}.", of, path, []);
        return new FileOutcome(true, $"Deleted {name}.");
    }

    // ---- Words ----

    private static string ReadOnlyMount(FileMount mount) => $"{mount.Target} is mounted read-only in the app, so Gitberth doesn't change it here.";

    // What an exit of the helper's script means, in a sentence.
    internal static string Sentence(int exit, string said, string path, FileMount mount) => exit switch
    {
        3 => "That path leads outside the volume (through a link), so Gitberth doesn't follow it.",
        4 => path.Length == 0 ? $"{mount.Target} isn't there." : $"{path} isn't there any more: the folder was changed meanwhile.",
        6 => "It's larger than 1 MiB, the most the editor takes.",
        7 => $"{mount.Target} is a single file, not a folder: Gitberth browses folders.",
        -1 => said,
        _ => $"It didn't work: {(said.Trim().Length > 0 ? said.Trim().TrimEnd('.') : $"exit code {exit}")}.",
    };

    private static string Shown(FilesOf of, string path) => path.Length == 0 ? of.Mount.Target : $"{of.Mount.Target.TrimEnd('/')}/{path}";

    internal static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GiB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MiB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0", CultureInfo.InvariantCulture) + " KiB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " B",
    };

    private void Record(string action, string summary, FilesOf of, string path, IReadOnlyList<Audit.AuditChange> changes) =>
        audit?.Record(new Audit.AuditEntry(action, summary)
        {
            AppId = of.AppId, AppName = of.AppName, Container = of.Container, Target = Shown(of, path), Changes = changes,
        });

    private static string? Str(JsonObject? node, string key) => node?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ---- The helpers ----

    /// <summary>How long a helper nobody used is kept: 2 minutes.</summary>
    public static readonly TimeSpan DefaultIdleAfter = TimeSpan.FromMinutes(2);

    /// <summary>How long a helper nobody used is kept (<see cref="DefaultIdleAfter"/>; shorter in tests).</summary>
    internal TimeSpan IdleAfter { get; init; } = DefaultIdleAfter;

    /// <summary>How often the helpers are looked at for one unused that long (15 s; shorter in tests).</summary>
    internal TimeSpan ReapEvery { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a helper waits unused before it ends by itself (<see cref="Life"/>): well past <see cref="IdleAfter"/>, so it
    /// never ends under Gitberth, which never uses one unused for longer than that.
    /// </summary>
    public static readonly TimeSpan OwnIdle = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<(string Container, FileMount Mount), Helper> _helpers = [];
    // The helpers this run made before its sweep was done: the sweep never takes one of them for one left behind.
    private readonly HashSet<string> _made = new(StringComparer.Ordinal);
    // The helpers' removals under way, each with its app's container (LetGoOfContainersAsync waits for that container's).
    private readonly List<(string Container, Task Removal)> _removing = [];
    private readonly CancellationTokenSource _life = new();
    private readonly SemaphoreSlim _sweeping = new(1, 1);
    private bool _swept;
    private IReadOnlyList<string>? _imageVolumes;
    private Task _reaping = Task.CompletedTask, _sweep = Task.CompletedTask;
    private bool _reaper;

    private DateTimeOffset Now => _clock.GetUtcNow();

    // One helper: its container's name, its start (everyone who needs it waits for that one), the scripts under way in it,
    // the tabs that hold it, and when it was last used. Retired once it's out of use: its container is removed then.
    private sealed class Helper((string Container, FileMount Mount) key, string name)
    {
        public (string Container, FileMount Mount) Key { get; } = key;
        public string Name { get; } = name;
        public Task Started { get; set; } = Task.CompletedTask;
        public int Running { get; set; }
        public HashSet<FilesHold> Holders { get; } = [];
        public bool Held { get; set; }
        public bool Retired { get; set; }
        public DateTimeOffset LastUsed { get; set; }
    }

    /// <summary>
    /// The helper's create body: Gitberth's image, the mount at /mnt read-only (and at /w read-write when the app can write
    /// it), no network, root with a few capabilities, a read-only root. The image's own VOLUME paths
    /// (<paramref name="imageVolumes"/>: Gitberth's /data) get a tmpfs each, so no helper leaves an anonymous volume behind.
    /// </summary>
    internal static JsonObject HelperBody(string image, FileMount mount, IReadOnlyList<string>? imageVolumes = null) => new()
    {
        ["Image"] = image,
        ["Entrypoint"] = new JsonArray("/bin/sh", "-c"),
        // It waits while Gitberth uses it, and ends by itself once unused for OwnIdle (Gitberth gone meanwhile).
        ["Cmd"] = new JsonArray(Life(OwnIdle)),
        ["User"] = "0",
        ["WorkingDir"] = "/",
        ["NetworkDisabled"] = true,
        ["Labels"] = new JsonObject { [HostScanHelper.Label] = HelperKind },
        ["HostConfig"] = new JsonObject
        {
            ["Binds"] = new JsonArray([.. Binds(mount).Select(b => (JsonNode?)b)]),
            ["NetworkMode"] = "none",
            ["CapDrop"] = new JsonArray("ALL"),
            // DAC_OVERRIDE reads and searches everything already: DAC_READ_SEARCH would only add open_by_handle_at, a way out.
            ["CapAdd"] = new JsonArray("CHOWN", "DAC_OVERRIDE", "FOWNER", "FSETID"),
            ["SecurityOpt"] = new JsonArray("no-new-privileges"),
            ["ReadonlyRootfs"] = true,
            ["Tmpfs"] = new JsonObject((imageVolumes ?? []).Where(v => v.TrimEnd('/') is not ("/mnt" or "/w" or "/tmp" or ""))
                .Select(v => KeyValuePair.Create(v, (JsonNode?)JsonValue.Create("size=1m")))
                .Append(KeyValuePair.Create("/tmp", (JsonNode?)JsonValue.Create("size=16m")))
                .DistinctBy(kv => kv.Key, StringComparer.Ordinal)),
            ["Memory"] = 256L * 1024 * 1024,
            ["PidsLimit"] = 128,
            ["AutoRemove"] = true,
            ["RestartPolicy"] = new JsonObject { ["Name"] = "no" },
        },
    };

    /// <summary>
    /// The helper's binds: the mount at /mnt read-only, for listings, reads and downloads; at /w read-write too, for
    /// changes, only when the app can write it. nocopy: Docker never fills an empty volume from the helper's own folders,
    /// nor gives the volume's root their owner.
    /// </summary>
    internal static IReadOnlyList<string> Binds(FileMount mount)
    {
        var (source, nocopy) = mount.Volume is { } volume ? (volume, ",nocopy") : (mount.Source, "");
        return mount.ReadOnly ? [$"{source}:/mnt:ro{nocopy}"] : [$"{source}:/mnt:ro{nocopy}", $"{source}:/w:rw{nocopy}"];
    }

    // ---- The agent's own files command, where no helper can share the mount ----

    /// <summary>Where Gitberth's agent is in each container it runs in (the layer it adds to every image it ships to a server).</summary>
    public const string AgentPath = "/.gitberth/gitberth-agent";

    // Each script's operation in the agent's files command, and whether it changes anything (then it's given the mount
    // read-write, else read-only).
    private static readonly Dictionary<string, (string Operation, bool Changes)> AgentOperations = new(StringComparer.Ordinal)
    {
        [ListScript] = ("list", false), [ReadScript] = ("read", false), [ArchiveScript] = ("archive", false), [WriteScript] = ("write", true),
        [FolderScript] = ("folder", true), [RenameScript] = ("rename", true), [DeleteScript] = ("delete", true),
    };

    /// <summary>
    /// The agent's command line for a script's operation on <paramref name="mount"/>: gitberth-agent files &lt;operation&gt;
    /// &lt;the mount's path&gt; &lt;ro|rw&gt; and the script's own arguments, which it reads as the script reads $1, $2, $3.
    /// </summary>
    internal static IReadOnlyList<string> AgentFiles(string script, FileMount mount, IReadOnlyList<string> args)
    {
        var (operation, changes) = AgentOperations[script];
        return [AgentPath, "files", operation, mount.Target, changes && !mount.ReadOnly ? "rw" : "ro", .. args];
    }

    // The engine a mount is on when it isn't this host's, and whether its own containers' files are its agents' to give:
    // an engine that runs commands but can't share a volume with a helper. Null for this host's (its helpers give them).
    private Engines.IEngine? AgentEngine(FileMount mount, out string? problem)
    {
        problem = null;
        if (mount.EngineId is not { } id) return null;
        if (engines.Get(id) is not { } engine || engine.Id == Engines.HomeEngine.HomeId)
        {
            problem = $"Gitberth couldn't open {mount.Target}: the server its app runs on isn't in Settings › Engines any more.";
            return null;
        }
        return engine.Can.HasFlag(Engines.EngineCan.SharedVolumes) ? null : engine;
    }

    // The operation, by the container's agent, as root (the helper's rights), through its engine: the script's exit code and
    // what it said, or -1 and why it couldn't run.
    private static async Task<(int Exit, string Said)> RunOnAgentAsync(Engines.IEngine engine, string container, FileMount mount, string script,
        IReadOnlyList<string> args, Stream? stdin, Stream? stdout, CancellationToken ct)
    {
        try
        {
            var result = await engine.Api.ExecAsync(container, AgentFiles(script, mount, args), null, stdin, stdout, ct, user: "0");
            return (result.ExitCode, result.StdErr);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException or NotSupportedException)
        {
            return (-1, $"{engine.Name} couldn't read or change {mount.Target}: {ex.Message.TrimEnd('.')}.");
        }
    }

    // The script, in the helper for the container's mount (started first when there's none): its exit code and what it
    // said, or -1 and why it couldn't run. A helper that died or was removed meanwhile (Docker: no such container, or not
    // running) is replaced, and the script runs in the new one, when nothing was read or written yet. A mount on another
    // engine whose containers' agents give their files (a Proxmox server's) is the agent's.
    private async Task<(int Exit, string Said)> RunAsync(string container, FileMount mount, string script, IReadOnlyList<string> args,
        Stream? stdin, Stream? stdout, FilesHold? hold, CancellationToken ct)
    {
        if (AgentEngine(mount, out var problem) is { } engine) return await RunOnAgentAsync(engine, container, mount, script, args, stdin, stdout, ct);
        if (problem is not null) return (-1, problem);
        var input = stdin is null ? null : new CountingReadStream(stdin);
        var output = stdout is null ? null : new CountingStream(stdout);
        for (var again = false; ; again = true)
        {
            Helper helper;
            try
            {
                helper = await UseAsync(container, mount, hold, ct);
            }
            catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException or InvalidOperationException)
            {
                logger.LogWarning(ex, "The files helper for {Container}'s {Target} couldn't be started", container, mount.Target);
                return (-1, $"Gitberth couldn't open {mount.Target}: {ex.Message.TrimEnd('.')}.");
            }
            catch (OperationCanceledException) when (_life.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return (-1, $"Gitberth couldn't open {mount.Target}: Gitberth is stopping.");
            }
            var gone = false;
            try
            {
                var result = await _api.ExecAsync(helper.Name, ["/bin/sh", "-c", script, "sh", .. args], null, input, output, ct);
                return (result.ExitCode, result.StdErr);
            }
            catch (DockerApiException ex) when (ex.Status is 404 or 409 && !again && (input?.Count ?? 0) == 0 && (output?.Count ?? 0) == 0)
            {
                logger.LogInformation("The files helper {Helper} for {Container}'s {Target} is gone ({Why}); starting another", helper.Name, container, mount.Target, ex.Message);
                gone = true;
            }
            catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException)
            {
                return (-1, $"Docker couldn't read or change {mount.Target}: {ex.Message.TrimEnd('.')}.");
            }
            finally
            {
                Done(helper, forget: gone);
            }
        }
    }

    // The helper for the container's mount, counted in use until Done: the one there is, or a new one when there's none,
    // or only one unused for IdleAfter, or one whose start failed. Everyone who needs it waits for its one start, which
    // goes on when a caller gives up.
    private async Task<Helper> UseAsync(string container, FileMount mount, FilesHold? hold, CancellationToken ct)
    {
        Helper helper;
        Helper? stale = null;
        lock (_gate)
        {
            var now = Now;
            if (_helpers.TryGetValue((container, mount), out var found)
                && (found.Running == 0 && now - found.LastUsed >= IdleAfter || found.Started.IsFaulted || found.Started.IsCanceled) && Retire(found))
                stale = found;
            if (!_helpers.TryGetValue((container, mount), out var current))
            {
                current = new Helper((container, mount), HostScanHelper.NewName(HelperKind)) { LastUsed = now };
                if (!_swept) _made.Add(current.Name);
                var made = current;
                current.Started = Task.Run(() => StartAsync(made));
                _helpers[(container, mount)] = current;
                if (!_reaper)
                {
                    _reaper = true;
                    _reaping = Task.Run(ReapAsync);
                }
            }
            helper = current;
            helper.Running++;
            if (hold is { Closed: false } && helper.Holders.Add(hold)) helper.Held = true;
        }
        if (stale is not null) _ = Remove(stale);
        try
        {
            await helper.Started.WaitAsync(ct);
            return helper;
        }
        catch
        {
            Done(helper);
            throw;
        }
    }

    // Makes and starts a helper, once no helper left behind is in the way (the sweep); one Docker made but wouldn't start
    // is removed again.
    private async Task StartAsync(Helper helper)
    {
        var ct = _life.Token;
        ct.ThrowIfCancellationRequested();
        await SweepOnceAsync(ct);
        var image = await self.OwnImageAsync(ct) ?? throw new InvalidOperationException("Gitberth isn't running in a container here, so it can't open an app's files");
        _imageVolumes ??= (await _api.InspectImageAsync(image, ct))?["Config"]?["Volumes"] is JsonObject declared ? declared.Select(v => v.Key).ToList() : [];
        await _api.CreateContainerAsync(helper.Name, HelperBody(image, helper.Key.Mount, _imageVolumes), ct);
        try
        {
            await _api.StartContainerAsync(helper.Name, ct);
        }
        catch
        {
            await RemoveQuietlyAsync(helper.Name);
            throw;
        }
    }

    // A use of the helper is over, and its idle time starts again. It goes now when it's gone (forget) or its start
    // failed, or when nothing runs in it any more and every tab that held it has let go.
    private void Done(Helper helper, bool forget = false)
    {
        bool remove;
        lock (_gate)
        {
            helper.Running--;
            helper.LastUsed = Now;
            remove = (forget || helper.Started.IsFaulted || helper.Started.IsCanceled || helper is { Running: 0, Held: true, Holders.Count: 0 })
                && Retire(helper);
        }
        if (remove) _ = Remove(helper);
    }

    // Takes the helper out of use, once (under _gate): the next use of its mount starts another. True the first time.
    private bool Retire(Helper helper)
    {
        if (helper.Retired) return false;
        helper.Retired = true;
        if (_helpers.TryGetValue(helper.Key, out var current) && current == helper) _helpers.Remove(helper.Key);
        return true;
    }

    // A retired helper's removal, kept until it's done (Gitberth's stop waits for it). It waits for the helper's start to
    // be over: one still being made would otherwise be made after its removal.
    private Task Remove(Helper helper)
    {
        var removal = RemoveAsync(helper);
        lock (_gate)
        {
            _removing.RemoveAll(r => r.Removal.IsCompleted);
            _removing.Add((helper.Key.Container, removal));
        }
        return removal;
    }

    /// <summary>
    /// Before an app container's volumes are removed (the app removed with its data, its Redis dropped with its data, a
    /// container removed with its volumes): every helper of those containers goes now, held by a tab or not, and the ones
    /// already going are waited for, so none holds a volume Docker is about to remove. What runs in one ends with it (its
    /// data is going anyway); a tab that looks again gets a new helper, or nothing to look at once the container is gone.
    /// </summary>
    public async Task LetGoOfContainersAsync(IReadOnlyCollection<string> containers)
    {
        List<Helper> theirs;
        Task[] going;
        lock (_gate)
        {
            theirs = _helpers.Values.Where(h => containers.Contains(h.Key.Container)).ToList();
            theirs.RemoveAll(h => !Retire(h));
            going = [.. _removing.Where(r => containers.Contains(r.Container)).Select(r => r.Removal)];
        }
        await Task.WhenAll(theirs.Select(Remove).Concat(going));
    }

    private async Task RemoveAsync(Helper helper)
    {
        await Task.WhenAny(helper.Started);
        try
        {
            await RemoveQuietlyAsync(helper.Name);
        }
        catch (Exception ex)
        {
            // Nothing may reach the tab that let go (its circuit would end) or the background: the helper ends by itself
            // once unused, and the next start's sweep takes one left.
            logger.LogDebug(ex, "Couldn't remove the files helper {Helper}", helper.Name);
        }
    }

    /// <summary>
    /// A Files tab let go of its hold (it closed, or its circuit ended): each helper it held that no other tab holds goes
    /// now, or as soon as what runs in it is done.
    /// </summary>
    internal async ValueTask LetGoAsync(FilesHold hold)
    {
        List<Helper> free = [];
        lock (_gate)
        {
            if (hold.Closed) return;
            hold.Closed = true;
            foreach (var helper in _helpers.Values)
                if (helper.Holders.Remove(hold) && helper is { Holders.Count: 0, Running: 0 }) free.Add(helper);
            free.RemoveAll(h => !Retire(h));
        }
        await Task.WhenAll(free.Select(Remove));
    }

    // Every ReapEvery, until Gitberth stops: the helpers nobody used for IdleAfter go, whether a tab holds them or not.
    private async Task ReapAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(ReapEvery, _life.Token);
                await ReapIdleAsync();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal Task ReapIdleAsync()
    {
        List<Helper> idle;
        lock (_gate)
        {
            var now = Now;
            idle = _helpers.Values.Where(h => h.Running == 0 && now - h.LastUsed >= IdleAfter).ToList();
            idle.RemoveAll(h => !Retire(h));
        }
        return Task.WhenAll(idle.Select(Remove));
    }

    // Helpers a Gitberth that stopped left behind (never one of this run's): removed at Gitberth's start, and before the
    // first new one is made.
    private async Task SweepOnceAsync(CancellationToken ct)
    {
        if (_swept) return;
        await _sweeping.WaitAsync(ct);
        try
        {
            if (_swept) return;
            foreach (var c in await _api.ListAllAsync(ct))
                if (c.Labels.TryGetValue(HostScanHelper.Label, out var kind) && kind == HelperKind && !Made(c.Name)) await RemoveQuietlyAsync(c.Name);
            lock (_gate)
            {
                _swept = true;
                _made.Clear();
            }
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException)
        {
            logger.LogDebug(ex, "Couldn't look for files helpers left behind");
        }
        finally
        {
            _sweeping.Release();
        }
    }

    private async Task RemoveQuietlyAsync(string name)
    {
        try
        {
            await _api.RemoveContainerAsync(name, force: true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TimeoutException or InvalidOperationException)
        {
            logger.LogDebug(ex, "Couldn't remove the files helper {Helper}", name);
        }
    }

    private bool Made(string name)
    {
        lock (_gate) return _made.Contains(name);
    }

    /// <summary>At Gitberth's start: the helpers a Gitberth that stopped left behind go now (in the background), not at the first look.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sweep = Task.Run(async () =>
        {
            try
            {
                await SweepOnceAsync(_life.Token);
            }
            catch (OperationCanceledException)
            {
            }
        });
        return Task.CompletedTask;
    }

    /// <summary>At Gitberth's stop: every helper goes, a script under way in it with it.</summary>
    public Task StopAsync(CancellationToken cancellationToken) => StopHelpersAsync();

    public async ValueTask DisposeAsync()
    {
        await StopHelpersAsync();
        _sweeping.Dispose();
    }

    private async Task StopHelpersAsync()
    {
        List<Helper> all;
        lock (_gate)
        {
            all = [.. _helpers.Values];
            all.RemoveAll(h => !Retire(h));
        }
        // Starts under way give up, and no new one begins.
        await _life.CancelAsync();
        foreach (var helper in all) _ = Remove(helper);
        Task[] removing;
        lock (_gate) removing = [.. _removing.Select(r => r.Removal)];
        await Task.WhenAll(removing);
        await _reaping;
        await _sweep;
    }

    // ---- Counting what goes by ----

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long Count { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Count += count;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            Count += buffer.Length;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class CountingReadStream(Stream inner) : Stream
    {
        public long Count { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            Count += n;
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            Count += n;
            return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // An upload's bytes, then its call's marker, only once they ended as they should: a read that fails passes its failure
    // on, and the script finds no marker after what came (ArrivedWhole).
    private sealed class EndMarkedStream(Stream inner, byte[] marker) : Stream
    {
        // -1 while the upload's own bytes come; then how much of the marker went.
        private int _sent = -1;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_sent < 0)
            {
                var n = inner.Read(buffer);
                if (n > 0 || buffer.Length == 0) return n;
                _sent = 0;
            }
            return Tail(buffer);
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent < 0)
            {
                var n = await inner.ReadAsync(buffer, cancellationToken);
                if (n > 0 || buffer.Length == 0) return n;
                _sent = 0;
            }
            return Tail(buffer.Span);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        private int Tail(Span<byte> buffer)
        {
            var n = Math.Min(buffer.Length, marker.Length - _sent);
            marker.AsSpan(_sent, n).CopyTo(buffer);
            _sent += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
