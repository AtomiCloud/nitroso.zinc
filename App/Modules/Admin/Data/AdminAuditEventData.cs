using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Admin.Data;

// One immutable admin money action (owner decision !A162). Append-only: the migration installs a trigger
// that refuses UPDATE, DELETE and TRUNCATE. No foreign keys on purpose: nothing may cascade into it.
// Ids and amounts only; a PayNow beneficiary is a keyed hash (BeneficiaryHash), never a name or phone.
public class AdminAuditEventData
{
  public Guid Id { get; set; }

  [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
  public long Seq { get; set; }

  public DateTime OccurredAt { get; set; }

  [MaxLength(256)] public string ActorId { get; set; } = string.Empty;
  [MaxLength(16)] public string ActorKind { get; set; } = string.Empty;
  [MaxLength(64)] public string Type { get; set; } = string.Empty;
  [MaxLength(64)] public string Outcome { get; set; } = string.Empty;

  public Guid? WalletId { get; set; }
  [MaxLength(256)] public string? UserId { get; set; }
  public Guid? WithdrawalId { get; set; }
  public Guid? LegId { get; set; }
  public Guid? LedgerTransactionId { get; set; }
  public Guid? SubjectId { get; set; }
  [MaxLength(64)] public string? SubjectKind { get; set; }

  [Precision(16, 8)] public decimal? Amount { get; set; }
  [Precision(16, 8)] public decimal? Fee { get; set; }
  [MaxLength(16)] public string Direction { get; set; } = string.Empty;

  [MaxLength(4096)] public string? Reason { get; set; }
  [MaxLength(1024)] public string? BeneficiaryHash { get; set; }

  [Column(TypeName = "jsonb")] public string Details { get; set; } = "{}";
}
