using Gitberth.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gitberth.Tests;

/// <summary>
/// The update that keeps what an app's vercel.json says about when commits deploy (migration VercelSwitches): apps from
/// before come through with nothing kept, and take it from their next deploy. The migration only adds the column.
/// </summary>
public sealed class VercelSwitchesMigrationTests
{
    // The migration before it.
    private const string Before = "20261220120000_AppFunctions";

    [Fact]
    public void An_app_from_before_keeps_nothing_and_takes_its_switches_afterwards()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options;
        using (var db = new GitberthDb(options)) db.GetService<IMigrator>().Migrate(Before);
        var before = OldAppRows.Columns(connection);
        Assert.DoesNotContain("VercelSwitches", before);
        OldAppRows.Insert(connection, "inkwell");

        using (var db = new GitberthDb(options))
        {
            db.Database.Migrate();
            // (BaseImageUpdates' two columns come after it.)
            Assert.Equal(before.Append("VercelSwitches").Concat(["BaseImagePolicy", "BaseImages", "ThroughEdge", "Analytics", "EdgeHeld", "PasswordScope", "PasswordHash", "PasswordVersion", "PasswordDays", "BypassSecret", "ChecksGate", "RollingRelease", "Firewall", "PreviewHostAccess", "NotesProtected"]).Order(StringComparer.Ordinal), OldAppRows.Columns(connection).Order(StringComparer.Ordinal));
            var app = db.Apps.Single();
            Assert.Equal(("inkwell", (string?)null), (app.Slug, app.VercelSwitches));
            app.VercelSwitches = """{"git":{"deploymentEnabled":{"dev":false}}}""";
            db.SaveChanges();
        }
        using (var db = new GitberthDb(options)) Assert.Equal("""{"git":{"deploymentEnabled":{"dev":false}}}""", db.Apps.Single().VercelSwitches);
    }
}
