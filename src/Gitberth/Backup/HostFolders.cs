using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Docker;

namespace Gitberth.Backup;

/// <summary>What a bind mount's source is on the host, as a helper found it: a folder (and its size), or not one.</summary>
/// <param name="Folder">It's a folder (a file, or a path that isn't there, is never offered).</param>
/// <param name="Bytes">Its files' size, when it was measured in time.</param>
public sealed record HostPathInfo(bool Folder, long? Bytes);

/// <summary>
/// Host folders in backups: which bind-mounted folders are offered (never Docker's socket, the system's own folders, the
/// host's root or Gitberth's own data), and what a helper of Gitberth's own image does with one: measure it, look whether it
/// holds files, fill it from a tar, or move its files aside. Gitberth can't see the host's paths; a helper mounts them.
/// </summary>
public static class HostFolders
{
    /// <summary>A folder bigger than this is listed unticked (with its size): ticking it is the owner's choice.</summary>
    public const long BigBytes = 2L << 30;

    /// <summary>How long measuring the folders may take: a huge folder is left unmeasured, and ticked.</summary>
    public static readonly TimeSpan MeasureFor = TimeSpan.FromMinutes(2);

    /// <summary>The host's own folders: never offered, nor anything under them.</summary>
    private static readonly string[] Never = ["/proc", "/sys", "/dev", "/run", "/var/run", "/etc", "/var/lib/docker"];

