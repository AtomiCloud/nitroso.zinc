using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddWithdrawalClientRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClientRequestHash",
                table: "Withdrawals",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ClientRequestId",
                table: "Withdrawals",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Withdrawals_WalletId_ClientRequestId",
                table: "Withdrawals",
                columns: new[] { "WalletId", "ClientRequestId" },
                unique: true,
                filter: "\"ClientRequestId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Withdrawals_WalletId_ClientRequestId",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "ClientRequestHash",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "ClientRequestId",
                table: "Withdrawals");
        }
    }
}
