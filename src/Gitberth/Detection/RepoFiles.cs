namespace Gitberth.Detection;

/// <summary>A bounded index of a checked-out repo's files ('/'-separated relative paths), skipping dependency and build output folders.</summary>
public sealed class RepoFiles
{
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".next", ".nuxt", ".output", ".svelte-kit", "dist", "build", "out",
        "coverage", ".vs", ".idea", ".vscode", "vendor", ".yarn", ".pnpm-store", "TestResults", "wwwroot",
    };

    private readonly HashSet<string> _set;

    private RepoFiles(string root, List<string> files)
    {
        Root = root;
        Files = files;
        _set = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
    }

    public string Root { get; }
    public IReadOnlyList<string> Files { get; }

    public static RepoFiles Scan(string root, int maxFiles = 20_000)
    {
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0 && files.Count < maxFiles)
        {
            var dir = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (files.Count >= maxFiles) break;
                    files.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
                }
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var info = new DirectoryInfo(sub);
                    if (!SkipDirs.Contains(info.Name) && (info.Attributes & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        files.Sort(StringComparer.Ordinal);
        return new RepoFiles(root, files);
    }

    public bool Exists(string relativePath) => _set.Contains(relativePath.TrimStart('/'));

    public string Full(string relativePath) => Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public IEnumerable<string> WithExtension(params string[] extensions) =>
        Files.Where(f => extensions.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

    public static string Join(string dir, string name) => dir.Length == 0 ? name : $"{dir}/{name}";

    /// <summary>
    /// A host's file of the clone's as text (netlify.toml, _redirects, _headers, render.yaml, fly.toml, a Procfile…), for a
    /// reader of its rules or settings: null when it isn't there, is bigger than <paramref name="maxBytes"/> or can't be
    /// read, and when it's a link, or reached through one that leads out of the clone (as
    /// <see cref="Compose.ComposeTransform.LinksOut"/> keeps Compose's files in it): a repo's link never has Gitberth read a
    /// file of its own host's.
    /// </summary>
    /// <summary>The most of a repo's JSON file (package.json, composer.json, tsconfig.json…) Gitberth reads: 4 MiB.</summary>
    public const int MaxJson = 4 << 20;

    /// <summary>The most of a repo's Dockerfile Gitberth reads: 1 MiB.</summary>
    public const int MaxDockerfile = 1 << 20;

    // Where a repo's link may lead but its files never are: the kernel's devices and its own files.
    private static readonly string[] SystemFolders = ["/dev/", "/proc/", "/sys/"];

    /// <summary>
    /// A repo file's text, never more than <paramref name="maxBytes"/> of it read: null when it's missing, bigger, a folder,
    /// or can't be read. A repo's link can point anywhere on this host, to /dev/zero say, whose size reads 0 and which never
    /// ends: its size isn't trusted, only what's read, so no repo makes Gitberth read without end (the security review,
    /// 2026-12-17). Its encoding by its byte order mark, else UTF-8, as File.ReadAllText reads one.
    /// </summary>
    public static string? ReadBounded(string path, int maxBytes)
    {
        try
        {
            // Nor a device, the kernel's files or a pipe a link leads to: reading /dev/ptmx or a pipe nobody writes to never
            // returns, and nothing could stop it (the verification of the security fixes, 2026-12-18).
            if (File.ResolveLinkTarget(path, returnFinalTarget: true) is { } target
                && SystemFolders.Any(f => target.FullName.StartsWith(f, StringComparison.Ordinal))) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16 * 1024, FileOptions.SequentialScan);
            // A file of the repo can seek; a terminal, a pipe or a socket can't.
            if (!stream.CanSeek) return null;
            var buffer = new byte[(int)Math.Min(maxBytes + 1L, 64 * 1024)];
            var bytes = new MemoryStream();
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                bytes.Write(buffer, 0, read);
                if (bytes.Length > maxBytes) return null;
            }
            bytes.Position = 0;
            using var reader = new StreamReader(bytes, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string? ReadInside(string root, string path, int maxBytes)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is not null || Compose.ComposeTransform.LinksOut(root, path) || !info.Exists || info.Length > maxBytes) return null;
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
