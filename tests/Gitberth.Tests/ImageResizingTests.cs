using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Gitberth.Detection;
using Gitberth.Docker;
using Gitberth.ImageResizing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>vercel.json's images, read and checked as Vercel checks /_vercel/image's requests.</summary>
public sealed class ImageConfigTests
{
    private static ImageConfig Config(string json, List<string>? skipped = null)
    {
        using var doc = JsonDocument.Parse(json);
        return ImageConfig.Parse(doc.RootElement, skipped ?? [])!;
    }

    private static ImageRefusal Refused(ImageConfig config, string? url, string? w, string? q = null, string? accept = null) =>
        Assert.Throws<ImageRefusal>(() => Ask(config, url, w, q, accept));

    private static ImageAsk Ask(ImageConfig config, string? url, string? w, string? q = null, string? accept = null) =>
        config.Check(url is null ? [] : [url], w is null ? [] : [w], q is null ? [] : [q], accept);

    [Fact]
    public void A_caret_pattern_the_linear_engine_cant_take_is_skipped_never_run_with_backtracking()
    {
        // The security review of phase A (2026-12-20): such a pattern fell back to the backtracking engine, and fifty of them
        // took 12.5 seconds of CPU a request.
        var skipped = new List<string>();
        var config = Config("""{"sizes":[640],"remotePatterns":[{"hostname":"^(?=a)(a|a)+\\.x$"},{"hostname":"^img[0-9]+\\.example\\.com$"},{"hostname":"cdn.example","pathname":"^/(a)\\1$"}],"localPatterns":[{"pathname":"^/(?!private).*$"}]}""", skipped);
        Assert.Equal(["^img[0-9]+\\.example\\.com$"], config.RemotePatterns.Select(p => p.Hostname));
        Assert.Empty(config.LocalPatterns!);
        Assert.Contains("Skipped: images.remotePatterns #1: ^(?=a)(a|a)+\\.x$ has a lookaround, a backreference or another part that can take too long to run: write it without one.", skipped);
        Assert.Contains("Skipped: images.remotePatterns #3: ^/(a)\\1$ has a lookaround, a backreference or another part that can take too long to run: write it without one.", skipped);
        Assert.Contains("Skipped: images.localPatterns #1: ^/(?!private).*$ has a lookaround, a backreference or another part that can take too long to run: write it without one.", skipped);
        Assert.Throws<NotSupportedException>(() => ImageConfig.PatternRegex("^(?=a).*$", host: true));
        Assert.True(ImageConfig.PatternRegex("^img[0-9]+\\.example\\.com$", host: true).Options.HasFlag(System.Text.RegularExpressions.RegexOptions.NonBacktracking));
    }

    [Fact]
    public void Images_without_sizes_serve_nothing_and_the_log_says_why()
    {
        var skipped = new List<string>();
        using var doc = JsonDocument.Parse("""{"domains":["example.com"]}""");
        Assert.Null(ImageConfig.Parse(doc.RootElement, skipped));
        Assert.Equal(["Skipped: images: it has no sizes (the widths /_vercel/image may answer with), which Vercel requires."], skipped);
    }

    [Fact]
    public void What_vercel_json_says_is_checked_and_what_cant_be_taken_is_skipped_one_line_each()
    {
        var skipped = new List<string>();
        var config = Config("""
            {"sizes":[640,1080,640,0,"x"],"qualities":[50,75,101],"formats":["image/webp","image/png","image/avif"],
             "minimumCacheTTL":3600,"contentDispositionType":"inline","contentSecurityPolicy":"default-src 'self'",
             "remotePatterns":[{"protocol":"https","hostname":"*.example.com","pathname":"/images/**"},{"hostname":"^(\\d+$"},{"protocol":"ftp","hostname":"x.example"}],
             "localPatterns":[{"pathname":"^/assets/.*$","search":""}],"dangerouslyAllowSVG":true}
            """, skipped);
        Assert.Equal([640, 1080], config.Sizes);
        Assert.Equal([50, 75], config.Qualities);
        Assert.Equal(["image/webp", "image/avif"], config.Formats);
        Assert.Equal(3600, config.MinimumCacheTtl);
        Assert.Equal("inline", config.ContentDispositionType);
        Assert.Equal("default-src 'self'", config.SecurityPolicy);
        Assert.True(config.DangerouslyAllowSvg);
        Assert.Single(config.RemotePatterns);
        Assert.Equal([new LocalPattern("^/assets/.*$", "")], config.LocalPatterns!);
        Assert.Equal(
        [
            "Skipped: images.sizes #4: it isn't a whole number from 1 to 10,000.",
            "Skipped: images.sizes #5: it isn't a whole number from 1 to 10,000.",
            "Skipped: images.qualities #3: it isn't a whole number from 1 to 100.",
            "Skipped: images.remotePatterns #2: ^(\\d+$ isn't a regular expression Gitberth can read.",
            "Skipped: images.remotePatterns #3: its protocol isn't http or https.",
            "Skipped: images.formats #2: it isn't image/avif or image/webp.",
        ], skipped);
    }

    [Fact]
    public void The_checked_config_goes_in_a_header_and_comes_back_the_same()
    {
        var config = Config("""{"sizes":[640],"domains":["Images.Example.com"],"localPatterns":[],"formats":["image/webp"]}""");
        Assert.Equal("""{"sizes":[640],"domains":["images.example.com"],"localPatterns":[],"formats":["image/webp"]}""", config.ToJson());
        Assert.Matches("^[A-Za-z0-9_-]+$", config.Header);
        Assert.Equal(config.ToJson(), ImageConfig.FromHeader(config.Header)!.ToJson());
        Assert.Null(ImageConfig.FromHeader("not base64 json!"));
        Assert.Null(ImageConfig.FromHeader(null));
    }

