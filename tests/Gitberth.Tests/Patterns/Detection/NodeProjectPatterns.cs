namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Detection/NodeProject.cs: a folder name that goes on a Dockerfile's lines (its other patterns are on StillToWrite.txt).</summary>
public sealed class NodeProjectPatterns : IPatternTable
{
    private const string Type = "Gitberth.Detection.NodeScripts";

    public static IEnumerable<PatternCase> Cases =>
    [
        // One part of a folder that can go into WORKDIR and cd lines without quoting: letters, digits and . _ @ + - only.
        PatternCase.For(Type, "SafeName", "2cb66b18")
            .Matches("admin")
            .Matches("@scope")
            .Matches("web-app_2.0+x")
            .Matches("a")
            .Rejects("")
            .Rejects("admin\n")
            .Rejects("my app")
            .Rejects("a/b")
            .Rejects("$(id)")
            .Rejects("admin\\"),
    ];
}
