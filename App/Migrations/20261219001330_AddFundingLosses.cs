using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddFundingLosses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FundingLosses",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<short>(type: "smallint", nullable: false),
                    GatewayObjectId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PaymentIntentId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    WalletId = table.Column<Guid>(type: "uuid", nullable: true),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    Currency = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    LastEventName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    LastEventId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    FirstSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Freezes = table.Column<bool>(type: "boolean", nullable: false),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolvedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ResolutionNote = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FundingLosses", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WithdrawalRefunds_AirwallexRefundId",
                table: "WithdrawalRefunds",
                column: "AirwallexRefundId");

            migrationBuilder.CreateIndex(
                name: "IX_FundingLosses_Kind_GatewayObjectId",
                table: "FundingLosses",
                columns: new[] { "Kind", "GatewayObjectId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FundingLosses_WalletId",
                table: "FundingLosses",
                column: "WalletId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FundingLosses");

            migrationBuilder.DropIndex(
                name: "IX_WithdrawalRefunds_AirwallexRefundId",
                table: "WithdrawalRefunds");
        }
    }
}
