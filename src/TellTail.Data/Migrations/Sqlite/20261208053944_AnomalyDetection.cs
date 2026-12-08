using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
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
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Both");

            migrationBuilder.AddColumn<double>(
                name: "AnomalyMinDeviation",
                table: "AlertRules",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<TimeSpan>(
                name: "AnomalyMinHistory",
                table: "AlertRules",
                type: "TEXT",
                nullable: false,
                defaultValue: new TimeSpan(0, 0, 0, 0, 0));

            migrationBuilder.AddColumn<double>(
                name: "AnomalySensitivity",
                table: "AlertRules",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BandlessSince",
                table: "AlertRules",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BaselineBasis",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BaselineError",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BaselineRefreshedAt",
                table: "AlertRules",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Condition",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Threshold");

            migrationBuilder.AddColumn<double>(
                name: "LastExpected",
                table: "AlertRules",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "BandlessSince",
                table: "AlertGroups",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "LastExpected",
                table: "AlertGroups",
                type: "REAL",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AlertBaselines",
                columns: table => new
                {
                    RuleId = table.Column<int>(type: "INTEGER", nullable: false),
                    SeriesId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    Values = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: true),
                    Basis = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ComputedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    HistoryFrom = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    LearnedFrom = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Shortened = table.Column<bool>(type: "INTEGER", nullable: false),
                    Samples = table.Column<int>(type: "INTEGER", nullable: false),
                    Slots = table.Column<string>(type: "TEXT", nullable: false)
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
