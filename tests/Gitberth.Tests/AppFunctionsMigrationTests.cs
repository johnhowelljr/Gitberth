using Gitberth.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gitberth.Tests;

/// <summary>
/// The update from 1.18.0 (migration AppFunctions): its apps come through with no functions noted, and take the line their
/// next deploy finds. The migration only adds the column.
/// </summary>
public sealed class AppFunctionsMigrationTests
{
    // 1.18.0's last migration.
    private const string Before = "20261216200419_MoveIn";

    [Fact]
    public void An_app_from_before_has_no_functions_noted_and_takes_them_afterwards()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options;
        using (var db = new GitberthDb(options)) db.GetService<IMigrator>().Migrate(Before);
        var before = OldAppRows.Columns(connection);
        Assert.DoesNotContain("DetectedFunctions", before);
        OldAppRows.Insert(connection, "inkwell");

        using (var db = new GitberthDb(options))
        {
            db.Database.Migrate();
            // (VercelSwitches' column and BaseImageUpdates' two come after it.)
            Assert.Equal(before.Append("DetectedFunctions").Concat(["VercelSwitches", "BaseImagePolicy", "BaseImages", "ThroughEdge", "Analytics", "EdgeHeld", "PasswordScope", "PasswordHash", "PasswordVersion", "PasswordDays", "BypassSecret", "ChecksGate", "RollingRelease", "Firewall", "PreviewHostAccess", "NotesProtected"]).Order(StringComparer.Ordinal), OldAppRows.Columns(connection).Order(StringComparer.Ordinal));
            var app = db.Apps.Single();
            Assert.Equal(("inkwell", (string?)null), (app.Slug, app.DetectedFunctions));
            app.DetectedFunctions = "3 from api/ (Node, Python)";
            db.SaveChanges();
        }
        using (var db = new GitberthDb(options)) Assert.Equal("3 from api/ (Node, Python)", db.Apps.Single().DetectedFunctions);
    }
}
