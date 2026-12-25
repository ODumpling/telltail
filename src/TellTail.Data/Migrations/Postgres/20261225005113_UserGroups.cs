using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class UserGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Groups",
                table: "UsedSamlMessages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Groups",
                table: "AspNetUsers",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "GroupsProvider",
                table: "AspNetUsers",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "GroupsUpdatedAt",
                table: "AspNetUsers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Groups",
                table: "AccessPolicies",
                type: "text",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Groups",
                table: "UsedSamlMessages");

            migrationBuilder.DropColumn(
                name: "Groups",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "GroupsProvider",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "GroupsUpdatedAt",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "Groups",
                table: "AccessPolicies");
        }
    }
}
