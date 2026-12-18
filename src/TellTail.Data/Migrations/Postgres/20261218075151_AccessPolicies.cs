using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AccessPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RunAsUserId",
                table: "AlertRules",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RunScopeKey",
                table: "AlertRules",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RunScopeSince",
                table: "AlertRules",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChangedByUserId",
                table: "AlertRuleChannels",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChangedUnderPolicies",
                table: "AlertRuleChannels",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NotificationErrorScopeKey",
                table: "AlertRuleChannels",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScopeKey",
                table: "AlertHistory",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScopeKey",
                table: "AlertGroups",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AccessPolicies",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Filter = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    HiddenAttributes = table.Column<string>(type: "text", nullable: false),
                    Roles = table.Column<string>(type: "text", nullable: false),
                    UserIds = table.Column<string>(type: "text", nullable: false),
                    ApiKeyIds = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccessPolicies", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccessPolicies_Name",
                table: "AccessPolicies",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccessPolicies");

            migrationBuilder.DropColumn(
                name: "RunAsUserId",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "RunScopeKey",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "RunScopeSince",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "ChangedByUserId",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "ChangedUnderPolicies",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "NotificationErrorScopeKey",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "ScopeKey",
                table: "AlertHistory");

            migrationBuilder.DropColumn(
                name: "ScopeKey",
                table: "AlertGroups");
        }
    }
}
