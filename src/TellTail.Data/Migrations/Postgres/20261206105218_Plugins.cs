using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TellTail.Data.Migrations.Postgres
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
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PluginInstanceId",
                table: "ForwardingOutputs",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PluginInstances",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PluginId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Settings = table.Column<string>(type: "character varying(65536)", maxLength: 65536, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
