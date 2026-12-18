using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class Rollups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DeletedBefore",
                table: "RetentionSettings",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.CreateTable(
                name: "RollupLateHours",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Hour = table.Column<long>(type: "INTEGER", nullable: false),
                    FromTicks = table.Column<long>(type: "INTEGER", nullable: false),
                    DataKey = table.Column<Guid>(type: "TEXT", nullable: true),
                    Queued = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RollupLateHours", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Rollups",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    NormalizedName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Query = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    Interval = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    RetainDays = table.Column<int>(type: "INTEGER", nullable: true),
                    DataKey = table.Column<Guid>(type: "TEXT", nullable: false),
                    DataKeyAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    BuildError = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    LateSkippedTo = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Rollups", x => x.Id);
                });

            migrationBuilder.UpdateData(
                table: "RetentionSettings",
                keyColumn: "Id",
                keyValue: 1,
                column: "DeletedBefore",
                value: "[]");

            migrationBuilder.CreateIndex(
                name: "IX_RollupLateHours_Hour",
                table: "RollupLateHours",
                column: "Hour");

            migrationBuilder.CreateIndex(
                name: "IX_Rollups_NormalizedName",
                table: "Rollups",
                column: "NormalizedName",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RollupLateHours");

            migrationBuilder.DropTable(
                name: "Rollups");

            migrationBuilder.DropColumn(
                name: "DeletedBefore",
                table: "RetentionSettings");
        }
    }
}
