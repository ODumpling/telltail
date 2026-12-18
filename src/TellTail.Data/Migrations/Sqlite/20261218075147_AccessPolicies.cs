using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AccessPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RunAsUserId",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RunScopeKey",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RunScopeSince",
                table: "AlertRules",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChangedByUserId",
                table: "AlertRuleChannels",
                type: "TEXT",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChangedUnderPolicies",
                table: "AlertRuleChannels",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NotificationErrorScopeKey",
                table: "AlertRuleChannels",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScopeKey",
                table: "AlertHistory",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScopeKey",
                table: "AlertGroups",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AccessPolicies",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Filter = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: true),
                    HiddenAttributes = table.Column<string>(type: "TEXT", nullable: false),
                    Roles = table.Column<string>(type: "TEXT", nullable: false),
                    UserIds = table.Column<string>(type: "TEXT", nullable: false),
                    ApiKeyIds = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccessPolicies", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccessPolicies_Name",
                table: "AccessPolicies",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccessPolicies");

            migrationBuilder.DropColumn(
                name: "RunAsUserId",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "RunScopeKey",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "RunScopeSince",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "ChangedByUserId",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "ChangedUnderPolicies",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "NotificationErrorScopeKey",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "ScopeKey",
                table: "AlertHistory");

            migrationBuilder.DropColumn(
                name: "ScopeKey",
                table: "AlertGroups");
        }
    }
}
