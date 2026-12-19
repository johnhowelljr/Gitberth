using System.Formats.Tar;
using System.Net;
using System.Text;
using Gitberth.Data;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.Domains;
using Gitberth.Health;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// A static site's rewrites to other sites: its own nginx, which its domains reach straight, looks nothing up, and Gitberth
/// writes the addresses it checked are public into its container as it starts and when they change, so a public name that
/// leads to a private address reaches nothing there either. A static site built before is on the attention board until
/// it's built again (the security review of 2026-12-17).
/// </summary>
public sealed class StaticProxiesTests : IDisposable
{
    private static readonly ProxyTarget Api = new("https", "api.example.com", 443);
    private static readonly ProxyTarget Legacy = new("http", "legacy.example.org", 8080);

    // A static site's nginx as Gitberth built it before it checked the other sites: it looks them up itself.
    private static readonly string Before = "server {\n    listen 80;\n    " + NginxRouting.Marker + "\n"
        + "    location @gb_rw {\n        if ($gb_rw = \"1\") { rewrite ^ /.gitberth-proxy last; }\n    }\n"
        + "    location = /.gitberth-proxy {\n        internal;\n        resolver 1.1.1.1 9.9.9.9 ipv6=off valid=30s;\n        resolver_timeout 5s;\n"
        + "        proxy_pass $gb_px;\n    }\n}\n";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-18T12:00:00Z", global::System.Globalization.CultureInfo.InvariantCulture);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly ImageKit.Db _db = new();
    private readonly GitberthOptions _options = new() { DataDir = Path.Combine(Path.GetTempPath(), "gitberth-staticpx-" + Guid.NewGuid().ToString("N")[..8]) };
    private readonly Clock _clock = new();
    private readonly Dictionary<string, string[]> _dns = new(StringComparer.Ordinal) { ["api.example.com"] = ["93.184.215.14"], ["legacy.example.org"] = ["10.1.1.80"] };
    private readonly List<(List<string> Args, string? Stdin)> _calls = [];
    // The containers docker ps lists (all managed by Gitberth), by name: their ID, their image's upstreams label, their state.
    private readonly Dictionary<string, (string Id, string? Proxies, string State)> _containers = new(StringComparer.Ordinal);
    // Each container's nginx config, by name.
    private readonly Dictionary<string, string> _configs = new(StringComparer.Ordinal);
    // Each image's upstreams label, by its name.
    private readonly Dictionary<string, string> _images = new(StringComparer.Ordinal);
    // An exec's answer; done when null.
    private Func<List<string>, CancellationToken, Task<ProcessResult>>? _exec;
    // docker ps fails.
    private bool _psFails;
    private readonly AttentionBoard _board = new();
    private readonly ListLogger<StaticProxies> _log = new();
    private readonly ContainerEventWatcher _events;
    private readonly StaticProxies _proxies;

    public StaticProxiesTests()
    {
        Directory.CreateDirectory(_options.DataDir);
        var home = TestEngines.Home(cli: new DockerCli(_options) { Runner = RunAsync });
        _events = new ContainerEventWatcher(home, new StatsStore(_options), NullLogger<ContainerEventWatcher>.Instance);
        var targets = new RewriteTargets(NullLogger<RewriteTargets>.Instance)
        {
            Lookup = (host, _) => Task.FromResult(_dns.TryGetValue(host, out var found) ? found.Select(IPAddress.Parse).ToArray() : []),
            Time = _clock,
        };
        _proxies = new StaticProxies(home, _events, targets, _board, _db, _log) { ExecTimeout = TimeSpan.FromSeconds(1) };
    }

