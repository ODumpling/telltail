using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AlertGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "GroupsCapped",
                table: "AlertRules",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "GroupId",
                table: "AlertHistory",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GroupName",
                table: "AlertHistory",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AlertGroups",
                columns: table => new
                {
                    RuleId = table.Column<int>(type: "integer", nullable: false),
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Values = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    Shortened = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LastValue = table.Column<double>(type: "double precision", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FiringSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FiringNotified = table.Column<bool>(type: "boolean", nullable: false),
                    LastNotifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Muted = table.Column<bool>(type: "boolean", nullable: false),
                    Channels = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlertGroups", x => new { x.RuleId, x.Id });
                    table.ForeignKey(
                        name: "FK_AlertGroups_AlertRules_RuleId",
                        column: x => x.RuleId,
                        principalTable: "AlertRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AlertGroups");

            migrationBuilder.DropColumn(
                name: "GroupsCapped",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "GroupId",
                table: "AlertHistory");

            migrationBuilder.DropColumn(
                name: "GroupName",
                table: "AlertHistory");
        }
    }
}
