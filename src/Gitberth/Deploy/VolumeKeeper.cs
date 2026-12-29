using System.Formats.Tar;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Docker;
using Gitberth.Engines;

namespace Gitberth.Deploy;

/// <summary>A named volume by the name Docker knows it by (gb-shop-data), and the folder it's at in the container.</summary>
public sealed record VolumeAt(string Volume, string Target);

/// <summary>
/// Volumes that are new to an app. Docker makes one empty and root's, so a program that runs as another user (a USER in its
/// image, as .NET's, Node's and most hardened images have) can't write in it and stops at its first file: a new one is
/// handed to that user before the container starts. And a folder that gets its first volume may hold what the running
/// version wrote there, in its own container, which the swap throws away: that's copied into the volume first. Both by a
/// short-lived helper of Gitberth's own image, never by running the app's.
/// </summary>
public sealed class VolumeKeeper(HomeEngine home, SelfContainer self, ILogger<VolumeKeeper> logger)
{
    /// <summary>What the helpers' label says they're for.</summary>
    internal const string Kind = "volumes";

    // Each folder's state, a line each: "e" for an empty one or "f", and its owner's number.
    private const string LookScript = "for d in \"$@\"; do if [ -z \"$(ls -A \"$d\")\" ]; then printf 'e '; else printf 'f '; fi; stat -c %u \"$d\"; done";

    // Links themselves, never what they point to.
    private const string OwnScript = "o=$1; shift; for d in \"$@\"; do chown -Rh \"$o\" \"$d\" || exit 1; done";

    /// <summary>
    /// Hands the volumes to the user the app runs as: the empty ones root has (a volume that holds files, or that someone
    /// gave to another user, is left alone), or with <paramref name="everything"/> each of them, files and all. Returns the
    /// ones it handed over; none when the app runs as root, which may write anywhere.
    /// </summary>
    /// <param name="user">The app's own User setting; null for its image's.</param>
    public async Task<IReadOnlyList<VolumeAt>> HandOverAsync(string image, string? user, IReadOnlyList<VolumeAt> volumes, bool everything, CancellationToken ct = default)
    {
        if (volumes.Count == 0) return [];
        var keepsOwners = await KeepsOwnersAsync(ct);
        // Podman gives a new volume to its container's user by itself.
        if (!everything && !keepsOwners) return [];
        var runsAs = user is { Length: > 0 } ? user : Text((await home.Backup.InspectImageAsync(image, ct))?["Config"]?["User"]);
        if (IsRoot(runsAs)) return [];

        return await WithHelperAsync(volumes.Select((v, i) => $"{v.Volume}:{At(i)}").ToList(), image, async helper =>
        {
            var chosen = Enumerable.Range(0, volumes.Count).ToList();
            if (!everything)
            {
                var look = await LookAsync(helper, volumes.Count, ct);
                chosen = chosen.Where(i => look[i] is (true, 0)).ToList();
            }
            if (chosen.Count == 0) return [];
            // Made and never started: Docker fills an empty volume with what the image has at that folder as it makes the
            // container, and its /etc/passwd says which number the user is.
            var owner = await TwinAsync(image, everything ? [] : chosen.Select(i => volumes[i]).ToList(), twin => OwnerAsync(twin, runsAs!, ct), ct);
            if (owner is null)
            {
                logger.LogInformation("Couldn't tell which user {User} of {Image} is, so its new volumes stay root's", runsAs, image);
                return [];
            }
            if (!everything)
            {
                // The image had the folder, and gave it to a user of its own.
                var filled = await LookAsync(helper, volumes.Count, ct);
                chosen = chosen.Where(i => filled[i].Owner == 0).ToList();
                if (chosen.Count == 0) return [];
            }
            var done = await home.Backup.ExecAsync(helper, ["sh", "-c", OwnScript, "sh", owner, .. chosen.Select(At)], null, null, null, ct);
            if (!done.Ok) throw new IOException($"The files of {string.Join(", ", chosen.Select(i => volumes[i].Volume))} couldn't be given to the user it runs as: {done.StdErr.Trim()}");
            return (IReadOnlyList<VolumeAt>)chosen.Select(i => volumes[i]).ToList();
        }, ct);
    }

