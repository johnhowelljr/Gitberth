using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Caching.Memory;

namespace Gitberth.ImageResizing;

/// <summary>
/// Gitberth's image front: what runs in gitberth-images (Gitberth's own image, dotnet Gitberth.dll --image-front). A site's
/// nginx (or, for an app that serves itself, the edge's server for its domain) sends it /_vercel/image with vercel.json's
/// images in a header (<see cref="ConfigHeader"/>); it checks the request as Vercel does (<see cref="ImageConfig.Check"/>),
/// fetches the image itself, has imgproxy resize it (gitberth-imgproxy, which fetches only from here), keeps the answer
/// for minimumCacheTTL and answers with Vercel's headers.
/// <list type="bullet">
/// <item>A path of the site's is fetched back from whoever sent the request (that nginx, or the edge, with the request's
/// Host, so the edge hands it on to the app), on the port it says it was asked on (<see cref="PortHeader"/>). A request
/// that didn't come through Gitberth's nginx can only make it fetch from its own sender.</item>
/// <item>An absolute URL is fetched only from public IPv4 addresses: its name is looked up and every address it gives must
/// be public, and the connection goes to the address checked, never a second look-up; each redirect (3 at most) is
/// checked the same way. 20 MB at most, 7 seconds.</item>
/// <item>SVG (only with dangerouslyAllowSVG), ICO, ICNS, BMP, JPEG XL and HEIC are served as they are, as Next.js does;
/// JPEG, PNG, GIF, WebP, AVIF and TIFF are resized (never wider than they are), in the format the browser's Accept takes of
/// formats, else their own.</item>
/// </list>
/// </summary>
public static class ImageFrontServer
{
    /// <summary>The argument that makes Gitberth.dll the image front.</summary>
    public const string Flag = "--image-front";

    /// <summary>The header with vercel.json's images, checked (<see cref="ImageConfig.Header"/>).</summary>
    public const string ConfigHeader = "X-Gitberth-Images";

    /// <summary>The header with the port the site's nginx (or the edge) was asked on: where the site's own images are fetched back from.</summary>
    public const string PortHeader = "X-Gitberth-Port";

    /// <summary>Where imgproxy is (http://imgproxy.gitberth.internal:8080).</summary>
    public const string ProcessorVariable = "GITBERTH_IMAGES_PROCESSOR";

    /// <summary>Where imgproxy reaches the front (http://images.gitberth.internal:8080).</summary>
    public const string SelfVariable = "GITBERTH_IMAGES_SELF";

    /// <summary>Where the front listens (8080 unless a test says otherwise).</summary>
    public const string PortVariable = "GITBERTH_IMAGES_PORT";

    /// <summary>The path imgproxy fetches an image the front holds for it from.</summary>
    public const string SourcePath = "/_source/";

    /// <summary>
    /// How many connections one address may hold open at once: Gitberth's edge sends every app's images from one address, so
    /// enough for more than one address's turns (<see cref="ImageFront.PerAddress"/> worked on, twice
    /// <see cref="ImageFront.Waiting"/> waiting).
    /// </summary>
    public const int PerAddress = 256;

    /// <summary>The process: runs until it's stopped.</summary>
    public static async Task<int> RunAsync()
    {
        var port = int.TryParse(Environment.GetEnvironmentVariable(PortVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var given) ? given : ImageResizer.FrontPort;
        var processor = Environment.GetEnvironmentVariable(ProcessorVariable) is { Length: > 0 } p ? p : ImageResizer.ProcessorUrl;
        var self = Environment.GetEnvironmentVariable(SelfVariable) is { Length: > 0 } s ? s : ImageResizer.FrontUrl;
        var builder = Builder(port);
        var app = builder.Build();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Gitberth.ImageFront");
        using var front = new ImageFront(new SourceFetcher(), new HttpClient { BaseAddress = new Uri(processor), Timeout = TimeSpan.FromSeconds(40) }, self, log);
        app.Run(front.HandleAsync);
        log.LogInformation("Image front: /_vercel/image on {Port}, imgproxy at {Processor}", port, processor);
        await app.RunAsync();
        return 0;
    }

    /// <summary>
    /// The front's server as it's built: Kestrel on the port (HTTP/1.1, no body, headers up to 64 KiB), with the helpers'
    /// limits (<see cref="Security.AddressConnections.Limits"/>) and <see cref="PerAddress"/> connections at most from one
    /// address.
    /// </summary>
    internal static WebApplicationBuilder Builder(int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Gitberth", LogLevel.Information);
        var connections = new Security.AddressConnections(PerAddress);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 0;
            k.Limits.MaxRequestHeadersTotalSize = 64 * 1024;
            Security.AddressConnections.Limits(k.Limits);
            k.ListenAnyIP(port, l =>
            {
                l.Protocols = HttpProtocols.Http1;
                l.Use(connections.Middleware);
            });
        });
        return builder;
    }
}

