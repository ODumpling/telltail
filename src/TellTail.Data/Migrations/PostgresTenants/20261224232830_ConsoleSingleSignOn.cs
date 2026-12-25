using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TellTail.Data.Migrations.PostgresTenants
{
    /// <inheritdoc />
    public partial class ConsoleSingleSignOn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExternalIssuer",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalSubject",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ConsoleKeys",
                schema: "telltail_tenants",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FriendlyName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Xml = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConsoleKeys", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SuperAdmins_ExternalIssuer_ExternalSubject",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                columns: new[] { "ExternalIssuer", "ExternalSubject" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConsoleKeys",
                schema: "telltail_tenants");

            migrationBuilder.DropIndex(
                name: "IX_SuperAdmins_ExternalIssuer_ExternalSubject",
                schema: "telltail_tenants",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "ExternalIssuer",
                schema: "telltail_tenants",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "ExternalSubject",
                schema: "telltail_tenants",
                table: "SuperAdmins");
        }
    }
}