    /// <summary>
    /// The volumes of <paramref name="volumes"/> a container doesn't have yet, whose folder holds files it wrote in itself:
    /// a swap would throw those away. None when its folder is on a mount already, or there's no such container.
    /// </summary>
    public async Task<IReadOnlyList<VolumeAt>> LeftBehindAsync(string container, IReadOnlyList<VolumeAt> volumes, CancellationToken ct = default)
    {
        if (volumes.Count == 0 || await home.Backup.InspectContainerAsync(container, ct) is not { } inspect) return [];
        var mounts = (inspect["Mounts"] as JsonArray ?? []).Select(m => Text(m?["Destination"])).OfType<string>().ToList();
        var bare = volumes.Where(v => !mounts.Any(m => HostFolders.Under(v.Target, m) || HostFolders.Under(m, v.Target))).ToList();
        if (bare.Count == 0) return [];
        var written = await WrittenAsync(container, ct);
        return bare.Where(v => written.Any(w => w != v.Target && HostFolders.Under(w, v.Target))).ToList();
    }

    /// <summary>The files a container made in itself, outside its mounts (docker diff's A lines); none when Docker can't say.</summary>
    public async Task<IReadOnlyList<string>> WrittenAsync(string container, CancellationToken ct = default)
    {
        var diff = await home.Cli.DiffAsync(container, ct);
        return diff.Ok ? diff.StdOut.Split('\n').Where(l => l.StartsWith("A /", StringComparison.Ordinal)).Select(l => l[2..].TrimEnd('\r')).ToList() : [];
    }

    /// <summary>
    /// Copies what a stopped container keeps at the volume's folder into the volume, owners and times as they are. Only into
    /// an empty volume: false when it holds files already, which stay as they are.
    /// </summary>
    public async Task<bool> CarryAsync(string container, VolumeAt volume, string image, CancellationToken ct = default)
    {
        var (_, name) = VolumeFiles.Split(volume.Target);
        var at = "/v/" + name;
        return await WithHelperAsync([$"{volume.Volume}:{at}"], image, async helper =>
        {
            var empty = new MemoryStream();
            var look = await home.Backup.ExecAsync(helper, ["sh", "-c", LookScript, "sh", at], null, null, empty, ct);
            if (!look.Ok) throw new IOException($"The volume {volume.Volume} couldn't be read: {look.StdErr.Trim()}");
            if (!Encoding.UTF8.GetString(empty.ToArray()).StartsWith("e ", StringComparison.Ordinal)) return false;
            await using var files = await home.Backup.GetArchiveAsync(container, volume.Target, ct);
            await VolumeFiles.TarInAsync(home.Backup, helper, "/v", files, ct);
            return true;
        }, ct);
    }

    // ---- The helpers ----

    private static string At(int index) => "/v/" + index.ToString(CultureInfo.InvariantCulture);

    private async Task<bool> KeepsOwnersAsync(CancellationToken ct) => (await home.ReadCanAsync(ct)).HasFlag(EngineCan.ArchiveKeepsOwners);

    // Gitberth's own image, asleep, with the volumes in it; outside a container (a developer's run) the app's image does.
    private async Task<T> WithHelperAsync<T>(IReadOnlyList<string> binds, string image, Func<string, Task<T>> work, CancellationToken ct)
    {
        var helper = HostFolders.HelperName(Kind);
        await home.Backup.CreateContainerAsync(helper, VolumeFiles.Running(HostFolders.Body(await self.OwnImageAsync(ct) ?? image, binds, Kind)), ct);
        try
        {
            await home.Backup.StartContainerAsync(helper, ct);
            return await work(helper);
        }
        finally
        {
            await RemoveAsync(helper);
        }
    }

