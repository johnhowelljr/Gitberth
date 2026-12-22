using System.Formats.Tar;
using System.IO.Compression;

namespace Gitberth.Cli;

/// <summary>What a folder was packed into: the archive, and how many files and bytes went in.</summary>
public sealed record PackedFolder(string Archive, string FileName, int Files, long Bytes, IReadOnlyList<string> LeftOut);

/// <summary>
/// A folder as one .tar.gz for an upload, as New app's Upload a folder sends it: every file under it, with its path in the
/// folder, but what the build makes again and macOS's leftovers (.git, node_modules, .venv, venv, __pycache__,
/// .next/cache and .DS_Store, at any depth: the same list Gitberth leaves out again). A link is kept as a link (Gitberth
/// refuses one that leads outside the folder), and never followed.
/// </summary>
public static class FolderArchive
{
    /// <summary>The most an upload may be (Gitberth's own limit).</summary>
    public const long MaxUpload = 2L * 1024 * 1024 * 1024;

    /// <summary>Whether a path in the folder (its parts) is left out, as Gitberth's UploadArchives.LeftOutOfFolder says.</summary>
    public static bool LeftOut(IReadOnlyList<string> parts)
    {
        for (var i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            if (p is ".git" or "node_modules" or ".venv" or "venv" or "__pycache__") return true;
            if (p == ".next" && i + 1 < parts.Count && parts[i + 1] == "cache") return true;
        }
        return parts.Count > 0 && parts[^1] == ".DS_Store";
    }

    /// <summary>Packs <paramref name="folder"/> into a new .tar.gz in <paramref name="tempDir"/>, named after the folder.</summary>
    public static PackedFolder Pack(string folder, string tempDir)
    {
        var root = new DirectoryInfo(Path.GetFullPath(folder));
        if (!root.Exists) throw CliException.Usage($"There's no folder {folder}.");
        var name = Safe(root.Name);
        var fileName = name + ".tar.gz";
        Directory.CreateDirectory(tempDir);
        var archive = Path.Combine(tempDir, $"{name}-{Guid.NewGuid():N}.tar.gz");
        var files = 0;
        long bytes = 0;
        var leftOut = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            using (var output = File.Create(archive))
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
            using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
            {
                var pending = new Stack<(DirectoryInfo Dir, string Prefix)>();
                pending.Push((root, ""));
                while (pending.Count > 0)
                {
                    var (dir, prefix) = pending.Pop();
                    foreach (var entry in dir.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
                    {
                        var path = prefix + entry.Name;
                        // Its parent wasn't left out, so this is the folder (or file) itself: said once, as its path.
                        if (LeftOut(path.Split('/')))
                        {
                            leftOut.Add(path);
                            continue;
                        }
                        if (entry.LinkTarget is not null)
                        {
                            tar.WriteEntry(entry.FullName, path);
                            files++;
                            continue;
                        }
                        if (entry is DirectoryInfo sub)
                        {
                            tar.WriteEntry(sub.FullName, path);
                            pending.Push((sub, path + "/"));
                            continue;
                        }
                        var length = ((FileInfo)entry).Length;
                        bytes += length;
                        if (bytes > MaxUpload)
                            throw new CliException(ExitCodes.Failed, $"{folder} holds more than 2 GiB to upload, the most Gitberth takes at once.");
                        tar.WriteEntry(entry.FullName, path);
                        files++;
                    }
                }
            }
            if (new FileInfo(archive).Length > MaxUpload)
                throw new CliException(ExitCodes.Failed, $"{folder} packs to more than 2 GiB, the most Gitberth takes at once.");
            return new PackedFolder(archive, fileName, files, bytes, leftOut.ToList());
        }
        catch
        {
            File.Delete(archive);
            throw;
        }
    }

    // The archive's name, which a new site or app is named after: the folder's, in letters, digits, - and _ only.
    private static string Safe(string name)
    {
        var kept = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray()).Trim('-');
        return kept.Length == 0 ? "site" : kept;
    }
}