    [Fact]
    public void W_must_be_one_of_the_sizes_and_q_is_75_when_it_isnt_given()
    {
        var config = Config("""{"sizes":[640,1080]}""");
        var ask = Ask(config, "/photo.jpg", "640");
        Assert.Equal(("/photo.jpg", 640, 75, (string?)null, (Uri?)null), (ask.Url, ask.Width, ask.Quality, ask.Format, ask.Remote));
        Assert.Equal("\"w\" parameter (width) of 641 is not allowed", Refused(config, "/photo.jpg", "641").Message);
        Assert.Equal(400, Refused(config, "/photo.jpg", "641").Status);
        Assert.Equal("\"w\" parameter (width) is required", Refused(config, "/photo.jpg", null).Message);
        Assert.Equal("\"w\" parameter (width) must be an integer greater than 0", Refused(config, "/photo.jpg", "-640").Message);
        Assert.Equal("\"w\" parameter (width) must be an integer greater than 0", Refused(config, "/photo.jpg", "0").Message);
        Assert.Equal("\"w\" parameter (width) cannot be an array", Assert.Throws<ImageRefusal>(() => config.Check(["/photo.jpg"], ["640", "1080"], [], null)).Message);
        Assert.Equal(50, Ask(config, "/photo.jpg", "640", "50").Quality);
        Assert.Equal("\"q\" parameter (quality) must be an integer between 1 and 100", Refused(config, "/photo.jpg", "640", "101").Message);
        Assert.Equal("\"q\" parameter (quality) must be an integer between 1 and 100", Refused(config, "/photo.jpg", "640", "0").Message);
        Assert.Equal("\"q\" parameter (quality) must be an integer between 1 and 100", Refused(config, "/photo.jpg", "640", "7.5").Message);
    }

    [Fact]
    public void With_qualities_q_must_be_one_of_them_and_a_request_without_q_gets_the_one_closest_to_75()
    {
        var config = Config("""{"sizes":[640],"qualities":[25,50,90]}""");
        Assert.Equal("\"q\" parameter (quality) of 75 is not allowed", Refused(config, "/photo.jpg", "640", "75").Message);
        Assert.Equal(90, Ask(config, "/photo.jpg", "640").Quality);
        Assert.Equal(25, Ask(config, "/photo.jpg", "640", "25").Quality);
    }

    [Fact]
    public void A_url_is_required_and_never_protocol_relative_or_recursive_or_one_that_climbs_out()
    {
        var config = Config("""{"sizes":[640]}""");
        Assert.Equal("\"url\" parameter is required", Refused(config, null, "640").Message);
        Assert.Equal("\"url\" parameter cannot be a protocol-relative URL (//)", Refused(config, "//evil.example/x.jpg", "640").Message);
        Assert.Equal("\"url\" parameter cannot be recursive", Refused(config, "/_vercel/image?url=/a.jpg&w=640", "640").Message);
        Assert.Equal("\"url\" parameter cannot be recursive", Refused(config, "/_next/image?url=/a.jpg", "640").Message);
        Assert.Equal("\"url\" parameter cannot be an array", Assert.Throws<ImageRefusal>(() => config.Check(["/a.jpg", "/b.jpg"], ["640"], [], null)).Message);
        Assert.Equal("\"url\" parameter is too long", Refused(config, "/" + new string('a', 3100), "640").Message);
        // .. however it's written: as it is, percent-encoded once or twice, with an encoded slash.
        foreach (var climbing in new[] { "/assets/../secret.jpg", "/assets/%2e%2e/secret.jpg", "/assets/%252e%252e/secret.jpg", "/assets%2F..%2Fsecret.jpg", "/a\\b.jpg" })
            Assert.Equal("\"url\" parameter is invalid", Refused(config, climbing, "640").Message);
        Assert.Equal("\"url\" parameter is invalid", Refused(config, "ftp://example.com/a.jpg", "640").Message);
        Assert.Equal("\"url\" parameter is invalid", Refused(config, "https://user@example.com/a.jpg", "640").Message);
    }

    [Fact]
    public void Local_patterns_unset_take_every_path_an_empty_list_none_and_a_pattern_its_own()
    {
        Assert.Equal("/any/where.png", Ask(Config("""{"sizes":[640]}"""), "/any/where.png", "640").Url);
        Assert.Equal("\"url\" parameter is not allowed", Refused(Config("""{"sizes":[640],"localPatterns":[]}"""), "/photo.jpg", "640").Message);
        var regex = Config("""{"sizes":[640],"localPatterns":[{"pathname":"^/assets/.*$","search":""}]}""");
        Assert.Equal(640, Ask(regex, "/assets/a/b.jpg", "640").Width);
        Assert.Equal("\"url\" parameter is not allowed", Refused(regex, "/assets/a.jpg?v=2", "640").Message);
        Assert.Equal("\"url\" parameter is not allowed", Refused(regex, "/other/a.jpg", "640").Message);
        var glob = Config("""{"sizes":[640],"localPatterns":[{"pathname":"/img/*.png"}]}""");
        Assert.Equal(640, Ask(glob, "/img/logo.png", "640").Width);
        Assert.Equal("\"url\" parameter is not allowed", Refused(glob, "/img/deep/logo.png", "640").Message);
    }

    [Fact]
    public void Remote_urls_come_only_from_domains_or_remote_patterns()
    {
        var config = Config("""
            {"sizes":[640],"domains":["images.example.com"],
             "remotePatterns":[{"protocol":"https","hostname":"*.cdn.example.net","port":"","pathname":"/photos/**"},
                               {"hostname":"^assets[0-9]\\.example\\.org$","search":"?v=1"}]}
            """);
        Assert.Equal(new Uri("http://images.example.com:8080/a.jpg"), Ask(config, "http://images.example.com:8080/a.jpg", "640").Remote);
        Assert.NotNull(Ask(config, "https://eu.cdn.example.net/photos/2026/a.jpg", "640").Remote);
        Assert.NotNull(Ask(config, "http://assets1.example.org/x.jpg?v=1", "640").Remote);
        foreach (var off in new[]
        {
            "https://evil.example/a.jpg",
            "https://images.example.com.evil.example/a.jpg",
            "http://eu.cdn.example.net/photos/a.jpg",       // the protocol
            "https://eu.cdn.example.net:8443/photos/a.jpg", // the port
            "https://a.b.cdn.example.net/photos/a.jpg",     // * is one label
            "https://eu.cdn.example.net/videos/a.jpg",      // the path
            "http://assets1.example.org/x.jpg",             // the search
            "http://assets12.example.org/x.jpg?v=1",
        })
            Assert.Equal("\"url\" parameter is not allowed", Refused(config, off, "640").Message);
    }

