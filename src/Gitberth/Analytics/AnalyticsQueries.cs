namespace Gitberth.Analytics;

/// <summary>The stretches of time the analytics show: the last hour (a point a minute), 24 hours and 7 days (an hour), 30 and 90 days (a day).</summary>
public enum AnalyticsRange { Hour, Day, Week, Month, Quarter }

/// <summary>One point of a series: the stretch that starts at <see cref="At"/> (UTC).</summary>
/// <param name="Visitors">Visitors first seen that day in this stretch (none for a minute's point).</param>
public sealed record AnalyticsPoint(DateTime At, long Requests, long PageViews, long Visitors, long ClientErrors, long ServerErrors, double? P95Ms);

/// <summary>A range's totals.</summary>
/// <param name="ErrorRate">The share of answers that were 5xx (0 to 1).</param>
/// <param name="ClientErrorRate">The share of answers that were 4xx (0 to 1).</param>
public sealed record AnalyticsTotals(long Requests, long PageViews, long Visitors, long Bytes, long S2xx, long S3xx, long S4xx, long S5xx, double ErrorRate,
    double ClientErrorRate, double? P50Ms, double? P95Ms, double? AverageMs);

/// <summary>An entry of a top list, with its page views and the visitors first seen with it.</summary>
public sealed record AnalyticsEntry(string Key, long PageViews, long Visitors);

/// <summary>A page and how long it took: on average, and for the slowest 5% of its views (its 95th percentile).</summary>
public sealed record SlowPage(string Path, long PageViews, double AverageMs, double? P95Ms = null);

/// <summary>A path that answered 5xx, and how often.</summary>
public sealed record ErrorPath(string Path, long Errors);

/// <summary>What the analytics show for an app or a site over a range. The top lists cover the whole days (UTC) the range touches.</summary>
public sealed record AnalyticsReport(string Scope, AnalyticsRange Range, DateTime From, DateTime To, int StepMinutes, AnalyticsTotals Totals,
    IReadOnlyList<AnalyticsPoint> Series, IReadOnlyList<AnalyticsEntry> Pages, IReadOnlyList<AnalyticsEntry> Referrers, IReadOnlyList<AnalyticsEntry> Countries,
    IReadOnlyList<AnalyticsEntry> Browsers, IReadOnlyList<AnalyticsEntry> OperatingSystems, IReadOnlyList<AnalyticsEntry> Devices,
    IReadOnlyList<SlowPage> SlowestPages, IReadOnlyList<ErrorPath> Errors);

/// <summary>
/// The analytics' read side (the Analytics tab, get_app_analytics, the API): totals and a series for a range, the top lists,
/// error rates and the slowest pages, for an app ("a:12") or a site of files ("s:5"), from <see cref="AnalyticsStore"/>.
/// </summary>
public sealed class AnalyticsQueries(AnalyticsStore store)
{
    /// <summary>A range from its short name: 1h, 24h, 7d, 30d or 90d.</summary>
    public static bool TryRange(string? text, out AnalyticsRange range)
    {
        (var ok, range) = (text ?? "").Trim().ToLowerInvariant() switch
        {
            "1h" or "hour" => (true, AnalyticsRange.Hour),
            "24h" or "1d" or "day" or "" => (true, AnalyticsRange.Day),
            "7d" or "week" => (true, AnalyticsRange.Week),
            "30d" or "month" => (true, AnalyticsRange.Month),
            "90d" or "quarter" => (true, AnalyticsRange.Quarter),
            _ => (false, AnalyticsRange.Day),
        };
        return ok;
    }

    /// <summary>A range's short name.</summary>
    public static string NameOf(AnalyticsRange range) => range switch
    {
        AnalyticsRange.Hour => "1h",
        AnalyticsRange.Day => "24h",
        AnalyticsRange.Week => "7d",
        AnalyticsRange.Month => "30d",
        _ => "90d",
    };

    // Its step (the grain of its points, in minutes) and how many points.
    private static (int Grain, int Points) Shape(AnalyticsRange range) => range switch
    {
        AnalyticsRange.Hour => (AnalyticsStore.Minute, 60),
        AnalyticsRange.Day => (AnalyticsStore.Hour, 24),
        AnalyticsRange.Week => (AnalyticsStore.Hour, 168),
        AnalyticsRange.Month => (AnalyticsStore.Day, 30),
        _ => (AnalyticsStore.Day, 90),
    };

    public Task<AnalyticsReport> ForAppAsync(int appId, AnalyticsRange range, int top = 10, DateTime? now = null, CancellationToken ct = default) =>
        ReportAsync($"a:{appId}", range, top, now ?? DateTime.UtcNow, ct);

    public Task<AnalyticsReport> ForSiteAsync(int siteId, AnalyticsRange range, int top = 10, DateTime? now = null, CancellationToken ct = default) =>
        ReportAsync($"s:{siteId}", range, top, now ?? DateTime.UtcNow, ct);

