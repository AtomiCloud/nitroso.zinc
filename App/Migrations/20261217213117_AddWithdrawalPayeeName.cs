using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddWithdrawalPayeeName : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "GatewayCheckedAt",
                table: "Withdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GatewayStatus",
                table: "Withdrawals",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayeeName",
                table: "Withdrawals",
                type: "character varying(140)",
                maxLength: 140,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PayoutEmailClaimedAt",
                table: "Withdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayoutLastError",
                table: "Withdrawals",
                type: "character varying(4096)",
                maxLength: 4096,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayoutReceipt",
                table: "Withdrawals",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayoutReference",
                table: "Withdrawals",
                type: "character varying(140)",
                maxLength: 140,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayoutRemarks",
                table: "Withdrawals",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PayoutRequestedAt",
                table: "Withdrawals",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GatewayCheckedAt",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "GatewayStatus",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "PayeeName",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "PayoutEmailClaimedAt",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "PayoutLastError",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "PayoutReceipt",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "PayoutReference",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "PayoutRemarks",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "PayoutRequestedAt",
                table: "Withdrawals");
        }
    }
}
