using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AlertChannelDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FiringNotified",
                table: "AlertRuleChannels",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastNotifiedAt",
                table: "AlertRuleChannels",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NotificationError",
                table: "AlertRuleChannels",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Revision",
                table: "AlertRuleChannels",
                type: "integer",
                nullable: false,
                defaultValue: 0);


            // Links start with their rule's state, so a firing already notified isn't sent again after the upgrade.
            migrationBuilder.Sql(
                """
                UPDATE "AlertRuleChannels" SET
                    "FiringNotified" = (SELECT r."FiringNotified" FROM "AlertRules" r WHERE r."Id" = "AlertRuleChannels"."RuleId"),
                    "LastNotifiedAt" = (SELECT r."LastNotifiedAt" FROM "AlertRules" r WHERE r."Id" = "AlertRuleChannels"."RuleId");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FiringNotified",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "LastNotifiedAt",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "NotificationError",
                table: "AlertRuleChannels");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "AlertRuleChannels");
        }
    }
}