    // The range's points, oldest first: the last ends with the step that holds now.
    private static (int Grain, long Step, long First, long Last) Window(AnalyticsRange range, DateTime now)
    {
        var (grain, points) = Shape(range);
        var step = grain * 60L;
        var unix = AnalyticsStore.Unix(now);
        var last = unix - unix % step;
        return (grain, step, last - (points - 1) * step, last);
    }

    // A stretch's points (none counted is a zero) and their totals.
    private async Task<(AnalyticsTotals Totals, List<AnalyticsPoint> Series)> SpanAsync(string scope, int grain, long step, long first, long last, CancellationToken ct)
    {
        var rows = (await store.TrafficAsync(scope, grain, first, ct)).ToDictionary(r => r.T, r => r.Counts);
        var total = new TrafficCounts();
        var series = new List<AnalyticsPoint>((int)((last - first) / step) + 1);
        for (var t = first; t <= last; t += step)
        {
            var c = rows.GetValueOrDefault(t) ?? new TrafficCounts();
            total.Add(c);
            series.Add(new AnalyticsPoint(DateTime.UnixEpoch.AddSeconds(t), c.Requests, c.Views, c.Visitors, c.S4, c.S5, Traffic.Percentile(c.Histogram, 0.95)));
        }
        // A minute's points have no visitors: the hours the range touches give them.
        if (grain == AnalyticsStore.Minute)
            total.Visitors = (await store.TrafficAsync(scope, AnalyticsStore.Hour, first - first % 3600, ct)).Where(r => r.T <= last).Sum(r => r.Counts.Visitors);
        var totals = new AnalyticsTotals(total.Requests, total.Views, total.Visitors, total.Bytes, total.S2, total.S3, total.S4, total.S5,
            total.Requests == 0 ? 0 : Math.Round((double)total.S5 / total.Requests, 4), total.Requests == 0 ? 0 : Math.Round((double)total.S4 / total.Requests, 4),
            Traffic.Percentile(total.Histogram, 0.5), Traffic.Percentile(total.Histogram, 0.95), total.Requests == 0 ? null : Math.Round((double)total.TimeMs / total.Requests, 1));
        return (totals, series);
    }

    /// <summary>
    /// The totals of the stretch as long as the range just before it (the 7 days before the last 7, say): what the Analytics
    /// tab's tiles compare with.
    /// </summary>
    public async Task<AnalyticsTotals> PreviousAsync(string scope, AnalyticsRange range, DateTime now, CancellationToken ct = default)
    {
        var (grain, step, first, last) = Window(range, now);
        var length = last - first + step;
        return (await SpanAsync(scope, grain, step, first - length, last - length, ct)).Totals;
    }

    /// <summary>A scope's report: a point for every step of the range (none counted is a zero), its totals and its lists.</summary>
    public async Task<AnalyticsReport> ReportAsync(string scope, AnalyticsRange range, int top, DateTime now, CancellationToken ct = default)
    {
        top = Math.Clamp(top, 1, AnalyticsStore.KeptTop);
        var (grain, step, first, last) = Window(range, now);
        var (totals, series) = await SpanAsync(scope, grain, step, first, last, ct);
        var fromDay = AnalyticsStore.DayOf(DateTime.UnixEpoch.AddSeconds(first));

        async Task<IReadOnlyList<AnalyticsEntry>> List(string kind, bool byVisitors)
        {
            var found = await store.TopsAsync(scope, kind, fromDay, ct);
            return found.Select(e => new AnalyticsEntry(e.Key, e.Value.Views, e.Value.Visitors))
                .OrderByDescending(e => e.Key == AnalyticsStore.Other ? -1 : byVisitors ? e.Visitors : e.PageViews)
                .ThenByDescending(e => e.PageViews).ThenBy(e => e.Key, StringComparer.Ordinal).Take(top).ToList();
        }

        var pages = await store.TopsAsync(scope, "page", fromDay, ct);
        // The slowest by their 95th percentile (the slowest 5% of their views), then their average.
        var slowest = pages.Where(p => p.Key != AnalyticsStore.Other && p.Value.Requests > 0)
            .Select(p => new SlowPage(p.Key, p.Value.Views, Math.Round((double)p.Value.TimeMs / p.Value.Requests, 1), Traffic.Percentile(p.Value.Histogram, 0.95)))
            .OrderByDescending(p => p.P95Ms ?? p.AverageMs).ThenByDescending(p => p.AverageMs).ThenBy(p => p.Path, StringComparer.Ordinal).Take(top).ToList();
        var errors = (await store.TopsAsync(scope, "error", fromDay, ct)).Where(e => e.Value.Errors > 0)
            .Select(e => new ErrorPath(e.Key, e.Value.Errors)).OrderByDescending(e => e.Errors).ThenBy(e => e.Path, StringComparer.Ordinal).Take(top).ToList();
        return new AnalyticsReport(scope, range, DateTime.UnixEpoch.AddSeconds(first), DateTime.UnixEpoch.AddSeconds(last + step), grain, totals, series,
            await List("page", false), await List("referrer", false), await List("country", true), await List("browser", true), await List("os", true),
            await List("device", true), slowest, errors);
    }
}