/// <summary>An image fetched for resizing: its bytes, the type its server said, and how long its server says to keep it.</summary>
internal sealed record SourceImage(byte[] Bytes, string? ContentType, int MaxAge);

/// <summary>
/// Fetches the images /_vercel/image resizes (<see cref="ImageFrontServer"/>): a site's own from whoever asked, an absolute
/// URL's only from public addresses, checked at connect time on every hop.
/// </summary>
internal sealed class SourceFetcher : IDisposable
{
    /// <summary>The biggest image fetched (Vercel's limit for a source image is in this range; Next.js's is bigger).</summary>
    public const int MaxBytes = 20 * 1024 * 1024;

    /// <summary>How many redirects an absolute URL may take (Next.js's).</summary>
    public const int MaxRedirects = 3;

    /// <summary>How long a fetch may take (Next.js's).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(7);

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _lookup;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> _connect;
    private readonly TimeSpan _timeout;
    private readonly HttpClient _remote;
    private readonly HttpClient _local;

    /// <param name="lookup">The name look-up (the system's resolver, IPv4); a stand-in in tests.</param>
    /// <param name="connect">How a checked address is connected to; a stand-in in tests (to a server on loopback).</param>
    /// <param name="timeout">How long a fetch may take (<see cref="Timeout"/>; shorter in tests).</param>
    public SourceFetcher(Func<string, CancellationToken, Task<IPAddress[]>>? lookup = null, Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? connect = null,
        TimeSpan? timeout = null)
    {
        _lookup = lookup ?? ((host, ct) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct));
        _connect = connect ?? ConnectAsync;
        _timeout = timeout ?? Timeout;
        _remote = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            MaxResponseHeadersLength = 64,
            ConnectCallback = PinnedAsync,
        }) { Timeout = _timeout };
        _local = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            MaxResponseHeadersLength = 64,
            ConnectCallback = (context, ct) => _connect(new IPEndPoint(IPAddress.Parse(context.DnsEndPoint.Host.Trim('[', ']')), context.DnsEndPoint.Port), ct),
        }) { Timeout = _timeout };
    }

    public void Dispose()
    {
        _remote.Dispose();
        _local.Dispose();
    }

    private static async ValueTask<Stream> ConnectAsync(IPEndPoint endPoint, CancellationToken ct)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endPoint, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The connection to an absolute URL's host: its name looked up (an address as it is), every address it gives public
    /// (<see cref="Domains.RewriteTargets.Public"/>: IPv4, none of the private, loopback, link-local, shared, documentation
    /// or reserved blocks), and the first of them connected to. Nothing is looked up again after the check.
    /// </summary>
    private async ValueTask<Stream> PinnedAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        IPAddress[] addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await _lookup(host, ct);
        if (addresses.Length == 0) throw new NotPublicException(host, "it has no address");
        if (addresses.FirstOrDefault(a => !Domains.RewriteTargets.Public(a)) is { } inside)
            throw new NotPublicException(host, $"it leads to {inside}, which isn't a public address");
        return await _connect(new IPEndPoint(addresses[0].IsIPv4MappedToIPv6 ? addresses[0].MapToIPv4() : addresses[0], context.DnsEndPoint.Port), ct);
    }

    /// <summary>A host /_vercel/image won't fetch from: one that leads to an address that isn't public.</summary>
    internal sealed class NotPublicException(string host, string why) : Exception($"{host}: {why}");

    /// <summary>An image of the site's own, from whoever asked for it (<paramref name="from"/>, on <paramref name="port"/>), with the request's Host.</summary>
    /// <exception cref="ImageRefusal">It couldn't be fetched, or isn't there.</exception>
    public async Task<SourceImage> LocalAsync(IPAddress from, int port, string host, string path, CancellationToken ct)
    {
        var address = from.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{from}]" : from.ToString();
        if (!Uri.TryCreate($"http://{address}:{port.ToString(CultureInfo.InvariantCulture)}{path}", UriKind.Absolute, out var uri))
            throw new ImageRefusal(400, "\"url\" parameter is invalid");
        return await InTimeAsync(async limit =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (host.Length > 0) request.Headers.Host = host;
            return await GetAsync(_local, request, limit);
        }, ct);
    }

    /// <summary>An absolute URL's image, through redirects (each checked as the first was).</summary>
    /// <exception cref="ImageRefusal">Its host isn't public (400), too many redirects (508), or it couldn't be fetched.</exception>
    public Task<SourceImage> RemoteAsync(Uri url, CancellationToken ct) => InTimeAsync(limit => FollowAsync(url, limit), ct);

    // A whole fetch (every redirect, and the image to its last byte) within the timeout, not only until the headers come.
    private async Task<SourceImage> InTimeAsync(Func<CancellationToken, Task<SourceImage>> fetch, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        try
        {
            return await fetch(limit.Token);
        }
        catch (Exception ex) when (ex is not ImageRefusal && limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ImageRefusal(504, "\"url\" parameter is valid but upstream response timed out");
        }
    }

    private async Task<SourceImage> FollowAsync(Uri url, CancellationToken ct)
    {
        var current = url;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            HttpResponseMessage response;
            try
            {
                response = await SendAsync(_remote, request, ct);
            }
            catch (HttpRequestException ex) when (ex.InnerException is NotPublicException || ex.InnerException?.InnerException is NotPublicException)
            {
                throw new ImageRefusal(400, "\"url\" parameter is not allowed");
            }
            using (response)
            {
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                {
                    if (hop >= MaxRedirects) throw new ImageRefusal(508, "\"url\" parameter is valid but upstream response is invalid");
                    if (!Uri.TryCreate(current, location, out var next) || next.Scheme is not ("http" or "https") || next.UserInfo.Length > 0)
                        throw new ImageRefusal(400, "\"url\" parameter is not allowed");
                    current = next;
                    continue;
                }
                return await ReadAsync(response, ct);
            }
        }
    }

    private static async Task<SourceImage> GetAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await SendAsync(client, request, ct);
        return await ReadAsync(response, ct);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Accept.ParseAdd("image/*,*/*;q=0.8");
        request.Headers.UserAgent.ParseAdd("Gitberth-Image-Resizing");
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ImageRefusal(504, "\"url\" parameter is valid but upstream response timed out");
        }
        catch (HttpRequestException ex) when (ex.InnerException is not NotPublicException && ex.InnerException?.InnerException is not NotPublicException && !ct.IsCancellationRequested)
        {
            throw new ImageRefusal(502, "\"url\" parameter is valid but upstream response is invalid");
        }
    }

    private static async Task<SourceImage> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is < 200 or > 299) throw new ImageRefusal(status >= 400 ? status : 502, "\"url\" parameter is valid but upstream response is invalid");
        if (response.Content.Headers.ContentLength > MaxBytes) throw TooBig();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        try
        {
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (copy.Length + read > MaxBytes) throw TooBig();
                copy.Write(buffer, 0, read);
            }
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ImageRefusal(504, "\"url\" parameter is valid but upstream response timed out");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested)
        {
            throw new ImageRefusal(502, "\"url\" parameter is valid but upstream response is invalid");
        }
        return new SourceImage(copy.ToArray(), response.Content.Headers.ContentType?.MediaType, MaxAge(response.Headers.CacheControl));
    }

    private static ImageRefusal TooBig() => new(413, $"\"url\" parameter is valid but upstream response is bigger than {MaxBytes / 1024 / 1024} MB");

    // Its server's max-age (s-maxage first), as Next.js reads it; 0 without one.
    private static int MaxAge(CacheControlHeaderValue? cache)
    {
        var age = cache?.SharedMaxAge ?? cache?.MaxAge;
        return age is { } a && a > TimeSpan.Zero ? (int)Math.Min(a.TotalSeconds, ImageConfig.MaxTtl) : 0;
    }
}

