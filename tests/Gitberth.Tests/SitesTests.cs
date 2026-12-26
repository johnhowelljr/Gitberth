using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Domains;
using Gitberth.Services;
using Gitberth.Sites;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// Sites: names under one domain, each a version of an uploaded folder's files (or an app) served by Gitberth's edge
/// through one catch-all route. The edge's own copy of the files is a stand-in here (<see cref="FakeEdge"/>); the scripts
/// that write it run for real in the e2e group.
/// </summary>
public sealed class SitesTests
{
    // ---- Names ----

    [Theory]
    [InlineData("my-site", null)]
    [InlineData("a", null)]
    [InlineData("site-2", null)]
    [InlineData("", "Enter a name, like my-site.")]
    [InlineData("-site", "\"-site\" can't be a site's name: use lowercase letters, digits and hyphens, with a letter or digit at each end, like my-site.")]
    [InlineData("site-", "\"site-\" can't be a site's name: use lowercase letters, digits and hyphens, with a letter or digit at each end, like my-site.")]
    [InlineData("My-Site", "\"My-Site\" can't be a site's name: use lowercase letters, digits and hyphens, with a letter or digit at each end, like my-site.")]
    [InlineData("a.b", "\"a.b\" can't be a site's name: use lowercase letters, digits and hyphens, with a letter or digit at each end, like my-site.")]
    [InlineData("www", "www is kept for the domain itself, so a site can't have it.")]
    public void A_name_is_one_label_of_a_host_name(string name, string? problem) => Assert.Equal(problem, SiteNames.Problem(name));

    [Fact]
    public void A_name_is_at_most_63_characters() =>
        Assert.Equal("A site's name is 63 characters at most.", SiteNames.Problem(new string('a', 64)));

    [Theory]
    [InlineData("my-site.zip", "my-site")]
    [InlineData("My Site.tar.gz", "my-site")]
    [InlineData("docs_v2.tgz", "docs-v2")]
    [InlineData("Café Menu", "cafe-menu")]
    [InlineData("--weird__name!!", "weird-name")]
    [InlineData("www.zip", "site")]
    [InlineData("!!!", "site")]
    [InlineData(null, "site")]
    public void A_name_is_suggested_from_what_was_uploaded(string? uploaded, string name) => Assert.Equal(name, SiteNames.Suggest(uploaded));

    [Fact]
    public void A_suggestion_leaves_room_for_a_tag_and_a_tag_is_four_letters_or_digits()
    {
        var suggested = SiteNames.Suggest(new string('x', 100));
        Assert.Equal(58, suggested.Length);
        var tagged = SiteNames.Tagged(suggested);
        Assert.Equal(63, tagged.Length);
        Assert.Null(SiteNames.Problem(tagged));
        Assert.Matches("^x{58}-[a-z0-9]{4}$", tagged);
        Assert.NotEqual(SiteNames.Tagged("site"), SiteNames.Tagged("site") + "x");
    }

    [Fact]
    public void A_random_name_is_four_hex_digits_and_the_last_free_one_is_found_too()
    {
        var name = SiteNames.RandomName(new HashSet<string>());
        Assert.Matches("^[0-9a-f]{4}$", name);
        Assert.Null(SiteNames.Problem(name));
        // With one digit there are 16 names: with 15 taken, the last is found; with all of them, there's none.
        var taken = Enumerable.Range(0, 16).Select(n => n.ToString("x")).Where(n => n != "b").ToHashSet();
        Assert.Equal("b", SiteNames.RandomName(taken, digits: 1));
        taken.Add("b");
        Assert.Null(SiteNames.RandomName(taken, digits: 1));
    }

    [Theory]
    [InlineData(" My-Site ", null, "my-site")]
    [InlineData("https://my-site.example.net/", "example.net", "my-site")]
    [InlineData("my-site.example.net", "example.net", "my-site")]
    [InlineData("my-site.example.net", "other.net", "my-site.example.net")]
    public void A_typed_name_is_lowercased_and_its_domain_taken_off(string typed, string? domain, string name) =>
        Assert.Equal(name, SiteNames.Normalize(typed, domain));

    [Fact]
    public void A_sites_address_is_https_under_the_domain() => Assert.Equal("https://my-site.example.net", SiteNames.Address("my-site", "example.net"));

    // ---- What an upload is ----

    private static string Folder(params (string Path, string Text)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-site-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        return dir;
    }

    [Fact]
    public void A_folder_with_an_index_html_is_served_from_its_top()
    {
        var dir = Folder(("index.html", "<h1>hi</h1>"), ("css/site.css", "body{}"));
        var found = SiteFiles.Find(dir, new ProjectAnalyzer());
        Assert.Equal(dir, found.Root);
        Assert.False(found.Project);
        Assert.Null(found.Problem);
    }

    [Fact]
    public void A_folder_whose_pages_are_in_dist_is_served_from_there()
    {
        var dir = Folder(("dist/index.html", "<h1>built</h1>"), ("README.md", "notes"));
        Assert.Equal(Path.Combine(dir, "dist"), SiteFiles.Find(dir, new ProjectAnalyzer()).Root);
    }

    [Fact]
    public void A_project_is_an_app_not_files()
    {
        var dir = Folder(("package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"^4"}}"""), ("server.js", "require('express')"),
            ("public/index.html", "<h1>hi</h1>"));
        var found = SiteFiles.Find(dir, new ProjectAnalyzer());
        Assert.True(found.Project);
        Assert.Null(found.Root);
        Assert.False(string.IsNullOrEmpty(found.Kind));
    }

    [Fact]
    public void A_folder_with_no_page_is_served_with_a_list_of_its_files()
    {
        var dir = Folder(("notes.txt", "hello"), ("photos/2026/beach.jpg", "jpg"));
        Assert.Equal(new SiteContent(dir, false, null, Listed: true), SiteFiles.Find(dir, new ProjectAnalyzer()));
        // Projects further down are files of it, as everything else is.
        var mixed = Folder(("README.md", "my things"), ("old/shop/package.json", """{"scripts":{"start":"node s.js"},"dependencies":{"express":"^4"}}"""));
        Assert.Equal(new SiteContent(mixed, false, null, Listed: true), SiteFiles.Find(mixed, new ProjectAnalyzer()));
        // The folder its netlify.toml publishes has the page, so that's the site.
        var netlify = Folder(("netlify.toml", "[build]\n  publish = \"web/out\"\n"), ("web/out/index.html", "<h1>hi</h1>"), ("README.md", "notes"));
        Assert.Equal(new SiteContent(Path.Combine(netlify, "web/out"), false, null), SiteFiles.Find(netlify, new ProjectAnalyzer()));
    }

    [Theory]
    [InlineData("compose.yaml", "services:\n  web:\n    image: nginx:1.27\n", "compose.yaml")]
    [InlineData("mix.exs", "defmodule Shop.MixProject do\nend\n", "mix.exs")]
    [InlineData("start.sh", "#!/bin/sh\nexec ./server\n", "start.sh")]
    [InlineData("railpack.json", "{}", "railpack.json")]
    [InlineData("fly.toml", "app = 'shop'\n", "fly.toml")]
    [InlineData("api/hello.js", "export default (req, res) => res.json({})\n", "api/ functions")]
    [InlineData("package.json", "{ not json", "Node.js (unreadable package.json)")]
    public void A_project_gitberths_analyzer_cant_build_is_an_apps_too_and_its_code_is_never_listed(string file, string text, string kind)
    {
        var found = SiteFiles.Find(Folder((file, text), ("lib/secrets.txt", "x")), new ProjectAnalyzer());
        Assert.Equal(new SiteContent(null, true, null, kind), found);
    }

    [Fact]
    public async Task Packing_serves_files_and_folders_owned_by_root_leaves_out_dot_names_but_well_known_and_the_same_files_make_the_same_tar()
    {
        var dir = Folder(("index.html", "<h1>hi</h1>"), ("about.html", "about"), ("css/site.css", "body{}"), (".env", "SECRET=1"), (".git/config", "x"),
            (".well-known/security.txt", "Contact: a@example.com"));
        var tar = Path.Combine(dir, "..", Path.GetFileName(dir) + ".tar");
        var packed = await SiteFiles.PackAsync(dir, tar, CancellationToken.None);
        Assert.Equal(4, packed.Files);
        Assert.Equal("<h1>hi</h1>".Length + "about".Length + "body{}".Length + "Contact: a@example.com".Length, packed.Bytes);

        var entries = new List<(string Name, TarEntryType Type, UnixFileMode Mode, int Uid)>();
        await using (var file = File.OpenRead(tar))
        await using (var reader = new TarReader(file))
            while (await reader.GetNextEntryAsync() is { } entry) entries.Add((entry.Name, entry.EntryType, entry.Mode, entry.Uid));
        Assert.Equal([".well-known/", ".well-known/security.txt", "about.html", "css/", "css/site.css", "index.html"], entries.Select(e => e.Name).ToList());
        Assert.All(entries.Where(e => e.Type == TarEntryType.Directory), e => Assert.Equal((UnixFileMode)0x1ED, e.Mode));
        Assert.All(entries.Where(e => e.Type == TarEntryType.RegularFile), e => Assert.Equal((UnixFileMode)0x1A4, e.Mode));
        Assert.All(entries, e => Assert.Equal(0, e.Uid));

        File.SetLastWriteTimeUtc(Path.Combine(dir, "index.html"), DateTime.UtcNow.AddDays(-3));
        var again = await SiteFiles.PackAsync(dir, tar + "2", CancellationToken.None);
        Assert.Equal(packed.Sha, again.Sha);
        File.WriteAllText(Path.Combine(dir, "index.html"), "<h1>changed</h1>");
        Assert.NotEqual(packed.Sha, (await SiteFiles.PackAsync(dir, tar + "3", CancellationToken.None)).Sha);
    }

