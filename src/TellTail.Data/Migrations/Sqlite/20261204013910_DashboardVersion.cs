using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class DashboardVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Version",
                table: "Dashboards",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Version",
                table: "Dashboards");
        }
    }
}
