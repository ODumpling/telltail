using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class ProfilesRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ProfilesDays",
                table: "RetentionSettings",
                type: "integer",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "RetentionSettings",
                keyColumn: "Id",
                keyValue: 1,
                column: "ProfilesDays",
                value: null);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProfilesDays",
                table: "RetentionSettings");
        }
    }
}
