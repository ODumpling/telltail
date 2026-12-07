using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AnomalyDetection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AnomalyDirection",
                table: "AlertRules",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Both");

            migrationBuilder.AddColumn<double>(
                name: "AnomalyMinDeviation",
                table: "AlertRules",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<TimeSpan>(
                name: "AnomalyMinHistory",
                table: "AlertRules",
                type: "interval",
                nullable: false,
                defaultValue: new TimeSpan(0, 0, 0, 0, 0));

            migrationBuilder.AddColumn<double>(
                name: "AnomalySensitivity",
                table: "AlertRules",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BandlessSince",
                table: "AlertRules",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BaselineBasis",
                table: "AlertRules",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BaselineError",
                table: "AlertRules",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BaselineRefreshedAt",
                table: "AlertRules",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Condition",
                table: "AlertRules",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Threshold");

            migrationBuilder.AddColumn<double>(
                name: "LastExpected",
                table: "AlertRules",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BandlessSince",
                table: "AlertGroups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "LastExpected",
                table: "AlertGroups",
                type: "double precision",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AlertBaselines",
                columns: table => new
                {
                    RuleId = table.Column<int>(type: "integer", nullable: false),
                    SeriesId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Values = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Basis = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ComputedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    HistoryFrom = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LearnedFrom = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Shortened = table.Column<bool>(type: "boolean", nullable: false),
                    Samples = table.Column<int>(type: "integer", nullable: false),
                    Slots = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlertBaselines", x => new { x.RuleId, x.SeriesId });
                    table.ForeignKey(
                        name: "FK_AlertBaselines_AlertRules_RuleId",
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
                name: "AlertBaselines");

            migrationBuilder.DropColumn(
                name: "AnomalyDirection",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "AnomalyMinDeviation",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "AnomalyMinHistory",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "AnomalySensitivity",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "BandlessSince",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "BaselineBasis",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "BaselineError",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "BaselineRefreshedAt",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "Condition",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "LastExpected",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "BandlessSince",
                table: "AlertGroups");

            migrationBuilder.DropColumn(
                name: "LastExpected",
                table: "AlertGroups");
        }
    }
}