/// <summary>The image front's work for one request after its checks (<see cref="ImageFrontServer"/>).</summary>
internal sealed class ImageFront(SourceFetcher fetcher, HttpClient processor, string self, ILogger log) : IDisposable
{
    /// <summary>How many images are fetched and resized at once; the others wait.</summary>
    public const int AtOnce = 6;

    /// <summary>
    /// How many of one sender's requests (the address it comes from and the site it names) are worked on at once, their
    /// checks included: one site's visitors never take every turn (the security review of phase A, 2026-12-20).
    /// </summary>
    public const int PerSender = 2;

    /// <summary>How many of one address's requests are worked on at once, whatever sites they name (a container can name any).</summary>
    public const int PerAddress = 4;

    /// <summary>
    /// How many more of one sender's wait their turn (twice as many of one address's); past them, 503 at once. Enough for a
    /// page of many images on a cold cache, which its site's nginx sends all at once.
    /// </summary>
    public const int Waiting = 64;

    /// <summary>How long a request waits for its turn before it's answered 503.</summary>
    public static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(20);

    /// <summary>How much of resized images is kept in memory.</summary>
    public const long CacheBytes = 128L * 1024 * 1024;

    // The images imgproxy is fetching from here, by a random ID each, only while it does.
    private readonly ConcurrentDictionary<string, SourceImage> _held = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _atOnce = new(AtOnce, AtOnce);
    private readonly Security.KeyedGate _senders = new(PerSender, Waiting, TurnWait);
    private readonly Security.KeyedGate _addresses = new(PerAddress, Waiting * 2, TurnWait);
    // AVIF, the slowest to encode: one at a time for each sender, so one never takes both of imgproxy's workers.
    private readonly Security.KeyedGate _avif = new(1, Waiting, TurnWait);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = CacheBytes });
    // The configs requests came with, read once each (their patterns compiled): a site sends the same one every time.
    private readonly ConcurrentDictionary<string, ImageConfig> _configs = new(StringComparer.Ordinal);

    /// <summary>The cache, in tests.</summary>
    internal MemoryCache Cache => _cache;

    public void Dispose()
    {
        fetcher.Dispose();
        processor.Dispose();
        _cache.Dispose();
        _atOnce.Dispose();
    }

    private sealed record Kept(byte[] Bytes, string ContentType, string Extension, bool Svg, int MaxAge);

    /// <summary>The image types served as they are (Next.js's): never resized.</summary>
    private static readonly HashSet<string> AsTheyAre = new(StringComparer.Ordinal) { "image/svg+xml", "image/x-icon", "image/x-icns", "image/bmp", "image/jxl", "image/heic" };

    /// <summary>The image types imgproxy resizes.</summary>
    private static readonly HashSet<string> Resized = new(StringComparer.Ordinal) { "image/jpeg", "image/png", "image/gif", "image/webp", "image/avif", "image/tiff" };

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var ct = context.RequestAborted;
        if (request.Path.StartsWithSegments("/_source", out var rest))
        {
            await HeldAsync(context, rest.Value?.TrimStart('/') ?? "");
            return;
        }
        if (request.Path != "/_vercel/image")
        {
            await RefuseAsync(context, new ImageRefusal(404, "Not Found"));
            return;
        }
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            await RefuseAsync(context, new ImageRefusal(405, "Method Not Allowed"));
            return;
        }
        try
        {
            var from = context.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip) : IPAddress.Loopback;
            var host = request.Host.Host;
            // Its sender's turn, then its address's: everything below, the checks too, takes one (the security review of phase A).
            var sender = from + "|" + host;
            using var senderTurn = await _senders.EnterAsync(sender, ct) ?? throw Busy();
            using var addressTurn = await _addresses.EnterAsync(from.ToString(), ct) ?? throw Busy();
            var config = ConfigFor(ConfigOf(request.Headers)) ?? throw new ImageRefusal(404, "Not Found");
            var query = request.Query;
            static string[] All(Microsoft.Extensions.Primitives.StringValues values) => values.Select(v => v ?? "").ToArray();
            var ask = config.Check(All(query["url"]), All(query["w"]), All(query["q"]), request.Headers.Accept.ToString());
            var port = int.TryParse(request.Headers[ImageFrontServer.PortHeader].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536 ? p : 80;
            // A site's own image is its sender's: the key says whose, so another sender's answer is never served for it.
            var key = ask.Remote is null
                ? $"L|{from}|{port.ToString(CultureInfo.InvariantCulture)}|{host}|{ask.Url}|{ask.Width}|{ask.Quality}|{ask.Format}"
                : $"R|{ask.Remote.AbsoluteUri}|{ask.Width}|{ask.Quality}|{ask.Format}";
            var hit = _cache.TryGetValue(key, out Kept? kept) && kept is not null;
            if (!hit)
            {
                await _atOnce.WaitAsync(ct);
                try
                {
                    kept = await MakeAsync(config, ask, from, port, host, sender, ct);
                }
                finally
                {
                    _atOnce.Release();
                }
                var ttl = Math.Max(config.MinimumCacheTtl, kept.MaxAge);
                if (ttl > 0) _cache.Set(key, kept, new MemoryCacheEntryOptions { Size = kept.Bytes.Length + 256, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(ttl) });
            }
            // An SVG kept for a site that allows it is never served to one that doesn't.
            if (kept!.Svg && !config.DangerouslyAllowSvg) throw new ImageRefusal(400, "\"url\" parameter is valid but image type is not allowed");
            await AnswerAsync(context, config, ask, kept, hit);
        }
        catch (ImageRefusal refusal)
        {
            await RefuseAsync(context, refusal);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "/_vercel/image failed for {Query}", request.QueryString.Value);
            await RefuseAsync(context, new ImageRefusal(500, "Gitberth's image resizing failed."));
        }
    }

    // A sender that has as many requests waiting as it may, or one whose turn didn't come in time.
    private static ImageRefusal Busy() => new(503, "Too many images are being resized for this site at once: try again in a moment.");

    // A config read before is taken as it was; at most 256 are kept (more: the oldest go all at once).
    private ImageConfig? ConfigFor(string header)
    {
        if (_configs.TryGetValue(header, out var known)) return known;
        if (ImageConfig.FromHeader(header) is not { } config) return null;
        if (_configs.Count >= 256) _configs.Clear();
        _configs[header] = config;
        return config;
    }

    /// <summary>The config's header put together again: X-Gitberth-Images, then X-Gitberth-Images-2… while there's a next one.</summary>
    internal static string ConfigOf(IHeaderDictionary headers)
    {
        var config = new StringBuilder(headers[ImageFrontServer.ConfigHeader].ToString());
        for (var n = 2; n <= 8 && headers.TryGetValue(ImageFrontServer.ConfigHeader + "-" + n.ToString(CultureInfo.InvariantCulture), out var part); n++) config.Append(part.ToString());
        return config.ToString();
    }

    // The image fetched, then served as it is or resized by imgproxy.
    private async Task<Kept> MakeAsync(ImageConfig config, ImageAsk ask, IPAddress from, int port, string host, string sender, CancellationToken ct)
    {
        var source = ask.Remote is { } remote ? await fetcher.RemoteAsync(remote, ct) : await fetcher.LocalAsync(from, port, host, ask.Url, ct);
        var type = Sniff(source.Bytes) ?? (source.ContentType is { } said && said.StartsWith("image/", StringComparison.Ordinal) && !said.Contains(',') ? said : null)
            ?? throw new ImageRefusal(400, "The requested resource isn't a valid image.");
        if (type == "image/svg+xml" && !config.DangerouslyAllowSvg) throw new ImageRefusal(400, "\"url\" parameter is valid but image type is not allowed");
        if (AsTheyAre.Contains(type) || !Resized.Contains(type))
        {
            if (!AsTheyAre.Contains(type)) throw new ImageRefusal(400, "The requested resource isn't a valid image.");
            return new Kept(source.Bytes, type, ExtensionOf(type), type == "image/svg+xml", source.MaxAge);
        }
        // An AVIF it makes (asked for, or the image's own format): one at a time for the sender.
        using var avifTurn = ask.Format == "avif" || ask.Format is null && type == "image/avif" ? await _avif.EnterAsync(sender, ct) ?? throw Busy() : null;
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _held[id] = source with { ContentType = type };
        try
        {
            var path = ProcessorPath(self, id, ask.Width, ask.Quality, ask.Format);
            using var response = await processor.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var words = await ReadCappedAsync(response.Content, 64 * 1024, ct) is { } answered ? Encoding.UTF8.GetString(answered).Trim() : "";
                log.LogWarning("imgproxy answered {Status} for {Url}: {Words}", (int)response.StatusCode, ask.Url, words.Length > 300 ? words[..300] : words);
                throw (int)response.StatusCode == 422
                    ? new ImageRefusal(400, "The requested resource isn't a valid image" + (words.Length is > 0 and < 200 ? $": {words.TrimEnd('.')}." : "."))
                    : new ImageRefusal(502, "Gitberth's image resizing couldn't resize the image.");
            }
            // Never more of its answer than an image it makes can be (an image of 20 MB at most went in).
            var bytes = await ReadCappedAsync(response.Content, SourceFetcher.MaxBytes, ct)
                ?? throw new ImageRefusal(502, "Gitberth's image resizing couldn't resize the image.");
            var made = response.Content.Headers.ContentType?.MediaType ?? (ask.Format is { } f ? "image/" + f : type);
            return new Kept(bytes, made, ExtensionOf(made), false, source.MaxAge);
        }
        catch (HttpRequestException ex)
        {
            log.LogWarning("imgproxy couldn't be reached: {Why}", ex.Message);
            throw new ImageRefusal(502, "Gitberth's image resizing couldn't resize the image.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ImageRefusal(504, "Gitberth's image resizing took too long.");
        }
        finally
        {
            _held.TryRemove(id, out _);
        }
    }

    // A body up to max bytes, said or not (Content-Length); null for a bigger one.
    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, int max, CancellationToken ct)
    {
        if (content.Headers.ContentLength > max) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (copy.Length + read > max) return null;
            copy.Write(buffer, 0, read);
        }
        return copy.ToArray();
    }

    /// <summary>
    /// imgproxy's path for an image the front holds: fit within the width (never wider than it is), the quality, the source
    /// URL in base64url, and the format's extension when one was picked (else the image's own format).
    /// </summary>
    internal static string ProcessorPath(string self, string id, int width, int quality, string? format)
    {
        var source = Convert.ToBase64String(Encoding.UTF8.GetBytes(self.TrimEnd('/') + ImageFrontServer.SourcePath + id)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"/insecure/rs:fit:{width.ToString(CultureInfo.InvariantCulture)}:0:0/q:{quality.ToString(CultureInfo.InvariantCulture)}/{source}{(format is null ? "" : "." + format)}";
    }

    // GET /_source/<id>: an image imgproxy is fetching, while it is.
    private async Task HeldAsync(HttpContext context, string id)
    {
        if (!_held.TryGetValue(id, out var held))
        {
            context.Response.StatusCode = 404;
            return;
        }
        context.Response.ContentType = held.ContentType ?? "application/octet-stream";
        context.Response.ContentLength = held.Bytes.Length;
        await context.Response.Body.WriteAsync(held.Bytes, context.RequestAborted);
    }

    private static async Task AnswerAsync(HttpContext context, ImageConfig config, ImageAsk ask, Kept kept, bool hit)
    {
        var response = context.Response;
        var ttl = Math.Max(config.MinimumCacheTtl, kept.MaxAge);
        var etag = "\"" + Convert.ToBase64String(SHA256.HashData(kept.Bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_')[..27] + "\"";
        response.Headers.CacheControl = $"public, max-age={ttl.ToString(CultureInfo.InvariantCulture)}, must-revalidate";
        response.Headers.Vary = "Accept";
        response.Headers.ETag = etag;
        // The site's policy (Vercel's default without one); an image is never another page's frame, unless it says otherwise.
        var policy = config.SecurityPolicy ?? ImageConfig.DefaultPolicy;
        response.Headers.ContentSecurityPolicy = policy.Contains("frame-ancestors", StringComparison.OrdinalIgnoreCase) ? policy : policy.Trim().TrimEnd(';') + "; frame-ancestors 'none'";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentDisposition = $"{config.ContentDispositionType}; filename=\"{FileName(ask.Url, kept.Extension)}\"";
        response.Headers["X-Gitberth-Cache"] = hit ? "HIT" : "MISS";
        if (context.Request.Headers.IfNoneMatch.ToString().Split(',').Any(t => t.Trim() == etag))
        {
            response.StatusCode = 304;
            return;
        }
        response.StatusCode = 200;
        response.ContentType = kept.ContentType;
        response.ContentLength = kept.Bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method)) await response.Body.WriteAsync(kept.Bytes, context.RequestAborted);
    }

    private static async Task RefuseAsync(HttpContext context, ImageRefusal refusal)
    {
        if (context.Response.HasStarted) return;
        context.Response.StatusCode = refusal.Status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(refusal.Message, context.RequestAborted);
    }

    /// <summary>The answer's file name: the image's own name (its path's last part) with the extension of what's served, in plain characters.</summary>
    internal static string FileName(string url, string extension)
    {
        var path = url.Split('?', 2)[0];
        if (Uri.TryCreate(path, UriKind.Absolute, out var absolute)) path = absolute.AbsolutePath;
        var last = path.Split('/').LastOrDefault(s => s.Length > 0) ?? "image";
        try { last = Uri.UnescapeDataString(last); } catch (UriFormatException) { }
        var dot = last.LastIndexOf('.');
        if (dot > 0) last = last[..dot];
        var name = new string(last.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        if (name.Length == 0) name = "image";
        if (name.Length > 100) name = name[..100];
        return name + "." + extension;
    }

    private static string ExtensionOf(string type) => type switch
    {
        "image/jpeg" => "jpg", "image/svg+xml" => "svg", "image/x-icon" => "ico", "image/x-icns" => "icns",
        _ => type.StartsWith("image/", StringComparison.Ordinal) ? type["image/".Length..] : "bin",
    };

    /// <summary>An image's type from its first bytes, as Next.js tells them; null when they aren't an image it knows.</summary>
    internal static string? Sniff(byte[] b)
    {
        static bool At(byte[] b, int at, params byte[] want) => b.Length >= at + want.Length && b.AsSpan(at, want.Length).SequenceEqual(want);
        static bool Ascii(byte[] b, int at, string text) => At(b, at, Encoding.ASCII.GetBytes(text));
        if (At(b, 0, 0xFF, 0xD8, 0xFF)) return "image/jpeg";
        if (At(b, 0, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)) return "image/png";
        if (Ascii(b, 0, "GIF87a") || Ascii(b, 0, "GIF89a")) return "image/gif";
        if (Ascii(b, 0, "RIFF") && Ascii(b, 8, "WEBP")) return "image/webp";
        if (Ascii(b, 4, "ftyp"))
        {
            if (Ascii(b, 8, "avif") || Ascii(b, 8, "avis")) return "image/avif";
            if (Ascii(b, 8, "heic") || Ascii(b, 8, "heix") || Ascii(b, 8, "mif1") || Ascii(b, 8, "msf1") || Ascii(b, 8, "heim") || Ascii(b, 8, "heis")) return "image/heic";
        }
        if (At(b, 0, 0x49, 0x49, 0x2A, 0x00) || At(b, 0, 0x4D, 0x4D, 0x00, 0x2A)) return "image/tiff";
        if (At(b, 0, 0x00, 0x00, 0x01, 0x00)) return "image/x-icon";
        if (Ascii(b, 0, "icns")) return "image/x-icns";
        if (At(b, 0, 0x42, 0x4D)) return "image/bmp";
        if (At(b, 0, 0xFF, 0x0A) || At(b, 0, 0x00, 0x00, 0x00, 0x0C, 0x4A, 0x58, 0x4C, 0x20, 0x0D, 0x0A, 0x87, 0x0A)) return "image/jxl";
        // SVG: XML or <svg after any byte-order mark and white space.
        var head = Encoding.UTF8.GetString(b, 0, Math.Min(b.Length, 512)).TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)) return "image/svg+xml";
        if (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && Encoding.UTF8.GetString(b, 0, Math.Min(b.Length, 4096)).Contains("<svg", StringComparison.OrdinalIgnoreCase)) return "image/svg+xml";
        return null;
    }
}
