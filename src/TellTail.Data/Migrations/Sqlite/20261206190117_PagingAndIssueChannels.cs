using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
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
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IssueType",
                table: "NotificationChannels",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Labels",
                table: "NotificationChannels",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Project",
                table: "NotificationChannels",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Severity",
                table: "NotificationChannels",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TitleTemplate",
                table: "NotificationChannels",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Token",
                table: "NotificationChannels",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Username",
                table: "NotificationChannels",
                type: "TEXT",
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
