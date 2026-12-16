using Gitberth.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gitberth.Tests;

/// <summary>
/// The update from 1.16.0, whose sites all lived under one domain (sites.domain): each site there is says so afterwards,
/// so another domain made the default later doesn't move it.
/// </summary>
public sealed class SiteDomainsMigrationTests
{
    // 1.16.0's last migration.
    private const string Before = "20261215181650_SiteVisits";

    private static List<(string Name, string? Domain)> SitesAfterTheUpdate(string? domain, params string[] names)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite(connection).Options;
        using (var db = new GitberthDb(options)) db.GetService<IMigrator>().Migrate(Before);
        using (var command = connection.CreateCommand())
        {
            if (domain is not null)
            {
                command.CommandText = """INSERT INTO "Settings" ("Key", "Value") VALUES ('sites.domain', $domain)""";
                command.Parameters.AddWithValue("$domain", domain);
                command.ExecuteNonQuery();
            }
        }
        foreach (var name in names)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = """INSERT INTO "Sites" ("Name", "CreatedAt", "UpdatedAt") VALUES ($name, '2026-12-16 10:00:00', '2026-12-16 10:00:00')""";
            insert.Parameters.AddWithValue("$name", name);
            insert.ExecuteNonQuery();
        }
        using (var db = new GitberthDb(options)) db.Database.Migrate();
        using var read = connection.CreateCommand();
        read.CommandText = """SELECT "Name", "Domain" FROM "Sites" ORDER BY "Name" """;
        using var reader = read.ExecuteReader();
        var sites = new List<(string, string?)>();
        while (reader.Read()) sites.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return sites;
    }

    [Fact]
    public void The_sites_there_are_stay_under_the_domain_they_were_under()
    {
        Assert.Equal([("docs", "example.net"), ("shop", "example.net")], SitesAfterTheUpdate("example.net", "docs", "shop"));
    }

    [Fact]
    public void With_no_domain_the_sites_have_none_and_go_under_the_first_one_chosen()
    {
        Assert.Equal([("docs", (string?)null)], SitesAfterTheUpdate(null, "docs"));
    }
}
