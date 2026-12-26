using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.PostgresTenants
{
    /// <inheritdoc />
    public partial class ConsoleSaml : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ConsoleSamlMessages",
                schema: "telltail_tenants",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConsoleSamlMessages", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ConsoleSamlMessages_ExpiresAt",
                schema: "telltail_tenants",
                table: "ConsoleSamlMessages",
                column: "ExpiresAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConsoleSamlMessages",
                schema: "telltail_tenants");
        }
    }
}
