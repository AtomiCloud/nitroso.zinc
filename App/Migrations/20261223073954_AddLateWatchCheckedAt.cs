using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddLateWatchCheckedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LateWatchCheckedAt",
                table: "Withdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LateWatchCheckedAt",
                table: "WithdrawalRefunds",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Withdrawals_LateWatchCheckedAt",
                table: "Withdrawals",
                column: "LateWatchCheckedAt");

            migrationBuilder.CreateIndex(
                name: "IX_WithdrawalRefunds_LateWatchCheckedAt",
                table: "WithdrawalRefunds",
                column: "LateWatchCheckedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Withdrawals_LateWatchCheckedAt",
                table: "Withdrawals");

            migrationBuilder.DropIndex(
                name: "IX_WithdrawalRefunds_LateWatchCheckedAt",
                table: "WithdrawalRefunds");

            migrationBuilder.DropColumn(
                name: "LateWatchCheckedAt",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "LateWatchCheckedAt",
                table: "WithdrawalRefunds");
        }
    }
}
