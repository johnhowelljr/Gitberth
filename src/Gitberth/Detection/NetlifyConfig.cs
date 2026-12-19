namespace Gitberth.Detection;

/// <summary>
/// The parts of a repo's netlify.toml that say how its site is built: [build]'s base folder, build command and publish
/// folder, with [context.production]'s over them, as Netlify's production deploys read them. Read at every deploy, as a
/// vercel.json is: they win over the app's build settings (a host's dashboard fills in only what the repo's files don't
/// say), and a field the repo's vercel.json sets wins over them (the analysis reads vercel.json first, as it always has).
/// The site's redirects and headers are read by <see cref="HostRouting"/>.
/// </summary>
/// <param name="Base">The folder Netlify built the site in, from the repo's root; null for the root.</param>
/// <param name="Command">The build command.</param>
/// <param name="Publish">The folder the build leaves the site in, from the app's folder (the base); null for the folder itself.</param>
public sealed record NetlifyConfig(string? Base, string? Command, string? Publish)
{
    public const string FileName = "netlify.toml";

    /// <summary>The largest netlify.toml read; a bigger one says nothing.</summary>
    private const int MaxBytes = 256 * 1024;

    /// <summary>
    /// The netlify.toml that configures the app in <paramref name="appDir"/> (<see cref="FileFor"/>), with what it says of
    /// how the site is built. Null when there's none, or when it says nothing of that.
    /// </summary>
    public static NetlifyConfig? Find(string repoRoot, string appDir) =>
        FileFor(repoRoot, appDir) is { } folder && Read(repoRoot, folder) is { } toml ? Of(toml, ProjectAnalyzer.NormalizeDir(appDir)!) : null;

    /// <summary>
    /// The folder whose netlify.toml configures the app in <paramref name="appDir"/>: the app's folder when it has one, or
    /// else the repo's root when its netlify.toml's base is that folder (or it names none and the app is the repo's root), as
    /// Netlify reads the one its base folder has. Null when no netlify.toml configures it.
    /// </summary>
    public static string? FileFor(string repoRoot, string appDir)
    {
        if (ProjectAnalyzer.NormalizeDir(appDir) is not { } dir) return null;
        var folder = dir.Length == 0 ? repoRoot : Path.Combine(repoRoot, dir.Replace('/', Path.DirectorySeparatorChar));
        if (dir.Length > 0 && Read(repoRoot, folder) is not null) return folder;
        // The root's describes the folder its base names (the root's own when it names none).
        return Read(repoRoot, repoRoot) is { } root && BaseOf(root) == (dir.Length == 0 ? null : dir) ? repoRoot : null;
    }

    /// <summary>
    /// The base folder the repo root's netlify.toml names, when it's a folder of the repo (Netlify builds the site there): New
    /// app and Move in offer it as the app's Subfolder; a deploy never moves an app into it. Null for none, one outside the
    /// repo, or one that isn't there.
    /// </summary>
    public static string? BaseFolder(string repoRoot)
    {
        if (Read(repoRoot, repoRoot) is not { } root || BaseOf(root) is not { } dir) return null;
        return Directory.Exists(Path.Combine(repoRoot, dir.Replace('/', Path.DirectorySeparatorChar))) ? dir : null;
    }

    // What the file says for the app in dir: its command and publish folder (production's over [build]'s). The publish
    // folder is from the base; one written from the repo's root (base first, as Netlify's UI writes it) is taken from it too.
    private static NetlifyConfig? Of(Dictionary<string, object?> toml, string dir)
    {
        var command = Setting(toml, "command");
        var publish = Setting(toml, "publish") is { } p ? ProjectAnalyzer.NormalizeDir(p) : null;
        if (publish is not null && dir.Length > 0 && publish.StartsWith(dir + "/", StringComparison.Ordinal)) publish = publish[(dir.Length + 1)..];
        if (publish is { Length: 0 }) publish = null;
        return command is null && publish is null ? null : new NetlifyConfig(dir.Length == 0 ? null : dir, command, publish);
    }

    // [context.production]'s setting, else [build]'s; null for one that's blank or isn't text.
    private static string? Setting(Dictionary<string, object?> toml, string key) =>
        (Toml.String(toml, "context", "production", key) ?? Toml.String(toml, "build", key))?.Trim() is { Length: > 0 } value ? value : null;

    // The base folder the file names, as a repo folder ("" for the root is none); null for none or one outside the repo.
    private static string? BaseOf(Dictionary<string, object?> toml) =>
        Setting(toml, "base") is { } b && ProjectAnalyzer.NormalizeDir(b) is { Length: > 0 } dir ? dir : null;

    /// <summary>
    /// The netlify.toml of a folder of the clone at <paramref name="repoRoot"/>, read; null when it has none, one too big to
    /// read, or one that's a link or reached through one out of the clone (<see cref="RepoFiles.ReadInside"/>).
    /// </summary>
    internal static Dictionary<string, object?>? Read(string repoRoot, string folder) => Text(repoRoot, folder) is { } text ? Toml.Parse(text) : null;

    /// <summary>The netlify.toml of a folder of the clone as text, for the routing it holds; null when it has none (as <see cref="Read"/>).</summary>
    internal static string? Text(string repoRoot, string folder) => RepoFiles.ReadInside(repoRoot, Path.Combine(folder, FileName), MaxBytes);
}
