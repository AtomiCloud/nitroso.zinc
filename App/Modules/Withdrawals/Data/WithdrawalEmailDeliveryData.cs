using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// Bookkeeping for ONE withdrawal money email (a kind per withdrawal, or per leg): which attempt is running, when the
// next retry is due, why the last one failed. The once-only guard is still the claim column on Withdrawals /
// WithdrawalLegs (old pods know only that); this table only adds "retry after a definite failure" and "flag what is
// uncertain". Additive: old pods never read or write it. No foreign key (no lock on Withdrawals, a wiped user's
// withdrawal leaves an inert row). Never holds an address, a name or a message: ids, enum words and an exception type.
[PrimaryKey(nameof(WithdrawalId), nameof(Kind), nameof(LegId))]
public class WithdrawalEmailDeliveryData
{
  public Guid WithdrawalId { get; set; }

  // WithdrawalEmailKind by name
  [MaxLength(32)]
  public string Kind { get; set; } = string.Empty;

  // the leg for a per-leg email; Guid.Empty for a per-withdrawal one (a key column cannot be null)
  public Guid LegId { get; set; }

  // WithdrawalEmailDeliveryState by name
  [MaxLength(16)]
  public string State { get; set; } = string.Empty;

  // failed attempts so far
  public int Attempts { get; set; }

  // the claim value of the running attempt: the release / settle only act on THEIR OWN claim
  public DateTime? ClaimedAt { get; set; }

  public DateTime? NextAttemptAt { get; set; }

  // a Held row (Completed email waiting for a card refund ARN): when the hold ends and the email goes out without it
  public DateTime? HoldUntil { get; set; }

  public DateTime? FirstFailedAt { get; set; }

  // the exception TYPE or a reason code, never a message (messages can echo the recipient)
  [MaxLength(128)]
  public string? LastError { get; set; }

  public DateTime CreatedAt { get; set; }

  public DateTime UpdatedAt { get; set; }

  public DateTime? SentAt { get; set; }

  public DateTime? FlaggedAt { get; set; }
}
