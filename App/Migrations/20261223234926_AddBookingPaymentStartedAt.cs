using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddBookingPaymentStartedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PaymentStartedAt",
                table: "Bookings",
                type: "timestamp with time zone",
                nullable: true,
                comment: "When tin was about to pay KTMB for the current purchase attempt; while set KTMB may hold a paid ticket, so the reverter must not put the booking back on sale");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PaymentStartedAt",
                table: "Bookings");
        }
    }
}
