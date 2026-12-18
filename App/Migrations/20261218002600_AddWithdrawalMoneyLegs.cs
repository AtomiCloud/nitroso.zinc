using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddWithdrawalMoneyLegs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "Flow",
                table: "Withdrawals",
                type: "smallint",
                nullable: false,
                defaultValue: (byte)0);

            migrationBuilder.AddColumn<string>(
                name: "ManualReason",
                table: "Withdrawals",
                type: "character varying(4096)",
                maxLength: 4096,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "QuoteHash",
                table: "Withdrawals",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReserveCollectedAt",
                table: "Withdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SyncDiff",
                table: "Withdrawals",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddColumn<DateTime>(
                name: "SyncedAt",
                table: "Withdrawals",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Verified",
                table: "Withdrawals",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "WithdrawalLegs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WithdrawalId = table.Column<Guid>(type: "uuid", nullable: false),
                    LegNo = table.Column<int>(type: "integer", nullable: false),
                    Rail = table.Column<byte>(type: "smallint", nullable: false),
                    RailChanged = table.Column<bool>(type: "boolean", nullable: false),
                    RailChangedReason = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    Gross = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    Fee = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    Net = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    AbsorbedByFee = table.Column<bool>(type: "boolean", nullable: false),
                    Verified = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<byte>(type: "smallint", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    HasCard = table.Column<bool>(type: "boolean", nullable: false),
                    CardBrand = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CardLast4 = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: true),
                    RefundFragmentId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConfirmationNumber = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PayoutFee = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: true),
                    PayoutAttempt = table.Column<int>(type: "integer", nullable: false),
                    ReconcileAttempts = table.Column<int>(type: "integer", nullable: false),
                    PayoutPostSettlementFailure = table.Column<bool>(type: "boolean", nullable: false),
                    GatewayStatus = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    GatewayCheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PayoutLastError = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    PayoutReference = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: true),
                    PayoutRemarks = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    PayoutRequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Receipt = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PayoutReceipt = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PayNowFullName = table.Column<string>(type: "character varying(140)", maxLength: 140, nullable: true),
                    PayNowPhone = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PostSettlementFailure = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WithdrawalLegs", x => x.Id);
                    table.CheckConstraint("CK_WithdrawalLegs_Identity", "\"LegNo\" > 0 AND \"Attempt\" >= 0");
                    table.CheckConstraint("CK_WithdrawalLegs_Money", "\"Gross\" > 0 AND \"Fee\" >= 0 AND \"Net\" >= 0 AND \"Gross\" = \"Fee\" + \"Net\"");
                    table.CheckConstraint("CK_WithdrawalLegs_PayoutFee", "\"PayoutFee\" IS NULL OR (\"PayoutFee\" >= 0 AND \"PayoutFee\" = \"Fee\")");
                    table.CheckConstraint("CK_WithdrawalLegs_RefundRail", "\"RefundFragmentId\" IS NULL OR \"Rail\" = 0");
                    table.ForeignKey(
                        name: "FK_WithdrawalLegs_WithdrawalRefunds_RefundFragmentId",
                        column: x => x.RefundFragmentId,
                        principalTable: "WithdrawalRefunds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WithdrawalLegs_Withdrawals_WithdrawalId",
                        column: x => x.WithdrawalId,
                        principalTable: "Withdrawals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WithdrawalLegSlices",
                columns: table => new
                {
                    LegId = table.Column<Guid>(type: "uuid", nullable: false),
                    LotId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    Fee = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    Source = table.Column<short>(type: "smallint", nullable: false),
                    PieceCreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    PaymentIntentId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WithdrawalLegSlices", x => new { x.LegId, x.LotId });
                    table.CheckConstraint("CK_WithdrawalLegSlices_Money", "\"Amount\" > 0 AND \"Fee\" >= 0 AND \"Fee\" <= \"Amount\"");
                    table.ForeignKey(
                        name: "FK_WithdrawalLegSlices_WalletLots_LotId",
                        column: x => x.LotId,
                        principalTable: "WalletLots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WithdrawalLegSlices_WithdrawalLegs_LegId",
                        column: x => x.LegId,
                        principalTable: "WithdrawalLegs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WithdrawalLegs_RefundFragmentId",
                table: "WithdrawalLegs",
                column: "RefundFragmentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WithdrawalLegs_WithdrawalId_LegNo",
                table: "WithdrawalLegs",
                columns: new[] { "WithdrawalId", "LegNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WithdrawalLegSlices_LotId",
                table: "WithdrawalLegSlices",
                column: "LotId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WithdrawalLegSlices");

            migrationBuilder.DropTable(
                name: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "Flow",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "ManualReason",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "QuoteHash",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "ReserveCollectedAt",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "SyncDiff",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "SyncedAt",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "Verified",
                table: "Withdrawals");
        }
    }
}