    [Fact]
    public async Task Links_in_a_site_are_left_out()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Folder(("index.html", "hi"));
        File.CreateSymbolicLink(Path.Combine(dir, "passwd"), "/etc/passwd");
        Directory.CreateSymbolicLink(Path.Combine(dir, "etc"), "/etc");
        var packed = await SiteFiles.PackAsync(dir, dir + ".tar", CancellationToken.None);
        Assert.Equal(1, packed.Files);
    }

    // ---- The edge's configuration ----

    [Fact]
    public void The_sites_server_answers_every_name_under_the_domain_from_its_own_folder()
    {
        var server = NginxRouting.SitesServer("Example.net");
        Assert.Contains("server_name \"~^(?<gb_site>[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)\\.example\\.net$\";", server);
        Assert.Contains("root /srv/sites/$gb_site/current;", server);
        Assert.Contains("disable_symlinks on from=$document_root;", server);
        Assert.Contains("try_files $uri $uri.html $uri/ =404;", server);
        Assert.Contains("add_header Cache-Control \"public, max-age=0, must-revalidate\" always;", server);
        Assert.Contains("location ~ \"(^|/)\\.(?!well-known(/|$))\"", server);
        Assert.Contains("try_files /404.html @gb_sites_none;", server);
        Assert.Contains("absolute_redirect off;", server);
        Assert.DoesNotContain("$", NginxRouting.NothingHere);
        Assert.DoesNotContain("'", NginxRouting.NothingHere);
    }

    [Fact]
    public void The_edge_has_the_sites_server_only_when_sites_are_on()
    {
        var app = new EdgeSite("todo.example.net", null, "http://gb-todo:3000");
        Assert.DoesNotContain("gb_site", NginxRouting.EdgeConfig([app]));
        var on = NginxRouting.EdgeConfig([app], NginxRouting.DockerDns, ["example.net"]);
        Assert.Contains("(?<gb_site>", on);
        Assert.Contains("server_name todo.example.net;", on);
        Assert.Contains("listen 80 default_server;", on);
        // With sites on and nothing else, the edge still has its default server and the sites'.
        var alone = NginxRouting.EdgeConfig([], NginxRouting.DockerDns, ["example.net"]);
        Assert.Contains("listen 80 default_server;", alone);
        Assert.Contains("(?<gb_site>", alone);
    }

    // ---- The catch-all route ----

    private static JsonArray Ingress(string json) => (JsonArray)JsonNode.Parse(json)!;

    [Fact]
    public void The_catch_all_goes_after_every_other_rule_and_before_the_last_one()
    {
        var current = Ingress("""[{"hostname":"app.example.net","service":"http://localhost:3001"},{"hostname":"*.other.com","service":"http://localhost:9"},{"service":"http_status:404"}]""");
        var plan = TunnelRoutes.PlanSites(current, "*.example.net", "http://127.0.0.1:41234", []);
        Assert.True(plan.Changed);
        Assert.Equal("""[{"hostname":"app.example.net","service":"http://localhost:3001"},{"hostname":"*.other.com","service":"http://localhost:9"},{"hostname":"*.example.net","service":"http://127.0.0.1:41234"},{"service":"http_status:404"}]""",
            plan.Ingress.ToJsonString());
        Assert.Equal("Routed *.example.net to Gitberth's edge, for the sites", Assert.Single(plan.Notes).Text);

        // Already right: nothing changes, nothing is said.
        var again = TunnelRoutes.PlanSites(plan.Ingress, "*.example.net", "http://127.0.0.1:41234", []);
        Assert.False(again.Changed);
        Assert.Empty(again.Notes);
    }

    [Fact]
    public void A_catch_all_of_gitberths_moves_with_the_edge_and_one_of_someone_elses_is_kept_and_said()
    {
        var moved = TunnelRoutes.PlanSites(Ingress("""[{"hostname":"*.example.net","service":"http://localhost:40000"},{"hostname":"a.example.net","service":"http://localhost:3001"},{"service":"http_status:404"}]"""),
            "*.example.net", "http://127.0.0.1:41234", ["http://127.0.0.1:40000"]);
        Assert.Equal("""[{"hostname":"a.example.net","service":"http://localhost:3001"},{"hostname":"*.example.net","service":"http://127.0.0.1:41234"},{"service":"http_status:404"}]""",
            moved.Ingress.ToJsonString());
        Assert.Equal("Pointed *.example.net at Gitberth's edge (http://127.0.0.1:41234) again", Assert.Single(moved.Notes).Text);

        var foreign = TunnelRoutes.PlanSites(Ingress("""[{"hostname":"*.example.net","service":"http://localhost:9000"},{"service":"http_status:404"}]"""),
            "*.example.net", "http://127.0.0.1:41234", []);
        Assert.Equal("""[{"hostname":"*.example.net","service":"http://localhost:9000"},{"hostname":"*.example.net","service":"http://127.0.0.1:41234"},{"service":"http_status:404"}]""",
            foreign.Ingress.ToJsonString());
        Assert.Contains(foreign.Notes, n => n.Problem && n.Text.StartsWith("The tunnel has a rule of its own for *.example.net (to http://localhost:9000)", StringComparison.Ordinal));
        Assert.Equal("http://localhost:9000", TunnelRoutes.ForeignWildcard(foreign.Ingress, "*.example.net", ["http://127.0.0.1:41234"]));
        Assert.Null(TunnelRoutes.ForeignWildcard(moved.Ingress, "*.example.net", ["http://localhost:41234"]));
    }

    [Fact]
    public void Without_the_edge_or_a_domain_the_rules_stay_as_they_are()
    {
        var current = Ingress("""[{"hostname":"a.example.net","service":"http://localhost:3001"},{"service":"http_status:404"}]""");
        Assert.False(TunnelRoutes.PlanSites(current, (string?)null, "http://127.0.0.1:41234", []).Changed);
        Assert.False(TunnelRoutes.PlanSites(current, "*.example.net", null, []).Changed);
    }

    [Fact]
    public void An_earlier_domains_catch_all_goes_but_only_where_it_went_to_the_edge()
    {
        var current = Ingress("""[{"hostname":"*.old.net","service":"http://localhost:41234"},{"hostname":"*.old.net","path":"^/x","service":"http://localhost:9"},{"hostname":"*.keep.net","service":"http://localhost:41234"},{"service":"http_status:404"}]""");
        var plan = TunnelRoutes.DropSites(current, ["*.old.net"], ["http://127.0.0.1:41234"]);
        Assert.Equal("""[{"hostname":"*.old.net","path":"^/x","service":"http://localhost:9"},{"hostname":"*.keep.net","service":"http://localhost:41234"},{"service":"http_status:404"}]""",
            plan.Ingress.ToJsonString());
        Assert.Equal("Removed the tunnel's route for *.old.net: the sites aren't under it any more", Assert.Single(plan.Notes).Text);
    }

    [Fact]
    public void The_edges_listing_reads_each_sites_folder_and_its_link() =>
        Assert.Equal(new Dictionary<string, EdgeFolder> { ["a"] = new(".v-0123456789ab"), ["b"] = new(""), ["c"] = new(".v-0123456789ab", "example.org") },
            SitesEdge.ParseListing("a .v-0123456789ab \nb  \n\nc .v-0123456789ab example.org\n"));

    // ---- The service ----

    /// <summary>The edge's copy of the files, as a dictionary: what each site's folder holds and the version its link names.</summary>
    private sealed class FakeEdge : ISitesEdge
    {
        public bool Ready { get; set; } = true;
        public Dictionary<string, string> Links { get; } = new(StringComparer.Ordinal);
        /// <summary>The domain each site's folder is marked as under.</summary>
        public Dictionary<string, string> Marks { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = [];
        public Dictionary<string, List<string>> Files { get; } = new(StringComparer.Ordinal);

        public Task<bool> ReadyAsync(CancellationToken ct = default) => Task.FromResult(Ready);

        public async Task<string?> PutAsync(string name, string sha, string tarPath, string domain, CancellationToken ct = default)
        {
            Marks[name] = domain;
            Calls.Add($"put {name} {SitesEdge.VersionDir(sha)}");
            var names = new List<string>();
            await using (var file = File.OpenRead(tarPath))
            await using (var reader = new TarReader(file))
                while (await reader.GetNextEntryAsync(cancellationToken: ct) is { } entry) names.Add(entry.Name);
            Files[name] = names;
            Links[name] = SitesEdge.VersionDir(sha);
            return null;
        }

        public Task<string?> RenameAsync(string from, string to, CancellationToken ct = default)
        {
            Calls.Add($"rename {from} {to}");
            if (Links.Remove(from, out var link)) Links[to] = link;
            if (Marks.Remove(from, out var mark)) Marks[to] = mark;
            Visits?.Remove(from);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> RemoveAsync(string name, CancellationToken ct = default)
        {
            Calls.Add($"remove {name}");
            Links.Remove(name);
            Marks.Remove(name);
            Visits?.Remove(name);
            return Task.FromResult<string?>(null);
        }

        public Task<Dictionary<string, EdgeFolder>?> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<Dictionary<string, EdgeFolder>?>(Links.ToDictionary(l => l.Key, l => new EdgeFolder(l.Value, Marks.GetValueOrDefault(l.Key, "")), StringComparer.Ordinal));

        public Task<string?> MarkAsync(IReadOnlyDictionary<string, string> domains, CancellationToken ct = default)
        {
            foreach (var (name, domain) in domains.Where(d => Links.ContainsKey(d.Key)))
            {
                Calls.Add($"mark {name} {domain}");
                Marks[name] = domain;
            }
            return Task.FromResult<string?>(null);
        }

        /// <summary>The last visit the edge noted of each site; null when they can't be read.</summary>
        public Dictionary<string, DateTime>? Visits { get; set; } = new(StringComparer.Ordinal);

        public Task<Dictionary<string, DateTime>?> VisitsAsync(CancellationToken ct = default) =>
            Task.FromResult(Visits is null ? null : new Dictionary<string, DateTime>(Visits, StringComparer.Ordinal));
    }

    private sealed class Rig : IDisposable
    {
        public AppsRig Apps { get; } = new();
        public FakeEdge Edge { get; } = new();
        public UploadStore Store { get; }
        public SiteService Sites { get; }

        public Rig()
        {
            Store = new UploadStore(Apps.Options, NullLogger<UploadStore>.Instance);
            Sites = new SiteService(Apps.Db, Apps.Settings, Apps.Domains, Edge, Store, null!, new ProjectAnalyzer(), Apps.Options, NullLogger<SiteService>.Instance);
        }

        public Task DomainAsync(string domain = "example.net") => Apps.Settings.SetAsync(SettingKeys.SitesDomain, domain);

        public async Task<StagedUpload> UploadAsync(string fileName, params (string Path, string Text)[] files)
        {
            var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (path, text) in files)
                {
                    await using var entry = archive.CreateEntry(path).Open();
                    await entry.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
                }
            zip.Position = 0;
            return await Store.ReceiveArchiveAsync(fileName, zip, CancellationToken.None);
        }

        public void Dispose() => Apps.Dispose();
    }

    [Fact]
    public async Task Without_a_domain_an_upload_is_refused_and_one_can_only_be_set_with_domains_on()
    {
        using var rig = new Rig();
        var staged = await rig.UploadAsync("my-site.zip", ("index.html", "hi"));
        Assert.Equal("Sites have no domain yet: choose one in Settings › Sites first.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Sites.PutAsync(staged, null, mayMakeApp: false))).Message);
        Assert.Equal("Sites need Gitberth's domains: turn them on in Settings › Domains (Cloudflare), with a token, first.", (await rig.Sites.AddDomainAsync("example.net")).Error);
        Assert.Equal("\"localhost\" isn't a domain Gitberth can route. Use a name like example.net.", (await rig.Sites.AddDomainAsync("localhost")).Error);
        Assert.Equal("Enter a domain, like example.net.", (await rig.Sites.AddDomainAsync("  ")).Error);
        Assert.Null(await rig.Sites.DomainAsync());
        Assert.Empty(await rig.Sites.DomainsAsync());
    }

    [Fact]
    public async Task A_folder_becomes_a_site_named_after_it_with_its_files_in_the_edge_and_kept_here()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        var put = await rig.Sites.PutAsync(await rig.UploadAsync("my-site.zip", ("index.html", "hi"), ("css/a.css", "x"), (".env", "SECRET=1")), null, mayMakeApp: false);
        Assert.True(put.Created);
        Assert.False(put.Unchanged);
        Assert.Equal("my-site is up at https://my-site.example.net.", put.Message);
        Assert.Equal("https://my-site.example.net", put.Site.Address);
        Assert.Equal(2, put.Site.Current!.Files);
        Assert.Equal(["css/", "css/a.css", "index.html"], rig.Edge.Files["my-site"]);
        Assert.True(File.Exists(Path.Combine(rig.Sites.Root, put.Site.Id.ToString(), put.Site.Current.Sha + ".tar")));
        Assert.Equal($"put my-site {SitesEdge.VersionDir(put.Site.Current.Sha)}", Assert.Single(rig.Edge.Calls));

        // The same files again change nothing; other files are its new version.
        var same = await rig.Sites.PutAsync(await rig.UploadAsync("my-site.zip", ("index.html", "hi"), ("css/a.css", "x")), "my-site", mayMakeApp: false);
        Assert.True(same.Unchanged);
        Assert.Equal("my-site.zip holds what my-site serves already: nothing changed.", same.Message);
        var next = await rig.Sites.PutAsync(await rig.UploadAsync("v2.zip", ("index.html", "hello")), "my-site", mayMakeApp: false);
        Assert.False(next.Created);
        Assert.Equal("my-site serves the new version at https://my-site.example.net.", next.Message);
        Assert.Equal(2, next.Site.Versions);

        // A new site with the same name gets a tag.
        var other = await rig.Sites.PutAsync(await rig.UploadAsync("my-site.zip", ("index.html", "other")), null, mayMakeApp: false);
        Assert.Matches("^my-site-[a-z0-9]{4}$", other.Site.Name);
        Assert.Equal(2, (await rig.Sites.ListAsync(null)).Total);
        Assert.Equal(other.Site.Name, Assert.Single((await rig.Sites.ListAsync("site-")).Sites).Name);
    }

    [Fact]
    public async Task A_folder_without_an_index_html_is_up_with_a_page_for_each_folder_and_only_its_own_files_counted_and_explored()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        var put = await rig.Sites.PutAsync(await rig.UploadAsync("stuff.zip", ("report.pdf", "%PDF"), ("photos/beach.jpg", "jpg"), ("manual/index.html", "<h1>manual</h1>"), (".env", "KEY=1")),
            null, mayMakeApp: false);
        Assert.True(put.Created);
        Assert.Equal("stuff is up at https://stuff.example.net. It has no index.html, so it lists its files.", put.Message);
        // manual/ has its own page, so it's served as it is.
        Assert.Equal(["manual/", "manual/index.html", "photos/", "photos/beach.jpg", "report.pdf", "index.html", "photos/index.html"], rig.Edge.Files["stuff"]);
        Assert.Equal((3, 4L + 3 + "<h1>manual</h1>".Length), (put.Site.Current!.Files, put.Site.Current.Size));

        // Its explorer has what was uploaded, not the pages Gitberth made.
        var tar = Assert.Single(Directory.GetFiles(Path.Combine(rig.Sites.Root, put.Site.Id.ToString()), "*.tar"));
        Assert.Equal(["manual/index.html", "photos/beach.jpg", "report.pdf"], (await SiteBrowser.IndexAsync(tar)).Keys.Order(StringComparer.Ordinal));
        Assert.Null(await SiteBrowser.ReadAsync(tar, "index.html"));
        Assert.Equal("<h1>manual</h1>", (await SiteBrowser.ReadAsync(tar, "manual/index.html"))!.Text);

        // The same files again change nothing; with a page of its own it's a site as any other.
        Assert.True((await rig.Sites.PutAsync(await rig.UploadAsync("stuff.zip", ("report.pdf", "%PDF"), ("photos/beach.jpg", "jpg"), ("manual/index.html", "<h1>manual</h1>")), "stuff", mayMakeApp: false)).Unchanged);
        var page = await rig.Sites.PutAsync(await rig.UploadAsync("stuff.zip", ("index.html", "<h1>mine</h1>"), ("report.pdf", "%PDF")), "stuff", mayMakeApp: false);
        Assert.Equal("stuff serves the new version at https://stuff.example.net.", page.Message);
        Assert.Equal(["index.html", "report.pdf"], rig.Edge.Files["stuff"]);
    }

    [Fact]
    public async Task With_random_names_a_drop_gets_four_hex_digits_a_name_given_is_kept_and_switching_back_keeps_them()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        Assert.False(await rig.Sites.RandomNamesAsync());
        await rig.Sites.SetRandomNamesAsync(true);
        Assert.Equal(SiteService.RandomNames, await rig.Apps.Settings.GetAsync(SettingKeys.SitesNames));
        Assert.True(await rig.Sites.RandomNamesAsync());

        var put = await rig.Sites.PutAsync(await rig.UploadAsync("my-site.zip", ("index.html", "hi")), null, mayMakeApp: false);
        Assert.Matches("^[0-9a-f]{4}$", put.Site.Name);
        Assert.Equal($"{put.Site.Name} is up at https://{put.Site.Name}.example.net.", put.Message);
        Assert.Equal(["index.html"], rig.Edge.Files[put.Site.Name]);
        var named = await rig.Sites.PutAsync(await rig.UploadAsync("x.zip", ("index.html", "hi")), "docs", mayMakeApp: false);
        Assert.Equal("docs", named.Site.Name);

        // Names after the folder again: the sites keep theirs.
        await rig.Sites.SetRandomNamesAsync(false);
        Assert.Null(await rig.Apps.Settings.GetAsync(SettingKeys.SitesNames));
        Assert.Equal("my-site", (await rig.Sites.PutAsync(await rig.UploadAsync("my-site.zip", ("index.html", "again")), null, mayMakeApp: false)).Site.Name);
        Assert.NotNull(await rig.Sites.GetAsync(put.Site.Name));
        Assert.Equal(3, (await rig.Sites.ListAsync(null)).Total);
    }

    [Fact]
    public async Task A_random_name_is_never_an_apps_own_domain_and_none_left_is_said()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        await rig.Sites.SetRandomNamesAsync(true);
        // Every random name a site's but abcd.
        await using (var db = await rig.Apps.Db.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 65535)
                INSERT INTO Sites (Name, CreatedAt, UpdatedAt, PasswordVersion) SELECT printf('%04x', i), '2026-12-15 00:00:00', '2026-12-15 00:00:00', 0 FROM n WHERE i <> 43981
                """);
        Assert.Equal("abcd", await rig.Sites.FreeRandomNameAsync());

        // abcd.example.net is an app's own domain, so there's none left.
        await using (var db = await rig.Apps.Db.CreateDbContextAsync())
        {
            db.Domains.Add(new CustomDomain { AppId = rig.Apps.OrbId, Hostname = "abcd.example.net" });
            await db.SaveChangesAsync();
        }
        Assert.Equal("Every random name of 4 hex digits is taken. Give the site a name, or have new sites named after their folders on the Sites page.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Sites.FreeRandomNameAsync())).Message);
        Assert.Equal("Every random name of 4 hex digits is taken. Give the site a name, or have new sites named after their folders on the Sites page.",
            (await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await rig.Sites.PutAsync(await rig.UploadAsync("my-site.zip", ("index.html", "hi")), null, mayMakeApp: false))).Message);
        // A name given still works.
        Assert.Equal("docs", (await rig.Sites.PutAsync(await rig.UploadAsync("x.zip", ("index.html", "hi")), "docs", mayMakeApp: false)).Site.Name);
    }

    [Fact]
    public async Task An_upload_with_nothing_to_serve_or_a_project_without_admin_is_refused()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        // Only what a site never serves.
        Assert.Equal("There are no files in it to serve.", (await Assert.ThrowsAsync<UploadRefusedException>(async () =>
            await rig.Sites.PutAsync(await rig.UploadAsync("notes.zip", (".env", "KEY=1"), (".config/app.json", "{}")), null, mayMakeApp: false))).Message);
        Assert.Equal("This upload is a project (compose.yaml) that Gitberth builds and runs as an app, which takes Admin access.",
            (await Assert.ThrowsAsync<UploadRefusedException>(async () =>
                await rig.Sites.PutAsync(await rig.UploadAsync("shop.zip", ("compose.yaml", "services:\n  web:\n    image: nginx:1.27\n"), ("notes.txt", "x")), null, mayMakeApp: false))).Message);
        var project = await Assert.ThrowsAsync<UploadRefusedException>(async () =>
            await rig.Sites.PutAsync(await rig.UploadAsync("api.zip", ("package.json", """{"name":"api","scripts":{"start":"node s.js"},"dependencies":{"express":"^4"}}"""), ("s.js", "x")), null, mayMakeApp: false));
        Assert.EndsWith("that Gitberth builds and runs as an app, which takes Admin access.", project.Message);
        Assert.Equal(0, (await rig.Sites.ListAsync(null)).Total);
        Assert.Empty(rig.Edge.Calls);
    }

    [Fact]
    public async Task A_site_rolls_back_renames_and_goes_and_keeps_five_versions()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        for (var i = 1; i <= 7; i++) await rig.Sites.PutAsync(await rig.UploadAsync($"v{i}.zip", ("index.html", $"version {i}")), "docs", mayMakeApp: false);
        var site = (await rig.Sites.GetAsync("docs"))!;
        Assert.Equal(5, site.Versions.Count);
        Assert.Equal("v7.zip", site.Summary.Current!.FileName);
        Assert.Equal(5, Directory.GetFiles(Path.Combine(rig.Sites.Root, site.Summary.Id.ToString()), "*.tar").Length);

        var v4 = site.Versions.Single(v => v.FileName == "v4.zip");
        Assert.Null(await rig.Sites.RollBackAsync("docs", v4.Id));
        Assert.Equal("v4.zip", (await rig.Sites.GetAsync("docs"))!.Summary.Current!.FileName);
        Assert.Equal(SitesEdge.VersionDir(v4.Sha), rig.Edge.Links["docs"]);
        Assert.Equal("That version isn't kept any more.", await rig.Sites.RollBackAsync("docs", 999));

        Assert.Null(await rig.Sites.RenameAsync("docs", "Handbook"));
        Assert.Null(await rig.Sites.GetAsync("docs"));
        Assert.NotNull(await rig.Sites.GetAsync("handbook"));
        Assert.Contains("rename docs handbook", rig.Edge.Calls);

        Assert.Null(await rig.Sites.DeleteAsync("handbook"));
        Assert.Null(await rig.Sites.GetAsync("handbook"));
        Assert.Contains("remove handbook", rig.Edge.Calls);
        Assert.False(Directory.Exists(Path.Combine(rig.Sites.Root, site.Summary.Id.ToString())));
        Assert.Equal("There's no site called handbook.", await rig.Sites.DeleteAsync("handbook"));
    }

    [Fact]
    public async Task A_name_that_is_an_apps_domain_or_another_sites_is_refused()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        await rig.Apps.AddAsync(new CustomDomain { AppId = rig.Apps.OrbId, Hostname = "shop.example.net" });
        Assert.Equal("shop.example.net is an app's own domain, so a site can't have it.", await rig.Sites.NameProblemAsync("shop"));
        await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "a")), "a", mayMakeApp: false);
        Assert.Equal("There's a site called a already.", await rig.Sites.NameProblemAsync("a"));
        await rig.Sites.PutAsync(await rig.UploadAsync("b.zip", ("index.html", "b")), "b", mayMakeApp: false);
        Assert.Equal("There's a site called a already.", await rig.Sites.RenameAsync("b", "a"));
        Assert.Null(await rig.Sites.SetAppNameAsync(rig.Apps.OrbId, "orb"));
        Assert.Equal("orb is an app's site name already.", await rig.Sites.NameProblemAsync("orb"));
        Assert.Equal("orb is an app's site name: upload a new version on the app's page.",
            (await Assert.ThrowsAsync<InvalidOperationException>(async () => await rig.Sites.PutAsync(await rig.UploadAsync("o.zip", ("index.html", "o")), "orb", mayMakeApp: false))).Message);
    }

    [Fact]
    public async Task An_app_gets_a_site_name_changes_it_and_loses_it_and_it_goes_with_the_app()
    {
        using var rig = new Rig();
        Assert.Equal("Sites have no domain yet: choose one in Settings › Sites first.", await rig.Sites.SetAppNameAsync(rig.Apps.OrbId, "orb"));
        await rig.DomainAsync();
        Assert.Null(await rig.Sites.SetAppNameAsync(rig.Apps.OrbId, "orb"));
        var named = (await rig.Sites.ForAppAsync(rig.Apps.OrbId))!;
        Assert.Equal("https://orb.example.net", named.Address);
        Assert.True(named.IsApp);
        Assert.Equal("orb", named.AppName);
        Assert.Null(await rig.Sites.SetAppNameAsync(rig.Apps.OrbId, "orb-shop.example.net"));
        Assert.Equal("orb-shop", (await rig.Sites.ForAppAsync(rig.Apps.OrbId))!.Name);
        Assert.Equal((0, 1), await rig.Sites.CountAsync());

        Assert.Null(await rig.Sites.RemoveAppNameAsync(rig.Apps.OrbId));
        Assert.Null(await rig.Sites.ForAppAsync(rig.Apps.OrbId));

        Assert.Null(await rig.Sites.SetAppNameAsync(rig.Apps.KanbanId, "kanban"));
        await using (var db = rig.Apps.Db.CreateDbContext())
        {
            db.Apps.Remove(await db.Apps.SingleAsync(a => a.Id == rig.Apps.KanbanId));
            await db.SaveChangesAsync();
            Assert.False(await db.Sites.AnyAsync());
        }
        Assert.Empty(rig.Edge.Calls);
    }

    [Fact]
    public async Task The_keeper_puts_back_what_the_edge_is_missing_and_removes_what_no_site_has()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        var a = await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "a")), "a", mayMakeApp: false);
        await rig.Sites.PutAsync(await rig.UploadAsync("b.zip", ("index.html", "b")), "b", mayMakeApp: false);
        // The edge's volume is new: it has neither, and something no site has.
        rig.Edge.Links.Clear();
        rig.Edge.Links["gone"] = ".v-000000000000";
        rig.Edge.Calls.Clear();
        Assert.Equal((2, 1), await rig.Sites.KeepAsync());
        Assert.Equal(SitesEdge.VersionDir(a.Site.Current!.Sha), rig.Edge.Links["a"]);
        Assert.False(rig.Edge.Links.ContainsKey("gone"));
        // In step now: nothing to do.
        Assert.Equal((0, 0), await rig.Sites.KeepAsync());
        // The edge isn't there with the sites' volume: nothing is tried.
        rig.Edge.Ready = false;
        rig.Edge.Links.Clear();
        Assert.Equal((0, 0), await rig.Sites.KeepAsync());
    }

    [Fact]
    public async Task While_the_edge_isnt_ready_an_upload_is_kept_and_said_and_the_keeper_puts_it_in_place_later()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        rig.Edge.Ready = false;
        var put = await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "a")), null, mayMakeApp: false);
        Assert.StartsWith("a is up at https://a.example.net. Gitberth's edge doesn't have it yet: Gitberth's edge isn't running with the sites yet", put.Message);
        Assert.Empty(rig.Edge.Calls);
        rig.Edge.Ready = true;
        Assert.Equal((1, 0), await rig.Sites.KeepAsync());
    }

    // ---- Time to live ----

    [Fact]
    public void A_sites_time_to_live_is_the_earlier_of_its_age_and_its_time_without_a_visit()
    {
        var put = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        var limits = SiteLifetime.Default;
        Assert.Equal(new SiteLifetime(24, 6), limits);
        // Never visited: 6 hours after it was put up (its first version a moment after it).
        Assert.Equal(new SiteExpiry(put.AddHours(6).AddSeconds(2), Idle: true, "6 hours after it was put up"), limits.Of(put, put.AddSeconds(2), null));
        // Visited at 20:00: 6 hours on would be past its 24 hours, so it goes at 10:00 the next day.
        Assert.Equal(new SiteExpiry(put.AddHours(24), Idle: false, "24 hours after it was put up"), limits.Of(put, put, put.AddHours(20)));
        // A new version at 12:00 counts as a visit, the later of the two.
        Assert.Equal(new SiteExpiry(put.AddHours(18), Idle: true, "6 hours after its last change"), limits.Of(put, put.AddHours(12), put.AddHours(3)));
        Assert.Equal(new SiteExpiry(put.AddHours(19), Idle: true, "6 hours after its last visit"), limits.Of(put, put.AddHours(12), put.AddHours(13)));
        // 0 is no limit.
        Assert.Equal(new SiteExpiry(put.AddHours(48), Idle: false, "2 days after it was put up"), new SiteLifetime(48, 0).Of(put, put, put.AddHours(40)));
        Assert.Equal(new SiteExpiry(put.AddHours(41), Idle: true, "1 hour after its last visit"), new SiteLifetime(0, 1).Of(put, put, put.AddHours(40)));
        Assert.Null(new SiteLifetime(0, 0).Of(put, put, null));
        Assert.False(new SiteLifetime(0, 0).Limited);
        Assert.True(new SiteLifetime(0, 1).Limited);

        // Due: for its age always; for its time without a visit only when the edge's visits could be read.
        Assert.Equal("24 hours since it was put up", limits.Due(put, put, put.AddHours(23), put.AddHours(24), visitsKnown: false));
        Assert.Equal("6 hours without a visit", limits.Due(put, put, put.AddHours(1), put.AddHours(7), visitsKnown: true));
        Assert.Null(limits.Due(put, put, put.AddHours(1), put.AddHours(7), visitsKnown: false));
        Assert.Null(limits.Due(put, put, put.AddHours(1), put.AddHours(6.9), visitsKnown: true));
        Assert.Null(new SiteLifetime(0, 0).Due(put, put, null, put.AddYears(1), visitsKnown: true));

        Assert.Null(SiteLifetime.Problem(0));
        Assert.Null(SiteLifetime.Problem(8760));
        Assert.Equal("A time to live is 0 (no limit) to 8,760 hours.", SiteLifetime.Problem(8761));
        Assert.Equal("A time to live is 0 (no limit) to 8,760 hours.", SiteLifetime.Problem(-1));
        Assert.Equal("A site goes 24 hours after it's put up, or once it's had no visit for 6 hours.", limits.Sentence);
        Assert.Equal("A site goes 7 days after it's put up, visited or not.", new SiteLifetime(168, 0).Sentence);
        Assert.Equal("A site goes once it's had no visit for 1 hour.", new SiteLifetime(0, 1).Sentence);
        Assert.Equal("Sites stay until they're deleted.", new SiteLifetime(0, 0).Sentence);
        Assert.Equal("24 hours at most, 6 hours without a visit", limits.Short);
        Assert.Equal("36 hours at most", new SiteLifetime(36, 0).Short);
        Assert.Equal("No limit", new SiteLifetime(0, 0).Short);
        Assert.Equal("in 5 h 12 min", SiteExpiry.In(TimeSpan.FromMinutes(312.5)));
        Assert.Equal("in 6 h", SiteExpiry.In(TimeSpan.FromHours(6)));
        Assert.Equal("in 42 min", SiteExpiry.In(TimeSpan.FromMinutes(42.2)));
        Assert.Equal("in 2 d 3 h", SiteExpiry.In(TimeSpan.FromHours(51)));
        Assert.Equal("in 7 d", SiteExpiry.In(TimeSpan.FromDays(7)));
        Assert.Equal("in under a minute", SiteExpiry.In(TimeSpan.FromSeconds(20)));
        Assert.Equal("any moment now", SiteExpiry.In(TimeSpan.FromSeconds(-5)));
    }

    [Fact]
    public async Task The_time_to_live_is_24_hours_and_6_without_a_visit_until_its_set_and_0_is_no_limit()
    {
        using var rig = new Rig();
        Assert.Equal(SiteLifetime.Default, await rig.Sites.LifetimeAsync());
        Assert.Null(await rig.Sites.SetLifetimeAsync(48, 0));
        Assert.Equal("48", await rig.Apps.Settings.GetAsync(SettingKeys.SitesLifetime));
        Assert.Equal("0", await rig.Apps.Settings.GetAsync(SettingKeys.SitesIdle));
        Assert.Equal(new SiteLifetime(48, 0), await rig.Sites.LifetimeAsync());
        Assert.Equal("A time to live is 0 (no limit) to 8,760 hours.", await rig.Sites.SetLifetimeAsync(-1, 6));
        Assert.Equal("A time to live is 0 (no limit) to 8,760 hours.", await rig.Sites.SetLifetimeAsync(24, 9000));
        Assert.Equal(new SiteLifetime(48, 0), await rig.Sites.LifetimeAsync());
        // Back to 24 and 6: nothing is kept for them.
        Assert.Null(await rig.Sites.SetLifetimeAsync(24, 6));
        Assert.Null(await rig.Apps.Settings.GetAsync(SettingKeys.SitesLifetime));
        Assert.Null(await rig.Apps.Settings.GetAsync(SettingKeys.SitesIdle));
        // What isn't whole hours reads as the default.
        await rig.Apps.Settings.SetAsync(SettingKeys.SitesLifetime, "soon");
        await rig.Apps.Settings.SetAsync(SettingKeys.SitesIdle, "-3");
        Assert.Equal(SiteLifetime.Default, await rig.Sites.LifetimeAsync());
    }

    // ---- Several domains ----

    private static async Task TwoDomainsAsync(Rig rig)
    {
        await rig.Apps.Settings.SetAsync(SettingKeys.SitesDomain, "example.net");
        await rig.Apps.Settings.SetAsync(SettingKeys.SitesDomains, """["example.net","example.org"]""");
    }

    [Fact]
    public void The_domains_setting_reads_the_list_with_the_default_first()
    {
        Assert.Empty(SiteDomains.Parse(null, null));
        Assert.Equal(["example.net"], SiteDomains.Parse(null, "example.net"));
        Assert.Equal(["example.net", "example.org"], SiteDomains.Parse("""["example.net","example.org"]""", "example.net"));
        // An older Gitberth changed only the default (sites.domain): it's first all the same.
        Assert.Equal(["example.org", "example.net"], SiteDomains.Parse("""["example.net","example.org"]""", "example.org"));
        Assert.Equal(["a.example.com", "example.net"], SiteDomains.Parse("""["example.net"]""", "a.example.com"));
        Assert.Equal(["example.net"], SiteDomains.Parse("not json", "example.net"));
        Assert.Null(SiteDomains.Serialize([]));
        Assert.Equal("""["example.net","example.org"]""", SiteDomains.Serialize(["example.net", "example.org"]));
        Assert.Equal("example.org", SiteDomains.Of("example.org", ["example.net", "example.org"]));
        Assert.Equal("example.net", SiteDomains.Of(null, ["example.net", "example.org"]));
        Assert.Equal("example.net", SiteDomains.Of("gone.example.com", ["example.net"]));
        Assert.Null(SiteDomains.Of("example.net", []));
    }

    [Fact]
    public void With_several_domains_the_edge_serves_a_site_only_under_its_own()
    {
        // One domain: as before, with no mark to look for (so an update changes nothing there).
        Assert.Equal(NginxRouting.SitesServer("example.net"), NginxRouting.SitesServer(["example.net"]));
        Assert.DoesNotContain("gb_dom", NginxRouting.SitesServer(["example.net"]));
        var server = NginxRouting.SitesServer(["example.net", "Example.org"]);
        Assert.Contains("server_name \"~^(?<gb_site>[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)\\.(?<gb_dom>example\\.net|example\\.org)$\";", server);
        Assert.Contains("set $gb_root /srv/sites/$gb_site/current;", server);
        Assert.Contains("if (!-e /srv/sites/$gb_site/.on-$gb_dom) {\n        set $gb_root /srv/sites/.none;\n    }", server);
        Assert.Contains("root $gb_root;", server);
        Assert.Contains("disable_symlinks on from=$document_root;", server);
        Assert.DoesNotContain("\n    root /srv/sites/$gb_site/current;", server);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(NginxRouting.EdgeConfig([], NginxRouting.DockerDns, ["example.net", "example.org"]), "log_format gb_visit"));
    }

    [Fact]
    public void Each_domain_gets_its_catch_all_in_order_and_only_a_new_one_is_said()
    {
        var current = Ingress("""[{"hostname":"app.example.net","service":"http://localhost:3001"},{"hostname":"*.example.net","service":"http://127.0.0.1:41234"},{"service":"http_status:404"}]""");
        var plan = TunnelRoutes.PlanSites(current, ["*.example.net", "*.example.org"], "http://127.0.0.1:41234", []);
        Assert.Equal("""[{"hostname":"app.example.net","service":"http://localhost:3001"},{"hostname":"*.example.net","service":"http://127.0.0.1:41234"},{"hostname":"*.example.org","service":"http://127.0.0.1:41234"},{"service":"http_status:404"}]""",
            plan.Ingress.ToJsonString());
        Assert.Equal("Routed *.example.org to Gitberth's edge, for the sites", Assert.Single(plan.Notes).Text);
        // Already right: nothing changes, nothing is said, sync after sync.
        var again = TunnelRoutes.PlanSites(plan.Ingress, ["*.example.net", "*.example.org"], "http://127.0.0.1:41234", []);
        Assert.False(again.Changed);
        Assert.Empty(again.Notes);
        // One taken off: its route goes, and the other's stays as it is.
        var dropped = TunnelRoutes.DropSites(plan.Ingress, ["*.example.org"], ["http://127.0.0.1:41234"]);
        Assert.Equal(current.ToJsonString(), dropped.Ingress.ToJsonString());
        Assert.False(TunnelRoutes.PlanSites(dropped.Ingress, ["*.example.net"], "http://127.0.0.1:41234", []).Changed);
    }

    [Fact]
    public async Task A_site_goes_under_the_domain_chosen_and_its_name_is_its_own_under_every_one()
    {
        using var rig = new Rig();
        await TwoDomainsAsync(rig);
        var docs = await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "a")), "docs", mayMakeApp: false, domain: "example.org");
        Assert.Equal("example.org", docs.Site.Domain);
        Assert.Equal("https://docs.example.org", docs.Site.Address);
        Assert.Equal("example.org", rig.Edge.Marks["docs"]);
        // Nobody chose one: the default.
        var other = await rig.Sites.PutAsync(await rig.UploadAsync("b.zip", ("index.html", "b")), null, mayMakeApp: false);
        Assert.Equal("https://b.example.net", other.Site.Address);
        Assert.Equal("example.net", rig.Edge.Marks["b"]);
        // A new version stays under the site's domain; one asked under another says to move it first.
        Assert.Equal("https://docs.example.org", (await rig.Sites.PutAsync(await rig.UploadAsync("a2.zip", ("index.html", "a2")), "docs", mayMakeApp: false)).Site.Address);
        Assert.StartsWith("docs is under example.org: move it to example.net on its page first",
            (await Assert.ThrowsAsync<InvalidOperationException>(async () => await rig.Sites.PutAsync(await rig.UploadAsync("c.zip", ("index.html", "c")), "docs", mayMakeApp: false, domain: "example.net"))).Message);
        // A domain the sites don't live under.
        Assert.Equal("The sites don't live under example.com: it's one of example.net, example.org.",
            (await Assert.ThrowsAsync<InvalidOperationException>(async () => await rig.Sites.PutAsync(await rig.UploadAsync("d.zip", ("index.html", "d")), null, mayMakeApp: false, domain: "example.com"))).Message);
        Assert.Equal(new Dictionary<string, int> { ["example.net"] = 1, ["example.org"] = 1 }, await rig.Sites.CountsByDomainAsync());
    }

    [Fact]
    public async Task A_site_moves_to_another_domain_keeping_its_name()
    {
        using var rig = new Rig();
        await TwoDomainsAsync(rig);
        await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "a")), "docs", mayMakeApp: false);
        Assert.Equal("example.net", rig.Edge.Marks["docs"]);
        Assert.Null(await rig.Sites.MoveAsync("docs", "example.org"));
        Assert.Equal("https://docs.example.org", (await rig.Sites.GetAsync("docs"))!.Summary.Address);
        Assert.Equal("example.org", rig.Edge.Marks["docs"]);
        Assert.Contains("mark docs example.org", rig.Edge.Calls);
        Assert.Null(await rig.Sites.MoveAsync("docs", "example.org"));
        Assert.Equal("The sites don't live under example.com: add it in Settings › Sites first.", await rig.Sites.MoveAsync("docs", "example.com"));
        Assert.Equal("There's no site called nope.", await rig.Sites.MoveAsync("nope", "example.org"));
    }

    [Fact]
    public async Task Taking_a_domain_off_puts_its_sites_under_the_default_and_the_default_can_change()
    {
        using var rig = new Rig();
        await TwoDomainsAsync(rig);
        await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "a")), "alpha", mayMakeApp: false);
        await rig.Sites.PutAsync(await rig.UploadAsync("b.zip", ("index.html", "b")), "bravo", mayMakeApp: false, domain: "example.org");

        // Another default: the sites stay where they are, and new ones go under it.
        Assert.Null(await rig.Sites.SetDefaultDomainAsync("example.org"));
        Assert.Equal(["example.org", "example.net"], await rig.Sites.DomainsAsync());
        Assert.Equal("example.org", await rig.Apps.Settings.GetAsync(SettingKeys.SitesDomain));
        Assert.Equal("https://alpha.example.net", (await rig.Sites.GetAsync("alpha"))!.Summary.Address);
        Assert.Equal("https://c.example.org", (await rig.Sites.PutAsync(await rig.UploadAsync("c.zip", ("index.html", "c")), null, mayMakeApp: false)).Site.Address);

        // example.net taken off: alpha goes under the default, keeping its name; the catch-all is on its way out.
        Assert.Null(await rig.Sites.RemoveDomainAsync("example.net"));
        Assert.Equal(["example.org"], await rig.Sites.DomainsAsync());
        Assert.Equal("https://alpha.example.org", (await rig.Sites.GetAsync("alpha"))!.Summary.Address);
        await using (var db = await rig.Apps.Db.CreateDbContextAsync()) Assert.NotNull(await db.DomainRemovals.FindAsync("*.example.net"));

        // The last one taken off: no domain, no address, and the sites stay.
        Assert.Null(await rig.Sites.RemoveDomainAsync("example.org"));
        Assert.Empty(await rig.Sites.DomainsAsync());
        Assert.Null(await rig.Apps.Settings.GetAsync(SettingKeys.SitesDomain));
        Assert.Null(await rig.Apps.Settings.GetAsync(SettingKeys.SitesDomains));
        Assert.Null((await rig.Sites.GetAsync("alpha"))!.Summary.Address);
        Assert.Equal("The sites don't live under example.org.", await rig.Sites.RemoveDomainAsync("example.org"));
    }

    [Fact]
    public async Task The_keeper_marks_every_sites_folder_with_its_domain()
    {
        using var rig = new Rig();
        await TwoDomainsAsync(rig);
        await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "a")), "alpha", mayMakeApp: false, domain: "example.org");
        // A folder from before there were several domains: no mark.
        rig.Edge.Marks.Clear();
        await rig.Sites.KeepAsync();
        Assert.Equal("example.org", rig.Edge.Marks["alpha"]);
        Assert.Contains("mark alpha example.org", rig.Edge.Calls);
        // Marked already: nothing to do.
        rig.Edge.Calls.Clear();
        await rig.Sites.KeepAsync();
        Assert.DoesNotContain(rig.Edge.Calls, c => c.StartsWith("mark", StringComparison.Ordinal));
    }

    // ---- Replacing a site by its address ----

    [Fact]
    public void Replace_names_a_site_by_its_host_or_its_whole_address()
    {
        string[] domains = ["example.net", "pages.example.org"];
        Assert.Equal(("3fa9", "example.net", (string?)null), SiteEndpoints.ReplaceTarget("3fa9.example.net", domains));
        Assert.Equal(("3fa9", "example.net", (string?)null), SiteEndpoints.ReplaceTarget(" https://3FA9.example.net/ ", domains));
        Assert.Equal(("blog", "pages.example.org", (string?)null), SiteEndpoints.ReplaceTarget("https://blog.pages.example.org/index.html", domains));
        Assert.Equal(("blog", "pages.example.org", (string?)null), SiteEndpoints.ReplaceTarget("http://blog.pages.example.org:443", domains));
        Assert.StartsWith("3fa9.elsewhere.com isn't an address under the sites' domains (example.net, pages.example.org)",
            SiteEndpoints.ReplaceTarget("3fa9.elsewhere.com", domains).Problem);
        Assert.StartsWith("a.b.example.net isn't a site's address", SiteEndpoints.ReplaceTarget("a.b.example.net", domains).Problem);
        Assert.NotNull(SiteEndpoints.ReplaceTarget("example.net", domains).Problem);
    }

    [Fact]
    public async Task Replacing_puts_up_a_new_version_and_never_makes_a_site_that_is_gone()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "v1")), "3fa9", mayMakeApp: false);
        var put = await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "v2")), "3fa9", mayMakeApp: false, replace: true);
        Assert.False(put.Created);
        Assert.Equal(2, put.Site.Versions);
        Assert.Equal("There's no site called gone to replace: it may have been deleted, or gone at the end of its time to live. Leave out ?replace= to put up a new one.",
            (await Assert.ThrowsAsync<SiteGoneException>(async () => await rig.Sites.PutAsync(await rig.UploadAsync("b.zip", ("index.html", "b")), "gone", mayMakeApp: false, replace: true))).Message);
        Assert.Null(await rig.Sites.GetAsync("gone"));
    }

    // ---- The list's order ----

    [Fact]
    public async Task The_list_sorts_by_name_size_expiry_and_change()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        await rig.Sites.PutAsync(await rig.UploadAsync("b.zip", ("index.html", new string('b', 300))), "bravo", mayMakeApp: false);
        await rig.Sites.PutAsync(await rig.UploadAsync("a.zip", ("index.html", "a")), "alpha", mayMakeApp: false);
        await rig.Sites.PutAsync(await rig.UploadAsync("c.zip", ("index.html", new string('c', 100))), "charlie", mayMakeApp: false);
        var now = DateTime.UtcNow;
        await TimesAsync(rig, "alpha", now.AddHours(-3), now.AddHours(-3));
        await TimesAsync(rig, "bravo", now.AddHours(-2), now.AddHours(-2));
        await TimesAsync(rig, "charlie", now.AddHours(-1), now.AddHours(-1));
        async Task<string[]> NamesAsync(SiteSort sort, bool descending) =>
            (await rig.Sites.ListAsync(null, sort: sort, descending: descending)).Sites.Select(s => s.Name).ToArray();

        Assert.Equal(["charlie", "bravo", "alpha"], (await rig.Sites.ListAsync(null)).Sites.Select(s => s.Name));
        Assert.Equal(["alpha", "bravo", "charlie"], await NamesAsync(SiteSort.Changed, descending: false));
        Assert.Equal(["alpha", "bravo", "charlie"], await NamesAsync(SiteSort.Name, descending: false));
        Assert.Equal(["charlie", "bravo", "alpha"], await NamesAsync(SiteSort.Name, descending: true));
        Assert.Equal(["bravo", "charlie", "alpha"], await NamesAsync(SiteSort.Serves, descending: true));
        Assert.Equal(["alpha", "charlie", "bravo"], await NamesAsync(SiteSort.Serves, descending: false));
        // The soonest to expire first: 6 hours after each one's last change.
        Assert.Equal(["alpha", "bravo", "charlie"], await NamesAsync(SiteSort.Expires, descending: false));
        Assert.Equal(["charlie", "bravo", "alpha"], await NamesAsync(SiteSort.Expires, descending: true));
        Assert.True(SiteService.StartsDescending(SiteSort.Changed));
        Assert.False(SiteService.StartsDescending(SiteSort.Expires));
    }

    // ---- Browsing a version's files ----

    [Fact]
    public async Task A_sites_files_are_browsed_folder_by_folder_and_a_text_file_read()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        await rig.Sites.PutAsync(await rig.UploadAsync("docs.zip", ("index.html", "<h1>hi</h1>"), ("about.html", "about"), ("css/site.css", "body {}"),
            ("css/img/logo.png", "\u0089PNG\0\0")), "docs", mayMakeApp: false);
        var root = await rig.Sites.BrowseAsync("docs", null, null);
        Assert.Equal(["css", "about.html", "index.html"], root!.Entries.Select(e => e.Name));
        Assert.Equal((true, 2), (root.Entries[0].Folder, root.Entries[0].Files));
        var css = await rig.Sites.BrowseAsync("docs", null, "/css/");
        Assert.Equal("css", css!.Path);
        Assert.Equal(["img", "site.css"], css.Entries.Select(e => e.Name));
        Assert.Equal("css/site.css", css.Entries[1].Path);
        Assert.Equal(7, css.Entries[1].Size);
        // A folder that isn't there is the root.
        Assert.Equal("", (await rig.Sites.BrowseAsync("docs", null, "nope"))!.Path);

        Assert.Equal("body {}", (await rig.Sites.ReadFileAsync("docs", null, "css/site.css"))!.Text);
        Assert.Null((await rig.Sites.ReadFileAsync("docs", null, "css/img/logo.png"))!.Text);
        Assert.Null(await rig.Sites.ReadFileAsync("docs", null, "missing.html"));
        Assert.Null(await rig.Sites.BrowseAsync("nope", null, null));

        // An earlier version, by its id, while the site serves the newer one.
        await rig.Sites.PutAsync(await rig.UploadAsync("v2.zip", ("index.html", "v2")), "docs", mayMakeApp: false);
        var versions = (await rig.Sites.GetAsync("docs"))!.Versions;
        Assert.Equal(["index.html"], (await rig.Sites.BrowseAsync("docs", null, null))!.Entries.Select(e => e.Name));
        Assert.Equal(3, (await rig.Sites.BrowseAsync("docs", versions[^1].Id, null))!.Entries.Count);
    }

    private static async Task TimesAsync(Rig rig, string name, DateTime created, DateTime updated, DateTime? visited = null)
    {
        await using var db = await rig.Apps.Db.CreateDbContextAsync();
        var site = await db.Sites.SingleAsync(s => s.Name == name);
        (site.CreatedAt, site.UpdatedAt, site.VisitedAt) = (created, updated, visited);
        await db.SaveChangesAsync();
    }

    private static async Task PutSiteAsync(Rig rig, string name) =>
        await rig.Sites.PutAsync(await rig.UploadAsync($"{name}.zip", ("index.html", name)), name, mayMakeApp: false);

    [Fact]
    public async Task Sites_go_at_the_end_of_their_time_to_live_with_the_edges_visits_and_an_apps_name_stays()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        foreach (var name in new[] { "old", "idle", "visited", "changed" }) await PutSiteAsync(rig, name);
        Assert.Null(await rig.Sites.SetAppNameAsync(rig.Apps.OrbId, "orb"));
        var now = DateTime.UtcNow;
        // Put up 25 hours ago; 7 hours ago and never visited; 7 hours ago and visited an hour ago (the edge noted it);
        // 7 hours ago with a new version 2 hours ago. The app's name is a month old.
        await TimesAsync(rig, "old", now.AddHours(-25), now.AddHours(-25), now.AddMinutes(-10));
        await TimesAsync(rig, "idle", now.AddHours(-7), now.AddHours(-7));
        await TimesAsync(rig, "visited", now.AddHours(-7), now.AddHours(-7));
        await TimesAsync(rig, "changed", now.AddHours(-7), now.AddHours(-2));
        await TimesAsync(rig, "orb", now.AddDays(-30), now.AddDays(-30));
        rig.Edge.Visits!["visited"] = now.AddHours(-1);
        rig.Edge.Visits["gone-before"] = now;
        rig.Edge.Calls.Clear();

        // What saving the time to live would delete, by the visits noted so far: visited's isn't yet.
        Assert.Equal(3, await rig.Sites.DueCountAsync(SiteLifetime.Default, now));
        Assert.Equal(1, await rig.Sites.DueCountAsync(new SiteLifetime(24, 0), now));
        Assert.Equal(0, await rig.Sites.DueCountAsync(new SiteLifetime(0, 0), now));

        Assert.Equal(2, await rig.Sites.ExpireAsync(now));
        Assert.Null(await rig.Sites.GetAsync("old"));
        Assert.Null(await rig.Sites.GetAsync("idle"));
        Assert.Equal(["remove idle", "remove old"], rig.Edge.Calls.Order().ToList());
        var visited = (await rig.Sites.GetAsync("visited"))!.Summary;
        Assert.Equal(now.AddHours(-1), visited.VisitedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Equal(new SiteExpiry(visited.VisitedAt.Value.AddHours(6), Idle: true, "6 hours after its last visit"), visited.Expires);
        Assert.Equal(now.AddHours(4), (await rig.Sites.GetAsync("changed"))!.Summary.Expires!.At, TimeSpan.FromMilliseconds(1));
        var orb = (await rig.Sites.ForAppAsync(rig.Apps.OrbId))!;
        Assert.Null(orb.Expires);
        Assert.Equal(1, (await rig.Sites.CountAsync()).Apps);
        Assert.False(Directory.Exists(Path.Combine(rig.Sites.Root, "1")));

        // Four hours on, changed goes (its new version was 6 hours before); visited an hour after that.
        Assert.Equal(1, await rig.Sites.ExpireAsync(now.AddHours(4).AddMinutes(1)));
        Assert.Null(await rig.Sites.GetAsync("changed"));
        Assert.NotNull(await rig.Sites.GetAsync("visited"));
        Assert.Equal(1, await rig.Sites.ExpireAsync(now.AddHours(5).AddMinutes(1)));
        Assert.Equal(0, await rig.Sites.ExpireAsync(now.AddHours(5).AddMinutes(1)));
        Assert.Equal((0, 1), await rig.Sites.CountAsync());
        Assert.NotNull(await rig.Sites.ForAppAsync(rig.Apps.OrbId));
    }

    [Fact]
    public async Task Without_the_edges_visits_only_a_sites_age_counts_and_with_no_limit_none_goes()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        await PutSiteAsync(rig, "old");
        await PutSiteAsync(rig, "idle");
        var now = DateTime.UtcNow;
        await TimesAsync(rig, "old", now.AddHours(-25), now.AddHours(-25));
        await TimesAsync(rig, "idle", now.AddHours(-7), now.AddHours(-7));

        // The edge's visits can't be read: a visit may be missing, so idle stays; old goes for its age.
        rig.Edge.Visits = null;
        Assert.Equal(1, await rig.Sites.ExpireAsync(now));
        Assert.NotNull(await rig.Sites.GetAsync("idle"));
        // The edge isn't running with the sites, or the sites have no domain: the same.
        rig.Edge.Visits = new(StringComparer.Ordinal);
        rig.Edge.Ready = false;
        Assert.Equal(0, await rig.Sites.ExpireAsync(now));
        rig.Edge.Ready = true;
        await rig.Apps.Settings.SetAsync(SettingKeys.SitesDomain, null);
        Assert.Equal(0, await rig.Sites.ExpireAsync(now));
        await rig.DomainAsync();

        // No limit: nothing goes, and the visits are still noted.
        Assert.Null(await rig.Sites.SetLifetimeAsync(0, 0));
        rig.Edge.Visits["idle"] = now.AddMinutes(-5);
        Assert.Equal(0, await rig.Sites.ExpireAsync(now.AddDays(30)));
        var idle = (await rig.Sites.GetAsync("idle"))!.Summary;
        Assert.Equal(now.AddMinutes(-5), idle.VisitedAt!.Value, TimeSpan.FromMilliseconds(1));
        Assert.Null(idle.Expires);
        // An older visit than the one noted doesn't move it back.
        rig.Edge.Visits["idle"] = now.AddHours(-3);
        await rig.Sites.ExpireAsync(now);
        Assert.Equal(now.AddMinutes(-5), (await rig.Sites.GetAsync("idle"))!.Summary.VisitedAt!.Value, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public void The_edge_notes_each_visit_in_the_sites_own_file_and_reads_their_times()
    {
        var server = NginxRouting.SitesServer("example.net");
        Assert.StartsWith("log_format gb_visit '';\n", server);
        Assert.Contains("access_log /srv/sites/.visits/$gb_site gb_visit;", server);
        // Not a 404 or "Nothing here": nginx would test the root there and log an error for each one.
        Assert.Contains("location @gb_sites_404 {\n        access_log off;\n        try_files /404.html @gb_sites_none;", server);
        Assert.Contains("location @gb_sites_none {\n        access_log off;\n", server);
        var config = NginxRouting.EdgeConfig([new EdgeSite("todo.example.net", null, "http://gb-todo:3000")], NginxRouting.DockerDns, ["example.net"]);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(config, "log_format gb_visit"));
        Assert.DoesNotContain("gb_visit", NginxRouting.EdgeConfig([new EdgeSite("todo.example.net", null, "http://gb-todo:3000")]));

        var visits = SitesEdge.ParseVisits("1797357829 ./a\n1797328800 ./my-site\n12 ./a.t\nx ./b\n1797357829 ./Bad_Name\n99999999999999 ./far\n\n");
        Assert.Equal(new Dictionary<string, DateTime>
        {
            ["a"] = new(2026, 12, 15, 18, 3, 49, DateTimeKind.Utc),
            ["my-site"] = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc),
        }, visits);
    }

    private static (int Exit, string Out) Sh(string script)
    {
        using var sh = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sh")
        {
            ArgumentList = { "-c", script }, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        var output = sh.StandardOutput.ReadToEnd();
        sh.StandardError.ReadToEnd();
        sh.WaitForExit();
        return (sh.ExitCode, output);
    }

    [Fact]
    public void The_edges_scripts_read_the_visits_empty_a_big_file_keeping_its_time_and_forget_a_site_gone_or_renamed()
    {
        var root = Directory.CreateTempSubdirectory("gb-sites-").FullName;
        try
        {
            string Here(string script) => script.Replace(NginxRouting.SitesRoot, root);
            var visits = Path.Combine(root, ".visits");
            // A new volume: the folder is made, with no visits in it.
            Assert.Equal((0, ""), Sh(Here(SitesEdge.VisitsScript)));
            Assert.True(Directory.Exists(visits));

            Directory.CreateDirectory(Path.Combine(root, "a"));
            File.WriteAllText(Path.Combine(visits, "a"), "\n\n");
            File.WriteAllBytes(Path.Combine(visits, "big"), new byte[1536 * 1024]);
            File.WriteAllText(Path.Combine(visits, "big.t"), "");
            var at = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(visits, "a"), at);
            File.SetLastWriteTimeUtc(Path.Combine(visits, "big"), at.AddHours(-1));
            var (exit, output) = Sh(Here(SitesEdge.VisitsScript));
            Assert.Equal(0, exit);
            Assert.Equal(new Dictionary<string, DateTime> { ["a"] = at, ["big"] = at.AddHours(-1) }, SitesEdge.ParseVisits(output));
            Assert.Equal(0, new FileInfo(Path.Combine(visits, "big")).Length);
            Assert.Equal(at.AddHours(-1), File.GetLastWriteTimeUtc(Path.Combine(visits, "big")));
            Assert.Equal(2, new FileInfo(Path.Combine(visits, "a")).Length);

            // Renamed: the old name's visits go (the rename counts as one). Removed: its visits go with its folder.
            Assert.Equal(0, Sh(Here(SitesEdge.RenameScript).Replace("$1", "a").Replace("$2", "b")).Exit);
            Assert.False(File.Exists(Path.Combine(visits, "a")));
            Assert.True(Directory.Exists(Path.Combine(root, "b")));
            Assert.Equal(0, Sh(Here(SitesEdge.RemoveScript).Replace("$1", "big")).Exit);
            Assert.False(File.Exists(Path.Combine(visits, "big")));

            // A visits folder that can't be read is said, not taken for no visits.
            Directory.Delete(visits, recursive: true);
            File.WriteAllText(visits, "");
            Assert.Equal(3, Sh(Here(SitesEdge.VisitsScript)).Exit);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---- Who may change sites (the security review of 2026-12-21) ----

    // A Viewer could delete any site of files, or take any app's site name off it; a Developer could change the sites'
    // domains, new sites' names and their time to live, which Settings › Sites keeps for Owners and Admins.
    [Fact]
    public async Task A_viewer_changes_no_site_and_a_developer_none_of_the_sites_settings()
    {
        using var rig = new Rig();
        await rig.DomainAsync();
        await rig.Sites.PutAsync(await rig.UploadAsync("v1.zip", ("index.html", "one")), "docs", mayMakeApp: false);
        await rig.Sites.PutAsync(await rig.UploadAsync("v2.zip", ("index.html", "two")), "docs", mayMakeApp: false);
        Assert.Null(await rig.Sites.SetAppNameAsync(rig.Apps.OrbId, "orb"));
        var first = (await rig.Sites.GetAsync("docs"))!.Versions.Single(v => v.FileName == "v1.zip");

        var viewer = new Security.Who(5, "vic", UserRole.Viewer);
        var refused = Security.Rights.Refusal(viewer, Security.Act.ChangeApps);
        using (Security.Rights.Begin(viewer))
        {
            Assert.Equal(refused, await rig.Sites.DeleteAsync("docs"));
            Assert.Equal(refused, await rig.Sites.RenameAsync("docs", "mine"));
            Assert.Equal(refused, await rig.Sites.RollBackAsync("docs", first.Id));
            Assert.Equal(refused, await rig.Sites.MoveAsync("docs", "example.net"));
            Assert.Equal(refused, await rig.Sites.SetAppNameAsync(rig.Apps.OrbId, "mine"));
            Assert.Equal(refused, await rig.Sites.RemoveAppNameAsync(rig.Apps.OrbId));
            Assert.Equal(refused, await rig.Sites.DeleteAsync("orb"));
        }
        var docs = (await rig.Sites.GetAsync("docs"))!;
        Assert.Equal("v2.zip", docs.Summary.Current!.FileName);
        Assert.Equal("orb", (await rig.Sites.ForAppAsync(rig.Apps.OrbId))!.Name);

        var developer = new Security.Who(6, "dev", UserRole.Developer);
        var settingsOnly = Security.Rights.Refusal(developer, Security.Act.Settings);
        using (Security.Rights.Begin(developer))
        {
            Assert.Equal(settingsOnly, await rig.Sites.SetLifetimeAsync(1, 1));
            Assert.Equal(settingsOnly, (await rig.Sites.AddDomainAsync("example.org")).Error);
            Assert.Equal(settingsOnly, await rig.Sites.RemoveDomainAsync("example.net"));
            Assert.Equal(settingsOnly, await rig.Sites.SetDefaultDomainAsync("example.net"));
            Assert.Equal(settingsOnly, (await Assert.ThrowsAsync<Security.RightsException>(() => rig.Sites.SetRandomNamesAsync(true))).Message);
            // A Developer still changes the sites themselves.
            Assert.Null(await rig.Sites.RollBackAsync("docs", first.Id));
            Assert.Null(await rig.Sites.RenameAsync("docs", "handbook"));
        }
        Assert.Equal(SiteLifetime.Default, await rig.Sites.LifetimeAsync());
        Assert.False(await rig.Sites.RandomNamesAsync());
        Assert.Equal(["example.net"], await rig.Sites.DomainsAsync());
        Assert.NotNull(await rig.Sites.GetAsync("handbook"));
    }
}
