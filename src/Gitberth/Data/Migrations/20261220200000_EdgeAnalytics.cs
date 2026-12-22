using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gitberth.Data.Migrations
{
    /// <inheritdoc />
    public partial class EdgeAnalytics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every app from before goes through Gitberth's edge and is counted, as a new one is.
            migrationBuilder.AddColumn<bool>(
                name: "ThroughEdge",
                table: "Apps",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "Analytics",
                table: "Apps",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "EdgeHeld",
                table: "Apps",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ThroughEdge",
                table: "Apps");

            migrationBuilder.DropColumn(
                name: "Analytics",
                table: "Apps");

            migrationBuilder.DropColumn(
                name: "EdgeHeld",
                table: "Apps");
        }
    }
}
