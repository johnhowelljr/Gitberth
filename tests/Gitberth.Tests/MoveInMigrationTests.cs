using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.MoveIn;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gitberth.Tests;

/// <summary>
/// The update from 1.17.0 (migration MoveIn): its apps come through with no build settings and no Move in line, and take
/// both afterwards. The migration only adds the two columns.
/// </summary>
public sealed class MoveInMigrationTests
{
    // 1.17.0's last migration.
    private const string Before = "20261216150021_GuestPasses";

    [Fact]
    public void An_app_from_before_has_no_build_settings_and_takes_them_afterwards()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options;
        using (var db = new GitberthDb(options)) db.GetService<IMigrator>().Migrate(Before);
        var before = OldAppRows.Columns(connection);
        Assert.DoesNotContain("BuildSettings", before);
        OldAppRows.Insert(connection, "shop");

        using (var db = new GitberthDb(options))
        {
            db.Database.Migrate();
            // Add-only: every column there was is still there, and the two new ones (and AppFunctions' DetectedFunctions,
            // VercelSwitches' and BaseImageUpdates', after it).
            Assert.Equal(before.Order(StringComparer.Ordinal).Concat(["BuildSettings", "DetectedFunctions", "MovedFrom", "VercelSwitches", "BaseImagePolicy", "BaseImages", "ThroughEdge", "Analytics", "EdgeHeld", "PasswordScope", "PasswordHash", "PasswordVersion", "PasswordDays", "BypassSecret", "ChecksGate", "RollingRelease", "Firewall", "PreviewHostAccess", "NotesProtected"]).Order(StringComparer.Ordinal),
                OldAppRows.Columns(connection).Order(StringComparer.Ordinal));
            var app = db.Apps.Single();
            Assert.Equal(("shop", (string?)null, (string?)null), (app.Slug, app.BuildSettings, app.MovedFrom));
            // 1.19's switch: an app from before gives its previews and environments none of its extra permissions.
            Assert.False(app.PreviewHostAccess);
            Assert.True(GitAppSettings.ToGit(app).Build!.IsEmpty);
            app.BuildSettings = BuildSettings.ToJson(new BuildSettings { StartCommand = "node server.js" });
            app.MovedFrom = MovedFrom.ToJson(new MovedFrom(HostKind.Vercel, "shop", null, new DateTime(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc)));
            db.SaveChanges();
        }
        using (var db = new GitberthDb(options))
        {
            var app = db.Apps.Single();
            Assert.Equal("node server.js", BuildSettings.FromJson(app.BuildSettings).StartCommand);
            Assert.Equal((HostKind.Vercel, "shop"), (MovedFrom.FromJson(app.MovedFrom)!.Host, MovedFrom.FromJson(app.MovedFrom)!.Project));
        }
    }
}
