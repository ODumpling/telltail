using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class DashboardVariables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Variables",
                table: "Dashboards",
                type: "jsonb",
                nullable: true);

            // Dashboards saved before variables have none (an empty list, as the model writes one).
            migrationBuilder.Sql("UPDATE \"Dashboards\" SET \"Variables\" = '[]'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Variables",
                table: "Dashboards");
        }
    }
}
