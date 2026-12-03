using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gitberth.Data.Migrations
{
    /// <inheritdoc />
    public partial class GitHostLeftovers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HeadRepo",
                table: "Previews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PreviewForkSecrets",
                table: "Apps",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // An app that previews pull requests from forks already keeps giving those previews what they got so far, its
            // secrets included; every other app starts with the switch off.
            migrationBuilder.Sql("""UPDATE "Apps" SET "PreviewForkSecrets" = "PreviewForks";""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HeadRepo",
                table: "Previews");

            migrationBuilder.DropColumn(
                name: "PreviewForkSecrets",
                table: "Apps");
        }
    }
}
