using System.Formats.Tar;

namespace Gitberth.Backup;

/// <summary>
/// A picked app's files out of the saved file storage volume (every app's buckets): the tar of the volume as a save wrote it
/// (entries under one top folder, v/buckets/&lt;bucket&gt;/… and v/.meta/&lt;bucket&gt;/…), filtered to the app's own buckets and
/// renamed into the file storage server's /data, a copy's into its own bucket. Nothing else of the volume comes out: no other
/// app's files, and none of the server's keys (.iam).
/// </summary>
public static class StorageFiles
{
    /// <summary>What came out: each saved bucket's files (in-progress uploads left out), and the buckets anyone could read.</summary>
    public sealed record Picked(Dictionary<string, int> Files, HashSet<string> Public);

    /// <summary>
    /// The entries of <paramref name="tar"/> under buckets/&lt;b&gt; and .meta/&lt;b&gt; for each saved bucket b in
    /// <paramref name="buckets"/> (saved name to the name here), written to <paramref name="output"/> as data/buckets/&lt;here&gt;/…
    /// and data/.meta/&lt;here&gt;/…, for the server's archive at its root. Links and anything that isn't a file or a folder are left out.
    /// </summary>
    public static async Task<Picked> FilterAsync(Stream tar, IReadOnlyDictionary<string, string> buckets, Stream output, CancellationToken ct)
    {
        var picked = new Picked(buckets.Keys.ToDictionary(b => b, _ => 0, StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        await using var reader = new TarReader(tar, leaveOpen: true);
        await using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
                if (Rename(entry.Name, buckets) is not { } found) continue;
                var (name, saved, file, policy) = found;
                var copy = new PaxTarEntry(entry.EntryType == TarEntryType.V7RegularFile ? TarEntryType.RegularFile : entry.EntryType, name)
                {
                    Mode = entry.Mode, ModificationTime = entry.ModificationTime, Uid = entry.Uid, Gid = entry.Gid,
                };
                // A folder takes no data stream (setting even none throws). A file's goes through a copy that can seek: the
                // writer reads its length first, and neither the backup's part nor the server's archive can seek.
                await using var data = entry.EntryType == TarEntryType.Directory || entry.DataStream is not { } source ? null : await SeekableAsync(source, entry.Length, ct);
                if (data is not null) copy.DataStream = data;
                await writer.WriteEntryAsync(copy, ct);
                if (file && entry.EntryType != TarEntryType.Directory) picked.Files[saved]++;
                if (policy) picked.Public.Add(saved);
            }
        }
        return picked;
    }

    /// <summary>The largest file copied in memory on its way through; a bigger one goes through a temporary file, deleted after.</summary>
    internal const long InMemory = 16 << 20;

    // A file's data, read to its end into a copy that can seek: in memory, or a temporary file deleted when it's closed.
    private static async Task<Stream> SeekableAsync(Stream source, long length, CancellationToken ct)
    {
        Stream copy = length <= InMemory
            ? new MemoryStream((int)Math.Max(length, 0))
            : new FileStream(Path.Combine(Path.GetTempPath(), "gitberth-files-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                128 * 1024, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            await source.CopyToAsync(copy, 128 * 1024, ct);
            copy.Position = 0;
            return copy;
        }
        catch
        {
            await copy.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// An entry's name in the server's /data when it's one of the buckets' (its saved bucket; whether it's one of the bucket's
    /// files; whether it's the bucket's policy, which says anyone can read it), else null.
    /// </summary>
    internal static (string Name, string Saved, bool File, bool Policy)? Rename(string entry, IReadOnlyDictionary<string, string> buckets)
    {
        var path = entry.Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        var parts = path.TrimEnd('/').Split('/');
        // v/buckets/<b>[/…] or v/.meta/<b>[/…]: the volume's own folder first.
        if (parts.Length < 3 || parts[1] is not ("buckets" or ".meta") || !buckets.TryGetValue(parts[2], out var here)) return null;
        if (parts.Skip(3).Any(p => p is ".." or "." or "")) return null;
        var rest = parts.Length > 3 ? "/" + string.Join('/', parts[3..]) : "";
        var name = $"data/{parts[1]}/{here}{rest}{(path.EndsWith('/') ? "/" : "")}";
        var file = parts[1] == "buckets" && parts.Length > 3 && parts[3] != ".sgwtmp" && !path.EndsWith('/');
        var policy = parts[1] == ".meta" && parts.Length == 5 && parts[3] == "meta" && parts[4] == "policy";
        return (name, parts[2], file, policy);
    }
}
