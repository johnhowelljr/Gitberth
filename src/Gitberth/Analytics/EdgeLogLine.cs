using System.Globalization;
using System.Text.Json;

namespace Gitberth.Analytics;

/// <summary>
/// One request as Gitberth's edge logs it (<see cref="Detection.NginxRouting.AppLogFormat"/>): a JSON line on its output.
/// The app's id is its server block's own (never the request's); a site of files is named by the server's match.
/// </summary>
/// <param name="Time">When nginx finished the request (UTC, to the millisecond).</param>
/// <param name="AppId">The app it's for; null for a site of files.</param>
/// <param name="Site">The site of files it's for (its name, under <see cref="Host"/>'s domain); null for an app.</param>
/// <param name="Path">The path as the visitor sent it, without its query.</param>
/// <param name="RequestMs">How long the edge took, in milliseconds.</param>
/// <param name="UpstreamMs">How long the app took (every try added up), in milliseconds; null when nothing was asked of it.</param>
/// <param name="Referrer">scheme://host/path the visitor came from, without its query; empty for none.</param>
/// <param name="Ip">The visitor's address (Cloudflare's CF-Connecting-IP, else the connection's). Hashed with the day's salt, never kept.</param>
/// <param name="View">
/// What a page posted to <see cref="Traffic.InsightsView"/> said (Vercel's analytics script's page view, as JSON): only that
/// address's lines carry it (<see cref="Detection.NginxRouting.AppViewLogFormat"/>); null for any other.
/// </param>
/// <param name="Rollout">
/// During a rolling release, the version that answered and its deploy: "n:57" (the new version of deploy 57) or "o:57" (the
/// running one); null for any other line.
/// </param>
/// <param name="RolloutOnly">
/// A line of an app whose analytics are off, during its rolling release (NginxRouting's gb_roll): only the release counts it.
/// </param>
public sealed record EdgeLogLine(DateTime Time, int? AppId, string? Site, string Host, string Method, string Path, int Status, long Bytes, double RequestMs,
    double? UpstreamMs, string Referrer, string UserAgent, string Country, string Ip, string ContentType, string Purpose, string? View = null,
    string? Rollout = null, bool RolloutOnly = false)
{
    /// <summary>
    /// The line read, or null when it isn't one of the edge's (anything else on its output, a line cut short, a field of the
    /// wrong kind): such a line is passed over.
    /// </summary>
    public static EdgeLogLine? Parse(string text)
    {
        if (text.Length < 2 || text[0] != '{' || text.Length > 64 * 1024) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object) return null;
            if (!o.TryGetProperty("t", out var t) || t.ValueKind != JsonValueKind.Number || !t.TryGetDouble(out var seconds) || seconds <= 0) return null;
            if (!o.TryGetProperty("s", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out var status) || status is < 100 or > 999) return null;
            int? appId = null;
            if (Text(o, "app") is { Length: > 0 } app)
            {
                if (!int.TryParse(app, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) return null;
                appId = id;
            }
            var site = Text(o, "site") is { Length: > 0 } named ? named : null;
            if (appId is null == (site is null)) return null;
            var bytes = o.TryGetProperty("b", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt64(out var sent) && sent >= 0 ? sent : 0;
            var rt = o.TryGetProperty("rt", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetDouble(out var took) && took >= 0 ? took * 1000 : 0;
            var time = DateTime.UnixEpoch.AddTicks((long)Math.Round(seconds * 1000) * TimeSpan.TicksPerMillisecond);
            return new EdgeLogLine(time, appId, site, Text(o, "host") ?? "", Text(o, "m") ?? "", Text(o, "p") ?? "", status, bytes, rt,
                UpstreamOf(Text(o, "ut")), Text(o, "ref") ?? "", Text(o, "ua") ?? "", (Text(o, "cc") ?? "").ToUpperInvariant(), Text(o, "ip") ?? "",
                Text(o, "ct") ?? "", ((Text(o, "pu") ?? "") + " " + (Text(o, "sp") ?? "")).Trim(), Text(o, "vb") is { Length: > 0 } view ? view : null,
                Text(o, "rv") is { Length: > 0 } rv && RolloutOf(rv) is not null ? rv : null, RolloutOnly: !o.TryGetProperty("host", out _));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A rolling release's version label ("n:57", "o:57"): its deploy, and whether the new version answered; null for anything else.</summary>
    public static (int Deployment, bool New)? RolloutOf(string? label) =>
        label is { Length: >= 3 } && (label[0] == 'n' || label[0] == 'o') && label[1] == ':'
        && int.TryParse(label.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var deployment) && deployment > 0
            ? (deployment, label[0] == 'n')
            : null;

    /// <summary>
    /// nginx's $upstream_response_time in milliseconds: "0.012", or several tries ("0.004, 0.010" or "0.003 : 0.008"), added
    /// up; "-" (or nothing) when the app wasn't asked.
    /// </summary>
    internal static double? UpstreamOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        double total = 0;
        var any = false;
        foreach (var part in text.Split([',', ':', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)) continue;
            total += seconds * 1000;
            any = true;
        }
        return any ? total : null;
    }
}
