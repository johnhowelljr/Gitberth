namespace Gitberth.Tests.Patterns;

/// <summary>The cases of src/Gitberth/Previews/EnvironmentNames.cs's patterns.</summary>
public sealed class EnvironmentNamesPatterns : IPatternTable
{
    private const string Type = "Gitberth.Previews.EnvironmentNames";

    public static IEnumerable<PatternCase> Cases =>
    [
        // An environment's name: lower-case letters, digits and '-', starting with a letter, and nothing after (no line end: \z, not $).
        PatternCase.For(Type, "NameRule", "ffb721ab")
            .Matches("staging")
            .Matches("qa")
            .Matches("uat-2")
            .Matches("a")
            .Rejects("")
            .Rejects("Staging")
            .Rejects("2nd")
            .Rejects("-qa")
            .Rejects("qa_2")
            .Rejects("qa 2")
            .Rejects("release/1")
            .Rejects("staging\n"),
    ];
}
