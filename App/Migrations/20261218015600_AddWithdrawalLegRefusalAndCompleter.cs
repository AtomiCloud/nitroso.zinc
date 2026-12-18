using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddWithdrawalLegRefusalAndCompleter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(name: "DispatchStartedAt", table: "WithdrawalLegs",
                type: "timestamp with time zone", nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "CompleterId",
                table: "WithdrawalLegs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CreateRefused",
                table: "WithdrawalLegs",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "DispatchStartedAt", table: "WithdrawalLegs");
            migrationBuilder.DropColumn(
                name: "CompleterId",
                table: "WithdrawalLegs");

            migrationBuilder.DropColumn(
                name: "CreateRefused",
                table: "WithdrawalLegs");
        }
    }
}
