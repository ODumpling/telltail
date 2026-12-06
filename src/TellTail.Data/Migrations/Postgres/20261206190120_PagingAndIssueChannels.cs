using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class PagingAndIssueChannels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BodyTemplate",
                table: "NotificationChannels",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IssueType",
                table: "NotificationChannels",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Labels",
                table: "NotificationChannels",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Project",
                table: "NotificationChannels",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Severity",
                table: "NotificationChannels",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TitleTemplate",
                table: "NotificationChannels",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Token",
                table: "NotificationChannels",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Username",
                table: "NotificationChannels",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BodyTemplate",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "IssueType",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "Labels",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "Project",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "Severity",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "TitleTemplate",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "Token",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "Username",
                table: "NotificationChannels");
        }
    }
}
