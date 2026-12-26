using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Text;
using Gitberth.Data;

namespace Gitberth.Sites;

/// <summary>A file or folder in a version of a site, as its page's explorer shows it.</summary>
/// <param name="Path">From the site's root, without a leading slash: css/site.css.</param>
/// <param name="Size">A file's bytes; a folder's, of every file under it.</param>
/// <param name="Files">How many files a folder has under it (1 for a file).</param>
public sealed record SiteEntry(string Name, string Path, bool Folder, long Size, int Files);

/// <summary>A folder of a version of a site: what's in it, folders first, and whether the list was cut short.</summary>
public sealed record SiteFolder(SiteVersion Version, string Path, IReadOnlyList<SiteEntry> Entries, bool Cut);

/// <summary>A file of a version of a site, for a look at it: its text when it's text (the first part of a long one), and its size.</summary>
public sealed record SiteFile(string Path, long Size, string? Text, bool Cut);

/// <summary>
/// What a version of a site holds, read from the tar Gitberth keeps of it (/data/sites/&lt;site&gt;/&lt;sha&gt;.tar), so any
/// version it keeps can be looked through, not only the one the site serves. The pages Gitberth made to list its folders
/// (<see cref="FolderPages"/>) aren't among them. A tar's list of files is read once: a tar never changes, as its name is
/// its files' SHA-256.
/// </summary>
public static class SiteBrowser
{
    /// <summary>The most entries a folder shows.</summary>
    public const int MaxEntries = 1000;

    /// <summary>The most of a file shown as text.</summary>
    public const int MaxText = 256 * 1024;

    // Each tar's files (path to size), newest read last; a few dozen kept, as each is a list of paths.
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, long>> Indexes = new(StringComparer.Ordinal);
    private const int IndexesKept = 48;

    /// <summary>A path as the tar and the explorer have it: forward slashes, no leading ./ or /, no trailing slash.</summary>
    public static string Clean(string? path)
    {
        var p = (path ?? "").Replace('\\', '/').Trim();
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        return p.Trim('/');
    }

    // A file of the upload's: not a page Gitberth made to list a folder.
    private static bool IsFile(TarEntry entry) => entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
        && !(entry is PaxTarEntry pax && pax.ExtendedAttributes.ContainsKey(FolderPages.Mark));

    /// <summary>Every file in the tar, with its size.</summary>
    public static async Task<IReadOnlyDictionary<string, long>> IndexAsync(string tar, CancellationToken ct = default)
    {
        if (Indexes.TryGetValue(tar, out var known)) return known;
        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var stream = new FileStream(tar, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
        await using (var reader = new TarReader(stream))
            while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
                if (IsFile(entry) && Clean(entry.Name) is { Length: > 0 } path)
                    files[path] = entry.Length;
        if (Indexes.Count >= IndexesKept) Indexes.Clear();
        Indexes[tar] = files;
        return files;
    }

    /// <summary>What's right in a folder (Clean path; "" for the root): its folders first, then its files, each by name.</summary>
    public static (IReadOnlyList<SiteEntry> Entries, bool Cut) Folder(IReadOnlyDictionary<string, long> files, string path)
    {
        var prefix = path.Length == 0 ? "" : path + "/";
        var folders = new Dictionary<string, (long Size, int Files)>(StringComparer.Ordinal);
        var here = new List<SiteEntry>();
        foreach (var (file, size) in files)
        {
            if (!file.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = file[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash < 0)
            {
                here.Add(new SiteEntry(rest, file, Folder: false, size, 1));
                continue;
            }
            var name = rest[..slash];
            folders[name] = folders.TryGetValue(name, out var f) ? (f.Size + size, f.Files + 1) : (size, 1);
        }
        var all = folders.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .Select(f => new SiteEntry(f.Key, prefix + f.Key, Folder: true, f.Value.Size, f.Value.Files))
            .Concat(here.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();
        return all.Count > MaxEntries ? (all.Take(MaxEntries).ToList(), true) : (all, false);
    }

    /// <summary>Whether a folder (Clean path) has anything under it; the root always does.</summary>
    public static bool HasFolder(IReadOnlyDictionary<string, long> files, string path) =>
        path.Length == 0 || files.Keys.Any(f => f.StartsWith(path + "/", StringComparison.Ordinal));

    /// <summary>A file of the tar for a look: its text when it reads as UTF-8 text (up to <see cref="MaxText"/>), else no text. Null when there's no such file.</summary>
    public static async Task<SiteFile?> ReadAsync(string tar, string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(tar, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        await using var reader = new TarReader(stream);
        while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            if (!IsFile(entry) || Clean(entry.Name) != path) continue;
            if (entry.DataStream is null) return new SiteFile(path, entry.Length, "", Cut: false);
            var want = (int)Math.Min(entry.Length, MaxText);
            var buffer = new byte[want];
            var read = 0;
            while (read < want && await entry.DataStream.ReadAsync(buffer.AsMemory(read, want - read), ct) is var n and > 0) read += n;
            return new SiteFile(path, entry.Length, Text(buffer.AsSpan(0, read), cut: entry.Length > read), Cut: entry.Length > read);
        }
        return null;
    }

    // UTF-8 text with no NUL bytes is shown; anything else (an image, a font) isn't. A cut may end inside a character.
    private static string? Text(ReadOnlySpan<byte> bytes, bool cut)
    {
        if (bytes.Contains((byte)0)) return null;
        var end = bytes.Length;
        if (cut)
            for (var back = 0; back < 3 && end > 0 && (bytes[end - 1] & 0xC0) == 0x80; back++) end--;
        if (cut && end > 0 && bytes[end - 1] >= 0xC0) end--;
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes[..end]);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
