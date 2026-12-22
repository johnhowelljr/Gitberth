using System.Text.Json;

namespace Gitberth.Analytics;

/// <summary>
/// What a request counts as, from its access log line alone: a page view or not, a bot or not, the visitor's browser,
/// operating system and kind of device, where they came from, and the response time's bucket. Plain string tests, so the
/// rules are easy to read (docs/guides/analytics.md lists them).
/// </summary>
public static class Traffic
{
    /// <summary>
    /// Words in a user agent that mark a bot, a crawler, a link preview, a monitor or a script (compared ignoring case). An
    /// empty user agent is a bot too. Short on purpose: the rest of the world's bots mostly say one of these.
    /// </summary>
    public static readonly IReadOnlyList<string> BotWords =
    [
        "bot", "crawl", "spider", "slurp", "facebookexternalhit", "whatsapp", "preview", "headless", "lighthouse", "pingdom",
        "uptime", "monitor", "curl/", "wget/", "python", "go-http-client", "java/", "okhttp", "axios", "node-fetch", "httpclient",
        "libwww", "scrapy", "gitberth",
    ];

    /// <summary>Whether a user agent is a bot's (<see cref="BotWords"/>, or none at all).</summary>
    public static bool IsBot(string userAgent) =>
        string.IsNullOrWhiteSpace(userAgent) || BotWords.Any(w => userAgent.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the request is a browser's prefetch or prerender (Purpose or Sec-Purpose says so): not a visit yet.</summary>
    public static bool IsPrefetch(string purpose) =>
        purpose.Contains("prefetch", StringComparison.OrdinalIgnoreCase) || purpose.Contains("prerender", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A page view: a GET answered 2xx with an HTML page (or 304, a page the browser has already, when the path looks like a
    /// page: no file extension, or .html), not a prefetch, not a bot. Images, scripts, API calls and redirects aren't.
    /// </summary>
    public static bool IsPageView(EdgeLogLine line)
    {
        if (line.Method != "GET" || IsBot(line.UserAgent) || IsPrefetch(line.Purpose)) return false;
        if (line.Status == 304) return line.ContentType.Length == 0 ? LooksLikePage(line.Path) : IsHtml(line.ContentType);
        return line.Status is >= 200 and < 300 && IsHtml(line.ContentType);
    }

    /// <summary>
    /// Where Vercel's analytics script (@vercel/analytics, and the script Gitberth's edge serves in its place) posts a page
    /// view: a single-page app's navigations, which ask the server for no page.
    /// </summary>
    public const string InsightsView = "/_vercel/insights/view";

    /// <summary>
    /// The page a posted view names (its body's "o", the page's address; "r", where the visitor came from), or null when the
    /// line isn't one: another address, not a POST the edge took, a bot's, or a body that doesn't name a page.
    /// </summary>
    public static (string Path, string Referrer)? PostedView(EdgeLogLine line)
    {
        if (line.Method != "POST" || line.Path != InsightsView || line.View is not { Length: > 1 } body || line.Status is < 200 or >= 300 || IsBot(line.UserAgent))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("o", out var page) || page.ValueKind != JsonValueKind.String) return null;
            var address = page.GetString() ?? "";
            string path;
            if (address.StartsWith('/') && !address.StartsWith("//", StringComparison.Ordinal)) path = address.Split('?', '#')[0];
            else if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") path = uri.AbsolutePath;
            else return null;
            var referrer = o.TryGetProperty("r", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
            return (path.Length == 0 ? "/" : path, referrer);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsHtml(string contentType) =>
        contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) || contentType.StartsWith("application/xhtml+xml", StringComparison.OrdinalIgnoreCase);

    // A path with no extension in its last part, or one that ends .html/.htm.
    private static bool LooksLikePage(string path)
    {
        var last = path[(path.LastIndexOf('/') + 1)..];
        var dot = last.LastIndexOf('.');
        return dot < 0 || last[(dot + 1)..].ToLowerInvariant() is "html" or "htm";
    }

    /// <summary>The browser a user agent names, by its own word for itself; "Other" for any other.</summary>
    public static string Browser(string ua)
    {
        if (ua.Contains("Edg/", StringComparison.Ordinal) || ua.Contains("EdgA/", StringComparison.Ordinal) || ua.Contains("EdgiOS/", StringComparison.Ordinal)) return "Edge";
        if (ua.Contains("OPR/", StringComparison.Ordinal) || ua.Contains("Opera", StringComparison.Ordinal)) return "Opera";
        if (ua.Contains("SamsungBrowser/", StringComparison.Ordinal)) return "Samsung Internet";
        if (ua.Contains("Firefox/", StringComparison.Ordinal) || ua.Contains("FxiOS/", StringComparison.Ordinal)) return "Firefox";
        if (ua.Contains("Chrome/", StringComparison.Ordinal) || ua.Contains("CriOS/", StringComparison.Ordinal) || ua.Contains("Chromium/", StringComparison.Ordinal)) return "Chrome";
        if (ua.Contains("Safari/", StringComparison.Ordinal) && ua.Contains("Version/", StringComparison.Ordinal)) return "Safari";
        return "Other";
    }

    /// <summary>The operating system a user agent names; "Other" for any other.</summary>
    public static string OperatingSystem(string ua)
    {
        if (ua.Contains("iPhone", StringComparison.Ordinal) || ua.Contains("iPad", StringComparison.Ordinal) || ua.Contains("iPod", StringComparison.Ordinal)) return "iOS";
        if (ua.Contains("Android", StringComparison.Ordinal)) return "Android";
        if (ua.Contains("Windows", StringComparison.Ordinal)) return "Windows";
        if (ua.Contains("CrOS", StringComparison.Ordinal)) return "ChromeOS";
        if (ua.Contains("Mac OS X", StringComparison.Ordinal) || ua.Contains("Macintosh", StringComparison.Ordinal)) return "macOS";
        if (ua.Contains("Linux", StringComparison.Ordinal)) return "Linux";
        return "Other";
    }

    /// <summary>The kind of device: Tablet, Mobile or Desktop.</summary>
    public static string Device(string ua)
    {
        if (ua.Contains("iPad", StringComparison.Ordinal) || ua.Contains("Tablet", StringComparison.Ordinal)
            || (ua.Contains("Android", StringComparison.Ordinal) && !ua.Contains("Mobile", StringComparison.Ordinal))) return "Tablet";
        if (ua.Contains("Mobi", StringComparison.Ordinal) || ua.Contains("iPhone", StringComparison.Ordinal) || ua.Contains("Android", StringComparison.Ordinal)) return "Mobile";
        return "Desktop";
    }

    /// <summary>
    /// Where a visitor came from: the referrer's host, lower case without "www.", or null when there's none or it's the
    /// site itself (a link from one of its own pages).
    /// </summary>
    public static string? ReferrerHost(string referrer, string host)
    {
        var start = referrer.IndexOf("://", StringComparison.Ordinal);
        if (start <= 0) return null;
        var rest = referrer[(start + 3)..];
        var end = rest.IndexOfAny(['/', ':']);
        var name = (end < 0 ? rest : rest[..end]).ToLowerInvariant();
        if (name.Length == 0 || name.Length > 253) return null;
        static string Bare(string h) => h.StartsWith("www.", StringComparison.Ordinal) ? h[4..] : h;
        return Bare(name) == Bare(host.ToLowerInvariant()) ? null : Bare(name);
    }

    /// <summary>The response time buckets' upper ends, in milliseconds; the last bucket takes everything above the last end.</summary>
    public static readonly IReadOnlyList<int> Buckets = [10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 10000, 30000];

    /// <summary>How many buckets a histogram has: one per end, and one above them.</summary>
    public static int BucketCount => Buckets.Count + 1;

    /// <summary>The bucket a response time falls in.</summary>
    public static int BucketOf(double ms)
    {
        for (var i = 0; i < Buckets.Count; i++)
            if (ms <= Buckets[i]) return i;
        return Buckets.Count;
    }

    /// <summary>
    /// A percentile (0.5, 0.95) of the response times in a histogram, in milliseconds: found in its bucket, and placed in it
    /// as if the bucket's times were spread evenly. Null for an empty histogram; the last bucket's lower end for one there.
    /// </summary>
    public static double? Percentile(IReadOnlyList<long> histogram, double p)
    {
        var total = histogram.Sum();
        if (total == 0) return null;
        var target = p * total;
        long seen = 0;
        for (var i = 0; i < histogram.Count; i++)
        {
            if (histogram[i] == 0) continue;
            if (seen + histogram[i] >= target)
            {
                if (i >= Buckets.Count) return Buckets[^1];
                var low = i == 0 ? 0 : Buckets[i - 1];
                var high = Buckets[i];
                return Math.Round(low + (high - low) * ((target - seen) / histogram[i]), 1);
            }
            seen += histogram[i];
        }
        return Buckets[^1];
    }
}
