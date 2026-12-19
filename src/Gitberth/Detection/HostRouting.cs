using Gitberth.MoveIn.Files;

namespace Gitberth.Detection;

/// <summary>
/// The routing an app's repo gives it, read at every deploy: the vercel.json's (as before); else Netlify's files (the
/// [[redirects]] and [[headers]] of the netlify.toml that configures the app, and _redirects and _headers in the published
/// folder, the app's folder, or public/ or static/, where a site's build copies them from), converted by
/// <see cref="NetlifyRouting"/> into the same vercel.json routes, with a note for each rule that can't come over; else the
/// routing in the app's build settings. Sites get it in their nginx config, servers on their domains through the edge.
/// </summary>
public static class HostRouting
{
    /// <summary>
    /// The routing as vercel.json's own JSON (null for none), the file(s) it came from as the deploy log names them, and
    /// notes on Netlify's rules that can't come over (or that work a little differently here), for the deploy log.
    /// </summary>
    public sealed record Found(string? Json, string? File, IReadOnlyList<string> Notes);

    private static readonly Found None = new(null, null, []);

    /// <summary>The largest _redirects or _headers read; a bigger one is left out.</summary>
    private const int MaxBytes = 256 * 1024;

    /// <param name="settingsRouting">The routing in the app's build settings: used when the repo's files have none.</param>
    /// <param name="output">The app's output folder in its build settings, where its _redirects may be (after netlify.toml's publish).</param>
    public static Found For(string repoRoot, string appDir, string? settingsRouting = null, string? output = null)
    {
        // vercel.json's routing wins: it's what Gitberth read before Netlify's files were read at all.
        var (vercel, vercelFile) = VercelRouting.ReadFor(repoRoot, appDir);
        if (vercel is not null) return new Found(vercel, vercelFile, []);
        if (Netlify(repoRoot, appDir, output) is { } netlify) return netlify;
        var (settings, settingsFile) = VercelRouting.ReadFor(repoRoot, appDir, settingsRouting);
        return settings is null ? None : new Found(settings, settingsFile, []);
    }

    /// <summary>"the routing in netlify.toml and public/_redirects", as the deploy log and New app say it.</summary>
    public static string RoutingOf(string file) =>
        file == VercelRouting.SettingsFile || file.EndsWith("vercel.json", StringComparison.Ordinal) ? VercelRouting.RoutingOf(file) : $"the routing in {file}";

    // Netlify's files, when the app has any with rules: null when it has none.
    private static Found? Netlify(string repoRoot, string appDir, string? output)
    {
        if (ProjectAnalyzer.NormalizeDir(appDir) is not { } dir) return null;
        var appRoot = dir.Length == 0 ? repoRoot : Path.Combine(repoRoot, dir.Replace('/', Path.DirectorySeparatorChar));
        var tomlFolder = NetlifyConfig.FileFor(repoRoot, dir);
        var toml = tomlFolder is null ? null : NetlifyConfig.Text(repoRoot, tomlFolder);
        var parsed = toml is null ? null : Toml.Parse(toml);
        var tomlRules = Toml.Get(parsed, "redirects") is List<object?> { Count: > 0 } || Toml.Get(parsed, "headers") is List<object?> { Count: > 0 };
        var publish = (tomlFolder is null ? null : NetlifyConfig.Find(repoRoot, dir)?.Publish) ?? output;
        var (redirects, redirectsFile) = Near(repoRoot, appRoot, dir, publish, "_redirects");
        var (headers, headersFile) = Near(repoRoot, appRoot, dir, publish, "_headers");
        if (!tomlRules && redirects is null && headers is null) return null;

        var result = NetlifyRouting.FromToml(tomlRules ? parsed : null, redirects, headers);
        var files = new List<string>();
        if (tomlRules) files.Add(RepoFiles.Join(tomlFolder == repoRoot ? "" : dir, NetlifyConfig.FileName));
        if (redirectsFile is not null) files.Add(redirectsFile);
        if (headersFile is not null) files.Add(headersFile);
        var label = files.Count == 1 ? files[0] : string.Join(", ", files.Take(files.Count - 1)) + " and " + files[^1];
        return new Found(result.Json, label, result.Notes.Select(n => n.Text).ToList());
    }

    /// <summary>The _redirects and _headers the deploys of the app in <paramref name="appDir"/> read (null for one it hasn't): Move in's review checks their rules.</summary>
    internal static (string? Redirects, string? Headers) RedirectsAndHeaders(string repoRoot, string appDir, string? output = null)
    {
        if (ProjectAnalyzer.NormalizeDir(appDir) is not { } dir) return (null, null);
        var appRoot = dir.Length == 0 ? repoRoot : Path.Combine(repoRoot, dir.Replace('/', Path.DirectorySeparatorChar));
        var publish = NetlifyConfig.Find(repoRoot, dir)?.Publish ?? output;
        return (Near(repoRoot, appRoot, dir, publish, "_redirects").Text, Near(repoRoot, appRoot, dir, publish, "_headers").Text);
    }

    // A file of Netlify's (_redirects, _headers): in the published folder when the repo has it, the app's folder, then the
    // folders a site's build copies into the published one (public/, static/). Its text and its path from the repo's root;
    // never one that's a link, or reached through one out of the clone (RepoFiles.ReadInside).
    private static (string? Text, string? File) Near(string repoRoot, string appRoot, string dir, string? publish, string name)
    {
        var folders = new List<string>();
        if (publish is not null && ProjectAnalyzer.NormalizeDir(publish) is { } p) folders.Add(p);
        folders.AddRange(["", "public", "static"]);
        foreach (var folder in folders.Distinct(StringComparer.Ordinal))
        {
            var path = Path.Combine(appRoot, folder.Replace('/', Path.DirectorySeparatorChar), name);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                // A link (or a file reached through one out of the clone) is passed over, as if it weren't there.
                if (info.LinkTarget is not null || Compose.ComposeTransform.LinksOut(repoRoot, path)) continue;
                if (info.Length > MaxBytes) return (null, null);
                if (RepoFiles.ReadInside(repoRoot, path, MaxBytes) is { } text) return (text, RepoFiles.Join(RepoFiles.Join(dir, folder), name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return (null, null);
    }
}