    // A container of the app's image that's made and never started, with the volumes where the app has them.
    private async Task<T> TwinAsync<T>(string image, IReadOnlyList<VolumeAt> volumes, Func<string, Task<T>> work, CancellationToken ct)
    {
        var twin = HostFolders.HelperName(Kind);
        await home.Backup.CreateContainerAsync(twin, VolumeFiles.Running(HostFolders.Body(image, volumes.Select(v => $"{v.Volume}:{v.Target}"), Kind)), ct);
        try
        {
            return await work(twin);
        }
        finally
        {
            await RemoveAsync(twin);
        }
    }

    private async Task RemoveAsync(string helper)
    {
        try
        {
            await home.Backup.RemoveContainerAsync(helper, force: true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning(ex, "Couldn't remove the helper {Helper}", helper);
        }
    }

    // Each folder of the helper: whether it's empty, and its owner.
    private async Task<IReadOnlyList<(bool Empty, int Owner)>> LookAsync(string helper, int count, CancellationToken ct)
    {
        var output = new MemoryStream();
        var r = await home.Backup.ExecAsync(helper, ["sh", "-c", LookScript, "sh", .. Enumerable.Range(0, count).Select(At)], null, null, output, ct);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (!r.Ok || lines.Length != count) throw new IOException($"The new volumes couldn't be read: {r.StdErr.Trim()}");
        return lines.Select(l => (l[0] == 'e', int.TryParse(l[2..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ? owner : -1)).ToList();
    }

    // ---- Who the app runs as ----

    internal static bool IsRoot(string? user) => string.IsNullOrWhiteSpace(user) || user.Split(':')[0].Trim() is "root" or "0";

    // The user as chown takes it by number (1654:1654), read from the image's own /etc/passwd and /etc/group; null when it isn't there.
    private async Task<string?> OwnerAsync(string twin, string user, CancellationToken ct)
    {
        var parts = user.Split(':', 2);
        var numbers = parts.All(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _));
        if (numbers && parts.Length == 2) return user;
        return OwnerIn(user, await FileAsync(twin, "/etc/passwd", ct) ?? "", parts.Length == 2 && !numbers ? await FileAsync(twin, "/etc/group", ct) ?? "" : "");
    }

    /// <summary>The numbers of a USER ("app", "1654", "node:node") by the image's passwd and group files; null when they don't have it.</summary>
    internal static string? OwnerIn(string user, string passwd, string group)
    {
        var parts = user.Split(':', 2);
        var row = passwd.Split('\n').Select(l => l.TrimEnd('\r').Split(':')).FirstOrDefault(l => l.Length > 3 && (l[0] == parts[0] || l[2] == parts[0]));
        var uid = IsNumber(parts[0]) ? parts[0] : row?[2];
        if (uid is null || !IsNumber(uid)) return null;
        if (parts.Length == 1) return $"{uid}:{(row is not null && IsNumber(row[3]) ? row[3] : "0")}";
        if (IsNumber(parts[1])) return $"{uid}:{parts[1]}";
        return group.Split('\n').Select(l => l.TrimEnd('\r').Split(':')).FirstOrDefault(l => l.Length > 2 && l[0] == parts[1]) is { } g && IsNumber(g[2]) ? $"{uid}:{g[2]}" : null;
    }

    private static bool IsNumber(string text) => text.Length > 0 && text.All(char.IsAsciiDigit);

    // A small text file of a container that needn't run; null when it isn't there.
    private async Task<string?> FileAsync(string container, string path, CancellationToken ct)
    {
        try
        {
            await using var archive = await home.Backup.GetArchiveAsync(container, path, ct);
            await using var reader = new TarReader(archive, leaveOpen: true);
            while (await reader.GetNextEntryAsync(copyData: true, ct) is { } entry)
            {
                if (entry.DataStream is not { } data) continue;
                using var text = new StreamReader(data);
                return await text.ReadToEndAsync(ct);
            }
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or InvalidDataException)
        {
            logger.LogDebug(ex, "Couldn't read {Path} in {Container}", path, container);
        }
        return null;
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
