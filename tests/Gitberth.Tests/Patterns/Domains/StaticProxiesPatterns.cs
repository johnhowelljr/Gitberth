namespace Gitberth.Tests.Patterns;

/// <summary>
/// src/Gitberth/Domains/StaticProxies.cs: the ending a copy of an app's container has, so the copy is known as that app's:
/// a deploy's (DeployPipeline.BridgeSuffix, PreviousSuffix) or a settings change's (PortChanger.TempNameFor, OldNameFor).
/// </summary>
public sealed class StaticProxiesPatterns : IPatternTable
{
    private const string Type = "Gitberth.Domains.StaticProxies";

    public static IEnumerable<PatternCase> Cases =>
    [
        PatternCase.For(Type, "Copies", "0bdb7fb6")
            .Matches("gb-docs_next", ("0", "_next"))
            .Matches("gb-docs_prev", ("0", "_prev"))
            .Matches("gb-docs_new_0123456789ab", ("0", "_new_0123456789ab"))
            .Matches("gb-docs_old_fedcba987654", ("0", "_old_fedcba987654"))
            .Matches("gb-my-site_next", ("0", "_next"))
            // Only at the end: an ending twice over is stripped once.
            .FindsAll("gb-docs_next_prev", "_prev")
            .Matches("_prev", ("0", "_prev"))
            // $ takes a final newline too: no container's name has one.
            .Matches("gb-docs_next\n", ("0", "_next"))
            // The app's own name, and near-misses of each ending: glued on, in capitals, a hex digit short, long or off.
            .Rejects("gb-docs")
            .Rejects("gb-docs_nextx")
            .Rejects("gb-docs_next1")
            .Rejects("gb-docs-next")
            .Rejects("gb-docs_NEXT")
            .Rejects("gb-docs_previous")
            .Rejects("gb-docs_new_0123456789a")
            .Rejects("gb-docs_new_0123456789abc")
            .Rejects("gb-docs_old_0123456789AB")
            .Rejects("gb-docs_old_0123456789az")
            .Rejects("gb-docs_new0123456789ab")
            .Rejects("gb-docs_next-site")
            .Rejects(""),
    ];
}
