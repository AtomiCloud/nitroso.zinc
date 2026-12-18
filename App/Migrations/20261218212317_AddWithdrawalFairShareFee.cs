using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddWithdrawalFairShareFee : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "FeeCap",
                table: "Withdrawals",
                type: "numeric(16,8)",
                precision: 16,
                scale: 8,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "FeeFlat",
                table: "Withdrawals",
                type: "numeric(16,8)",
                precision: 16,
                scale: 8,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "FeePercentage",
                table: "Withdrawals",
                type: "numeric(16,8)",
                precision: 16,
                scale: 8,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "FinalFee",
                table: "Withdrawals",
                type: "numeric(16,8)",
                precision: 16,
                scale: 8,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "FeeRetained",
                table: "WithdrawalLegs",
                type: "numeric(16,8)",
                precision: 16,
                scale: 8,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddCheckConstraint(
                name: "CK_WithdrawalLegs_FeeRetained",
                table: "WithdrawalLegs",
                sql: "\"FeeRetained\" >= 0 AND \"FeeRetained\" <= \"Gross\" AND (\"FeeRetained\" = 0 OR \"Status\" = 7)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_WithdrawalLegs_FeeRetained",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "FeeCap",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "FeeFlat",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "FeePercentage",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "FinalFee",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "FeeRetained",
                table: "WithdrawalLegs");
        }
    }
}
