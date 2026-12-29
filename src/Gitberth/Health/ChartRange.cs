namespace Gitberth.Health;

/// <summary>How much of the charts to show: the Health page's and an app's. Shortest first, which <see cref="ChartRanges"/> goes by.</summary>
public enum ChartRange { Minute, FiveMinutes, QuarterHour, Hour, SixHours, HalfDay, Day, Week, Month, Quarter }

/// <summary>
/// Each range's window, the step its points are apart, and where they come from: every reading (up to 1 hour), 30-second
/// averages of the readings (6 hours), the 5-minute roll-ups (12 and 24 hours), the 1-hour ones (7 and 30 days), and those
/// averaged over 3 hours (90 days), so no chart draws more than about 720 points.
/// </summary>
public static class ChartRanges
{
    public static readonly IReadOnlyList<ChartRange> All = Enum.GetValues<ChartRange>();

    public static TimeSpan Window(ChartRange r) => r switch
    {
        ChartRange.Minute => TimeSpan.FromMinutes(1),
        ChartRange.FiveMinutes => TimeSpan.FromMinutes(5),
        ChartRange.QuarterHour => TimeSpan.FromMinutes(15),
        ChartRange.Hour => ContainerStatsCollector.RecentWindow,
        ChartRange.SixHours => ContainerStatsCollector.Kept,
        ChartRange.HalfDay => TimeSpan.FromHours(12),
        ChartRange.Day => TimeSpan.FromHours(24),
        ChartRange.Week => TimeSpan.FromDays(7),
        ChartRange.Month => TimeSpan.FromDays(30),
        _ => TimeSpan.FromDays(90),
    };

    public static TimeSpan Step(ChartRange r) => r switch
    {
        <= ChartRange.Hour => ContainerStatsCollector.Interval,
        ChartRange.SixHours => ContainerStatsCollector.HistoryStep,
        ChartRange.HalfDay or ChartRange.Day => StatsStore.FiveMinutes,
        ChartRange.Week or ChartRange.Month => StatsStore.OneHour,
        _ => TimeSpan.FromHours(3),
    };

    /// <summary>Where a chart's line breaks: a whole step (and a half) missing; the readings' own gap for up to an hour.</summary>
    public static TimeSpan Gap(ChartRange r) => r <= ChartRange.Hour ? ContainerStatsCollector.MaxGap : Step(r) * 1.5;

    /// <summary>Read from stats.db's roll-ups, not from what the sampler holds.</summary>
    public static bool Stored(ChartRange r) => r >= ChartRange.HalfDay;

    /// <summary>
    /// The points of a range that isn't <see cref="Stored"/>, among what the sampler holds of a container: the 6 hours'
    /// averages, every reading of the last hour, or of its last minutes up to <paramref name="end"/>.
    /// </summary>
    public static IReadOnlyList<StatsPoint> Held(ContainerHealth c, ChartRange r, DateTime end) => r switch
    {
        ChartRange.SixHours => c.History,
        ChartRange.Hour => c.Recent,
        _ => [.. c.Recent.Where(p => p.Time >= end - Window(r))],
    };

    /// <summary>"1 hour", "7 days": the range's button.</summary>
    public static string Label(ChartRange r) => r switch
    {
        ChartRange.Minute => "1 minute",
        ChartRange.FiveMinutes => "5 minutes",
        ChartRange.QuarterHour => "15 minutes",
        ChartRange.Hour => "1 hour",
        ChartRange.SixHours => "6 hours",
        ChartRange.HalfDay => "12 hours",
        ChartRange.Day => "24 hours",
        ChartRange.Week => "7 days",
        ChartRange.Month => "30 days",
        _ => "90 days",
    };

    /// <summary>"the last 7 days": the range in a sentence.</summary>
    public static string InWords(ChartRange r) => r switch
    {
        ChartRange.Minute => "the last minute",
        ChartRange.Hour => "the last hour",
        _ => "the last " + Label(r),
    };

    /// <summary>"Last 7 days · every hour": what a chart's card says under its title.</summary>
    public static string Sub(ChartRange r) => r switch
    {
        ChartRange.Minute => "Last minute · every 5 s",
        ChartRange.FiveMinutes => "Last 5 minutes · every 5 s",
        ChartRange.QuarterHour => "Last 15 minutes · every 5 s",
        ChartRange.Hour => "Last hour · every 5 s",
        ChartRange.SixHours => "Last 6 hours · every 30 s",
        ChartRange.HalfDay => "Last 12 hours · every 5 min",
        ChartRange.Day => "Last 24 hours · every 5 min",
        ChartRange.Week => "Last 7 days · every hour",
        ChartRange.Month => "Last 30 days · every hour",
        _ => "Last 90 days · every 3 hours",
    };

    /// <summary>", averaged over 5 minutes": how a table of the points says what each is; nothing for every reading.</summary>
    public static string Averaged(ChartRange r) => r switch
    {
        <= ChartRange.Hour => "",
        ChartRange.SixHours => ", averaged over 30 seconds",
        ChartRange.HalfDay or ChartRange.Day => ", averaged over 5 minutes",
        ChartRange.Week or ChartRange.Month => ", averaged over an hour",
        _ => ", averaged over 3 hours",
    };
}
