using Bunit;
using Gitberth.Components.Apps;
using Gitberth.Health;

namespace Gitberth.Tests;

/// <summary>
/// The charts' short ranges (1, 5 and 15 minutes) and the 12 hours, on an app's Overview: which points each draws, what it
/// says under the title and along the bottom, and that the charts still start on the hour. (The Health page's are in
/// <see cref="HealthPageComponentTests"/>, the stored averages in <see cref="HealthLeftoversTests"/>.)
/// </summary>
public sealed class ChartRangesTests
{
    private static readonly TimeSpan Wait = PageSteps.Wait;
    private static readonly DateTime Now = new(2026, 12, 29, 18, 0, 0, DateTimeKind.Utc);

    // A reading every 5 seconds over the last hour, and an average every 30 seconds over the last six.
    private static ContainerHealth Readings(DateTime now) => new("gb-orb", "gitberth/orb:1d2948c", "running", "Up 2 hours", "orb", "bridge", true, 96UL << 20, 512UL << 20,
        [.. Enumerable.Range(0, 720).Select(i => new StatsPoint(now.AddSeconds(-5 * (719 - i)), 2 + i % 5, 1000, 500, (64.0 + i % 9) * 1024 * 1024))],
        [.. Enumerable.Range(0, 720).Select(i => new StatsPoint(now.AddSeconds(-30 * (719 - i)), 1 + i % 4, 1000, 500, (60.0 + i % 9) * 1024 * 1024))], [], []);

    [Theory]
    [InlineData(ChartRange.Minute, 13)]
    [InlineData(ChartRange.FiveMinutes, 61)]
    [InlineData(ChartRange.QuarterHour, 181)]
    [InlineData(ChartRange.Hour, 720)]
    [InlineData(ChartRange.SixHours, 720)]
    public void Up_to_six_hours_are_drawn_from_what_the_sampler_holds_every_reading_of_the_last_minutes(ChartRange range, int points)
    {
        var held = ChartRanges.Held(Readings(Now), range, Now);
        Assert.Equal(points, held.Count);
        Assert.All(held, p => Assert.True(p.Time >= Now - ChartRanges.Window(range)));
        Assert.Equal(Now, held[^1].Time);
        // A container that stopped a while ago has none of the last minutes' readings.
        if (range < ChartRange.Hour) Assert.Empty(ChartRanges.Held(Readings(Now.AddMinutes(-20)), range, Now));
    }

    [Fact]
    public void The_new_ranges_say_what_they_show()
    {
        Assert.Equal(["Last minute · every 5 s", "Last 5 minutes · every 5 s", "Last 15 minutes · every 5 s", "Last 12 hours · every 5 min"],
            new[] { ChartRange.Minute, ChartRange.FiveMinutes, ChartRange.QuarterHour, ChartRange.HalfDay }.Select(ChartRanges.Sub));
        Assert.Equal(["the last minute", "the last 15 minutes", "the last hour", "the last 12 hours"],
            new[] { ChartRange.Minute, ChartRange.QuarterHour, ChartRange.Hour, ChartRange.HalfDay }.Select(ChartRanges.InWords));
        Assert.Equal("", ChartRanges.Averaged(ChartRange.Minute));
        Assert.Equal(", averaged over 5 minutes", ChartRanges.Averaged(ChartRange.HalfDay));
        // A line breaks after three missed readings, or a step and a half of averages.
        Assert.Equal(ContainerStatsCollector.MaxGap, ChartRanges.Gap(ChartRange.Minute));
        Assert.Equal(TimeSpan.FromMinutes(7.5), ChartRanges.Gap(ChartRange.HalfDay));
    }

    [Fact]
    public async Task An_apps_resources_start_on_the_hour_and_go_from_a_minute_to_ninety_days()
    {
        await using var page = new PageRig();
        var view = await page.Rig.Catalog.GetAsync("gb-orb", "10.1.1.80") ?? throw new InvalidOperationException("No orb.");
        var cut = page.Show<AppOverviewTab>(p => p.Add(x => x.View, view).Add(x => x.Health, Readings(DateTime.UtcNow)).Add(x => x.HostMemory, 8UL << 30));
        cut.WaitForAssertion(() => Assert.Contains("Recent activity", NewAppRig.Text(cut)), Wait);

        Assert.Equal(["1 m", "5 m", "15 m", "1 h", "6 h", "12 h", "24 h", "7 d", "30 d", "90 d"],
            cut.FindAll("[aria-label='Time range'] button").Select(PageRig.Text));
        Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "Time range", "1 h").GetAttribute("aria-checked"));
        string Axis() => string.Join(' ', cut.Find(".gb-chart-x").TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("60 min ago 30 min ago now", Axis());

        foreach (var (choice, sub, axis, said) in new[]
        {
            ("1 m", "Last minute · every 5 s", "1 min ago 30 s ago now", "over the last minute."),
            ("5 m", "Last 5 minutes · every 5 s", "5 min ago 2.5 min ago now", "over the last 5 minutes."),
            ("15 m", "Last 15 minutes · every 5 s", "15 min ago 7.5 min ago now", "over the last 15 minutes."),
            ("12 h", "Last 12 hours · every 5 min", "12 h ago 6 h ago now", "over the last 12 hours."),
            ("1 h", "Last hour · every 5 s", "60 min ago 30 min ago now", "over the last hour."),
        })
        {
            await NewAppWizardComponentTests.Seg(cut, "Time range", choice).PressAsync();
            cut.WaitForAssertion(() => Assert.Equal("true", NewAppWizardComponentTests.Seg(cut, "Time range", choice).GetAttribute("aria-checked")), Wait);
            Assert.Contains(sub, NewAppRig.Text(cut));
            Assert.Equal(axis, Axis());
            Assert.Contains(said, cut.Find(".gb-chart-plot").GetAttribute("aria-label"));
        }

        // A reading short of the window's start: the last value still stands in the key, and none does with no readings.
        cut.Render(p => p.Add(x => x.View, view).Add(x => x.Health, Readings(DateTime.UtcNow.AddMinutes(-20))));
        await NewAppWizardComponentTests.Seg(cut, "Time range", "5 m").PressAsync();
        cut.WaitForAssertion(() => Assert.Equal("–", PageRig.Text(cut.Find(".gb-chart-key strong"))), Wait);
        Assert.Contains("No data yet", PageRig.Text(cut.Find(".gb-chart-plot")));
    }
}
