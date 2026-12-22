using System.Globalization;
using System.Text;

namespace Gitberth.Logs;

/// <summary>
/// The History's download: GET /logs/export with the app's keys and the History's filters, every matching line as text,
/// written while it's read (so millions of lines never sit in memory). Signed in only.
/// </summary>
public static class LogEndpoints
{
    public const string ExportPath = "/logs/export";

    public static IEndpointConventionBuilder Map(IEndpointRouteBuilder app) =>
        app.MapGet(ExportPath, async (HttpContext context, LogStore store, [Microsoft.AspNetCore.Mvc.FromServices] Workbench.WorkbenchTickets tickets) =>
        {
            if (!await Security.ExportTickets.AllowsAsync(context, tickets, ExportPath)) return;
            var q = context.Request.Query;
            var keys = q["key"].OfType<string>().Where(IsKey).Distinct(StringComparer.Ordinal).Take(8).ToList();
            if (keys.Count == 0)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var query = new LogQuery(keys, Time(q["from"]), Time(q["to"]), q["q"].FirstOrDefault(), Streams(q["stream"].FirstOrDefault()));
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.Headers.ContentDisposition = $"attachment; filename=\"{FileName(q["name"].FirstOrDefault(), DateTime.Now)}\"";
            context.Response.Headers.CacheControl = "no-store";
            await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), 64 * 1024);
            await store.ExportAsync(query, writer, context.RequestAborted);
            await writer.FlushAsync(context.RequestAborted);
        }).RequireAuthorization(Security.Rights.Policy(Security.Act.See));

    /// <summary>The download's address for an app's History as it's filtered (relative, as the page's links are).</summary>
    public static string ExportUrl(IReadOnlyList<string> keys, DateTime? from, DateTime? to, string? search, LogStreams streams, string name)
    {
        var sb = new StringBuilder(ExportPath.TrimStart('/')).Append('?');
        foreach (var key in keys) sb.Append("key=").Append(Uri.EscapeDataString(key)).Append('&');
        if (from is { } f) sb.Append("from=").Append(f.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)).Append('&');
        if (to is { } t) sb.Append("to=").Append(t.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)).Append('&');
        if (!string.IsNullOrWhiteSpace(search)) sb.Append("q=").Append(Uri.EscapeDataString(search.Trim())).Append('&');
        if (streams != LogStreams.All) sb.Append("stream=").Append(streams == LogStreams.Stdout ? "stdout" : "stderr").Append('&');
        sb.Append("name=").Append(Uri.EscapeDataString(name));
        return sb.ToString();
    }

    /// <summary>A source key as the store keeps them: app:&lt;slug&gt;[/&lt;part&gt;] or ctr:&lt;container&gt;.</summary>
    public static bool IsKey(string? key) =>
        key is { Length: > 4 and <= 300 } && (key.StartsWith("app:", StringComparison.Ordinal) || key.StartsWith("ctr:", StringComparison.Ordinal));

    /// <summary>"web-logs-20261128-2131.txt": the app's name in letters, digits, - and _ only.</summary>
    public static string FileName(string? name, DateTime at)
    {
        var word = new string((name ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(60).ToArray());
        return $"{(word.Length > 0 ? word : "app")}-logs-{at.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.txt";
    }

    private static DateTime? Time(string? ticks) =>
        long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var t) && t > 0 && t < DateTime.MaxValue.Ticks
            ? new DateTime(t, DateTimeKind.Utc) : null;

    private static LogStreams Streams(string? text) => text switch
    {
        "stdout" => LogStreams.Stdout,
        "stderr" => LogStreams.Stderr,
        _ => LogStreams.All,
    };
}
