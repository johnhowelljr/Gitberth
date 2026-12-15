namespace Gitberth.Tests.Patterns;

/// <summary>The cases of src/Gitberth/Sites/SiteNames.cs's patterns.</summary>
public sealed class SiteNamesPatterns : IPatternTable
{
    private const string Type = "Gitberth.Sites.SiteNames";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A site's name: one DNS label, lowercase letters, digits and hyphens, a letter or digit at each end, 63 at most.
        PatternCase.For(Type, "Label", "379d9899")
            .Matches("a")
            .Matches("my-site")
            .Matches("site-2")
            .Matches("0")
            .Matches("a" + new string('b', 61) + "c")
            .Matches("xn--caf-dma")
            .Rejects("")
            .Rejects("-site")
            .Rejects("site-")
            .Rejects("My-Site")
            .Rejects("my_site")
            .Rejects("my.site")
            .Rejects("a" + new string('b', 62) + "c")
            .Rejects("site\n")
            .Rejects("café"),
        // Two or more hyphens in a row, which a suggested name has one of.
        PatternCase.For(Type, "Hyphens", "b1f42643")
            .FindsAll("a--b---c-d", "--", "---")
            .Matches("x--y", ("0", "--"))
            .Rejects("a-b-c")
            .Rejects("abc"),
    ];
}
