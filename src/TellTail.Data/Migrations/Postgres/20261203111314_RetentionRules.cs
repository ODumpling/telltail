using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class RetentionRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EventRules",
                table: "RetentionSettings",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.UpdateData(
                table: "RetentionSettings",
                keyColumn: "Id",
                keyValue: 1,
                column: "EventRules",
                value: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EventRules",
                table: "RetentionSettings");
        }
    }
}
