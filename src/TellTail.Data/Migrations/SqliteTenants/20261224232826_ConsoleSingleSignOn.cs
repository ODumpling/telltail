using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.SqliteTenants
{
    /// <inheritdoc />
    public partial class ConsoleSingleSignOn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExternalIssuer",
                table: "SuperAdmins",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalSubject",
                table: "SuperAdmins",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ConsoleKeys",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    FriendlyName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    Xml = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConsoleKeys", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SuperAdmins_ExternalIssuer_ExternalSubject",
                table: "SuperAdmins",
                columns: new[] { "ExternalIssuer", "ExternalSubject" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConsoleKeys");

            migrationBuilder.DropIndex(
                name: "IX_SuperAdmins_ExternalIssuer_ExternalSubject",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "ExternalIssuer",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "ExternalSubject",
                table: "SuperAdmins");
        }
    }
}
