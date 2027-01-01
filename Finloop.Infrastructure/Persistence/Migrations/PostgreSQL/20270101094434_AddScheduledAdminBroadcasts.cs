using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Finloop.Infrastructure.Persistence.Migrations.PostgreSQL
{
    /// <inheritdoc />
    public partial class AddScheduledAdminBroadcasts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PushFailed",
                table: "AdminBroadcasts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "ScheduledForUtc",
                table: "AdminBroadcasts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SentAtUtc",
                table: "AdminBroadcasts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Status",
                table: "AdminBroadcasts",
                type: "text",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PushFailed",
                table: "AdminBroadcasts");

            migrationBuilder.DropColumn(
                name: "ScheduledForUtc",
                table: "AdminBroadcasts");

            migrationBuilder.DropColumn(
                name: "SentAtUtc",
                table: "AdminBroadcasts");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "AdminBroadcasts");
        }
    }
}
