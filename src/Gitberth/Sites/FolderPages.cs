using System.Globalization;
using System.Text;
using Gitberth.Components.Apps;
using static System.Net.WebUtility;
using static MudBlazor.Icons.Material;

namespace Gitberth.Sites;

/// <summary>A row of a folder's page: a file, or a folder with every file under it.</summary>
/// <param name="Size">A file's bytes; a folder's, of every file under it.</param>
/// <param name="Files">How many files a folder has under it (1 for a file).</param>
public sealed record FolderRow(string Name, bool Folder, long Size, int Files);

/// <summary>
/// The pages of a folder that's served as it is and has no index.html: one for each folder in it without an index.html of
/// its own, listing its folders and files with their sizes, each a link (directory browsing). They're plain HTML, made when
/// the files are put up (<see cref="SiteFiles.PackAsync"/>) or built into an app's image (the deploy), so what serves the
/// files needs to know nothing of them. Links are relative, so they work at any address; names are escaped. What a site
/// never serves (<see cref="SiteFiles.Served"/>: names that start with a dot, links) isn't listed.
/// </summary>
public static class FolderPages
{
    /// <summary>The page's name in its folder: what a web server serves for the folder.</summary>
    public const string FileName = "index.html";

    /// <summary>The attribute a page has in a site's tar, so the site's own explorer leaves it out: nobody uploaded it.</summary>
    public const string Mark = "GITBERTH.listing";

    // The folders a page's path shows above its own: a deeper one starts with an ellipsis, so its page stays small.
    private const int MaxCrumbs = 6;

    // As a file manager sorts names: photo 2 before photo 10.
    private static readonly Comparer<string> ByName = Comparer<string>.Create(AppSorting.Natural);

    /// <summary>
    /// Each folder under <paramref name="root"/> with no index.html of its own (its path from the root with a slash at the
    /// end; "" for the root) and its page. The folders are read before the first page is given, so the pages can be written
    /// into them.
    /// </summary>
    public static IEnumerable<(string Folder, string Page)> Of(string root)
    {
        var folders = new List<(string Path, List<FolderRow> Rows)>();
        Read(new DirectoryInfo(root), "", folders);
        return folders.Where(f => f.Rows.All(r => r.Name != FileName)).Select(f => (f.Path, Page(f.Path, f.Rows)));
    }

