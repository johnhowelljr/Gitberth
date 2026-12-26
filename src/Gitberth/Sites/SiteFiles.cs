using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using Gitberth.Detection;

namespace Gitberth.Sites;

/// <summary>What an upload is, as a site: files to serve from a folder in it, or a project for an app.</summary>
/// <param name="Root">The folder whose files are served (the upload's own, or the one holding its index.html); null when it isn't files.</param>
/// <param name="Project">It's something Gitberth builds and runs (a package.json, a Dockerfile…): it becomes an app.</param>
/// <param name="Problem">Why it's neither, in a sentence; null otherwise.</param>
/// <param name="Listed">It has no index.html where a site's is: its files are served, and each folder lists what's in it (<see cref="FolderPages"/>).</param>
public sealed record SiteContent(string? Root, bool Project, string? Problem, string? Kind = null, bool Listed = false);

/// <summary>
/// An upload's files as a site: which folder of it is served, and that folder packed as Gitberth keeps it. A site is served
/// as its files are, with nothing built: from an index.html at the top (or in a folder sites are usually built into:
/// public/, dist/, build/…), or, with none, as a folder of files that lists them. A folder that's a project (a package.json,
/// a Dockerfile, anything else Gitberth builds) is an app.
/// </summary>
public static class SiteFiles
{
    /// <summary>What the upload's files are, as a site (<see cref="ProjectAnalyzer"/> says what Gitberth would build).</summary>
    public static SiteContent Find(string dir, ProjectAnalyzer analyzer)
    {
        DetectionResult detection;
        try
        {
            detection = analyzer.Analyze(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SiteContent(null, false, "Gitberth couldn't read the upload: " + ex.Message);
        }
        if (detection.Kind is not (ProjectKind.Unknown or ProjectKind.Static)) return new SiteContent(null, true, null, detection.Title);
        foreach (var sub in detection.SiteFolder is { } named ? ProjectAnalyzer.StaticDirs.Prepend(named) : ProjectAnalyzer.StaticDirs)
        {
            var folder = sub.Length == 0 ? dir : Path.Combine(dir, sub);
            var index = new FileInfo(Path.Combine(folder, "index.html"));
            if (!index.Exists || index.LinkTarget is not null) continue;
            if (sub.Length > 0 && new DirectoryInfo(folder).LinkTarget is not null) continue;
            return new SiteContent(folder, false, null);
        }
        // No page. A project Gitberth's analyzer can't build is an app's too (Compose or Railpack may run it): its code is never
        // listed. Anything else is a folder of files.
        if (detection is { Kind: ProjectKind.Unknown, Unrecognized: false }) return new SiteContent(null, true, null, detection.Title);
        return FileFolder.ProjectFile(dir, "") is { } project ? new SiteContent(null, true, null, project) : new SiteContent(dir, false, null, Listed: true);
    }

    /// <summary>Whether a file or folder of a site is served: never a link, never a name that starts with a dot but .well-known.</summary>
    public static bool Served(FileSystemInfo entry) =>
        entry.LinkTarget is null && (!entry.Name.StartsWith('.') || entry is DirectoryInfo && entry.Name == ".well-known");

    /// <summary>The packed files: the tar's SHA-256 (hex), its size, and the files and bytes in it.</summary>
    public sealed record Packed(string Sha, long TarSize, int Files, long Bytes);

    /// <summary>
    /// The site's folder as a tar of its served files (<see cref="Served"/>), each by its path in the folder, in name order,
    /// every one owned by root, files 644 and folders 755, all with one time: the same files make the same tar, so the same
    /// SHA-256. The edge unpacks it as it is.
    /// </summary>
    /// <param name="list">Each folder without an index.html gets the page that lists it (<see cref="FolderPages"/>), which isn't counted as one of its files.</param>
    public static async Task<Packed> PackAsync(string root, string tarPath, CancellationToken ct, bool list = false)
    {
        var fixedTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var files = 0;
        long bytes = 0;
        await using (var file = new FileStream(tarPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
        await using (var tar = new TarWriter(file, TarEntryFormat.Pax, leaveOpen: true))
        {
            async Task AddAsync(DirectoryInfo dir, string prefix)
            {
                foreach (var entry in dir.EnumerateFileSystemInfos().Where(Served).OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    var name = prefix + entry.Name;
                    if (entry is DirectoryInfo sub)
                    {
                        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, name + "/") { Mode = (UnixFileMode)0x1ED, ModificationTime = fixedTime }, ct);
                        await AddAsync(sub, name + "/");
                    }
                    else if (entry is FileInfo f)
                    {
                        await using var data = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
                        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name) { Mode = (UnixFileMode)0x1A4, ModificationTime = fixedTime, DataStream = data }, ct);
                        files++;
                        bytes += f.Length;
                    }
                }
            }
            await AddAsync(new DirectoryInfo(root), "");
            foreach (var (folder, page) in list ? FolderPages.Of(root) : [])
                await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, folder + FolderPages.FileName, [new(FolderPages.Mark, "1")])
                {
                    Mode = (UnixFileMode)0x1A4, ModificationTime = fixedTime, DataStream = new MemoryStream(Encoding.UTF8.GetBytes(page)),
                }, ct);
        }
        string sha;
        await using (var read = new FileStream(tarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(read, ct));
        return new Packed(sha, new FileInfo(tarPath).Length, files, bytes);
    }
}
