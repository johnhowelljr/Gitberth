using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gitberth.Data.Migrations
{
    /// <inheritdoc />
    public partial class SiteVisits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "VisitedAt",
                table: "Sites",
                type: "TEXT",
                nullable: true);

            // The time to live comes with this column. A Gitberth that has sites of files already (from 1.14.0) keeps them
            // as they were, with no limit until one is chosen on the Sites page: otherwise the first pass after the update
            // would delete each one put up over a day before, or unchanged for 6 hours, since no visit was noted yet.
            migrationBuilder.Sql("""
                INSERT OR IGNORE INTO "Settings" ("Key", "Value")
                SELECT 'sites.lifetime', '0' WHERE EXISTS (SELECT 1 FROM "Sites" WHERE "AppId" IS NULL);
                """);
            migrationBuilder.Sql("""
                INSERT OR IGNORE INTO "Settings" ("Key", "Value")
                SELECT 'sites.idle', '0' WHERE EXISTS (SELECT 1 FROM "Sites" WHERE "AppId" IS NULL);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VisitedAt",
                table: "Sites");
        }
    }
}
