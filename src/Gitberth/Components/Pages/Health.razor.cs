using System.Text.RegularExpressions;

namespace Gitberth.Components.Pages;

// The page's patterns: generated, so each has its own tests (tests/Gitberth.Tests/Patterns).
public partial class Health
{
    // Docker's status "Up 3 hours (healthy)": how long, and the health it adds.
    [GeneratedRegex(@"^Up (.+?)(\s*\((healthy|unhealthy|health: starting|paused)\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex UpStatus();

    // "Exited (0) 5 minutes ago": since when.
    [GeneratedRegex(@"^Exited \(\d+\) (.+)$")]
    private static partial Regex ExitedSince();

    // "3 hours", "About a minute", "Less than a second": the number, and the unit.
    [GeneratedRegex(@"^(About an? |Less than a |(\d+) )?(second|minute|hour|day|week|month)s?", RegexOptions.IgnoreCase)]
    private static partial Regex SinceWords();

    // "Exited (137) 2 hours ago": the exit code.
    [GeneratedRegex(@"^Exited \((\d+)\)")]
    private static partial Regex ExitCodeOf();
}
