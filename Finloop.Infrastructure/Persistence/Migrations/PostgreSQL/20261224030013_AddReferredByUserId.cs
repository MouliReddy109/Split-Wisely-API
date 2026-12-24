using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Finloop.Infrastructure.Persistence.Migrations.PostgreSQL
{
    /// <inheritdoc />
    public partial class AddReferredByUserId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SettlementApprovalPreferences_GroupId_ReceiverUserId_PayerU~",
                table: "SettlementApprovalPreferences");

            migrationBuilder.AddColumn<Guid>(
                name: "ReferredByUserId",
                table: "Users",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_SettlementApprovalPreferences_GroupId_ReceiverUserId_PayerU~",
                table: "SettlementApprovalPreferences",
                columns: new[] { "GroupId", "ReceiverUserId", "PayerUserId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_SettlementApprovalPreferences_GroupId_ReceiverUserId_PayerU~",
                table: "SettlementApprovalPreferences");

            migrationBuilder.DropColumn(
                name: "ReferredByUserId",
                table: "Users");

            migrationBuilder.CreateIndex(
                name: "IX_SettlementApprovalPreferences_GroupId_ReceiverUserId_PayerU~",
                table: "SettlementApprovalPreferences",
                columns: new[] { "GroupId", "ReceiverUserId", "PayerUserId" });
        }
    }
}
