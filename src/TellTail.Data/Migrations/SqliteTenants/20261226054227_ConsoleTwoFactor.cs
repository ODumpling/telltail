using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.SqliteTenants
{
    /// <inheritdoc />
    public partial class ConsoleTwoFactor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SecondFactor",
                table: "Tokens",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "FailedCodes",
                table: "SuperAdmins",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "MustSetUpTwoFactor",
                table: "SuperAdmins",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "TwoFactorEnabledAt",
                table: "SuperAdmins",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TwoFactorLastStep",
                table: "SuperAdmins",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "TwoFactorLockouts",
                table: "SuperAdmins",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TwoFactorSecret",
                table: "SuperAdmins",
                type: "TEXT",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TwoFactorUses",
                table: "SuperAdmins",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "RecoveryCodes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SuperAdminId = table.Column<int>(type: "INTEGER", nullable: false),
                    CodeHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoveryCodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RecoveryCodes_SuperAdmins_SuperAdminId",
                        column: x => x.SuperAdminId,
                        principalTable: "SuperAdmins",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryCodes_SuperAdminId_CodeHash",
                table: "RecoveryCodes",
                columns: new[] { "SuperAdminId", "CodeHash" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RecoveryCodes");

            migrationBuilder.DropColumn(
                name: "SecondFactor",
                table: "Tokens");

            migrationBuilder.DropColumn(
                name: "FailedCodes",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "MustSetUpTwoFactor",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorEnabledAt",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorLastStep",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorLockouts",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorSecret",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorUses",
                table: "SuperAdmins");
        }
    }
}
