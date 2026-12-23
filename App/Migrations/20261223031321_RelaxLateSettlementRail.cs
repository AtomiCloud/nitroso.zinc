using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class RelaxLateSettlementRail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_WithdrawalLegs_LateSettlement",
                table: "WithdrawalLegs");

            migrationBuilder.AddCheckConstraint(
                name: "CK_WithdrawalLegs_LateSettlement",
                table: "WithdrawalLegs",
                sql: "(\"LateSettledAt\" IS NULL OR \"Status\" IN (2, 3, 5, 7)) AND (\"LateResolvedAt\" IS NULL OR \"LateSettledAt\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_WithdrawalLegs_LateSettlement",
                table: "WithdrawalLegs");

            migrationBuilder.AddCheckConstraint(
                name: "CK_WithdrawalLegs_LateSettlement",
                table: "WithdrawalLegs",
                sql: "(\"LateSettledAt\" IS NULL OR (\"Rail\" = 0 AND \"Status\" IN (2, 3, 5, 7))) AND (\"LateResolvedAt\" IS NULL OR \"LateSettledAt\" IS NOT NULL)");
        }
    }
}
