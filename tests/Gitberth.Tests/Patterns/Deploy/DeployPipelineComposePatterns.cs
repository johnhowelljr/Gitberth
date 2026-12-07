namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Deploy/DeployPipeline.Compose.cs: a health check's start_period as docker compose config writes it (5m0s).</summary>
public sealed class DeployPipelineComposePatterns : IPatternTable
{
    private const string Type = "Gitberth.Deploy.DeployPipeline";

    public static IEnumerable<PatternCase> Cases =>
    [
        // One number and unit of a Go duration, as docker compose config writes them (5m0s, 1h30m0s, 1m30.5s, 500ms): GoDuration
        // adds the parts up, and takes the text only when they start at its beginning and meet end to end.
        PatternCase.For(Type, "DurationPart", "87980559")
            .FindsAll("5m0s", "5m", "0s")
            .FindsAll("1h30m0s", "1h", "30m", "0s")
            .FindsAll("1m30.5s", "1m", "30.5s")
            .FindsAll("2s300us", "2s", "300us")
            .Matches("1500ms", ("1", "1500"), ("2", "ms"))
            .Matches("90ns", ("1", "90"), ("2", "ns"))
            .Matches("1.5µs", ("1", "1.5"), ("2", "µs"))
            .Matches("10m", ("1", "10"), ("2", "m"))
            .Matches("2h", ("1", "2"), ("2", "h"))
            .Matches("0s", ("1", "0"), ("2", "s"))
            // What's around and between the parts is GoDuration's to refuse.
            .FindsAll("x5s", "5s")
            .FindsAll("5m 0s", "5m", "0s")
            .FindsAll("1.5.5s", "5.5s")
            .FindsAll("5mh", "5m")
            .Rejects("5")
            .Rejects("5d")
            .Rejects("30d")
            .Rejects("5.m")
            .Rejects("5 s")
            .Rejects("5nx")
            .Rejects("5ux")
            .Rejects("5µx")
            .Rejects("s")
            .Rejects("")
            // Go writes the micro sign (U+00B5); the Greek mu (U+03BC) its parser also takes never comes out of compose config.
            .Rejects("5\u03BCs")
            // ASCII digits only: double.Parse takes no other.
            .Rejects("٥m"),
    ];
}
