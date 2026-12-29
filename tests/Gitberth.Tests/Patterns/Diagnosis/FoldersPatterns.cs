namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Diagnosis/Folders.cs: a path's last part, as a file's name and as a volume's.</summary>
public sealed class FoldersPatterns : IPatternTable
{
    private const string Type = "Gitberth.Diagnosis.Folders";

    public static IEnumerable<PatternCase> Cases =>
    [
        // A name with an extension is a file's; without one it's taken for a folder's.
        PatternCase.For(Type, "FileName", "0f6aff59")
            .Matches("shop.db")
            .Matches("settings.json")
            .Matches("archive.tar.gz")
            .Matches("a.b")
            .Matches("shop.sqlite3")
            // 8 characters at most, as in .markdown.
            .Matches("readme.markdown")
            .Rejects("readme.markdowns")
            .Rejects("uploads")
            .Rejects(".env")
            .Rejects(".cache.d")
            // A version, or the date in a folder's name.
            .Rejects("v1.2")
            .Rejects("2026.12")
            .Rejects("shop.")
            .Rejects("shop.db-wal")
            .Rejects(""),

        // What Docker doesn't take in a volume's name, in one lowered already.
        PatternCase.For(Type, "NotInName", "9810988a")
            .FindsAll("my files (old)", " ", " (", ")")
            .FindsAll("a@@b", "@@")
            .FindsAll("größe", "öß")
            .FindsAll("Data", "D")
            .Rejects("data")
            .Rejects("my-data_2.old")
            .Rejects(""),
    ];
}
