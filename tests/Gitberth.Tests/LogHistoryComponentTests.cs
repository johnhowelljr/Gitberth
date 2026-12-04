using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using Gitberth.Components.Shared;
using Gitberth.Logs;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace Gitberth.Tests;

/// <summary>
/// An app's log History as someone reads it: the kept lines of a time range (the last hour, day, 7 days, or a range of
/// one's own, either way round), one stream or both, found by words as they're typed, long lines wrapped or not, older
/// lines a page at a time up to the most it holds, and what it says when the history can't be read.
/// </summary>
public sealed class LogHistoryComponentTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly LogSource Orb = new("app:orb", "orb", "gb-orb");

    [Fact]
    public async Task The_history_is_read_again_for_each_range_and_stream_and_a_range_of_ones_own_either_way_round()
    {
        await using var page = new PageRig();
        var now = DateTime.UtcNow;
        await AddAsync(page,
        [
            Line(now.AddDays(-3), LogStreamKind.Stdout, "GET /old 200"),
            Line(now.AddHours(-3), LogStreamKind.Stderr, "warn: cache cold"),
            Line(now.AddMinutes(-30), LogStreamKind.Stdout, "GET / 200"),
        ]);
        var cut = Show(page);
        Assert.Equal(["warn: cache cold", "GET / 200"], Texts(cut));

        Choose(cut, "Last hour");
        cut.WaitForAssertion(() => Assert.Equal(["GET / 200"], Texts(cut)), Wait);
        Choose(cut, "7 days");
        cut.WaitForAssertion(() => Assert.Equal(["GET /old 200", "warn: cache cold", "GET / 200"], Texts(cut)), Wait);
        Choose(cut, "stderr");
        cut.WaitForAssertion(() => Assert.Equal(["warn: cache cold"], Texts(cut)), Wait);
        Choose(cut, "Both");
        cut.WaitForAssertion(() => Assert.Equal(3, Texts(cut).Count), Wait);

        // A range of one's own, its ends typed the wrong way round: read from the earlier to the later.
        Choose(cut, "Custom");
        cut.Find("#lh-from").Change(Local(now.AddHours(1)));
        cut.Find("#lh-to").Change(Local(now.AddHours(-4)));
        cut.WaitForAssertion(() => Assert.Equal(["warn: cache cold", "GET / 200"], Texts(cut)), Wait);
        // What isn't a time is let be.
        cut.Find("#lh-to").Change("");
        Assert.Equal(Local(now.AddHours(-4)), cut.Find("#lh-to").GetAttribute("value"));
        Assert.Equal(2, Texts(cut).Count);

        // Back to it from another range, a range whose end isn't after its start starts again at the last hour.
        Choose(cut, "Last day");
        Choose(cut, "Custom");
        cut.WaitForAssertion(() => Assert.Equal(["GET / 200"], Texts(cut)), Wait);
        Assert.True(DateTime.Parse(cut.Find("#lh-to").GetAttribute("value")!, CultureInfo.InvariantCulture)
            > DateTime.Parse(cut.Find("#lh-from").GetAttribute("value")!, CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Words_are_found_a_moment_after_typing_and_long_lines_wrap_until_told_not_to()
    {
        await using var page = new PageRig();
        var now = DateTime.UtcNow;
        await AddAsync(page, [Line(now.AddMinutes(-20), LogStreamKind.Stderr, "warn: cache cold"), Line(now.AddMinutes(-10), LogStreamKind.Stdout, "GET / 200")]);
        var cut = Show(page);

        cut.Find("#lh-search").Input("cache");
        cut.WaitForAssertion(() => Assert.Equal(["warn: cache cold"], Texts(cut)), Wait);
        Assert.Equal("cache", cut.Find("#lh-lines mark.gb-lh-hit").TextContent);
        Assert.Equal("cache", cut.Find("#lh-search").GetAttribute("value"));

        var lines = () => cut.Find("#lh-lines");
        Assert.Contains("gb-terminal-body--wrap", lines().ClassList);
        await cut.Find("button[aria-label='Toggle line wrap']").ClickAsync(new MouseEventArgs());
        Assert.DoesNotContain("gb-terminal-body--wrap", lines().ClassList);
        Assert.Equal("Wrap long lines", cut.Find("button[aria-label='Toggle line wrap']").GetAttribute("data-tip-text"));
    }

    [Fact]
    public async Task Older_lines_come_a_page_at_a_time_up_to_the_most_it_holds()
    {
        await using var page = new PageRig();
        var start = DateTime.UtcNow.AddMinutes(-50);
        await AddAsync(page, [.. Enumerable.Range(0, 5100).Select(i => Line(start.AddMilliseconds(500.0 * i), LogStreamKind.Stdout, $"line {i}"))]);
        var cut = Show(page);
        Assert.Equal(500, Texts(cut).Count);
        Assert.StartsWith("500 lines (older ones too), ", cut.Find("#lh-count").TextContent);

        for (var shown = 1000; shown <= 5000; shown += 500)
        {
            await PageRig.Button(cut, "Load older lines").PressAsync();
            Assert.Equal(shown, Texts(cut).Count);
        }
        Assert.Equal("line 100", Texts(cut)[0]);
        Assert.Empty(cut.FindAll(".gb-lh-more button"));
        Assert.Equal("The newest 5,000 lines of this range are shown: download them all, or narrow the range or the search.",
            PageRig.Text(cut.Find(".gb-lh-more")));
    }

    [Fact]
    public async Task A_history_that_cant_be_read_says_so_where_its_lines_would_be()
    {
        await using var page = new PageRig();
        var now = DateTime.UtcNow;
        await AddAsync(page, [Line(now.AddMinutes(-5), LogStreamKind.Stdout, "GET / 200")]);
        await BreakAsync(page);
        // The browser went away before it could scroll: nothing to do about it.
        page.JSInterop.SetupVoid("gitberth.scrollToBottom", _ => true).SetException(new JSDisconnectedException("The circuit went away."));
        var cut = page.Show<LogHistory>(p => p.Add(x => x.Keys, [Orb.Key]).Add(x => x.Name, "orb"));

        cut.WaitForAssertion(() => Assert.Equal("The history couldn't be read: SQLite Error 1: 'no such table: lines'.", cut.Find("#lh-lines .gb-ln--error").TextContent), Wait);
        Assert.Equal("", cut.Find("#lh-count").TextContent);
    }

    [Fact]
    public async Task Older_lines_that_cant_be_read_say_so_and_the_browser_gone_before_scrolling_is_let_be()
    {
        await using var page = new PageRig();
        var start = DateTime.UtcNow.AddMinutes(-40);
        await AddAsync(page, [.. Enumerable.Range(0, 600).Select(i => Line(start.AddSeconds(i), LogStreamKind.Stdout, $"line {i}"))]);
        page.JSInterop.SetupVoid("gitberth.scrollToBottom", _ => true).SetException(new JSDisconnectedException("The circuit went away."));
        var cut = Show(page);
        Assert.Contains(page.JSInterop.Invocations, i => i.Identifier == "gitberth.scrollToBottom");

        await BreakAsync(page);
        await PageRig.Button(cut, "Load older lines").PressAsync();
        Assert.Equal("Older lines couldn't be read: SQLite Error 1: 'no such table: lines'.", cut.Find("#lh-lines .gb-ln--error").TextContent);
    }

    // ---- helpers ----

    private static PendingLine Line(DateTime at, LogStreamKind stream, string text) => new(Orb, "c0ffee", at, stream, text);

    private static Task AddAsync(PageRig page, IReadOnlyList<PendingLine> lines) => page.Services.GetRequiredService<LogStore>().AddAsync(lines);

    // orb's History once it has read its first page.
    private static IRenderedComponent<LogHistory> Show(PageRig page)
    {
        var cut = page.Show<LogHistory>(p => p.Add(x => x.Keys, [Orb.Key]).Add(x => x.Title, "orb").Add(x => x.Name, "orb"));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.Find("#lh-count").TextContent), Wait);
        return cut;
    }

    private static List<string> Texts(IRenderedComponent<LogHistory> cut) =>
        cut.FindAll("#lh-lines .gb-ln:not(.gb-lh-mark):not(.gb-ln--dim):not(.gb-ln--error) .gb-ln-text").Select(e => e.TextContent).ToList();

    private static void Choose(IRenderedComponent<LogHistory> cut, string option) =>
        cut.FindAll(".gb-seg-btn").Single(b => b.TextContent.Trim() == option).Click();

    // A time as the range's fields show it: local, to the minute.
    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);

    // The kept lines' table is gone from logs.db: every read of the history fails.
    private static async Task BreakAsync(PageRig page)
    {
        await using var db = new SqliteConnection($"Data Source={page.Services.GetRequiredService<LogStore>().FilePath}");
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "ALTER TABLE lines RENAME TO lines_gone";
        await cmd.ExecuteNonQueryAsync();
    }
}
