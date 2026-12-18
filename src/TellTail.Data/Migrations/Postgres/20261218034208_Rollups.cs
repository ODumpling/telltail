using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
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
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.CreateTable(
                name: "RollupLateHours",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Hour = table.Column<long>(type: "bigint", nullable: false),
                    FromTicks = table.Column<long>(type: "bigint", nullable: false),
                    DataKey = table.Column<Guid>(type: "uuid", nullable: true),
                    Queued = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RollupLateHours", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Rollups",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Query = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    Interval = table.Column<TimeSpan>(type: "interval", nullable: false),
                    RetainDays = table.Column<int>(type: "integer", nullable: true),
                    DataKey = table.Column<Guid>(type: "uuid", nullable: false),
                    DataKeyAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    BuildError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    LateSkippedTo = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