    /// <summary>The pages of <see cref="Of"/>, written into the folder itself (an app's source, before its image is built). Returns how many.</summary>
    public static int WriteInto(string root)
    {
        var written = 0;
        foreach (var (folder, page) in Of(root))
        {
            var file = new FileInfo(Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar), FileName));
            // A link called index.html is the folder's page in an image: it's kept, and never written through.
            if (file.Exists || file.LinkTarget is not null) continue;
            File.WriteAllText(file.FullName, page);
            written++;
        }
        return written;
    }

    // The folder's rows and those of every folder in it. Returns how many files are under it, and their size.
    private static (int Files, long Size) Read(DirectoryInfo dir, string path, List<(string Path, List<FolderRow> Rows)> into)
    {
        var rows = new List<FolderRow>();
        into.Add((path, rows));
        foreach (var entry in dir.EnumerateFileSystemInfos().Where(SiteFiles.Served))
        {
            if (entry is FileInfo file)
            {
                rows.Add(new FolderRow(file.Name, Folder: false, file.Length, 1));
                continue;
            }
            var (files, size) = Read((DirectoryInfo)entry, path + entry.Name + "/", into);
            rows.Add(new FolderRow(entry.Name, Folder: true, size, files));
        }
        return (rows.Sum(r => r.Files), rows.Sum(r => r.Size));
    }

    /// <summary>
    /// A folder's page: where it is (each folder above a link), what it holds, then its folders and its files, each by name.
    /// The first part of the path is the address the page is at, once its one line of script has run ("Files" until then).
    /// </summary>
    /// <param name="path">The folder's path from the root, with a slash at the end (photos/2026/); "" for the root.</param>
    public static string Page(string path, IReadOnlyList<FolderRow> rows)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var sorted = rows.OrderByDescending(r => r.Folder).ThenBy(r => r.Name, ByName).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();
        var used = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string Icon(string id, string shapes)
        {
            used[id] = shapes;
            return $"<svg aria-hidden=\"true\"><use href=\"#{id}\"/></svg>";
        }

        var list = new StringBuilder();
        if (parts.Length > 0)
            list.Append("<li><a href=\"../\" aria-label=\"Up one folder\">").Append(Icon("up", Outlined.ArrowUpward)).Append("<span>..</span></a></li>\n");
        foreach (var r in sorted)
        {
            var (id, shapes) = r.Folder ? ("folder", Outlined.Folder) : IconOf(r.Name);
            list.Append(r.Folder ? "<li class=\"folder\"><a href=\"" : "<li><a href=\"").Append(Uri.EscapeDataString(r.Name)).Append(r.Folder ? "/\">" : "\">")
                .Append(Icon(id, shapes)).Append("<span>").Append(HtmlEncode(r.Name)).Append("</span><small>")
                .Append(!r.Folder ? Size(r.Size) : r.Files == 0 ? "Empty" : Count(r.Files, "file")).Append("</small></a></li>\n");
        }

        var h = new StringBuilder();
        h.Append("<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">\n")
            .Append("<meta name=\"color-scheme\" content=\"light dark\">\n<title>").Append(parts.Length == 0 ? "Files" : HtmlEncode(parts[^1])).Append("</title>\n")
            .Append("<style>").Append(Css).Append("</style>\n</head>\n<body>\n<svg class=\"icons\" aria-hidden=\"true\">");
        foreach (var (id, shapes) in used) h.Append("<symbol id=\"").Append(id).Append("\" viewBox=\"0 0 24 24\">").Append(shapes).Append("</symbol>");
        h.Append("</svg>\n<main>\n<h1>");
        // The root, then the folders above, each a link up to it.
        void Crumb(int up, string html) => h.Append(up == 0 ? html : $"<a href=\"{string.Concat(Enumerable.Repeat("../", up))}\">{html}</a><i>/</i>");
        Crumb(parts.Length, "<b id=\"home\">Files</b>");
        var from = Math.Max(0, parts.Length - MaxCrumbs);
        if (from > 0) h.Append("<i>…</i><i>/</i>");
        for (var n = from; n < parts.Length; n++) Crumb(parts.Length - 1 - n, HtmlEncode(parts[n]));
        h.Append("</h1>\n<p>").Append(Summary(rows)).Append("</p>\n");
        if (list.Length > 0) h.Append("<ul>\n").Append(list).Append("</ul>\n");
        h.Append("</main>\n<script>document.getElementById(\"home\").textContent=location.host")
            .Append(parts.Length == 0 ? ";document.title=location.host" : "").Append("</script>\n</body>\n</html>\n");
        return h.ToString();
    }

    // "2 folders, 14 files, 48.3 MB": what's right here, and the size of everything under it.
    private static string Summary(IReadOnlyList<FolderRow> rows)
    {
        if (rows.Count == 0) return "This folder is empty.";
        var said = new List<string>();
        if (rows.Count(r => r.Folder) is var folders and > 0) said.Add(Count(folders, "folder"));
        if (rows.Count(r => !r.Folder) is var files and > 0) said.Add(Count(files, "file"));
        said.Add(Size(rows.Sum(r => r.Size)));
        return string.Join(", ", said);
    }

    private static string Count(int n, string what) => $"{n.ToString("N0", CultureInfo.InvariantCulture)} {what}{(n == 1 ? "" : "s")}";

    /// <summary>A size as a file manager says it: 0 KB for nothing, 1 KB for less than one, 3.2 MB.</summary>
    internal static string Size(long bytes)
    {
        const double K = 1024;
        return bytes < K ? (bytes == 0 ? "0 KB" : "1 KB")
            : bytes < K * K ? Whole(bytes / K) + " KB"
            : bytes < K * K * K ? Part(bytes / (K * K)) + " MB"
            : Part(bytes / (K * K * K)) + " GB";

        static string Whole(double n) => Math.Ceiling(n).ToString("N0", CultureInfo.InvariantCulture);
        static string Part(double n) => n.ToString("#,0.#", CultureInfo.InvariantCulture);
    }

    // A file's icon, by the end of its name.
    private static (string Id, string Shapes) IconOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".avif" or ".svg" or ".bmp" or ".ico" or ".tif" or ".tiff" or ".heic" => ("image", Outlined.Image),
        ".mp4" or ".mov" or ".webm" or ".mkv" or ".avi" or ".m4v" or ".wmv" => ("video", Outlined.Movie),
        ".mp3" or ".wav" or ".flac" or ".m4a" or ".ogg" or ".aac" or ".wma" => ("audio", Outlined.MusicNote),
        ".zip" or ".tar" or ".gz" or ".tgz" or ".7z" or ".rar" or ".bz2" or ".xz" or ".iso" => ("archive", Outlined.FolderZip),
        ".pdf" => ("pdf", Outlined.PictureAsPdf),
        ".txt" or ".md" or ".log" or ".csv" or ".json" or ".xml" or ".yml" or ".yaml" or ".html" or ".htm" or ".rtf" or ".doc" or ".docx" or ".odt" => ("text", Outlined.Description),
        _ => ("file", Outlined.InsertDriveFile),
    };

    private const string Css =
        ":root{--bg:#f6f7f9;--card:#fff;--text:#1b2029;--muted:#667080;--line:#e4e7ec;--hover:#f1f5fd;--accent:#2f6fe4}"
        + "@media(prefers-color-scheme:dark){:root{--bg:#0b0f15;--card:#11161e;--text:#e6edf3;--muted:#8b98a5;--line:#232b36;--hover:#18202b;--accent:#6ea4ff}}"
        + "*{box-sizing:border-box}"
        + "body{margin:0;background:var(--bg);color:var(--text);font:15px/1.5 system-ui,-apple-system,\"Segoe UI\",Roboto,sans-serif}"
        + "main{max-width:880px;margin:0 auto;padding:44px 24px 72px}"
        + "h1{margin:0;font-size:21px;line-height:1.35;font-weight:600;letter-spacing:-.01em;overflow-wrap:anywhere}"
        + "h1 b{font-weight:inherit}h1 a{color:var(--muted);text-decoration:none}h1 a:hover{color:var(--accent)}"
        + "h1 i{margin:0 8px;color:var(--muted);font-style:normal;font-weight:400;opacity:.6}h1 i+i{margin-left:0}"
        + "p{margin:4px 0 22px;color:var(--muted);font-size:13.5px}"
        + "ul{margin:0;padding:0;list-style:none;border:1px solid var(--line);border-radius:12px;background:var(--card);overflow:hidden}"
        + "li+li{border-top:1px solid var(--line)}"
        + "li a{display:grid;grid-template-columns:20px minmax(0,1fr) auto;gap:14px;align-items:center;min-height:46px;padding:9px 18px;color:inherit;text-decoration:none}"
        + "li a:hover{background:var(--hover)}a:focus-visible{outline:2px solid var(--accent);outline-offset:-2px;border-radius:6px}"
        + "li svg{width:20px;height:20px;fill:var(--muted)}.folder svg{fill:var(--accent)}li span{overflow-wrap:anywhere}"
        + "small{color:var(--muted);font-size:13px;font-variant-numeric:tabular-nums;white-space:nowrap}"
        + ".icons{position:absolute;width:0;height:0}"
        + "@media(max-width:560px){main{padding:24px 12px 48px}h1,p{padding:0 4px}li a{padding:9px 14px;gap:12px}}";
}
