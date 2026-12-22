using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gitberth.Data.Migrations
{
    /// <inheritdoc />
    public partial class Environments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SharedVariables_Key_Scope",
                table: "SharedVariables");

            migrationBuilder.DropIndex(
                name: "IX_EnvVars_AppId_Key_Scope",
                table: "EnvVars");

            migrationBuilder.AddColumn<string>(
                name: "Environment",
                table: "SharedVariables",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Databases",
                table: "Previews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Environment",
                table: "Previews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Pattern",
                table: "Previews",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Environment",
                table: "EnvVars",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_SharedVariables_Key_Scope_Environment",
                table: "SharedVariables",
                columns: new[] { "Key", "Scope", "Environment" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EnvVars_AppId_Key_Scope_Environment",
                table: "EnvVars",
                columns: new[] { "AppId", "Key", "Scope", "Environment" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SharedVariables_Key_Scope_Environment",
                table: "SharedVariables");

            migrationBuilder.DropIndex(
                name: "IX_EnvVars_AppId_Key_Scope_Environment",
                table: "EnvVars");

            migrationBuilder.DropColumn(
                name: "Environment",
                table: "SharedVariables");

            migrationBuilder.DropColumn(
                name: "Databases",
                table: "Previews");

            migrationBuilder.DropColumn(
                name: "Environment",
                table: "Previews");

            migrationBuilder.DropColumn(
                name: "Pattern",
                table: "Previews");

            migrationBuilder.DropColumn(
                name: "Environment",
                table: "EnvVars");

            migrationBuilder.CreateIndex(
                name: "IX_SharedVariables_Key_Scope",
                table: "SharedVariables",
                columns: new[] { "Key", "Scope" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EnvVars_AppId_Key_Scope",
                table: "EnvVars",
                columns: new[] { "AppId", "Key", "Scope" },
                unique: true);
        }
    }
}
