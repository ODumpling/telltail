using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class ErrorGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ErrorGroupEnvironment",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ErrorGroupService",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ErrorGroupsCheckedUntil",
                table: "AlertRules",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Query");

            migrationBuilder.CreateTable(
                name: "ErrorGroups",
                columns: table => new
                {
                    Fingerprint = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Type = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    Culprit = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    IgnoredUntil = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RegressedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    StatusChangedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    StatusChangedBy = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ErrorGroups", x => x.Fingerprint);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ErrorGroups_CreatedAt",
                table: "ErrorGroups",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_ErrorGroups_Status",
                table: "ErrorGroups",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_ErrorGroups_StatusChangedAt",
                table: "ErrorGroups",
                column: "StatusChangedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ErrorGroups");

            migrationBuilder.DropColumn(
                name: "ErrorGroupEnvironment",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "ErrorGroupService",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "ErrorGroupsCheckedUntil",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "AlertRules");
        }
    }
}
