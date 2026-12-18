using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddWithdrawalManualClaimLateSettlement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LateResolutionNote",
                table: "WithdrawalLegs",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LateResolvedAt",
                table: "WithdrawalLegs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LateResolvedBy",
                table: "WithdrawalLegs",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LateSettledAt",
                table: "WithdrawalLegs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManualClaimNote",
                table: "WithdrawalLegs",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ManualClaimedAt",
                table: "WithdrawalLegs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ManualClaimedBy",
                table: "WithdrawalLegs",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_WithdrawalLegs_LateSettledAt",
                table: "WithdrawalLegs",
                column: "LateSettledAt",
                filter: "\"LateSettledAt\" IS NOT NULL AND \"LateResolvedAt\" IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_WithdrawalLegs_LateSettlement",
                table: "WithdrawalLegs",
                sql: "(\"LateSettledAt\" IS NULL OR (\"Rail\" = 0 AND \"Status\" IN (2, 3, 5, 7))) AND (\"LateResolvedAt\" IS NULL OR \"LateSettledAt\" IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_WithdrawalLegs_ManualClaim",
                table: "WithdrawalLegs",
                sql: "(\"ManualClaimedBy\" IS NULL) = (\"ManualClaimedAt\" IS NULL) AND (\"ManualClaimedBy\" IS NULL OR \"Rail\" = 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WithdrawalLegs_LateSettledAt",
                table: "WithdrawalLegs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_WithdrawalLegs_LateSettlement",
                table: "WithdrawalLegs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_WithdrawalLegs_ManualClaim",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "LateResolutionNote",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "LateResolvedAt",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "LateResolvedBy",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "LateSettledAt",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "ManualClaimNote",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "ManualClaimedAt",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "ManualClaimedBy",
                table: "WithdrawalLegs");
        }
    }
}
