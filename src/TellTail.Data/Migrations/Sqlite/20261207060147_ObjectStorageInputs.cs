using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TellTail.Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class ObjectStorageInputs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "S3Inputs",
                columns: table => new
                {
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Bucket = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    Prefix = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    Endpoint = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Since = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_S3Inputs", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "S3InputObjects",
                columns: table => new
                {
                    Input = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Key = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    ETag = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Lines = table.Column<long>(type: "INTEGER", nullable: false),
                    Offset = table.Column<long>(type: "INTEGER", nullable: false),
                    Completed = table.Column<bool>(type: "INTEGER", nullable: false),
                    Unreadable = table.Column<bool>(type: "INTEGER", nullable: false),
                    Failures = table.Column<int>(type: "INTEGER", nullable: false),
                    RetryAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_S3InputObjects", x => new { x.Input, x.Key });
                    table.ForeignKey(
                        name: "FK_S3InputObjects_S3Inputs_Input",
                        column: x => x.Input,
                        principalTable: "S3Inputs",
                        principalColumn: "Name",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "S3InputObjects");

            migrationBuilder.DropTable(
                name: "S3Inputs");
        }
    }
}
