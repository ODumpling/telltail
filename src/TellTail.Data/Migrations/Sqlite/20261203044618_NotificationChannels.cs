using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class NotificationChannels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NotificationChannels",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    Secret = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Recipients = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotificationChannels", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AlertRuleChannels",
                columns: table => new
                {
                    ChannelId = table.Column<int>(type: "INTEGER", nullable: false),
                    RuleId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlertRuleChannels", x => new { x.ChannelId, x.RuleId });
                    table.ForeignKey(
                        name: "FK_AlertRuleChannels_AlertRules_RuleId",
                        column: x => x.RuleId,
                        principalTable: "AlertRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AlertRuleChannels_NotificationChannels_ChannelId",
                        column: x => x.ChannelId,
                        principalTable: "NotificationChannels",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AlertRuleChannels_RuleId",
                table: "AlertRuleChannels",
                column: "RuleId");

            // Each rule's webhook becomes a channel of its own, linked to it. The table is new, so channel ids can
            // reuse rule ids for the link.
            migrationBuilder.Sql("""
                INSERT INTO NotificationChannels (Id, Name, Kind, Url, Secret, Recipients, CreatedAt, UpdatedAt)
                SELECT Id, substr(Title, 1, 190) || ' webhook', 'Webhook', WebhookUrl, WebhookSecret, NULL, CreatedAt, UpdatedAt
                FROM AlertRules WHERE WebhookUrl IS NOT NULL AND WebhookUrl <> '';
                INSERT INTO AlertRuleChannels (ChannelId, RuleId)
                SELECT Id, Id FROM AlertRules WHERE WebhookUrl IS NOT NULL AND WebhookUrl <> '';
                """);

            // SQLite's own DROP COLUMN, not a table rebuild: a rebuild turns foreign keys off outside the transaction.
            migrationBuilder.Sql("ALTER TABLE \"AlertRules\" DROP COLUMN \"WebhookSecret\";");
            migrationBuilder.Sql("ALTER TABLE \"AlertRules\" DROP COLUMN \"WebhookUrl\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WebhookSecret",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WebhookUrl",
                table: "AlertRules",
                type: "TEXT",
                maxLength: 2000,
                nullable: true);

            // Back to one webhook per rule: its first linked webhook channel (other kinds are lost).
            migrationBuilder.Sql("""
                UPDATE AlertRules SET
                    WebhookUrl = (SELECT c.Url FROM AlertRuleChannels l JOIN NotificationChannels c ON c.Id = l.ChannelId
                        WHERE l.RuleId = AlertRules.Id AND c.Kind = 'Webhook' ORDER BY c.Id LIMIT 1),
                    WebhookSecret = (SELECT c.Secret FROM AlertRuleChannels l JOIN NotificationChannels c ON c.Id = l.ChannelId
                        WHERE l.RuleId = AlertRules.Id AND c.Kind = 'Webhook' ORDER BY c.Id LIMIT 1);
                """);

            migrationBuilder.DropTable(
                name: "AlertRuleChannels");

            migrationBuilder.DropTable(
                name: "NotificationChannels");
        }
    }
}
