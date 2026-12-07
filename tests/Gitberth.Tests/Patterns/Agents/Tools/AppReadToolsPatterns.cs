namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Agents/Tools/AppReadTools.cs: an agent's since for docker logs, when it's a duration (10m, 2h, 1d).</summary>
public sealed class AppReadToolsPatterns : IPatternTable
{
    private const string Type = "Gitberth.Agents.Tools.AppReadTools";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A logs call's since as a duration: 1 to 6 digits, then s, m, h or d in either case, spaces between allowed. Anything
        // else goes on to be read as a time (2026-11-15T10:00:00Z).
        PatternCase.For(Type, "SinceDuration", "f8177d54")
            .Matches("10m", ("1", "10"), ("2", "m"))
            .Matches("2h", ("1", "2"), ("2", "h"))
            .Matches("1d", ("1", "1"), ("2", "d"))
            .Matches("30s", ("1", "30"), ("2", "s"))
            .Matches("0S", ("1", "0"), ("2", "S"))
            .Matches("15 M", ("1", "15"), ("2", "M"))
            .Matches("5\t H", ("1", "5"), ("2", "H"))
            .Matches("12D", ("1", "12"), ("2", "D"))
            .Matches("999999d", ("1", "999999"), ("2", "d"))
            .Rejects("1000000d")
            .Rejects("10")
            .Rejects("10 ")
            .Rejects("m")
            .Rejects("10w")
            .Rejects("10ms")
            .Rejects("10m ago")
            .Rejects("-5m")
            .Rejects("1.5h")
            .Rejects(" 10m")
            .Rejects("2026-11-15T10:00:00Z")
            .Rejects("")
            // $ lets one final newline through: Since trims what it's given first.
            .Matches("10m\n", ("1", "10"), ("2", "m"))
            .Rejects("10m\n\n")
            // ASCII digits only: int.Parse takes no other.
            .Rejects("٥m"),
    ];
}
