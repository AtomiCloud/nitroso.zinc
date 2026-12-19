using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace App.Migrations
{
    /// <inheritdoc />
    public partial class AddAdminAuditEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AdminAuditEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OccurredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActorId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ActorKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    WalletId = table.Column<Guid>(type: "uuid", nullable: true),
                    UserId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    WithdrawalId = table.Column<Guid>(type: "uuid", nullable: true),
                    LegId = table.Column<Guid>(type: "uuid", nullable: true),
                    LedgerTransactionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    SubjectKind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Amount = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: true),
                    Fee = table.Column<decimal>(type: "numeric(16,8)", precision: 16, scale: 8, nullable: true),
                    Direction = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    BeneficiaryHash = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    Details = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdminAuditEvents", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEvents_ActorId_Seq",
                table: "AdminAuditEvents",
                columns: new[] { "ActorId", "Seq" });

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEvents_OccurredAt",
                table: "AdminAuditEvents",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEvents_Seq",
                table: "AdminAuditEvents",
                column: "Seq",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEvents_WalletId_Seq",
                table: "AdminAuditEvents",
                columns: new[] { "WalletId", "Seq" });

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEvents_WithdrawalId_Seq",
                table: "AdminAuditEvents",
                columns: new[] { "WithdrawalId", "Seq" });

            // Append-only at the database (!A162): no UPDATE, DELETE or TRUNCATE, whoever asks.
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION admin_audit_events_append_only() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'AdminAuditEvents is append-only: % is not allowed', TG_OP
    USING ERRCODE = 'insufficient_privilege';
END;
$$;");
            migrationBuilder.Sql(@"
CREATE TRIGGER ""TR_AdminAuditEvents_AppendOnly""
BEFORE UPDATE OR DELETE ON ""AdminAuditEvents""
FOR EACH ROW EXECUTE FUNCTION admin_audit_events_append_only();");
            migrationBuilder.Sql(@"
CREATE TRIGGER ""TR_AdminAuditEvents_NoTruncate""
BEFORE TRUNCATE ON ""AdminAuditEvents""
FOR EACH STATEMENT EXECUTE FUNCTION admin_audit_events_append_only();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DROP TRIGGER IF EXISTS ""TR_AdminAuditEvents_NoTruncate"" ON ""AdminAuditEvents"";");
            migrationBuilder.Sql(@"DROP TRIGGER IF EXISTS ""TR_AdminAuditEvents_AppendOnly"" ON ""AdminAuditEvents"";");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS admin_audit_events_append_only();");
            migrationBuilder.DropTable(
                name: "AdminAuditEvents");
        }
    }
}
