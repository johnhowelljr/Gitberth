using Gitberth.Compose;
using Gitberth.Railpack;
using Gitberth.Sites;

namespace Gitberth.Detection;

/// <summary>
/// An uploaded folder with nothing in it to build: loose files, with no index.html where a site's is. It's served as it is
/// by nginx, each folder without an index.html by a page that lists what's in it (<see cref="FolderPages"/>, which the deploy
/// writes). Only an upload is taken for one, never a repo: a repo Gitberth doesn't know is a project, whose code nobody
/// asked to put up.
/// </summary>
public static class FileFolder
{
    /// <summary>What it's called: under How it will run, on the app's page and in its deploy's log.</summary>
    public const string Title = "Folder of files";

    /// <summary>
    /// The upload's folder as a folder of files; null when it's something else: what the analyzer knows
    /// (<paramref name="found"/>), a project all the same (<see cref="ProjectFile"/>), or a folder with no files.
    /// </summary>
    /// <param name="found">What the analyzer said of the folder.</param>
    /// <param name="root">The upload's root.</param>
    /// <param name="appDir">The app's folder in it ("" for its root).</param>
    public static DetectionResult? For(DetectionResult found, string root, string appDir)
    {
        if (found is not { Kind: ProjectKind.Unknown, Unrecognized: true } || ProjectFile(root, appDir) is not null
            || new DirectoryInfo(In(root, appDir)) is not { Exists: true } folder || !HasFiles(folder)) return null;
        var r = new DetectionResult
        {
            Kind = ProjectKind.Static,
            Title = Title,
            ContainerPort = 80,
            BuildContext = appDir,
            Dockerfile = DockerfileTemplates.Files(),
            DockerIgnore = DockerfileTemplates.FilesIgnore,
            ListsFiles = true,
        };
        r.Evidence.Add("No index.html and nothing to build, so its files are served as they are, by nginx");
        r.Evidence.Add("Each folder shows a list of what's in it");
        return r;
    }

    /// <summary>
    /// What makes a folder the analyzer doesn't know a project all the same, so its code is never put up as files: a Compose
    /// file, one Railpack goes by (mix.exs, start.sh…), a host's config (fly.toml, a Procfile…) or api/ functions. Null when
    /// there's none.
    /// </summary>
    public static string? ProjectFile(string root, string appDir)
    {
        var folder = In(root, appDir);
        return ComposeFiles.Find(folder).FirstOrDefault() ?? RailpackProviders.MarkerIn(folder) ?? ProjectAnalyzer.HostConfigIn(folder)
            ?? (ApiFunctions.Find(root, appDir).Any ? "api/ functions" : null);
    }

    private static string In(string root, string appDir) => appDir.Length == 0 ? root : Path.Combine(root, appDir.Replace('/', Path.DirectorySeparatorChar));

    private static bool HasFiles(DirectoryInfo dir) =>
        dir.EnumerateFileSystemInfos().Where(SiteFiles.Served).Any(e => e is not DirectoryInfo sub || HasFiles(sub));
}
