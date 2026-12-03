using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class RedactionRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RedactionRules",
                table: "ApiKeys",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.CreateTable(
                name: "RedactionSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Rules = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RedactionSettings", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "RedactionSettings",
                columns: new[] { "Id", "Rules" },
                values: new object[] { 1, "[{\"Pattern\":\"*password*\",\"Action\":\"Mask\"},{\"Pattern\":\"*passwd*\",\"Action\":\"Mask\"},{\"Pattern\":\"pwd\",\"Action\":\"Mask\"},{\"Pattern\":\"*secret*\",\"Action\":\"Mask\"},{\"Pattern\":\"*token\",\"Action\":\"Mask\"},{\"Pattern\":\"*authorization*\",\"Action\":\"Mask\"},{\"Pattern\":\"*cookie*\",\"Action\":\"Mask\"},{\"Pattern\":\"*api?key*\",\"Action\":\"Mask\"},{\"Pattern\":\"*apikey*\",\"Action\":\"Mask\"},{\"Pattern\":\"*credential*\",\"Action\":\"Mask\"},{\"Pattern\":\"*private?key*\",\"Action\":\"Mask\"},{\"Pattern\":\"*privatekey*\",\"Action\":\"Mask\"},{\"Pattern\":\"*connection?string*\",\"Action\":\"Mask\"},{\"Pattern\":\"*connectionstring*\",\"Action\":\"Mask\"},{\"Pattern\":\"*card?number*\",\"Action\":\"Mask\"},{\"Pattern\":\"*cardnumber*\",\"Action\":\"Mask\"},{\"Pattern\":\"cvv\",\"Action\":\"Mask\"}]" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RedactionSettings");

            migrationBuilder.DropColumn(
                name: "RedactionRules",
                table: "ApiKeys");
        }
    }
}
