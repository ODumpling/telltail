using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TellTail.Data.Migrations.PostgresTenants
{
    /// <inheritdoc />
    public partial class ConsoleTwoFactor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SecondFactor",
                schema: "telltail_tenants",
                table: "Tokens",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "FailedCodes",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "MustSetUpTwoFactor",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TwoFactorEnabledAt",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TwoFactorLastStep",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "TwoFactorLockouts",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TwoFactorSecret",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TwoFactorUses",
                schema: "telltail_tenants",
                table: "SuperAdmins",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "RecoveryCodes",
                schema: "telltail_tenants",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SuperAdminId = table.Column<int>(type: "integer", nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecoveryCodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RecoveryCodes_SuperAdmins_SuperAdminId",
                        column: x => x.SuperAdminId,
                        principalSchema: "telltail_tenants",
                        principalTable: "SuperAdmins",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RecoveryCodes_SuperAdminId_CodeHash",
                schema: "telltail_tenants",
                table: "RecoveryCodes",
                columns: new[] { "SuperAdminId", "CodeHash" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RecoveryCodes",
                schema: "telltail_tenants");

            migrationBuilder.DropColumn(
                name: "SecondFactor",
                schema: "telltail_tenants",
                table: "Tokens");

            migrationBuilder.DropColumn(
                name: "FailedCodes",
                schema: "telltail_tenants",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "MustSetUpTwoFactor",
                schema: "telltail_tenants",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorEnabledAt",
                schema: "telltail_tenants",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorLastStep",
                schema: "telltail_tenants",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorLockouts",
                schema: "telltail_tenants",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorSecret",
                schema: "telltail_tenants",
                table: "SuperAdmins");

            migrationBuilder.DropColumn(
                name: "TwoFactorUses",
                schema: "telltail_tenants",
                table: "SuperAdmins");
        }
    }
}
