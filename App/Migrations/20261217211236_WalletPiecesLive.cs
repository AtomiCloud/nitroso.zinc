using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class WalletPiecesLive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PiecesVersion",
                table: "Wallets",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "PiecesBroken",
                table: "Wallets",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "WithdrawalId",
                table: "Transactions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_WithdrawalId",
                table: "Transactions",
                column: "WithdrawalId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Transactions_WithdrawalId",
                table: "Transactions");

            migrationBuilder.DropColumn(
                name: "PiecesVersion",
                table: "Wallets");

            migrationBuilder.DropColumn(
                name: "PiecesBroken",
                table: "Wallets");

            migrationBuilder.DropColumn(
                name: "WithdrawalId",
                table: "Transactions");
        }
    }
}
