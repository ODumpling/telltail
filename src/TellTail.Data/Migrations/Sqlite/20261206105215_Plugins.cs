using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class Plugins : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PluginInstanceId",
                table: "NotificationChannels",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PluginInstanceId",
                table: "ForwardingOutputs",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PluginInstances",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    PluginId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Settings = table.Column<string>(type: "TEXT", maxLength: 65536, nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PluginInstances", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NotificationChannels_PluginInstanceId",
                table: "NotificationChannels",
                column: "PluginInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_ForwardingOutputs_PluginInstanceId",
                table: "ForwardingOutputs",
                column: "PluginInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_PluginInstances_Name",
                table: "PluginInstances",
                column: "Name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_ForwardingOutputs_PluginInstances_PluginInstanceId",
                table: "ForwardingOutputs",
                column: "PluginInstanceId",
                principalTable: "PluginInstances",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_NotificationChannels_PluginInstances_PluginInstanceId",
                table: "NotificationChannels",
                column: "PluginInstanceId",
                principalTable: "PluginInstances",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ForwardingOutputs_PluginInstances_PluginInstanceId",
                table: "ForwardingOutputs");

            migrationBuilder.DropForeignKey(
                name: "FK_NotificationChannels_PluginInstances_PluginInstanceId",
                table: "NotificationChannels");

            migrationBuilder.DropTable(
                name: "PluginInstances");

            migrationBuilder.DropIndex(
                name: "IX_NotificationChannels_PluginInstanceId",
                table: "NotificationChannels");

            migrationBuilder.DropIndex(
                name: "IX_ForwardingOutputs_PluginInstanceId",
                table: "ForwardingOutputs");

            migrationBuilder.DropColumn(
                name: "PluginInstanceId",
                table: "NotificationChannels");

            migrationBuilder.DropColumn(
                name: "PluginInstanceId",
                table: "ForwardingOutputs");
        }
    }
}
