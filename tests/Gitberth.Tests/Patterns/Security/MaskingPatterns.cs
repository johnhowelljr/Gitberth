namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Security/Masking.cs: a request header in a command line (its other patterns are on StillToWrite.txt).</summary>
public sealed class MaskingPatterns : IPatternTable
{
    private const string Type = "Gitberth.Security.Masking";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A header as curl's -H writes one: its name, and its credential after the scheme word when there's one.
        PatternCase.For(Type, "HeaderValue", "c37cc952")
            .Matches("Authorization: Bearer ghp_abc", ("name", "Authorization"), ("value", "ghp_abc"))
            .Matches("-H \"authorization:basic dXNlcjpwYXNz\"", ("name", "authorization"), ("value", "dXNlcjpwYXNz"))
            .Matches("X-Api-Key:\tk-123", ("name", "X-Api-Key"), ("value", "k-123"))
            .Matches("PRIVATE-TOKEN: glpat-xyz", ("name", "PRIVATE-TOKEN"), ("value", "glpat-xyz"))
            .Matches("Authorization: Bearer", ("name", "Authorization"), ("value", "Bearer"))
            .FindsAll("-H 'Cookie: s=1' -H 'Authorization: Token t'", "Cookie: s=1", "Authorization: Token t")
            .Rejects("Authorization:")
            .Rejects("Authorization: ")
            .Rejects("x-Authorization : y")
            .Rejects("1password: x")
            .Rejects(""),
    ];
}
