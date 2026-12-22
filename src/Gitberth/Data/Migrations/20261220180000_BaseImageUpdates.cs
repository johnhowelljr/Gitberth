using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gitberth.Data.Migrations
{
    /// <inheritdoc />
    public partial class BaseImageUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BaseImagePolicy",
                table: "Apps",
                type: "TEXT",
                nullable: false,
                defaultValue: "Notify");

            migrationBuilder.AddColumn<string>(
                name: "BaseImages",
                table: "Apps",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BaseImages",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RebuiltFor",
                table: "Deployments",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BaseImagePolicy",
                table: "Apps");

            migrationBuilder.DropColumn(
                name: "BaseImages",
                table: "Apps");

            migrationBuilder.DropColumn(
                name: "BaseImages",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "RebuiltFor",
                table: "Deployments");
        }
    }
}