    /// <summary>A bind source as a clean absolute path (no trailing slash, no . or .. parts); null when it isn't one.</summary>
    public static string? Clean(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Contains('\0') || path.Contains('\n') || path.Contains('\r')) return null;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or "..")) return null;
        return "/" + string.Join('/', parts);
    }

    /// <summary>
    /// Whether a container's bind source may be saved as a host folder: an absolute path that isn't the root, a socket,
    /// one of the host's own folders (or under one), nor Gitberth's own data (<paramref name="ownData"/>, its host path).
    /// </summary>
    public static bool Offered(string? source, string? ownData)
    {
        if (Clean(source) is not { } path || path == "/") return false;
        if (path.EndsWith(".sock", StringComparison.Ordinal) || path.EndsWith("/docker.sock", StringComparison.Ordinal)) return false;
        if (Never.Any(n => Under(path, n))) return false;
        return Clean(ownData) is not { } data || !Under(path, data) && !Under(data, path);
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or inside it.</summary>
    public static bool Under(string path, string folder) =>
        path == folder || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    /// <summary>The save list's item of a folder ("folder:/srv/photos"), and its part in the file.</summary>
    public static string ItemId(string path) => "folder:" + path;

    public static string PartName(string path) => "folder:" + path;

    /// <summary>Where Replace keeps the folder's files as they were: /srv/photos.before-202611271830.</summary>
    public static string BeforePath(string path, DateTime at) => $"{path}.before-{at.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}";

    /// <summary>A copy's own folder, next to the original's: /srv/photos-website2.</summary>
    public static string CopyPath(string path, string copyName) => $"{path}-{copyName}";

    /// <summary>A helper's create body: Gitberth's own image, its binds, no network; a command, or asleep for execs.</summary>
    internal static JsonObject Body(string image, IEnumerable<string> binds, string kind, IReadOnlyList<string>? command = null)
    {
        var list = binds.ToList();
        var host = new JsonObject { ["Binds"] = new JsonArray([.. list.Select(b => (JsonNode?)b)]), ["NetworkMode"] = "none" };
        if (OwnDataTmpfs(list) is { } tmpfs) host["Tmpfs"] = tmpfs;
        // No SELinux label of its own: one would keep it out of folders a container labelled as its own (:Z), so a way check
        // there would see nothing and pass.
        host["SecurityOpt"] = new JsonArray("label=disable");
        var body = new JsonObject
        {
            ["Image"] = image,
            ["User"] = "0:0",
            ["Labels"] = new JsonObject { [HostScanHelper.Label] = kind },
            ["NetworkDisabled"] = true,
            ["HostConfig"] = host,
        };
        if (command is not null)
        {
            body["Entrypoint"] = new JsonArray([.. command.Take(1).Select(c => (JsonNode?)c)]);
            body["Cmd"] = new JsonArray([.. command.Skip(1).Select(c => (JsonNode?)c)]);
        }
        return body;
    }

    /// <summary>
    /// Gitberth's own image declares VOLUME /data. A helper made from it with nothing at /data would make Docker create an
    /// anonymous volume for it each time, and removing the helper leaves that volume behind. So /data gets a tmpfs
    /// instead, unless one of <paramref name="binds"/> puts something there (null then).
    /// </summary>
    internal static JsonObject? OwnDataTmpfs(IEnumerable<string> binds) =>
        binds.Any(b => b.Split(':') is { Length: >= 2 } parts && parts[1].TrimEnd('/') == OwnDataPath) ? null : new JsonObject { [OwnDataPath] = "" };

    /// <summary>The VOLUME Gitberth's own image declares (the Dockerfile's VOLUME /data).</summary>
    internal const string OwnDataPath = "/data";

    internal static string HelperName(string kind) => $"{HostScanHelper.NamePrefix}{kind}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}";

    private const string MeasureScript =
        "for p in \"$@\"; do if [ -d \"$p\" ]; then printf 'd\\t%s\\t%s\\n' \"$p\" \"$(du -sxb \"$p\" 2>/dev/null | cut -f1)\"; " +
        "elif [ -e \"$p\" ]; then printf 'f\\t%s\\t\\n' \"$p\"; else printf 'm\\t%s\\t\\n' \"$p\"; fi; done";

    /// <summary>
    /// Each path as a helper finds it (mounted read-only): a folder and its size, or not a folder. Paths it couldn't look
    /// at in <paramref name="timeout"/> are left out.
    /// </summary>
    public static async Task<Dictionary<string, HostPathInfo>> MeasureAsync(IBackupEngine engine, string image, IReadOnlyList<string> paths, TimeSpan timeout,
        CancellationToken ct)
    {
        var found = new Dictionary<string, HostPathInfo>(StringComparer.Ordinal);
        if (paths.Count == 0) return found;
        var helper = HelperName("measure");
        var binds = paths.Select((p, i) => $"{p}:/h/{i.ToString(CultureInfo.InvariantCulture)}:ro").ToList();
        await engine.CreateContainerAsync(helper, Body(image, binds, "backup", ["sleep", "600"]), ct);
        try
        {
            await engine.StartContainerAsync(helper, ct);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(timeout);
            var output = new MemoryStream();
            try
            {
                await engine.ExecAsync(helper, ["sh", "-c", MeasureScript, "sh", .. paths.Select((_, i) => $"/h/{i.ToString(CultureInfo.InvariantCulture)}")], null, null, output, timer.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // What came before the time ran out still counts.
            }
            foreach (var line in Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var cols = line.Split('\t');
                if (cols.Length < 2 || !cols[1].StartsWith("/h/", StringComparison.Ordinal)
                    || !int.TryParse(cols[1][3..], NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= paths.Count) continue;
                long? bytes = cols.Length > 2 && long.TryParse(cols[2], NumberStyles.None, CultureInfo.InvariantCulture, out var b) ? b : null;
                found[paths[index]] = new HostPathInfo(cols[0] == "d", cols[0] == "d" ? bytes : null);
            }
        }
        finally
        {
            await RemoveQuietlyAsync(engine, helper);
        }
        return found;
    }

    /// <summary>
    /// Whether the host folder holds anything (a helper's archive of it has more than the folder itself, read as
    /// <see cref="FillAsync"/> writes it). A missing one is made, empty.
    /// </summary>
    public static async Task<bool> HasFilesAsync(IBackupEngine engine, string image, string path, CancellationToken ct, bool archiveKeepsOwners = true)
    {
        var helper = HelperName("restore");
        var body = Body(image, [$"{path}:/h:ro"], "restore");
        await engine.CreateContainerAsync(helper, archiveKeepsOwners ? body : VolumeFiles.Running(body), ct);
        try
        {
            if (!archiveKeepsOwners) await engine.StartContainerAsync(helper, ct);
            await using var archive = archiveKeepsOwners ? await engine.GetArchiveAsync(helper, "/h", ct) : VolumeFiles.TarOut(engine, helper, "/h", ct);
            var reader = new TarReader(archive, leaveOpen: true);
            var entries = 0;
            while (await reader.GetNextEntryAsync(copyData: false, ct) is not null)
                if (++entries > 1) return true;
            return false;
        }
        finally
        {
            await RemoveQuietlyAsync(engine, helper);
        }
    }

    /// <summary>
    /// The host folder filled from a tar whose entries are h/… (made when it isn't there); ownership and modes as the tar has
    /// them: through the engine's archive on a helper never started, or, where the archive doesn't keep owners
    /// (<paramref name="archiveKeepsOwners"/> false: Podman), by tar in a helper started for it (<see cref="VolumeFiles"/>).
    /// </summary>
    public static async Task FillAsync(IBackupEngine engine, string image, string path, Stream tar, CancellationToken ct, bool archiveKeepsOwners = true)
    {
        var helper = HelperName("restore");
        var body = Body(image, [$"{path}:/h"], "restore");
        try
        {
            if (archiveKeepsOwners)
            {
                await engine.CreateContainerAsync(helper, body, ct);
                await engine.PutArchiveAsync(helper, "/", tar, ct);
            }
            else
            {
                await engine.CreateContainerAsync(helper, VolumeFiles.Running(body), ct);
                await engine.StartContainerAsync(helper, ct);
                await VolumeFiles.TarInAsync(engine, helper, "/", tar, ct);
            }
        }
        finally
        {
            await RemoveQuietlyAsync(engine, helper);
        }
    }

    /// <summary>
    /// The host folder's files moved into <paramref name="to"/> (made next to it, with its owner and mode), leaving it empty:
    /// Replace keeps what a folder held this way. Only the two folders are mounted, never their parent.
    /// </summary>
    public static async Task MoveAsideAsync(IBackupEngine engine, string image, string path, string to, CancellationToken ct)
    {
        var helper = HelperName("restore");
        const string script = "set -e; cp -a /h/. /b/; chown --reference=/h /b; chmod --reference=/h /b; find /h -mindepth 1 -delete";
        await engine.CreateContainerAsync(helper, Body(image, [$"{path}:/h", $"{to}:/b"], "restore", ["sh", "-c", script]), ct);
        try
        {
            await engine.StartContainerAsync(helper, ct);
            var exit = await engine.WaitContainerAsync(helper, ct);
            if (exit != 0) throw new InvalidOperationException($"Moving the files of {path} to {to} failed (exit code {exit.ToString(CultureInfo.InvariantCulture)}).");
        }
        finally
        {
            await RemoveQuietlyAsync(engine, helper);
        }
    }

    /// <summary>
    /// What a way check runs (<see cref="CheckWayAsync"/>), its folder mounted at /a: each argument "d:a/b/c" is a folder
    /// to bind (none on the way to it may be a link, nor anything but a folder; a missing one is made under real folders),
    /// and "n:a/b/c" one that mustn't be there yet. Exit 3: a link; 4: not a folder; 5: there already; 6: a folder on the
    /// way it can't look into (its answers about what's below would mean nothing).
    /// </summary>
    internal const string WayScript =
        "for spec in \"$@\"; do kind=${spec%%:*}; rest=${spec#*:}; p=/a; " +
        "while [ -n \"$rest\" ]; do [ -x \"$p\" ] || exit 6; part=${rest%%/*}; if [ \"$part\" = \"$rest\" ]; then rest=; else rest=${rest#*/}; fi; p=\"$p/$part\"; " +
        "if [ -L \"$p\" ]; then exit 3; fi; if [ ! -e \"$p\" ]; then break; fi; if [ ! -d \"$p\" ]; then exit 4; fi; done; " +
        "if [ \"$kind\" = n ] && [ -z \"$rest\" ] && { [ -e \"$p\" ] || [ -L \"$p\" ]; }; then exit 5; fi; done";

    /// <summary>
    /// The way down to <paramref name="path"/> (and to <paramref name="beside"/>, which mustn't be there yet) from
    /// <paramref name="above"/>, a folder another container can write in, has no link: Docker follows one in a bind's
    /// source, so a container that swapped the folder (or one on its way) for a link to /etc would have the backup's files
    /// written there as root (the security review of 2026-12-17). A helper with <paramref name="above"/> mounted read-only
    /// looks, while the containers that write in it are paused (<c>RestoreService.FillFolderAsync</c>).
    /// </summary>
    public static Task CheckWayAsync(IBackupEngine engine, string image, string above, string path, string? beside, CancellationToken ct) =>
        CheckWayAsync(engine, image, above, path, Below(above, path), beside, beside is null ? null : Below(above, beside), ct);

    /// <summary>
    /// <see cref="CheckWayAsync(IBackupEngine, string, string, string, string?, CancellationToken)"/>, the way given below
    /// <paramref name="above"/> as the host has it (<paramref name="below"/>, <paramref name="besideBelow"/>): for a folder
    /// another container reaches by another spelling of its path (<see cref="RealAsync"/>).
    /// </summary>
    internal static async Task CheckWayAsync(IBackupEngine engine, string image, string above, string path, string below, string? beside, string? besideBelow,
        CancellationToken ct)
    {
        var helper = HelperName("restore");
        List<string> specs = ["d:" + below];
        if (besideBelow is not null) specs.Add("n:" + besideBelow);
        await engine.CreateContainerAsync(helper, Body(image, [$"{above}:/a:ro"], "restore", ["sh", "-c", WayScript, "sh", .. specs]), ct);
        try
        {
            await engine.StartContainerAsync(helper, ct);
            var exit = await engine.WaitContainerAsync(helper, ct);
            if (exit == 5) throw new InvalidOperationException($"{beside} is there already, so {path}'s files can't be kept in it.");
            if (exit != 0)
                throw new InvalidOperationException($"{path}, or a folder on the way to it, is {exit switch { 3 => "a link", 6 => "a folder Gitberth can't look into", _ => "something but a folder" }} now. "
                    + $"A container that can write in {above} could point it anywhere on this host, so the backup's files aren't put there: look at it on the host first.");
        }
        finally
        {
            await RemoveQuietlyAsync(engine, helper);
        }
    }

    // A path below a folder, without the folder: "photos/2026" below /srv for /srv/photos/2026.
    internal static string Below(string above, string path) => path[(above == "/" ? 1 : above.TrimEnd('/').Length + 1)..];

    /// <summary>
    /// What <see cref="RealAsync"/>'s helper runs, the host's root at /host (read-only): its first argument's real path, with
    /// each link on the way followed in the host's own tree (as Docker's binds follow them), then that path's and each folder
    /// above it's identity (device and inode) as "a	dev:ino	path" lines, root last; then each other argument's as an
    /// "s	dev:ino	path" line, in order ("-" for one that isn't there).
    /// </summary>
    internal const string RealScript =
        "real() { p=$1; n=0; while :; do out=; rest=${p#/}; again=; while [ -n \"$rest\" ]; do " +
        "case $rest in */*) part=${rest%%/*}; rest=${rest#*/};; *) part=$rest; rest=;; esac; " +
        "case $part in ''|.) continue;; ..) out=${out%/*}; continue;; esac; " +
        "if [ -L \"/host$out/$part\" ] && [ \"$n\" -lt 40 ]; then n=$((n+1)); l=$(readlink -- \"/host$out/$part\"); " +
        "case $l in /*) p=$l;; *) p=$out/$l;; esac; [ -n \"$rest\" ] && p=$p/$rest; again=1; break; fi; out=$out/$part; done; " +
        "[ -z \"$again\" ] && break; done; printf '%s' \"${out:-/}\"; }; " +
        "ino() { stat -c %d:%i -- \"/host$1\" 2>/dev/null || printf -; }; " +
        "t=$(real \"$1\"); shift; a=$t; " +
        "while :; do printf 'a\\t%s\\t%s\\n' \"$(ino \"$a\")\" \"$a\"; [ \"$a\" = / ] && break; a=${a%/*}; [ -n \"$a\" ] || a=/; done; " +
        "for s in \"$@\"; do c=$(real \"$s\"); printf 's\\t%s\\t%s\\n' \"$(ino \"$c\")\" \"$c\"; done";

    /// <summary>
    /// A folder (<paramref name="target"/>) and the folders other containers can write in (<paramref name="sources"/>) as
    /// the host has them, through a helper with the host's root mounted read-only: each one's real path and identity. A
    /// source is above the target when it's one of the folders the target really is under (a link on the way, a .. in it,
    /// a bind mount of the host's of the same folder: another spelling of its path, which a writer reaches it by all the
    /// same). Throws when the helper can't say, so a folder isn't filled without the check.
    /// </summary>
    public static async Task<RealFolders> RealAsync(IBackupEngine engine, string image, string target, IReadOnlyList<string> sources, CancellationToken ct)
    {
        var helper = HelperName("restore");
        await engine.CreateContainerAsync(helper, Body(image, ["/:/host:ro"], "restore", ["sleep", "600"]), ct);
        try
        {
            await engine.StartContainerAsync(helper, ct);
            var output = new MemoryStream();
            var r = await engine.ExecAsync(helper, ["sh", "-c", RealScript, "sh", target, .. sources], null, null, output, ct);
            var real = RealFolders.Parse(Encoding.UTF8.GetString(output.ToArray()), sources);
            if (!r.Ok || real is null)
                throw new InvalidOperationException($"Gitberth couldn't tell which containers can write in a folder above {target}, so its files aren't put there.");
            return real;
        }
        finally
        {
            await RemoveQuietlyAsync(engine, helper);
        }
    }

    private static async Task RemoveQuietlyAsync(IBackupEngine engine, string helper)
    {
        try
        {
            await engine.RemoveContainerAsync(helper, force: true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A helper left behind is removed at the next start (BackupService.RecoverAsync).
        }
    }
}

/// <summary>
/// A folder and the folders other containers can write in, as the host has them (<see cref="HostFolders.RealAsync"/>).
/// </summary>
/// <param name="Above">The identity (dev:ino) of each folder the target is really under, but itself, with its real path.</param>
/// <param name="Sources">Each source's identity ("-" when it isn't there) and real path, by its spelling.</param>
public sealed record RealFolders(string Target, IReadOnlyDictionary<string, string> Above, IReadOnlyDictionary<string, (string Id, string Real)> Sources)
{
    /// <summary>
    /// The target's way below <paramref name="source"/>, as the host has it ("photos" for /srv/photos under a /mnt/srv that's
    /// /srv), when the source is one of the folders the target is really under; null when it isn't.
    /// </summary>
    public string? Below(string source)
    {
        if (!Sources.TryGetValue(source, out var s) || s.Id == "-" || !Above.TryGetValue(s.Id, out var folder)) return null;
        return HostFolders.Below(folder, Target);
    }

    /// <summary>The helper's lines; null when they aren't a whole answer.</summary>
    public static RealFolders? Parse(string output, IReadOnlyList<string> sources)
    {
        string? target = null;
        var above = new Dictionary<string, string>(StringComparer.Ordinal);
        var real = new List<(string Id, string Real)>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = line.Split('\t', 3);
            if (cols.Length != 3 || !cols[2].StartsWith('/')) return null;
            if (cols[0] == "a")
            {
                target ??= cols[2];
                if (cols[2] != target && cols[1] != "-") above.TryAdd(cols[1], cols[2]);
            }
            else if (cols[0] == "s") real.Add((cols[1], cols[2]));
            else return null;
        }
        if (target is null || real.Count != sources.Count) return null;
        return new RealFolders(target, above, sources.Select((source, i) => (source, real[i])).GroupBy(x => x.source, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Item2, StringComparer.Ordinal));
    }
}
