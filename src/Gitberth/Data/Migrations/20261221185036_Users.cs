using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gitberth.Data.Migrations
{
    /// <inheritdoc />
    public partial class Users : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "UserId",
                table: "ApiTokens",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Users",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserName = table.Column<string>(type: "TEXT", nullable: false),
                    NormalizedName = table.Column<string>(type: "TEXT", nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    Email = table.Column<string>(type: "TEXT", nullable: true),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", nullable: false),
                    Stamp = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastSignInAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Users", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "UserLinks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    TokenHash = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<int>(type: "INTEGER", nullable: true),
                    Note = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UsedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_UserLinks_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ApiTokens_UserId",
                table: "ApiTokens",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_UserLinks_TokenHash",
                table: "UserLinks",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserLinks_UserId",
                table: "UserLinks",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Users_NormalizedName",
                table: "Users",
                column: "NormalizedName",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_ApiTokens_Users_UserId",
                table: "ApiTokens",
                column: "UserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            // The admin of a Gitberth from before users becomes the first user: an Owner called admin, with the same password
            // and the same stamp, so every browser signed in before stays signed in. Their API tokens are theirs. A new
            // Gitberth has no admin yet: its first start makes the Owner (AdminAuthService.EnsureAdminPasswordAsync).
            migrationBuilder.Sql("""
                INSERT INTO "Users" ("UserName", "NormalizedName", "DisplayName", "Email", "Role", "PasswordHash", "Stamp", "CreatedAt", "LastSignInAt", "CreatedBy")
                SELECT 'admin', 'admin', 'admin', NULL, 'Owner', "Value",
                       COALESCE((SELECT "Value" FROM "Settings" WHERE "Key" = 'admin.stamp'), ''),
                       strftime('%Y-%m-%d %H:%M:%f', 'now'), NULL, NULL
                FROM "Settings" WHERE "Key" = 'admin.passwordHash';
                """);
            migrationBuilder.Sql("""UPDATE "ApiTokens" SET "UserId" = (SELECT "Id" FROM "Users" WHERE "NormalizedName" = 'admin') WHERE "UserId" IS NULL;""");
            migrationBuilder.Sql("""DELETE FROM "Settings" WHERE "Key" IN ('admin.passwordHash', 'admin.stamp');""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                INSERT OR REPLACE INTO "Settings" ("Key", "Value")
                SELECT 'admin.passwordHash', "PasswordHash" FROM "Users" WHERE "Role" = 'Owner' ORDER BY "Id" LIMIT 1;
                """);
            migrationBuilder.Sql("""
                INSERT OR REPLACE INTO "Settings" ("Key", "Value")
                SELECT 'admin.stamp', "Stamp" FROM "Users" WHERE "Role" = 'Owner' AND "Stamp" <> '' ORDER BY "Id" LIMIT 1;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_ApiTokens_Users_UserId",
                table: "ApiTokens");

            migrationBuilder.DropTable(
                name: "UserLinks");

            migrationBuilder.DropTable(
                name: "Users");

            migrationBuilder.DropIndex(
                name: "IX_ApiTokens_UserId",
                table: "ApiTokens");

            migrationBuilder.DropColumn(
                name: "UserId",
                table: "ApiTokens");
        }
    }
}