    public void Dispose()
    {
        _db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_options.DataDir, recursive: true); }
        catch (IOException) { }
    }

    private void Container(string name, string id, string? proxies = null, string state = "running") => _containers[name] = (id, proxies, state);

    // Apps by their slug and kind (their containers are gb-<slug>).
    private async Task AppsAsync(params (string Slug, ProjectKind Kind)[] apps)
    {
        foreach (var (slug, kind) in apps) await _db.AddAsync(new AppDefinition { Name = slug, Slug = slug, DetectedKind = kind.ToString() });
    }

    private List<(List<string> Args, string? Stdin)> Execs()
    {
        lock (_calls) return [.. _calls.Where(c => c.Args[0] == "exec")];
    }

    private Task<ProcessResult> RunAsync(IReadOnlyList<string> args, ProcessOptions? options, CancellationToken ct)
    {
        lock (_calls) _calls.Add(([.. args], options?.Stdin));
        switch (args)
        {
            case ["ps", ..] when _psFails:
                return Task.FromResult(new ProcessResult(1, "", "Cannot connect to the Docker daemon at unix:///var/run/docker.sock."));
            case ["ps", ..]:
                return Done(string.Join('\n', _containers.Select(c => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["Names"] = c.Key, ["State"] = c.Value.State, ["Status"] = "Up 1 minute", ["Image"] = "gitberth/site:1", ["Ports"] = "",
                    ["Labels"] = "gitberth.managed=true" + (c.Value.Proxies is { } p ? $",{ImageLabels.Proxies}={p}" : ""), ["Command"] = "\"/docker-entrypoint.sh\"", ["ID"] = c.Value.Id,
                }))));
            case ["container", "inspect", "--format", _, var name]:
                return _containers.TryGetValue(name, out var c) ? Done($"{c.Id}\t{c.Proxies}\n") : Task.FromResult(new ProcessResult(1, "", $"Error: No such container: {name}"));
            case ["image", "inspect", "--format", var format, var image] when format.Contains(ImageLabels.Proxies, StringComparison.Ordinal):
                return Done((_images.GetValueOrDefault(image) ?? "<no value>") + "\n");
            case ["exec", "-i", _, "sh", "-c", _]:
                return _exec?.Invoke([.. args], ct) ?? Done("");
            case ["cp", var from, "-"]:
                // By its name or its ID, as docker cp takes either.
                var at = from.IndexOf(':', StringComparison.Ordinal);
                var named = _containers.FirstOrDefault(c => c.Value.Id == from[..at]).Key ?? from[..at];
                return _configs.TryGetValue(named, out var config) && from[(at + 1)..] == StaticProxies.SiteConfig
                    ? Done(Tar(config)) : Task.FromResult(new ProcessResult(1, "", "Error: Could not find the file"));
            default:
                return Task.FromResult(new ProcessResult(1, "", "not here: " + string.Join(' ', args)));
        }
    }

    private static Task<ProcessResult> Done(string stdout) => Task.FromResult(new ProcessResult(0, stdout, ""));

    // A file as docker cp … - gives it: a tar stream.
    private static string Tar(string text)
    {
        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Ustar, leaveOpen: true))
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "default.conf") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<ProcessResult> HangAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new ProcessResult(0, "", "");
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var n = 0; n < 400 && !done(); n++) await Task.Delay(25);
        Assert.True(done());
    }

    [Theory]
    [InlineData("https://api.example.com:443", true)]
    [InlineData("http://legacy.example.org:8080", true)]
    [InlineData("http://xn--bcher-kva.example:80", true)]
    [InlineData("ftp://api.example.com:21", false)]
    [InlineData("https://API.example.com:443", false)]
    [InlineData("https://api.example.com", false)]
    [InlineData("https://api.example.com:0", false)]
    [InlineData("https://api.example.com:65536", false)]
    [InlineData("https://api.example.com:+443", false)]
    [InlineData("https://api.example.com:0443", false)]
    [InlineData("https://api.example.com:443/v1", false)]
    [InlineData("https://user@api.example.com:443", false)]
    [InlineData("https://10.1.1.80:443", false)]
    [InlineData("https://api.example.com.:443", false)]
    [InlineData("https://:443", false)]
    [InlineData("", false)]
    public void A_sites_url_is_read_back_only_when_its_one_gitberth_writes(string text, bool read) =>
        Assert.Equal(read ? text : null, ProxyTarget.Parse(text)?.Url);

    [Fact]
    public void A_sites_upstreams_file_names_each_other_site_and_is_down_until_given_its_checked_addresses()
    {
        var (first, second) = string.CompareOrdinal(Api.Upstream, Legacy.Upstream) < 0 ? (Api, Legacy) : (Legacy, Api);
        var down = NginxRouting.ProxiesConfig([Legacy, Api, Api]);
        Assert.Equal("# The other sites this site's rewrites proxy to, at the addresses Gitberth checked: written by Gitberth. Don't edit it here.\n"
            + $"# {first.Upstream} {first.Url}\nupstream {first.Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n"
            + $"# {second.Upstream} {second.Url}\nupstream {second.Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n", down);
        // Given its checked addresses (four at most), at its own port; one with none stays down.
        var given = NginxRouting.ProxiesConfig([Api, Legacy], new Dictionary<string, IReadOnlyList<IPAddress>>
        {
            ["api.example.com"] = [.. Enumerable.Range(1, 5).Select(n => IPAddress.Parse($"93.184.215.{n}"))],
            ["legacy.example.org"] = [],
        });
        Assert.Contains($"upstream {Api.Upstream} {{\n    server 93.184.215.1:443;\n    server 93.184.215.2:443;\n    server 93.184.215.3:443;\n    server 93.184.215.4:443;\n}}\n", given);
        Assert.Contains($"upstream {Legacy.Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n", given);
        // What the file says it has comes back from it, and from a Dockerfile that writes it; a line whose upstream isn't
        // its site's, or that's spelled otherwise, doesn't.
        Assert.Equal([first, second], NginxRouting.ProxiesIn(given));
        Assert.Equal([first, second], NginxRouting.ProxiesIn("FROM nginx:stable-alpine\r\nCOPY <<'EOF' x\r\n" + down.Replace("\n", "\r\n") + "EOF\r\n"));
        Assert.Empty(NginxRouting.ProxiesIn($"# {Legacy.Upstream} {Api.Url}\n# {Api.Upstream}  {Api.Url}\n#{Api.Upstream} {Api.Url}\n# {Api.Upstream} {Api.Url} x\n"));
        Assert.Empty(NginxRouting.ProxiesIn(null));
        // The image's label: each site's URL, a space between; a word that isn't one is left out.
        Assert.Equal("https://api.example.com:443 http://legacy.example.org:8080", NginxRouting.ProxiesLabel([Api, Legacy]));
        Assert.Equal([first, second], NginxRouting.ProxiesOfLabel("  https://api.example.com:443 junk http://legacy.example.org:8080 https://api.example.com:443 "));
        Assert.Empty(NginxRouting.ProxiesOfLabel(null));
        Assert.Empty(NginxRouting.ProxiesOfLabel("<no value>"));
    }

    [Fact]
    public void A_static_sites_rewrites_other_sites_are_its_external_ones_once_each()
    {
        var rules = VercelRouting.Parse("""
            {"rewrites":[
              {"source":"/api/:p*","destination":"https://api.example.com/v1/:p*"},
              {"source":"/v2/:p*","destination":"https://API.example.com/v2/:p*"},
              {"source":"/old/:p","destination":"http://legacy.example.org:8080/:p"},
              {"source":"/a","destination":"/b.html"}]}
            """);
        Assert.Equal(new[] { Api, Legacy }.OrderBy(t => t.Upstream, StringComparer.Ordinal), NginxRouting.ProxyTargets(rules));
        Assert.Empty(NginxRouting.ProxyTargets(VercelRouting.Parse("""{"rewrites":[{"source":"/a","destination":"/b.html"}]}""")));
    }

    [Fact]
    public void A_generated_static_sites_dockerfile_has_its_rewrites_upstreams_down_before_nginx_t()
    {
        var rules = VercelRouting.Parse("""{"rewrites":[{"source":"/api/:p*","destination":"https://api.example.com/v1/:p*"},{"source":"/a","destination":"/b.html"}]}""");
        var routed = DockerfileTemplates.WithRouting(DockerfileTemplates.Static("public"), rules)!;
        Assert.Contains($"EOF\nCOPY <<'EOF' {NginxRouting.ProxiesFile}\n{NginxRouting.ProxiesConfig([Api])}EOF\nRUN nginx -t", routed);
        Assert.True(routed.IndexOf("/etc/nginx/conf.d/default.conf", StringComparison.Ordinal) < routed.IndexOf(NginxRouting.ProxiesFile, StringComparison.Ordinal));
        Assert.Equal([Api], NginxRouting.ProxiesIn(routed));
        // Its nginx config itself has no upstream and no resolver: the rewrite goes to the upstream by its name.
        var config = NginxRouting.StaticConfig(rules, spaFallback: false);
        Assert.DoesNotContain("upstream ", config, StringComparison.Ordinal);
        Assert.DoesNotContain("resolver", config, StringComparison.Ordinal);
        Assert.Contains($" set $gb_px \"https://{Api.Upstream}/v1/", config, StringComparison.Ordinal);
        // A site whose rewrites stay on it has none.
        var own = DockerfileTemplates.WithRouting(DockerfileTemplates.Static("public"), VercelRouting.Parse("""{"rewrites":[{"source":"/a","destination":"/b.html"}]}"""))!;
        Assert.DoesNotContain(NginxRouting.ProxiesFile, own);
        Assert.Empty(NginxRouting.ProxiesIn(own));
    }

    [Fact]
    public void A_deploy_builds_in_the_addresses_it_found_and_leaves_any_other_dockerfile_as_it_is()
    {
        var down = DockerfileTemplates.WithRouting(DockerfileTemplates.Static("public"), VercelRouting.Parse(
            """{"rewrites":[{"source":"/api/:p*","destination":"https://api.example.com/v1/:p*"},{"source":"/old/:p","destination":"http://legacy.example.org:8080/:p"}]}"""))!;
        var found = new Dictionary<string, IReadOnlyList<IPAddress>> { ["api.example.com"] = [IPAddress.Parse("93.184.215.14")], ["legacy.example.org"] = [] };
        var built = NginxRouting.WithProxies(down, found);
        // The file's lines alone change: the one site at its address, the other (none found) down.
        var file = $"COPY <<'EOF' {NginxRouting.ProxiesFile}\n{NginxRouting.ProxiesConfig([Api, Legacy], found)}EOF\nRUN nginx -t";
        Assert.Contains(file, built);
        Assert.Equal(down[..down.IndexOf(NginxRouting.ProxiesFile, StringComparison.Ordinal)], built[..built.IndexOf(NginxRouting.ProxiesFile, StringComparison.Ordinal)]);
        const string after = "EOF\nRUN nginx -t";
        Assert.Equal(down[down.IndexOf(after, StringComparison.Ordinal)..], built[built.IndexOf(after, StringComparison.Ordinal)..]);
        Assert.Equal(NginxRouting.ProxiesIn(down), NginxRouting.ProxiesIn(built));
        // Without upstreams, or without their file's ending, as it was.
        var plain = DockerfileTemplates.Static("public");
        Assert.Same(plain, NginxRouting.WithProxies(plain, found));
        var cut = down[..down.IndexOf("EOF\nRUN nginx -t", StringComparison.Ordinal)];
        Assert.Same(cut, NginxRouting.WithProxies(cut, found));
        var empty = $"FROM nginx:stable-alpine\nCOPY <<'EOF' {NginxRouting.ProxiesFile}\nEOF\n";
        Assert.Same(empty, NginxRouting.WithProxies(empty, found));
    }

    [Fact]
    public async Task A_static_site_that_starts_gets_its_rewrites_checked_addresses_in_its_nginx_at_once()
    {
        await AppsAsync(("docs", ProjectKind.Static), ("api", ProjectKind.NodeServer));
        Container("gb-docs", "c1", "https://api.example.com:443 http://legacy.example.org:8080");
        Container("gb-api", "c2");
        await _proxies.StartedAsync("gb-docs", default);
        var write = Assert.Single(Execs());
        Assert.Equal(["exec", "-i", "c1", "sh", "-c", StaticProxies.Push], write.Args);
        // The one's public address; the other's private one never (it's down: a 502).
        Assert.Equal(NginxRouting.ProxiesConfig([Api, Legacy], new Dictionary<string, IReadOnlyList<IPAddress>> { ["api.example.com"] = [IPAddress.Parse("93.184.215.14")] }), write.Stdin);
        Assert.Contains($"upstream {Api.Upstream} {{\n    server 93.184.215.14:443;\n}}\n", write.Stdin);
        Assert.Contains($"upstream {Legacy.Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n", write.Stdin);
        Assert.DoesNotContain("10.1.1.80", write.Stdin);
        // One whose image has none, and one that's gone, get nothing.
        await _proxies.StartedAsync("gb-api", default);
        await _proxies.StartedAsync("gb-gone", default);
        Assert.Single(Execs());
        // Started again (a restart): written again, whatever it was given before.
        await _proxies.StartedAsync("gb-docs", default);
        Assert.Equal(2, Execs().Count);
        Assert.Contains(_log.Lines, l => l.Level == LogLevel.Information && l.Text == "gb-docs's rewrites to api.example.com, legacy.example.org go to the addresses Gitberth checked");
    }

    [Fact]
    public async Task The_pass_writes_each_running_sites_upstreams_once_and_again_when_an_address_changes_or_its_container_is_new()
    {
        await AppsAsync(("docs", ProjectKind.Static), ("old", ProjectKind.Static), ("api", ProjectKind.NodeServer));
        Container("gb-docs", "c1", "https://api.example.com:443");
        Container("gb-old", "c3", "https://api.example.com:443", state: "exited");
        Container("gb-api", "c2");
        await _proxies.PassAsync(default);
        Assert.Equal(["c1"], Execs().Select(e => e.Args[2]));
        Assert.Contains("    server 93.184.215.14:443;\n", Execs()[0].Stdin);
        await _proxies.PassAsync(default);
        Assert.Single(Execs());
        // Its address changed (looked up again after five minutes): written again.
        _dns["api.example.com"] = ["93.184.215.20"];
        _clock.Now += RewriteTargets.Kept + TimeSpan.FromSeconds(1);
        await _proxies.PassAsync(default);
        Assert.Equal(2, Execs().Count);
        Assert.Contains("    server 93.184.215.20:443;\n", Execs()[^1].Stdin);
        // It now leads to a private address: down again.
        _dns["api.example.com"] = ["192.168.1.10"];
        _clock.Now += RewriteTargets.Kept + TimeSpan.FromSeconds(1);
        await _proxies.PassAsync(default);
        Assert.Contains($"upstream {Api.Upstream} {{\n    server 127.0.0.1:9 down;\n}}\n", Execs()[^1].Stdin);
        // A deploy's new container (another ID) is written, though its addresses are the same.
        Container("gb-docs", "c4", "https://api.example.com:443");
        await _proxies.PassAsync(default);
        Assert.Equal(["c1", "c1", "c1", "c4"], Execs().Select(e => e.Args[2]));
        Assert.Empty(_board.Items);
    }

    [Fact]
    public async Task A_write_nginx_refuses_or_that_hangs_says_why_and_is_tried_again_at_the_next_pass()
    {
        await AppsAsync(("docs", ProjectKind.Static), ("blog", ProjectKind.NodeSpa));
        Container("gb-docs", "c1", "https://api.example.com:443");
        Container("gb-blog", "c5", "https://api.example.com:443");
        var fail = true;
        _exec = (args, ct) => !fail ? Done("")
            : args[2] == "c1" ? Task.FromResult(new ProcessResult(3, "", "nginx: [emerg] unknown directive \"x\" in /etc/nginx/conf.d/gitberth-proxies.conf:2\n"))
            : HangAsync(ct);
        await _proxies.PassAsync(default);
        Assert.Equal(2, Execs().Count);
        Assert.Contains(_log.Lines, l => l.Level == LogLevel.Warning
            && l.Text == "The addresses of gb-docs's rewrites couldn't be written into its nginx, so it keeps the ones it had: nginx: [emerg] unknown directive \"x\" in /etc/nginx/conf.d/gitberth-proxies.conf:2");
        Assert.Contains(_log.Lines, l => l.Level == LogLevel.Warning
            && l.Text == "The addresses of gb-blog's rewrites couldn't be written into its nginx, so it keeps the ones it had: it took longer than 1 s");
        fail = false;
        await _proxies.PassAsync(default);
        Assert.Equal(4, Execs().Count);
        await _proxies.PassAsync(default);
        Assert.Equal(4, Execs().Count);
        // Written once, then refused as it starts again: the next pass writes it again, though its addresses are the same.
        fail = true;
        await _proxies.StartedAsync("gb-docs", default);
        Assert.Equal(5, Execs().Count);
        fail = false;
        await _proxies.PassAsync(default);
        Assert.Equal(["c1"], Execs().Skip(5).Select(e => e.Args[2]));
    }

    [Fact]
    public async Task A_static_site_built_before_gitberth_checked_its_rewrites_is_on_the_attention_board_until_its_built_again()
    {
        await _db.AddAsync(new AppDefinition { Name = "Docs", Slug = "docs", DetectedKind = nameof(ProjectKind.Static) });
        await _db.AddAsync(new AppDefinition { Name = "Shop", Slug = "shop", DetectedKind = nameof(ProjectKind.NodeSpa) });
        await _db.AddAsync(new AppDefinition { Name = "Own", Slug = "own", DockerfileMode = DockerfileMode.Custom, CustomDockerfile = "FROM nginx:stable-alpine\n# " + NginxRouting.Marker + "\n" });
        await _db.AddAsync(new AppDefinition { Name = "Api", Slug = "api", DetectedKind = nameof(ProjectKind.NodeServer) });
        Container("gb-docs", "c1");
        _configs["gb-docs"] = Before;
        Container("gb-shop", "c2");
        _configs["gb-shop"] = NginxRouting.StaticConfig(VercelRouting.Parse("""{"redirects":[{"source":"/a","destination":"/b"}]}"""), spaFallback: true);
        Container("gb-own", "c3");
        _configs["gb-own"] = Before;
        Container("gb-api", "c4");
        _configs["gb-api"] = Before;
        await _proxies.PassAsync(default);
        Assert.Equal(["static-rewrites:docs", "static-rewrites:own"], _board.Items.Select(i => i.Key).Order(StringComparer.Ordinal));
        var docs = _board.Items.Single(i => i.Key == "static-rewrites:docs");
        Assert.Equal(StaticProxies.Source, docs.Source);
        Assert.Equal(AttentionLevel.Warn, docs.Level);
        Assert.Equal("Docs needs a rebuild for its rewrites", docs.Title);
        Assert.Equal("It was built before Gitberth checked other sites' addresses, so its nginx looks the sites its rewrites proxy to up itself, and a public "
            + "name that leads to an address on your network would be reached. Redeploy it to build it again.", docs.Text);
        Assert.Equal("apps/docs", docs.Href);
        Assert.Equal([new AttentionAction("Open Docs", "apps/docs")], docs.Actions);
        Assert.Equal("Docs's nginx looks the sites its rewrites proxy to up itself (built before Gitberth checked their addresses): redeploy it.", docs.Problem);
        var own = _board.Items.Single(i => i.Key == "static-rewrites:own");
        Assert.Equal("Own's Dockerfile has Gitberth's older rewrites", own.Title);
        Assert.StartsWith("Its Dockerfile in Settings has the nginx config Gitberth wrote before it checked other sites' addresses", own.Text);
        // Only the static sites' nginx is read, each container's once.
        Assert.DoesNotContain(_calls, c => c.Args[0] == "cp" && c.Args[1].StartsWith("gb-api:", StringComparison.Ordinal));
        await _proxies.PassAsync(default);
        Assert.Equal(3, _calls.Count(c => c.Args[0] == "cp"));
        // The containers can't be listed: the board keeps what it had, and nothing is written.
        _psFails = true;
        await _proxies.PassAsync(default);
        Assert.Equal(["static-rewrites:docs", "static-rewrites:own"], _board.Items.Select(i => i.Key).Order(StringComparer.Ordinal));
        _psFails = false;
        // Built again (a new container, its image with the upstreams' label): off the board, and given its addresses.
        Container("gb-docs", "c5", "https://api.example.com:443");
        await _proxies.PassAsync(default);
        Assert.Equal(["static-rewrites:own"], _board.Items.Select(i => i.Key));
        Assert.Equal(["c5"], Execs().Select(e => e.Args[2]));
        // One that's stopped isn't served: off the board too.
        Container("gb-own", "c3", state: "exited");
        await _proxies.PassAsync(default);
        Assert.Empty(_board.Items);
    }

    [Fact]
    public async Task A_static_site_whose_container_doesnt_carry_its_images_labels_gets_its_upstreams_from_its_image()
    {
        // On an engine whose containers carry only the labels they were given, the app's image (on this host) has them.
        await _db.AddAsync(new AppDefinition { Name = "Docs", Slug = "docs", DetectedKind = nameof(ProjectKind.Static), CurrentImage = "gitberth/docs:abc1234" });
        await _db.AddAsync(new AppDefinition { Name = "Api", Slug = "api", DetectedKind = nameof(ProjectKind.NodeServer), CurrentImage = "gitberth/api:abc1234" });
        _images["gitberth/docs:abc1234"] = "https://api.example.com:443";
        _images["gitberth/api:abc1234"] = "https://api.example.com:443";
        Container("gb-docs", "c1");
        Container("gb-api", "c2");
        await _proxies.PassAsync(default);
        var write = Assert.Single(Execs());
        Assert.Equal("c1", write.Args[2]);
        Assert.Contains($"upstream {Api.Upstream} {{\n    server 93.184.215.14:443;\n}}\n", write.Stdin);
        // Only a static site's image is asked.
        Assert.DoesNotContain(_calls, c => c.Args is ["image", "inspect", _, _, "gitberth/api:abc1234"]);
        Assert.Empty(_board.Items);
    }

    [Fact]
    public async Task Only_a_static_sites_container_and_its_copies_are_ever_written_whatever_an_image_says()
    {
        // The label is an image's: a repo's own Dockerfile (shop), another app's image (api) or a container that's no app's
        // can carry it too. Nothing is run in those; a static site's own container and the copies a deploy or a settings
        // change make of it (by the names Gitberth gave them) get their upstreams.
        await AppsAsync(("docs", ProjectKind.Static), ("shop", ProjectKind.Dockerfile), ("api", ProjectKind.NodeServer));
        const string label = "https://api.example.com:443";
        Container("gb-docs_next", "c1", label);
        Container("gb-docs_old_0123456789ab", "c2", label);
        Container("gb-shop", "c3", label);
        Container("gb-api", "c4", label);
        Container("intruder", "c5", label);
        Container("gb-docs_nextx", "c6", label);
        await _proxies.PassAsync(default);
        Assert.Equal(["c1", "c2"], Execs().Select(e => e.Args[2]).Order(StringComparer.Ordinal));
        foreach (var name in new[] { "gb-shop", "gb-api", "intruder", "gb-docs_nextx" }) await _proxies.StartedAsync(name, default);
        Assert.Equal(2, Execs().Count);
        Container("gb-docs_new_0123456789ab", "c7", label);
        await _proxies.StartedAsync("gb-docs_new_0123456789ab", default);
        Assert.Equal("c7", Execs()[^1].Args[2]);
        // Not even a file is read in another's container.
        Assert.DoesNotContain(_calls, c => c.Args[0] == "cp");
        Assert.Empty(_board.Items);
    }

    [Fact]
    public void A_sites_nginx_looks_its_rewrites_other_sites_up_itself_only_when_built_before()
    {
        Assert.True(StaticProxies.LooksUp(Before));
        Assert.True(StaticProxies.LooksUp(Before.Replace("1.1.1.1 9.9.9.9", "127.0.0.11", StringComparison.Ordinal)));
        var rules = VercelRouting.Parse("""{"rewrites":[{"source":"/api/:p*","destination":"https://api.example.com/v1/:p*"}]}""");
        Assert.False(StaticProxies.LooksUp(NginxRouting.StaticConfig(rules, spaFallback: false)));
        Assert.False(StaticProxies.LooksUp(Before.Replace("location = /.gitberth-proxy", "location = /elsewhere", StringComparison.Ordinal)));
        Assert.False(StaticProxies.LooksUp(Before.Replace(NginxRouting.Marker, "# mine", StringComparison.Ordinal)));
        Assert.False(StaticProxies.LooksUp(Before.Replace("resolver 1.1.1.1", "# resolver 1.1.1.1", StringComparison.Ordinal).Replace("resolver_timeout", "# timeout", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Running_it_writes_at_its_start_and_each_time_a_static_sites_container_starts()
    {
        await AppsAsync(("docs", ProjectKind.Static));
        Container("gb-docs", "c1", "https://api.example.com:443");
        await _proxies.StartAsync(default);
        try
        {
            await UntilAsync(() => Execs().Count == 1);
            _events.Heard(new ContainerEvent(DateTime.UtcNow, "c1", "gb-docs", "start"), DateTime.UtcNow);
            await UntilAsync(() => Execs().Count == 2);
        }
        finally
        {
            await _proxies.StopAsync(default);
        }
        // Stopped, it hears no more.
        _events.Heard(new ContainerEvent(DateTime.UtcNow.AddSeconds(1), "c1", "gb-docs", "start"), DateTime.UtcNow);
        await Task.Delay(300);
        Assert.Equal(2, Execs().Count);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public IReadOnlyList<(LogLevel Level, string Text)> Lines
        {
            get
            {
                lock (_lines) return [.. _lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((logLevel, formatter(state, exception)));
        }
    }
}
