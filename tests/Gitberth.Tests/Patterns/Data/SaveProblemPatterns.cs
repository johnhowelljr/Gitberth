namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Data/SaveProblem.cs: the columns a UNIQUE constraint SQLite refused a save on names.</summary>
public sealed class SaveProblemPatterns : IPatternTable
{
    private const string Type = "Gitberth.Data.SaveProblem";

    public static IEnumerable<PatternCase> Cases =>
    [
        // SQLite's message for a unique index or a primary key: each column as table.column, a comma and a space between.
        // What follows (the quote and full stop Microsoft.Data.Sqlite puts round it) isn't taken.
        PatternCase.For(Type, "UniqueColumns", "9dc32f10")
            .Matches("UNIQUE constraint failed: Apps.Name", ("columns", "Apps.Name"))
            .Matches("SQLite Error 19: 'UNIQUE constraint failed: Apps.Name'.", ("columns", "Apps.Name"))
            .Matches("SQLite Error 19: 'UNIQUE constraint failed: Settings.Key'.", ("columns", "Settings.Key"))
            .Matches("SQLite Error 19: 'UNIQUE constraint failed: AppDomains.AppId, AppDomains.Host'.", ("columns", "AppDomains.AppId, AppDomains.Host"))
            .Matches("UNIQUE constraint failed: Volumes.AppId, Volumes.Name, Volumes.Target", ("columns", "Volumes.AppId, Volumes.Name, Volumes.Target"))
            .Matches("UNIQUE constraint failed: Shared_Variables.Name_2", ("columns", "Shared_Variables.Name_2"))
            // A column after the comma that isn't table.column ends the list there; no space after the comma, likewise.
            .Matches("UNIQUE constraint failed: Apps.Name, Slug", ("columns", "Apps.Name"))
            .Matches("UNIQUE constraint failed: Apps.Name,Apps.Slug", ("columns", "Apps.Name"))
            .Matches("UNIQUE constraint failed: Apps.Name, ", ("columns", "Apps.Name"))
            .FindsAll("UNIQUE constraint failed: Apps.Name\nUNIQUE constraint failed: Apps.Slug", "UNIQUE constraint failed: Apps.Name",
                "UNIQUE constraint failed: Apps.Slug")
            // The other constraints, and an index on an expression (no column to name), which SaveProblem says plainly.
            .Rejects("NOT NULL constraint failed: Apps.Name")
            .Rejects("FOREIGN KEY constraint failed")
            .Rejects("CHECK constraint failed: Port > 0")
            .Rejects("UNIQUE constraint failed: index 'IX_Apps_LowerName'")
            .Rejects("UNIQUE constraint failed: Name")
            .Rejects("UNIQUE constraint failed: .Name")
            .Rejects("UNIQUE constraint failed: Apps.")
            .Rejects("UNIQUE constraint failed:Apps.Name")
            .Rejects("UNIQUE constraint failed:  Apps.Name")
            .Rejects("unique constraint failed: Apps.Name")
            .Rejects("UNIQUE  constraint failed: Apps.Name")
            .Rejects(""),
    ];
}
