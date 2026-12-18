using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddWithdrawalSingleSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SourceCardBrand",
                table: "Withdrawals",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceCardLast4",
                table: "Withdrawals",
                type: "character varying(4)",
                maxLength: 4,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceKey",
                table: "Withdrawals",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "SourceKind",
                table: "Withdrawals",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReturnEmailClaimedAt",
                table: "WithdrawalLegs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReturnedAt",
                table: "WithdrawalLegs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_WithdrawalLegs_Returned",
                table: "WithdrawalLegs",
                sql: "\"Status\" <> 7 OR (\"Rail\" = 0 AND \"ReturnedAt\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_WithdrawalLegs_Returned",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "SourceCardBrand",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "SourceCardLast4",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "SourceKey",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "SourceKind",
                table: "Withdrawals");

            migrationBuilder.DropColumn(
                name: "ReturnEmailClaimedAt",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "ReturnedAt",
                table: "WithdrawalLegs");
        }
    }
}
