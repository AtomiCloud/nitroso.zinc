using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddNotRunningRefund : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EndReason",
                table: "Bookings",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MissingTrains",
                columns: table => new
                {
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    Direction = table.Column<int>(type: "integer", nullable: false),
                    Time = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                    Since = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastCountedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Reads = table.Column<int>(type: "integer", nullable: false),
                    Suspicious = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MissingTrains", x => new { x.Date, x.Direction, x.Time });
                });

            migrationBuilder.CreateTable(
                name: "NotRunningEmails",
                columns: table => new
                {
                    BookingId = table.Column<Guid>(type: "uuid", nullable: false),
                    RefundedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Refunded = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: false),
                    BoostFee = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: true),
                    ClaimedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ReportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotRunningEmails", x => x.BookingId);
                });

            migrationBuilder.CreateTable(
                name: "TrainLists",
                columns: table => new
                {
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    Direction = table.Column<int>(type: "integer", nullable: false),
                    Times = table.Column<TimeOnly[]>(type: "time without time zone[]", nullable: false),
                    ReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrainLists", x => new { x.Date, x.Direction });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MissingTrains");

            migrationBuilder.DropTable(
                name: "NotRunningEmails");

            migrationBuilder.DropTable(
                name: "TrainLists");

            migrationBuilder.DropColumn(
                name: "EndReason",
                table: "Bookings");
        }
    }
}
