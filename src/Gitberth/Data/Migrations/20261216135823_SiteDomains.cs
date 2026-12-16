using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gitberth.Data.Migrations
{
    /// <inheritdoc />
    public partial class SiteDomains : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Domain",
                table: "Sites",
                type: "TEXT",
                nullable: true);

            // The sites there are stay under the domain they're under now (sites.domain, the only one before 1.17), so
            // another domain made the default later doesn't move them.
            migrationBuilder.Sql("""
                UPDATE "Sites" SET "Domain" = (SELECT "Value" FROM "Settings" WHERE "Key" = 'sites.domain')
                WHERE "Domain" IS NULL AND EXISTS (SELECT 1 FROM "Settings" WHERE "Key" = 'sites.domain' AND "Value" IS NOT NULL AND "Value" <> '');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Domain",
                table: "Sites");
        }
    }
}
