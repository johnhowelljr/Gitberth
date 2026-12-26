using System.Formats.Tar;
using System.Text;
using Gitberth.Detection;
using Gitberth.Sites;

namespace Gitberth.Tests;

/// <summary>
/// A folder of files served as it is (directory browsing): the page each folder without an index.html gets, how those pages
/// go into a site's tar and an app's source, and which uploads are folders of files and which are projects.
/// </summary>
public sealed class FolderPagesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-files-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string Folder(params (string Path, string Text)[] files)
    {
        var dir = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return dir;
    }

    // The page's list, a row a string: its link, its name and what it says beside it.
    private static List<string> Rows(string page)
    {
        var html = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(page);
        return html.QuerySelectorAll("li a").Select(a => $"{a.GetAttribute("href")} {a.QuerySelector("span")!.TextContent} {a.QuerySelector("small")?.TextContent}".TrimEnd()).ToList();
    }

    private static string Said(string page) => new AngleSharp.Html.Parser.HtmlParser().ParseDocument(page).QuerySelector("main > p")!.TextContent;

    // ---- the pages ----

    [Fact]
    public void A_folders_page_lists_its_folders_then_its_files_by_name_each_a_link_with_its_size()
    {
        var pages = FolderPages.Of(Folder(("b.txt", "12345"), ("A.txt", ""), ("zoo/one.png", new string('x', 2048)), ("zoo/deep/10.png", "x"), ("zoo/deep/2.png", "x"), ("Docs/read.md", "x")))
            .ToDictionary(p => p.Folder, p => p.Page);

        Assert.Equal(["", "Docs/", "zoo/", "zoo/deep/"], pages.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["Docs/ Docs 1 file", "zoo/ zoo 3 files", "A.txt A.txt 0 KB", "b.txt b.txt 1 KB"], Rows(pages[""]));
        Assert.Equal("2 folders, 2 files, 3 KB", Said(pages[""]));
        // A folder in it: a way up first.
        Assert.Equal(["../ ..", "deep/ deep 2 files", "one.png one.png 2 KB"], Rows(pages["zoo/"]));
        Assert.Equal(["../ ..", "2.png 2.png 1 KB", "10.png 10.png 1 KB"], Rows(pages["zoo/deep/"]));
        Assert.Equal("1 folder, 1 file, 3 KB", Said(pages["zoo/"]));
        Assert.Contains("<title>Files</title>", pages[""]);
        Assert.Contains("document.title=location.host", pages[""]);
        Assert.Contains("<title>zoo</title>", pages["zoo/"]);
        Assert.DoesNotContain("document.title", pages["zoo/"]);
    }

    [Fact]
    public void Names_are_escaped_in_the_links_and_on_the_page()
    {
        var page = FolderPages.Page("a&b/<i>/", [new("50% off? #1.txt", false, 1, 1), new("<script>alert(1)</script>", true, 0, 0), new("\"q\" 'n'.txt", false, 1, 1), new("été 写真.jpg", false, 1, 1),
            new("javascript:x", false, 1, 1)]);

        Assert.DoesNotContain("<script>alert", page);
        Assert.DoesNotContain("<i>/</h1>", page);
        Assert.Equal(["../ ..", "%3Cscript%3Ealert%281%29%3C%2Fscript%3E/ <script>alert(1)</script> Empty", "%22q%22%20%27n%27.txt \"q\" 'n'.txt 1 KB", "50%25%20off%3F%20%231.txt 50% off? #1.txt 1 KB",
            "javascript%3Ax javascript:x 1 KB", "%C3%A9t%C3%A9%20%E5%86%99%E7%9C%9F.jpg été 写真.jpg 1 KB"], Rows(page));
        var html = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(page);
        Assert.Equal("Files/a&b/<i>", html.QuerySelector("h1")!.TextContent);
        Assert.Equal("<i>", html.Title);
    }

    [Fact]
    public void A_pages_path_links_to_each_folder_above_and_a_deep_one_leaves_out_the_first()
    {
        static string[] Links(string page) => new AngleSharp.Html.Parser.HtmlParser().ParseDocument(page).QuerySelectorAll("h1 a").Select(a => $"{a.GetAttribute("href")} {a.TextContent}").ToArray();

        Assert.Empty(Links(FolderPages.Page("", [])));
        Assert.Equal(["../../../ Files", "../../ a", "../ b"], Links(FolderPages.Page("a/b/c/", [])));
        var deep = FolderPages.Page("1/2/3/4/5/6/7/8/", []);
        Assert.Equal(["../../../../../../../../ Files", "../../../../../ 3", "../../../../ 4", "../../../ 5", "../../ 6", "../ 7"], Links(deep));
        Assert.Contains("</a><i>/</i><i>…</i><i>/</i><a", deep);
        Assert.Equal("This folder is empty.", Said(deep));
    }

    [Theory]
    [InlineData(0, "0 KB")]
    [InlineData(1, "1 KB")]
    [InlineData(1024, "1 KB")]
    [InlineData(1025, "2 KB")]
    [InlineData(1024 * 1000, "1,000 KB")]
    [InlineData(1024 * 1024, "1 MB")]
    [InlineData(3_355_443, "3.2 MB")]
    [InlineData(5L * 1024 * 1024 * 1024 / 2, "2.5 GB")]
    [InlineData(2048L * 1024 * 1024 * 1024, "2,048 GB")]
    public void Sizes_are_said_as_a_file_manager_says_them(long bytes, string said) => Assert.Equal(said, FolderPages.Size(bytes));

    [Fact]
    public void Each_kind_of_file_has_its_icon_once_on_the_page()
    {
        var page = FolderPages.Page("", new[] { "a.JPG", "b.png", "c.mp4", "d.mp3", "e.tar.gz", "f.pdf", "g.csv", "h.bin", "LICENSE" }.Select(n => new FolderRow(n, false, 1, 1)).ToList());
        var html = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(page);
        Assert.Equal(["#image", "#image", "#video", "#audio", "#archive", "#pdf", "#text", "#file", "#file"], html.QuerySelectorAll("li use").Select(u => u.GetAttribute("href")));
        Assert.Equal(["archive", "audio", "file", "image", "pdf", "text", "video"], html.QuerySelectorAll("symbol").Select(s => s.Id));
        Assert.All(html.QuerySelectorAll("symbol"), s => Assert.NotEmpty(s.QuerySelectorAll("path, circle, rect, polygon")));
    }

    // ---- into a site's tar, and an app's source ----

    [Fact]
    public async Task A_sites_tar_has_the_pages_marked_as_gitberths_and_leaves_them_out_of_what_it_holds()
    {
        (string, string)[] files = [("photos/a.jpg", "jpg"), ("own/index.html", "mine"), ("own/x.txt", "x"), (".env", "KEY=1"), (".git/config", "x"), (".well-known/security.txt", "Contact"), ("empty.txt", "")];
        var dir = Folder(files);
        var tar = Path.Combine(_dir, "listed.tar");

        var packed = await SiteFiles.PackAsync(dir, tar, CancellationToken.None, list: true);

        Assert.Equal((5, 3L + 4 + 1 + 7), (packed.Files, packed.Bytes));
        var entries = new List<(string Name, bool Marked, UnixFileMode Mode, string Text)>();
        await using (var file = File.OpenRead(tar))
        await using (var reader = new TarReader(file))
            while (await reader.GetNextEntryAsync() is { } e)
                entries.Add((e.Name, ((PaxTarEntry)e).ExtendedAttributes.ContainsKey(FolderPages.Mark), e.Mode, e.DataStream is { } data ? await new StreamReader(data).ReadToEndAsync() : ""));
        // Only the folders without a page of their own get one, after the files; dot names aren't in it, nor listed.
        Assert.Equal([".well-known/index.html", "index.html", "photos/index.html"], entries.Where(e => e.Marked).Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.All(entries.Where(e => e.Marked), e => Assert.Equal((UnixFileMode)0x1A4, e.Mode));
        Assert.Equal([".well-known/ .well-known 1 file", "own/ own 2 files", "photos/ photos 1 file", "empty.txt empty.txt 0 KB"], Rows(entries.Single(e => e.Name == "index.html").Text));
        Assert.Equal("mine", entries.Single(e => e.Name == "own/index.html").Text);

        // The same files make the same tar, so a site that has them already is left alone.
        Assert.Equal(packed.Sha, (await SiteFiles.PackAsync(Folder(files), Path.Combine(_dir, "again.tar"), CancellationToken.None, list: true)).Sha);
        Assert.NotEqual(packed.Sha, (await SiteFiles.PackAsync(dir, Path.Combine(_dir, "plain.tar"), CancellationToken.None)).Sha);
    }

    [Fact]
    public void Written_into_an_apps_source_the_pages_never_take_the_place_of_a_file_or_a_link()
    {
        var dir = Folder(("a.txt", "x"), ("own/index.html", "mine"), ("sub/b.txt", "x"));
        Assert.Equal(2, FolderPages.WriteInto(dir));
        Assert.Equal(["own/ own 1 file", "sub/ sub 1 file", "a.txt a.txt 1 KB"], Rows(File.ReadAllText(Path.Combine(dir, "index.html"))));
        Assert.Equal(["../ ..", "b.txt b.txt 1 KB"], Rows(File.ReadAllText(Path.Combine(dir, "sub", "index.html"))));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(dir, "own", "index.html")));
        // Written once: they're files of the folder now.
        Assert.Equal(0, FolderPages.WriteInto(dir));

        if (OperatingSystem.IsWindows()) return;
        var linked = Folder(("home.html", "home"), ("a.txt", "x"));
        File.CreateSymbolicLink(Path.Combine(linked, "index.html"), "home.html");
        Assert.Equal(0, FolderPages.WriteInto(linked));
        Assert.Equal("home", File.ReadAllText(Path.Combine(linked, "home.html")));
    }

    // ---- which uploads are folders of files ----

    private static DetectionResult? Look(string root, string dir = "") => FileFolder.For(new ProjectAnalyzer().Analyze(root, new AnalyzeOptions(AppDir: dir)), root, dir);

    [Fact]
    public void A_folder_with_nothing_to_build_is_served_by_nginx_as_it_is()
    {
        var root = Folder(("report.pdf", "%PDF"), ("photos/a.jpg", "jpg"), ("web/package.json", """{"scripts":{"start":"node s.js"},"dependencies":{"express":"^4"}}"""));
        var found = Look(root)!;
        Assert.Equal((ProjectKind.Static, "Folder of files", 80, "", true, true), (found.Kind, found.Title, found.ContainerPort, found.BuildContext, found.ListsFiles, found.CanBuild));
        Assert.Equal(DockerfileTemplates.FilesIgnore, found.DockerIgnore);
        Assert.Contains("COPY ./ /usr/share/nginx/html/", found.Dockerfile);
        // One of its folders is one too; a folder with an app in it isn't, nor one that isn't there.
        Assert.Equal("photos", Look(root, "photos")!.BuildContext);
        Assert.Null(Look(root, "web"));
        Assert.Null(Look(root, "gone"));
    }

    [Theory]
    [InlineData("index.html")]
    [InlineData("dist/index.html")]
    [InlineData("package.json")]
    [InlineData("Dockerfile")]
    [InlineData("requirements.txt")]
    [InlineData("docker-compose.yml")]
    [InlineData("start.sh")]
    [InlineData("CMakeLists.txt")]
    [InlineData("railpack.json")]
    [InlineData("Procfile")]
    [InlineData("vercel.json")]
    [InlineData("netlify.toml")]
    [InlineData("api/hello.js")]
    public void A_site_or_a_project_isnt_a_folder_of_files(string file) => Assert.Null(Look(Folder((file, file.EndsWith("json", StringComparison.Ordinal) ? "{}" : "x\n"), ("notes.txt", "x"))));

    [Fact]
    public void A_folder_with_only_what_a_site_never_serves_isnt_one()
    {
        Assert.Null(Look(Folder((".env", "KEY=1"), (".config/x.json", "{}"))));
        Assert.NotNull(Look(Folder((".env", "KEY=1"), ("a/b/c.txt", "x"))));
        Directory.CreateDirectory(Path.Combine(_dir, "bare", "sub"));
        Assert.Null(Look(Path.Combine(_dir, "bare")));
    }
}