    [Fact]
    public void The_format_is_the_first_of_formats_the_accept_names_itself()
    {
        var config = Config("""{"sizes":[640],"formats":["image/avif","image/webp"]}""");
        Assert.Equal("avif", Ask(config, "/a.jpg", "640", accept: "image/avif,image/webp,*/*").Format);
        Assert.Equal("webp", Ask(config, "/a.jpg", "640", accept: "image/webp,image/apng,*/*;q=0.8").Format);
        Assert.Equal("webp", Ask(config, "/a.jpg", "640", accept: "image/avif;q=0.5,image/webp").Format);
        Assert.Null(Ask(config, "/a.jpg", "640", accept: "*/*").Format);
        Assert.Null(Ask(config, "/a.jpg", "640", accept: "image/avif;q=0").Format);
        Assert.Null(Ask(Config("""{"sizes":[640]}"""), "/a.jpg", "640", accept: "image/webp").Format);
    }
}

/// <summary>Image resizing in the routing: the routes label, a site's own nginx, the edge and the Dockerfile.</summary>
public sealed class ImageRoutingTests
{
    private const string Images = """{"images":{"sizes":[640,1080],"formats":["image/webp"]}}""";

    [Fact]
    public void Images_alone_are_routing_that_travels_with_the_app_and_the_log_says_so()
    {
        var rules = VercelRouting.Parse(Images);
        Assert.True(rules.Any);
        Assert.Equal([640, 1080], rules.Images!.Sizes);
        Assert.Equal("image resizing at /_vercel/image (widths 640, 1080)", rules.Summary);
        Assert.True(ImageResizer.RoutesHaveImages(Images));
        Assert.False(ImageResizer.RoutesHaveImages("""{"cleanUrls":true}"""));
        Assert.False(ImageResizer.RoutesHaveImages(null));

        var dir = Path.Combine(Path.GetTempPath(), "gitberth-images-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "vercel.json"), """{"buildCommand":"npm run build","images":{"sizes":[640]}}""");
            var (json, file) = VercelRouting.ReadFor(dir, "");
            Assert.Equal(("""{"images":{"sizes":[640]}}""", "vercel.json"), (json, file));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_sites_own_nginx_sends_vercel_image_to_the_front_before_any_rule_with_the_config_and_its_port()
    {
        var rules = VercelRouting.Parse("""{"images":{"sizes":[640]},"rewrites":[{"source":"/(.*)","destination":"/index.html"}]}""");
        var conf = NginxRouting.StaticConfig(rules, spaFallback: true);
        var marker = conf.IndexOf(NginxRouting.ImagesMarker, StringComparison.Ordinal);
        Assert.True(marker > 0);
        // Its rewrite comes before the chain's first directive, so no rule of the site's takes /_vercel/image.
        Assert.True(marker < conf.IndexOf("set $gb_p $request_uri;", StringComparison.Ordinal));
        Assert.Contains("if ($request_uri ~ \"^/_vercel/image(?:\\\\?|$)\") { rewrite ^ /.gitberth-image last; }", conf);
        Assert.Contains("include " + NginxRouting.ResolverFile + ";", conf);
        Assert.Contains("set $gb_img \"http://images.gitberth.internal:8080\";", conf);
        Assert.Contains("proxy_pass $gb_img/_vercel/image$is_args$args;", conf);
        Assert.Contains($"proxy_set_header X-Gitberth-Images \"{rules.Images!.Header}\";", conf);
        Assert.Contains("proxy_set_header X-Gitberth-Port $server_port;", conf);
        Assert.Contains("proxy_set_header Cookie \"\";", conf);
        Assert.Contains("proxy_set_header Authorization \"\";", conf);
        Assert.Contains("error_page 502 504 = @gb_img_down;", conf);
        Assert.Contains("return 503 \"Image resizing isn't running yet.", conf);
        // Without images, none of it.
        Assert.DoesNotContain("gitberth-image", NginxRouting.StaticConfig(VercelRouting.Parse("""{"cleanUrls":true}"""), spaFallback: false));
    }

    [Fact]
    public void The_edge_answers_vercel_image_on_an_apps_domains_with_its_own_resolver()
    {
        var rules = VercelRouting.Parse(Images);
        var conf = NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", rules), new EdgeSite("blog.example.com", null, "http://gb-blog:3000", VercelRouting.Parse("""{"cleanUrls":true}"""))]);
        var shop = conf[conf.IndexOf("server_name shop.example.com;", StringComparison.Ordinal)..];
        var blog = conf[conf.IndexOf("server_name blog.example.com;", StringComparison.Ordinal)..conf.IndexOf("server_name shop.example.com;", StringComparison.Ordinal)];
        Assert.Contains("location = /.gitberth-image {", shop);
        Assert.True(shop.IndexOf(NginxRouting.ImagesMarker, StringComparison.Ordinal) < shop.IndexOf("set $gb_up ", StringComparison.Ordinal));
        Assert.DoesNotContain("include " + NginxRouting.ResolverFile, conf);
        Assert.DoesNotContain("gitberth-image", blog);
    }

    [Fact]
    public void A_sites_dockerfile_gets_the_resolver_from_the_containers_own_dns_for_images()
    {
        var rules = VercelRouting.Parse(Images);
        var dockerfile = DockerfileTemplates.WithRouting(DockerfileTemplates.Static(""), rules)!;
        Assert.Contains("ENV NGINX_ENTRYPOINT_LOCAL_RESOLVERS=1\n", dockerfile);
        Assert.Contains("COPY <<'EOF' /etc/nginx/templates/gitberth-resolver.inc.template\nresolver ${NGINX_LOCAL_RESOLVERS} ipv6=off valid=10s;\nEOF\n", dockerfile);
        Assert.Contains("COPY <<'EOF' /etc/nginx/conf.d/gitberth-resolver.inc\nresolver 127.0.0.11 ipv6=off valid=10s;\nEOF\nRUN nginx -t", dockerfile);
        Assert.Contains(NginxRouting.ImagesMarker, dockerfile);
        Assert.DoesNotContain("gitberth-resolver", DockerfileTemplates.WithRouting(DockerfileTemplates.Static(""), VercelRouting.Parse("""{"cleanUrls":true}"""))!);
        // The functions' start script writes it too (its CMD isn't nginx's, so nginx's entrypoint doesn't).
        Assert.Contains("/etc/nginx/conf.d/gitberth-resolver.inc", FunctionsRuntime.Start);
    }

    [Fact]
    public void A_long_config_goes_in_parts_nginx_reads_and_the_front_puts_them_together()
    {
        // 50 remote patterns: about 4.7 KB of JSON, 6.3 KB in base64. nginx reads no word of its configuration longer than
        // 4 KB ("too long parameter"), so one header with all of it would fail the site's build (and the edge's reload).
        var patterns = string.Join(",", Enumerable.Range(0, 50).Select(n => $"{{\"protocol\":\"https\",\"hostname\":\"images{n}.example.com\",\"pathname\":\"/photos/{n}/**\",\"search\":\"\"}}"));
        var rules = VercelRouting.Parse("{\"images\":{\"sizes\":[640,1080],\"remotePatterns\":[" + patterns + "]}}");
        Assert.True(rules.Images!.Header.Length > 4096, rules.Images.Header.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var conf in new[] { NginxRouting.StaticConfig(rules, spaFallback: false), NginxRouting.EdgeConfig([new EdgeSite("shop.example.com", null, "http://gb-shop:3000", rules)]) })
        {
            Assert.All(conf.Split('\n'), line => Assert.True(line.Length < 4000, line[..Math.Min(line.Length, 60)]));
            var headers = new HeaderDictionary();
            foreach (var line in conf.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("proxy_set_header X-Gitberth-Images", StringComparison.Ordinal)))
                headers[line.Split(' ')[1]] = line.Split(' ')[2].TrimEnd(';').Trim('"');
            Assert.Equal(["X-Gitberth-Images", "X-Gitberth-Images-2", "X-Gitberth-Images-3"], headers.Keys);
            Assert.Equal(rules.Images.ToJson(), ImageConfig.FromHeader(ImageFront.ConfigOf(headers))!.ToJson());
        }
    }

    [Fact]
    public void Images_too_big_to_go_with_each_request_are_skipped()
    {
        var domains = string.Join(",", Enumerable.Range(0, 50).Select(n => $"\"{new string('a', 60)}{n}.example.com\""));
        var patterns = string.Join(",", Enumerable.Range(0, 50).Select(n => $"{{\"hostname\":\"{new string('b', 60)}{n}.example.com\",\"pathname\":\"/{new string('c', 60)}/**\"}}"));
        var rules = VercelRouting.Parse("{\"images\":{\"sizes\":[640],\"domains\":[" + domains + "],\"remotePatterns\":[" + patterns + "]}}");
        Assert.Null(rules.Images);
        Assert.Contains("Skipped: images: it's longer than 8 KB once checked, more than goes with each request to Gitberth's image resizing.", rules.Skipped);
    }
}

/// <summary>
/// A tiny HTTP server on a loopback address of the test's own: each request's line and headers are kept, and the test
/// says what it answers.
/// </summary>
internal sealed class TinyServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly Func<string, IReadOnlyDictionary<string, string>, (int Status, string? Type, string Headers, byte[] Body)> _answer;

    public ConcurrentQueue<(string Path, IReadOnlyDictionary<string, string> Headers)> Seen { get; } = new();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public TinyServer(Func<string, IReadOnlyDictionary<string, string>, (int Status, string? Type, string Headers, byte[] Body)> answer, string address = "127.0.0.1")
    {
        _answer = answer;
        _listener = new TcpListener(IPAddress.Parse(address), 0);
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var head = new StringBuilder();
                    var one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1) head.Append((char)one[0]);
                    var lines = head.ToString().Split("\r\n");
                    var path = lines[0].Split(' ')[1];
                    var headers = lines.Skip(1).Where(l => l.Contains(':')).ToDictionary(l => l[..l.IndexOf(':')].Trim().ToLowerInvariant(), l => l[(l.IndexOf(':') + 1)..].Trim());
                    Seen.Enqueue((path, headers));
                    var (status, type, extra, body) = _answer(path, headers);
                    var response = $"HTTP/1.1 {status} X\r\n" + (type is null ? "" : $"Content-Type: {type}\r\n") + extra
                        + (extra.Contains("Content-Length", StringComparison.Ordinal) ? "" : $"Content-Length: {body.Length}\r\n") + "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    await stream.WriteAsync(body);
                    // A server that sends part of its answer and then nothing (X-Stall), until the test is done with it.
                    if (extra.Contains("X-Stall", StringComparison.Ordinal))
                    {
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token); }
                        catch (OperationCanceledException) { }
                    }
                }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _loop; }
        catch (Exception) { }
        _stop.Dispose();
    }
}

/// <summary>
/// Gitberth's image front: an absolute URL's image only from public addresses (also after DNS answers and redirects), a
/// site's own from whoever asked, imgproxy given only what the front holds, and Vercel's headers.
/// </summary>
public sealed class ImageFrontTests : IAsyncDisposable
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, .. Encoding.ASCII.GetBytes("a photo of the harbor")];
    private static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    private readonly TinyServer _site;
    private readonly Dictionary<string, IPAddress[]> _dns = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IPEndPoint> _connected = [];

    public ImageFrontTests()
    {
        _site = new TinyServer((path, _) => path switch
        {
            "/photo.jpg" or "/b.jpg" => (200, "image/jpeg", "Cache-Control: public, max-age=600\r\n", Jpeg),
            "/logo.svg" => (200, "image/svg+xml", "", Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")),
            "/page.html" => (200, "text/html", "", Encoding.UTF8.GetBytes("<!doctype html><p>hi</p>")),
            "/to-b" => (301, null, "Location: /b.jpg\r\n", []),
            "/to-inside" => (302, null, "Location: http://inside.example/x.jpg\r\n", []),
            "/to-metadata" => (302, null, "Location: http://169.254.169.254/latest/meta-data/\r\n", []),
            "/loop" => (302, null, "Location: /loop\r\n", []),
            "/huge.jpg" => (200, "image/jpeg", "Content-Length: 22000000\r\n", Jpeg),
            "/slow.jpg" => (200, "image/jpeg", "Content-Length: 4096\r\nX-Stall: 1\r\n", Jpeg),
            _ => (404, "text/plain", "", Encoding.UTF8.GetBytes("Not Found")),
        });
        _dns["cdn.example"] = [Public];
        _dns["inside.example"] = [IPAddress.Parse("10.1.2.3")];
        _dns["mixed.example"] = [Public, IPAddress.Parse("192.168.1.10")];
    }

    public async ValueTask DisposeAsync() => await _site.DisposeAsync();

    // The public address goes to the test's server on loopback; nothing else is ever connected to.
    private SourceFetcher Fetcher(TimeSpan? timeout = null) => new(
        (host, _) => Task.FromResult(_dns.TryGetValue(host, out var found) ? found : []),
        async (endPoint, ct) =>
        {
            lock (_connected) _connected.Add(endPoint);
            var to = endPoint.Address.Equals(Public) ? new IPEndPoint(IPAddress.Loopback, _site.Port) : endPoint;
            var socket = new Socket(to.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(to, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }, timeout);

    [Fact]
    public async Task A_name_that_resolves_to_a_private_address_is_never_fetched()
    {
        using var fetcher = Fetcher();
        var refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.RemoteAsync(new Uri("http://inside.example/a.jpg"), CancellationToken.None));
        Assert.Equal((400, "\"url\" parameter is not allowed"), (refused.Status, refused.Message));
        refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.RemoteAsync(new Uri("http://mixed.example/a.jpg"), CancellationToken.None));
        Assert.Equal(400, refused.Status);
        refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.RemoteAsync(new Uri("http://127.0.0.1:9/a.jpg"), CancellationToken.None));
        Assert.Equal(400, refused.Status);
        Assert.Empty(_connected);
    }

    [Fact]
    public async Task A_redirect_to_a_private_address_is_never_followed()
    {
        using var fetcher = Fetcher();
        var refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.RemoteAsync(new Uri("http://cdn.example/to-inside"), CancellationToken.None));
        Assert.Equal((400, "\"url\" parameter is not allowed"), (refused.Status, refused.Message));
        refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.RemoteAsync(new Uri("http://cdn.example/to-metadata"), CancellationToken.None));
        Assert.Equal(400, refused.Status);
        // Only the public address was ever connected to.
        Assert.All(_connected, e => Assert.Equal(Public, e.Address));
        refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.RemoteAsync(new Uri("http://cdn.example/loop"), CancellationToken.None));
        Assert.Equal(508, refused.Status);
    }

    [Fact]
    public async Task A_public_image_comes_through_its_redirects_from_the_address_that_was_checked()
    {
        using var fetcher = Fetcher();
        var image = await fetcher.RemoteAsync(new Uri("http://cdn.example/to-b"), CancellationToken.None);
        Assert.Equal(Jpeg, image.Bytes);
        Assert.Equal(("image/jpeg", 600), (image.ContentType, image.MaxAge));
        Assert.Equal(["/to-b", "/b.jpg"], _site.Seen.Select(s => s.Path));
        Assert.Equal("cdn.example", _site.Seen.Last().Headers["host"]);
        var refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.RemoteAsync(new Uri("http://cdn.example/huge.jpg"), CancellationToken.None));
        Assert.Equal(413, refused.Status);
    }

    [Fact]
    public async Task A_fetch_that_stalls_partway_through_its_image_ends_in_time()
    {
        // The headers come at once and part of the image, then nothing: the whole fetch has its time, not only the headers.
        using var fetcher = Fetcher(TimeSpan.FromMilliseconds(400));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.RemoteAsync(new Uri("http://cdn.example/slow.jpg"), CancellationToken.None));
        Assert.Equal((504, "\"url\" parameter is valid but upstream response timed out"), (refused.Status, refused.Message));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        refused = await Assert.ThrowsAsync<ImageRefusal>(() => fetcher.LocalAsync(IPAddress.Loopback, _site.Port, "shop.example.com", "/slow.jpg", CancellationToken.None));
        Assert.Equal(504, refused.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), watch.Elapsed.ToString());
    }

    private sealed class Processor(Func<ImageFront> front) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<byte[]> Sources { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            // The source is the front's own held image: fetched from it as imgproxy would.
            var encoded = path.Split('/').Last().Split('.')[0].Replace('-', '+').Replace('_', '/');
            var source = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=')));
            Assert.StartsWith(ImageResizer.FrontUrl + ImageFrontServer.SourcePath, source);
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = new Uri(source).AbsolutePath;
            context.Response.Body = new MemoryStream();
            await front().HandleAsync(context);
            Assert.Equal(200, context.Response.StatusCode);
            Sources.Add(((MemoryStream)context.Response.Body).ToArray());
            var webp = path.EndsWith(".webp", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.ASCII.GetBytes(webp ? "RIFF0000WEBPresized" : "resized"))
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(webp ? "image/webp" : "image/jpeg") },
                },
            };
        }
    }

    private (ImageFront Front, Processor Processor) Front(TimeSpan? fetch = null)
    {
        ImageFront? front = null;
        var processor = new Processor(() => front!);
        front = new ImageFront(Fetcher(fetch), new HttpClient(processor) { BaseAddress = new Uri(ImageResizer.ProcessorUrl) }, ImageResizer.FrontUrl, NullLogger.Instance);
        return (front, processor);
    }

    private static ImageConfig Config(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ImageConfig.Parse(doc.RootElement, [])!;
    }

    private async Task<DefaultHttpContext> CallAsync(ImageFront front, string query, ImageConfig? config, string accept = "image/webp,*/*", string from = "127.0.0.1", int? port = null,
        string? ifNoneMatch = null, string host = "shop.example.com")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/_vercel/image";
        context.Request.QueryString = new QueryString(query);
        context.Request.Host = new HostString(host);
        context.Request.Headers.Accept = accept;
        if (config is not null) context.Request.Headers[ImageFrontServer.ConfigHeader] = config.Header;
        context.Request.Headers[ImageFrontServer.PortHeader] = (port ?? _site.Port).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (ifNoneMatch is not null) context.Request.Headers.IfNoneMatch = ifNoneMatch;
        context.Connection.RemoteIpAddress = IPAddress.Parse(from);
        context.Response.Body = new MemoryStream();
        await front.HandleAsync(context);
        return context;
    }

    private static string Body(DefaultHttpContext context) => Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    [Fact]
    public async Task A_sites_own_image_is_fetched_back_from_whoever_asked_resized_by_imgproxy_and_kept()
    {
        var (front, processor) = Front();
        using var _ = front;
        var config = Config("""{"sizes":[640,1080],"formats":["image/webp"]}""");
        var context = await CallAsync(front, "?url=%2Fphoto.jpg&w=640", config);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("image/webp", context.Response.ContentType);
        Assert.Equal("RIFF0000WEBPresized", Body(context));
        var h = context.Response.Headers;
        // max-age: the image's own 600 seconds, more than minimumCacheTTL's 60.
        Assert.Equal("public, max-age=600, must-revalidate", h.CacheControl.ToString());
        Assert.Equal("Accept", h.Vary.ToString());
        Assert.Equal("script-src 'none'; frame-src 'none'; sandbox; frame-ancestors 'none'", h.ContentSecurityPolicy.ToString());
        Assert.Equal("attachment; filename=\"photo.webp\"", h.ContentDisposition.ToString());
        Assert.Equal("nosniff", h.XContentTypeOptions.ToString());
        Assert.Equal("MISS", h["X-Gitberth-Cache"].ToString());
        // Fetched from the sender, with the request's Host; imgproxy got it from the front, to fit 640 wide at 75, as WebP.
        Assert.Equal(("/photo.jpg", "shop.example.com"), (_site.Seen.Single().Path, _site.Seen.Single().Headers["host"]));
        Assert.Matches("^/insecure/rs:fit:640:0:0/q:75/[A-Za-z0-9_-]+\\.webp$", processor.Paths.Single());
        Assert.Equal(Jpeg, processor.Sources.Single());

        // Again: from what was kept, with the same ETag; If-None-Match gets 304.
        var again = await CallAsync(front, "?url=%2Fphoto.jpg&w=640", config);
        Assert.Equal(("HIT", 200), (again.Response.Headers["X-Gitberth-Cache"].ToString(), again.Response.StatusCode));
        Assert.Single(processor.Paths);
        var etag = again.Response.Headers.ETag.ToString();
        Assert.Equal(304, (await CallAsync(front, "?url=%2Fphoto.jpg&w=640", config, ifNoneMatch: etag)).Response.StatusCode);

        // Without WebP in the Accept: its own format, kept apart.
        var jpeg = await CallAsync(front, "?url=/photo.jpg&w=640&q=50", config, accept: "*/*");
        Assert.Equal(("image/jpeg", "attachment; filename=\"photo.jpg\""), (jpeg.Response.ContentType, jpeg.Response.Headers.ContentDisposition.ToString()));
        Assert.Matches("^/insecure/rs:fit:640:0:0/q:50/[A-Za-z0-9_-]+$", processor.Paths.Last());
    }

    [Fact]
    public async Task Another_senders_answer_is_never_served_for_a_sites_own_image()
    {
        // A container on Gitberth's network that sends the front a request of its own gets its own image back, which is
        // never kept for the site's visitors (the key says whose it is).
        await using var forger = new TinyServer((_, _) => (200, "image/jpeg", "", [0xFF, 0xD8, 0xFF, 0xE1, .. Encoding.ASCII.GetBytes("forged")]), "127.0.0.2");
        var (front, processor) = Front();
        using var _ = front;
        var config = Config("""{"sizes":[640]}""");
        Assert.Equal(200, (await CallAsync(front, "?url=/photo.jpg&w=640", config, from: "127.0.0.2", port: forger.Port)).Response.StatusCode);
        var real = await CallAsync(front, "?url=/photo.jpg&w=640", config);
        Assert.Equal("MISS", real.Response.Headers["X-Gitberth-Cache"].ToString());
        Assert.Equal(Jpeg, processor.Sources.Last());
        Assert.Single(forger.Seen);
    }

    [Fact]
    public async Task Requests_the_checks_refuse_answer_400_with_vercels_words()
    {
        var (front, processor) = Front();
        using var _ = front;
        var config = Config("""{"sizes":[640],"domains":["cdn.example"]}""");
        var wide = await CallAsync(front, "?url=/photo.jpg&w=641", config);
        Assert.Equal((400, "\"w\" parameter (width) of 641 is not allowed"), (wide.Response.StatusCode, Body(wide)));
        Assert.Equal("no-store", wide.Response.Headers.CacheControl.ToString());
        var off = await CallAsync(front, "?url=https%3A%2F%2Fevil.example%2Fa.jpg&w=640", config);
        Assert.Equal((400, "\"url\" parameter is not allowed"), (off.Response.StatusCode, Body(off)));
        var html = await CallAsync(front, "?url=/page.html&w=640", config);
        Assert.Equal((400, "The requested resource isn't a valid image."), (html.Response.StatusCode, Body(html)));
        var missing = await CallAsync(front, "?url=/nothing.jpg&w=640", config);
        Assert.Equal((404, "\"url\" parameter is valid but upstream response is invalid"), (missing.Response.StatusCode, Body(missing)));
        // Without the config (not sent by Gitberth's nginx): there's no /_vercel/image.
        Assert.Equal(404, (await CallAsync(front, "?url=/photo.jpg&w=640", null)).Response.StatusCode);
        Assert.Empty(processor.Paths);
    }

    [Fact]
    public async Task An_svg_is_refused_unless_dangerously_allowed_and_then_served_as_it_is_with_the_policy()
    {
        var (front, processor) = Front();
        using var _ = front;
        var refused = await CallAsync(front, "?url=/logo.svg&w=640", Config("""{"sizes":[640]}"""));
        Assert.Equal((400, "\"url\" parameter is valid but image type is not allowed"), (refused.Response.StatusCode, Body(refused)));
        var allowed = Config("""{"sizes":[640],"dangerouslyAllowSVG":true,"contentSecurityPolicy":"default-src 'none'; sandbox;","contentDispositionType":"inline"}""");
        var svg = await CallAsync(front, "?url=/logo.svg&w=640", allowed);
        Assert.Equal((200, "image/svg+xml"), (svg.Response.StatusCode, svg.Response.ContentType));
        Assert.StartsWith("<svg", Body(svg));
        Assert.Equal("default-src 'none'; sandbox; frame-ancestors 'none'", svg.Response.Headers.ContentSecurityPolicy.ToString());
        Assert.Equal("inline; filename=\"logo.svg\"", svg.Response.Headers.ContentDisposition.ToString());
        Assert.Empty(processor.Paths);
        // Kept for the site that allows it, never served to one that doesn't.
        var other = await CallAsync(front, "?url=/logo.svg&w=640", Config("""{"sizes":[640]}"""));
        Assert.Equal(400, other.Response.StatusCode);
    }

    // ---- One sender's requests and everyone else's (the security review of phase A, 2026-12-20) ----

    // Images that come in part and then nothing (until the server's stopped): each holds its turn for the whole fetch time.
    private static TinyServer Dripping() => new((_, _) => (200, "image/jpeg", "Content-Length: 4096\r\nX-Stall: 1\r\n", Jpeg));

    [Fact]
    public async Task One_sites_images_that_drip_in_never_hold_up_another_sites()
    {
        // One site's visitors kept six requests whose images drip in, and every other site's /_vercel/image waited behind them.
        var (front, _) = Front(TimeSpan.FromSeconds(4));
        using var _ = front;
        var config = Config("""{"sizes":[640],"domains":["cdn.example"]}""");
        var slow = Dripping();
        try
        {
            var dripping = Enumerable.Range(0, ImageFront.AtOnce).Select(_ => CallAsync(front, "?url=%2Fslow.jpg&w=640", config, port: slow.Port)).ToList();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (slow.Seen.IsEmpty && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
            await Task.Delay(200);
            // Another site from the same address, and another address: each answered at once.
            watch.Restart();
            Assert.Equal(200, (await CallAsync(front, "?url=%2Fphoto.jpg&w=640", config, host: "harbor.example.com")).Response.StatusCode);
            Assert.Equal(200, (await CallAsync(front, "?url=http%3A%2F%2Fcdn.example%2Fphoto.jpg&w=640", config, from: "127.0.0.3")).Response.StatusCode);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
            // Two of the dripping ones were fetched at once; the others wait their sender's turn.
            Assert.Equal(2, slow.Seen.Count);
            await slow.DisposeAsync();
            slow = null;
            await Task.WhenAll(dripping);
        }
        finally
        {
            if (slow is not null) await slow.DisposeAsync();
        }
    }

    [Fact]
    public async Task One_address_gets_some_of_the_turns_whatever_sites_it_names()
    {
        // A container on Gitberth's network can name any site in Host: its address is a sender too.
        var (front, _) = Front(TimeSpan.FromSeconds(4));
        using var _ = front;
        var config = Config("""{"sizes":[640],"domains":["cdn.example"]}""");
        var slow = Dripping();
        try
        {
            var dripping = Enumerable.Range(0, ImageFront.AtOnce).Select(i => CallAsync(front, "?url=%2Fslow.jpg&w=640", config, port: slow.Port, host: $"site{i}.example.com")).ToList();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (slow.Seen.IsEmpty && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
            await Task.Delay(200);
            watch.Restart();
            Assert.Equal(200, (await CallAsync(front, "?url=http%3A%2F%2Fcdn.example%2Fphoto.jpg&w=640", config, from: "127.0.0.3")).Response.StatusCode);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
            Assert.Equal(4, slow.Seen.Count);
            await slow.DisposeAsync();
            slow = null;
            await Task.WhenAll(dripping);
        }
        finally
        {
            if (slow is not null) await slow.DisposeAsync();
        }
    }

    // imgproxy as a test plays it: each answer takes a while, and how many it's working on at once is counted.
    private sealed class Counting(Func<HttpResponseMessage> answer, TimeSpan takes) : HttpMessageHandler
    {
        private int _now;
        public int Most;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _now);
            lock (this) Most = Math.Max(Most, now);
            try
            {
                await Task.Delay(takes, ct);
                return answer();
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }
    }

    // A body of zeros, read as it comes, with no length said.
    private sealed class Zeros(long length) : Stream
    {
        private long _left = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, _left);
            Array.Clear(buffer, offset, n);
            _left -= n;
            return n;
        }
    }

    [Fact]
    public async Task One_senders_avif_encodes_go_one_at_a_time_and_imgproxys_answer_is_read_up_to_a_limit()
    {
        var config = Config("""{"sizes":[640,1080],"formats":["image/avif"]}""");
        var avif = new Counting(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("avif"u8.ToArray()) { Headers = { ContentType = new("image/avif") } } },
            TimeSpan.FromMilliseconds(300));
        using (var front = new ImageFront(Fetcher(), new HttpClient(avif) { BaseAddress = new Uri(ImageResizer.ProcessorUrl) }, ImageResizer.FrontUrl, NullLogger.Instance))
        {
            // AVIF, the slowest to make: one sender's never take both of imgproxy's workers.
            var both = await Task.WhenAll(CallAsync(front, "?url=%2Fphoto.jpg&w=640", config, accept: "image/avif"), CallAsync(front, "?url=%2Fphoto.jpg&w=1080", config, accept: "image/avif"));
            Assert.All(both, c => Assert.Equal((200, "image/avif"), (c.Response.StatusCode, c.Response.ContentType)));
            Assert.Equal(1, avif.Most);
        }

        // An answer bigger than any image it makes is refused, said or not.
        foreach (var big in new Func<HttpContent>[]
        {
            () => new ByteArrayContent("small"u8.ToArray()) { Headers = { ContentType = new("image/webp"), ContentLength = 25_000_000 } },
            () => new StreamContent(new Zeros(21L * 1024 * 1024)) { Headers = { ContentType = new("image/webp") } },
        })
        {
            var huge = new Counting(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = big() }, TimeSpan.Zero);
            using var front = new ImageFront(Fetcher(), new HttpClient(huge) { BaseAddress = new Uri(ImageResizer.ProcessorUrl) }, ImageResizer.FrontUrl, NullLogger.Instance);
            var context = await CallAsync(front, "?url=%2Fphoto.jpg&w=640", Config("""{"sizes":[640]}"""));
            Assert.Equal((502, "Gitberth's image resizing couldn't resize the image."), (context.Response.StatusCode, Body(context)));
        }
    }

    [Fact]
    public void Image_types_are_told_by_their_first_bytes()
    {
        Assert.Equal("image/jpeg", ImageFront.Sniff(Jpeg));
        Assert.Equal("image/png", ImageFront.Sniff([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]));
        Assert.Equal("image/webp", ImageFront.Sniff(Encoding.ASCII.GetBytes("RIFF1234WEBPVP8 ")));
        Assert.Equal("image/avif", ImageFront.Sniff([0, 0, 0, 0x1C, .. Encoding.ASCII.GetBytes("ftypavif")]));
        Assert.Equal("image/gif", ImageFront.Sniff(Encoding.ASCII.GetBytes("GIF89a....")));
        Assert.Equal("image/svg+xml", ImageFront.Sniff(Encoding.UTF8.GetBytes("﻿ <?xml version=\"1.0\"?>\n<svg></svg>")));
        Assert.Null(ImageFront.Sniff(Encoding.UTF8.GetBytes("<!doctype html>")));
        Assert.Equal("photo.webp", ImageFront.FileName("/img/photo.jpg?v=2", "webp"));
        Assert.Equal("my_photo.jpg", ImageFront.FileName("https://cdn.example/a/my%20photo.png", "jpg"));
        Assert.Equal("image.png", ImageFront.FileName("/", "png"));
    }
}

/// <summary>The image helpers: made as they should be, made again when they aren't, removed when nothing needs them.</summary>
public sealed class ImageResizerTests
{
    private readonly StandInDocker _docker = new();
    private readonly HeldTime _time = new();
    private readonly ImageResizer _resizer;

    private sealed class HeldTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public ImageResizerTests()
    {
        var options = new GitberthOptions { DataDir = Path.GetTempPath(), OwnContainer = "gitberth" };
        // Gitberth's network is there; imgproxy's image is pulled once.
        var pulled = false;
        _docker.Answers = a => a switch
        {
            ["network", "inspect", ..] => new ProcessResult(0, "gitberth\n", ""),
            ["image", "inspect", "--format", "{{.Id}}", ImageResizer.ProcessorImage] => pulled ? new ProcessResult(0, "sha256:1\n", "") : new ProcessResult(1, "", "No such image"),
            ["pull", ..] => (pulled = true) ? new ProcessResult(0, "", "") : null,
            _ => null,
        };
        var cli = new DockerCli(options) { Runner = _docker.RunAsync };
        _resizer = new ImageResizer(cli, options, new SelfContainer(cli, options, NullLogger<SelfContainer>.Instance), NullLogger<ImageResizer>.Instance, time: _time);
    }

    private IReadOnlyList<string> RunOf(string name) => _docker.Runs.Last(r => r.Args.Contains(name)).Args;

    [Fact]
    public async Task Both_helpers_are_made_locked_down_on_gitberths_network_and_imgproxy_fetches_only_from_the_front()
    {
        await _resizer.EnsureAsync();
        var imgproxy = RunOf(ImageResizer.ProcessorContainer);
        Assert.Equal(ImageResizer.ProcessorImage, imgproxy[^1]);
        Assert.Equal(1, _docker.Count(a => a is ["pull", ..]));
        foreach (var expected in new[]
        {
            "--network-alias imgproxy.gitberth.internal", "--user 65534:65534", "--read-only", "--cap-drop ALL", "--security-opt no-new-privileges",
            "--memory 768m", "--label gitberth.helper=imgproxy", "-e IMGPROXY_ALLOWED_SOURCES=http://images.gitberth.internal:8080/_source/",
            "-e IMGPROXY_ALLOW_LOOPBACK_SOURCE_ADDRESSES=false", "-e IMGPROXY_ALLOW_LINK_LOCAL_SOURCE_ADDRESSES=false", "-e IMGPROXY_MAX_SRC_RESOLUTION=40",
            "-e IMGPROXY_MAX_SRC_FILE_SIZE=20971520", "-e IMGPROXY_MAX_ANIMATION_FRAMES=100", "-e IMGPROXY_TIMEOUT=30",
        })
            Assert.Contains(expected, string.Join(' ', imgproxy));
        Assert.DoesNotContain("-p", imgproxy);
        var front = string.Join(' ', RunOf(ImageResizer.FrontContainer));
        foreach (var expected in new[]
        {
            "--network-alias images.gitberth.internal", "--user 65534:65534", "--read-only", "--cap-drop ALL", "--pull never",
            "--label gitberth.helper=images", $"--label gitberth.images-image={StandInDocker.OwnImage}",
            "-e GITBERTH_IMAGES_PROCESSOR=http://imgproxy.gitberth.internal:8080", "-e GITBERTH_IMAGES_SELF=http://images.gitberth.internal:8080",
            $"--entrypoint dotnet {StandInDocker.OwnImage} Gitberth.dll --image-front",
        })
            Assert.Contains(expected, front);

        // Again: both are as they should be, so nothing's made.
        var runs = _docker.Runs.Count;
        await _resizer.EnsureAsync();
        Assert.Equal(runs, _docker.Runs.Count);
        // The front on an older image of Gitberth's (an update): made again; a stopped imgproxy is only started.
        _docker.SetLabel(ImageResizer.FrontContainer, ImageResizer.ImageLabel, "sha256:older");
        _docker.Containers[ImageResizer.FrontContainer]["Image"] = "sha256:older";
        _docker.Containers[ImageResizer.FrontContainer]["Config"]!["Image"] = "sha256:older";
        _docker.Containers[ImageResizer.ProcessorContainer]["State"]!["Running"] = false;
        await _resizer.EnsureAsync();
        Assert.Equal(runs + 1, _docker.Runs.Count);
        Assert.Equal(1, _docker.Count(a => a is ["start", ImageResizer.ProcessorContainer]));
    }

    [Fact]
    public async Task The_keeper_keeps_them_while_a_container_has_images_and_removes_them_a_while_after_none_has()
    {
        // Nothing needs them: none is made.
        await _resizer.TidyAsync();
        Assert.Empty(_docker.Runs);
        // An app's container with images: both made.
        var app = StandInDocker.Server("gb-shop");
        app["Config"]!["Labels"]![ImageLabels.Images] = "1";
        _docker.Containers["gb-shop"] = app;
        Assert.True(await _resizer.NeededAsync());
        await _resizer.TidyAsync();
        Assert.True(_docker.Containers.ContainsKey(ImageResizer.FrontContainer) && _docker.Containers.ContainsKey(ImageResizer.ProcessorContainer));
        // The app goes: they stay for a while (a deploy may need them again), then go.
        _docker.Containers.Remove("gb-shop");
        _time.Now += TimeSpan.FromMinutes(5);
        await _resizer.TidyAsync();
        Assert.True(_docker.Containers.ContainsKey(ImageResizer.FrontContainer));
        _time.Now += TimeSpan.FromMinutes(6);
        await _resizer.TidyAsync();
        Assert.False(_docker.Containers.ContainsKey(ImageResizer.FrontContainer) || _docker.Containers.ContainsKey(ImageResizer.ProcessorContainer));
    }

    [Fact]
    public async Task A_container_by_a_helpers_name_that_isnt_gitberths_is_left_alone()
    {
        _docker.Containers[ImageResizer.ProcessorContainer] = StandInDocker.Server(ImageResizer.ProcessorContainer);
        var refused = await Assert.ThrowsAsync<ImageResizerException>(() => _resizer.EnsureAsync());
        Assert.Equal("There's a container called gitberth-imgproxy that isn't Gitberth's image resizer: Gitberth leaves it alone.", refused.Message);
        Assert.Equal(0, _docker.Count(a => a is ["rm", ..]));
    }
}
