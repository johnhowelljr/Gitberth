using Gitberth.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gitberth.Tests;

/// <summary>
/// The update from 1.14.0, which had sites but no time to live. A Gitberth with sites of files keeps them as they were:
/// both limits start at 0 (no limit), so the first pass after the update deletes none of them. One with no sites, or only
/// apps' site names (which never go), starts at 24 hours, or 6 without a visit, as a new install does.
/// </summary>
public sealed class SiteVisitsMigrationTests
{
    // 1.14.0's last migration.
    private const string Before = "20261215023416_Sites";

    /// <summary>The sites' settings once a 1.14.0 database with these sites is brought up to date.</summary>
    private static Dictionary<string, string> SettingsAfterTheUpdate(params (string Name, bool OfAnApp)[] sites)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options;
        using (var db = new GitberthDb(options)) db.GetService<IMigrator>().Migrate(Before);
        foreach (var (name, ofAnApp) in sites)
        {
            int? appId = null;
            if (ofAnApp)
            {
                // The Apps table is the same then and now, so today's model can add the app.
                using var db = new GitberthDb(options);
                var app = new AppDefinition { Name = name, Slug = name };
                db.Apps.Add(app);
                db.SaveChanges();
                appId = app.Id;
            }
            // As 1.14.0 kept a site, put up the day before: its table had no VisitedAt yet.
            using var insert = connection.CreateCommand();
            insert.CommandText = """INSERT INTO "Sites" ("Name", "AppId", "CreatedAt", "UpdatedAt") VALUES ($name, $app, '2026-12-14 13:00:00', '2026-12-14 13:00:00')""";
            insert.Parameters.AddWithValue("$name", name);
            insert.Parameters.AddWithValue("$app", (object?)appId ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }
        using (var db = new GitberthDb(options)) db.Database.Migrate();
        using var read = connection.CreateCommand();
        read.CommandText = """SELECT "Key", "Value" FROM "Settings" WHERE "Key" LIKE 'sites.%'""";
        using var reader = read.ExecuteReader();
        var settings = new Dictionary<string, string>();
        while (reader.Read()) settings[reader.GetString(0)] = reader.GetString(1);
        return settings;
    }

    [Fact]
    public void A_gitberth_with_sites_of_files_keeps_them_with_no_time_to_live_after_the_update()
    {
        var settings = SettingsAfterTheUpdate(("my-site", false), ("todo-api", true));

        Assert.Equal("0", settings["sites.lifetime"]);
        Assert.Equal("0", settings["sites.idle"]);
    }

    [Fact]
    public void A_gitberth_with_no_sites_of_files_starts_at_24_hours_or_6_without_a_visit()
    {
        Assert.Empty(SettingsAfterTheUpdate());
        // An app's site name never goes by itself, so it keeps nothing from the defaults.
        Assert.Empty(SettingsAfterTheUpdate(("todo-api", true)));
    }
}
