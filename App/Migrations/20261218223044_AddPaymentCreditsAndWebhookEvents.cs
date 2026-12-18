using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentCreditsAndWebhookEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentCredits",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    WalletId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentCredits", x => x.PaymentId);
                });

            migrationBuilder.CreateTable(
                name: "WebhookEvents",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    State = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WebhookEvents", x => x.EventId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WebhookEvents_ReceivedAt",
                table: "WebhookEvents",
                column: "ReceivedAt");

            // Every payment that already has its linked Deposit ledger row was
            // credited: give it the immutable marker too, so the new fence
            // covers history. Additive and idempotent (PaymentId is unique on
            // both sides; ON CONFLICT keeps a re-run harmless).
            migrationBuilder.Sql(
                "INSERT INTO \"PaymentCredits\" (\"PaymentId\", \"WalletId\", \"Amount\", \"CreatedAt\") " +
                "SELECT \"PaymentId\", \"WalletId\", \"Amount\", \"CreatedAt\" FROM \"Transactions\" " +
                "WHERE \"PaymentId\" IS NOT NULL ON CONFLICT (\"PaymentId\") DO NOTHING;");

            // A payment whose Deposit ledger row was already deleted still has its
            // wallet lot (WalletLots.PaymentId survives the deletion): that proves
            // it was credited, so it must carry a marker too. Where several lots
            // point at one payment the earliest wins.
            migrationBuilder.Sql(
                "INSERT INTO \"PaymentCredits\" (\"PaymentId\", \"WalletId\", \"Amount\", \"CreatedAt\") " +
                "SELECT DISTINCT ON (\"PaymentId\") \"PaymentId\", \"WalletId\", \"Original\", \"CreatedAt\" FROM \"WalletLots\" " +
                "WHERE \"PaymentId\" IS NOT NULL ORDER BY \"PaymentId\", \"CreatedAt\" ON CONFLICT (\"PaymentId\") DO NOTHING;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaymentCredits");

            migrationBuilder.DropTable(
                name: "WebhookEvents");
        }
    }
}
