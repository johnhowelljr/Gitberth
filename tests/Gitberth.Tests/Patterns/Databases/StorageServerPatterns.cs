namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Databases/StorageServer.cs: a bucket name S3 takes, as file storage names an app's bucket.</summary>
public sealed class StorageServerPatterns : IPatternTable
{
    private const string Type = "Gitberth.Databases.StorageServer";

    public static IEnumerable<PatternCase> Cases =>
    [
        // 3 to 63 lower-case letters, digits and '-', starting and ending with a letter or a digit: never a path, a dot or a space.
        PatternCase.For(Type, "BucketPattern", "b9d2c1f8")
            .Matches("shop-files")
            .Matches("abc")
            .Matches("a1-files-2")
            .Matches(new string('a', 63))
            .Rejects("ab")
            .Rejects(new string('a', 64))
            .Rejects("Shop-files")
            .Rejects("-shop")
            .Rejects("shop-")
            .Rejects("shop.files")
            .Rejects("../x")
            .Rejects("a/b")
            .Rejects("shop files")
            .Rejects("shop-files\n")
            .Rejects(""),
    ];
}
