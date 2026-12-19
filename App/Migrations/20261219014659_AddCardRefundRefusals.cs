using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddCardRefundRefusals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "CardRefusalAllowance",
                table: "Withdrawals",
                type: "numeric(16,8)",
                precision: 16,
                scale: 8,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateTime>(
                name: "CardRefusalEmailClaimedAt",
                table: "Withdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CardRefusalParkedAttempt",
                table: "Withdrawals",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CardRefundRefusals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentIntentId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    WalletId = table.Column<Guid>(type: "uuid", nullable: false),
                    WithdrawalId = table.Column<Guid>(type: "uuid", nullable: false),
                    FragmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    ReturnedAmount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    GatewayRefundId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProvenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardRefundRefusals", x => x.Id);
                    table.CheckConstraint("CK_CardRefundRefusals_Amount", "\"Amount\" > 0 AND \"ReturnedAmount\" >= 0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_CardRefundRefusals_PaymentIntentId_GatewayRefundId",
                table: "CardRefundRefusals",
                columns: new[] { "PaymentIntentId", "GatewayRefundId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardRefundRefusals_WalletId",
                table: "CardRefundRefusals",
                column: "WalletId");

            migrationBuilder.CreateIndex(
                name: "IX_CardRefundRefusals_WithdrawalId",
                table: "CardRefundRefusals",
                column: "WithdrawalId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CardRefundRefusals");

            migrationBuilder.DropColumn(
                name: "CardRefusalAllowance",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "CardRefusalEmailClaimedAt",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "CardRefusalParkedAttempt",
                table: "Withdrawals");
        }
    }
}
