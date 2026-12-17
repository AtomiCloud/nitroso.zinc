using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Domain.Payment;

// One stored Payments row, as the sync sees it.
public record StoredPaymentFact
{
  public required Guid PaymentId { get; init; }

  // the gateway's intent id (Payments.ExternalReference)
  public required string IntentId { get; init; }

  public required string Status { get; init; }

  public required decimal Amount { get; init; }

  public required decimal CapturedAmount { get; init; }

  // true when a Deposit ledger row is linked to this payment: the wallet was
  // credited for it (Transactions.PaymentId is UNIQUE, so at most once)
  public required bool HasDepositRow { get; init; }
}

public record GatewayAttemptFact
{
  public required string Status { get; init; }

  // payment_method.type, e.g. card / paynow / googlepay; null when unknown
  public string? PaymentMethodType { get; init; }
}

public record GatewayRefundFact
{
  public required decimal Amount { get; init; }

  public required string Status { get; init; }
}

// What the gateway says about ONE intent. Verified=false means the facts are
// the last data we saw (a call timed out or errored) — good for a report,
// never good enough to write.
public record GatewayIntentFact
{
  public required string IntentId { get; init; }

  public required string Status { get; init; }

  public required decimal CapturedAmount { get; init; }

  public IReadOnlyList<GatewayAttemptFact> Attempts { get; init; } = [];

  public IReadOnlyList<GatewayRefundFact> Refunds { get; init; } = [];

  public bool Verified { get; init; } = true;
}

public enum PaymentRepairKind
{
  // the wallet was credited, the gateway says the money arrived, but the
  // stored row was regressed: put it back to SUCCEEDED + captured. Applied.
  RestoreSucceeded,

  // the gateway says the money arrived but no Deposit row exists: the wallet
  // was never credited. REPORT ONLY — never applied, never auto-credited.
  MissedCredit,
}

public record PaymentRepair
{
  public required PaymentRepairKind Kind { get; init; }

  public required Guid PaymentId { get; init; }

  public required string IntentId { get; init; }

  public required string OldStatus { get; init; }

  public required decimal OldCaptured { get; init; }

  public required string NewStatus { get; init; }

  public required decimal NewCaptured { get; init; }

  // human-readable gateway facts that justify the repair
  public required string Evidence { get; init; }

  // false when the facts are last-known, not freshly read
  public required bool Verified { get; init; }

  public string KindName =>
    this.Kind switch
    {
      PaymentRepairKind.RestoreSucceeded => "restore-succeeded",
      PaymentRepairKind.MissedCredit => "missed-credit",
      _ => this.Kind.ToString(),
    };

  // only a verified restore is ever written
  public bool IsApplicable => this.Kind == PaymentRepairKind.RestoreSucceeded && this.Verified;
}

public record PaymentSyncPlan
{
  public required IReadOnlyList<PaymentRepair> Repairs { get; init; }

  // intent id -> captured minus every non-FAILED refund, floored at 0
  public required IReadOnlyDictionary<string, decimal> RefundRoomByIntent { get; init; }
}

// Pure reconciliation of stored payments against the gateway's facts.
//
// A payment "really succeeded" when its intent is SUCCEEDED, or any attempt
// reached PAID / SETTLED / CAPTURE_REQUESTED — an intent can read CANCELLED
// (or REQUIRES_*) afterwards while the attempt already took the money.
//
// Repairs only ever move a row TOWARDS the guard-approved state, so running
// the plan again after applying it yields nothing (idempotent).
public static class PaymentSync
{
  public const string FailedRefund = "FAILED";

  private static readonly string[] PaidAttemptStatuses = ["PAID", "SETTLED", "CAPTURE_REQUESTED"];

  public static bool AttemptTookMoney(string status) =>
    PaidAttemptStatuses.Contains(status, StringComparer.OrdinalIgnoreCase);

  public static bool GatewayShowsMoneyArrived(GatewayIntentFact fact) =>
    string.Equals(fact.Status, PaymentStatusGuard.Succeeded, StringComparison.OrdinalIgnoreCase)
    || fact.Attempts.Any(a => AttemptTookMoney(a.Status));

  // what is still refundable on an intent: captured minus every refund that
  // is not FAILED (in flight and settled both hold the money)
  public static decimal RefundRoom(decimal captured, IEnumerable<GatewayRefundFact> refunds)
  {
    var refunded = refunds
      .Where(r => !string.Equals(r.Status, FailedRefund, StringComparison.OrdinalIgnoreCase))
      .Sum(r => r.Amount);
    return Math.Max(0m, captured - refunded);
  }

  public static PaymentSyncPlan Plan(
    IEnumerable<StoredPaymentFact> stored,
    IReadOnlyDictionary<string, GatewayIntentFact> facts
  )
  {
    var repairs = new List<PaymentRepair>();
    var room = new SortedDictionary<string, decimal>(StringComparer.Ordinal);

    foreach (var row in stored.OrderBy(x => x.IntentId, StringComparer.Ordinal).ThenBy(x => x.PaymentId))
    {
      if (!facts.TryGetValue(row.IntentId, out var fact))
        continue;

      var arrived = GatewayShowsMoneyArrived(fact);
      var captured = Math.Max(fact.CapturedAmount, 0m);
      var capturedFromAmount = false;
      if (arrived && captured == 0m)
      {
        // the gateway reports no captured figure but shows the money in
        // (prod has no partial captures): the intent amount is what arrived
        captured = row.Amount;
        capturedFromAmount = true;
      }

      if (arrived)
      {
        var target = Math.Max(captured, row.CapturedAmount);
        if (row.HasDepositRow)
        {
          // the guard decides: a SUCCEEDED row is frozen (status and captured
          // amount — the wallet was credited at that figure, a mismatch is a
          // manual-review matter, not a repair), CANCELLED yields to
          // SUCCEEDED, anything else moves
          var alreadySucceeded = string.Equals(
            row.Status,
            PaymentStatusGuard.Succeeded,
            StringComparison.OrdinalIgnoreCase
          );
          if (
            !alreadySucceeded
            && PaymentStatusGuard.ShouldApply(
              row.Status,
              row.CapturedAmount,
              PaymentStatusGuard.Succeeded,
              target
            )
          )
            repairs.Add(
              new PaymentRepair
              {
                Kind = PaymentRepairKind.RestoreSucceeded,
                PaymentId = row.PaymentId,
                IntentId = row.IntentId,
                OldStatus = row.Status,
                OldCaptured = row.CapturedAmount,
                NewStatus = PaymentStatusGuard.Succeeded,
                NewCaptured = target,
                Evidence = Describe(fact, capturedFromAmount),
                Verified = fact.Verified,
              }
            );
        }
        else
        {
          repairs.Add(
            new PaymentRepair
            {
              Kind = PaymentRepairKind.MissedCredit,
              PaymentId = row.PaymentId,
              IntentId = row.IntentId,
              OldStatus = row.Status,
              OldCaptured = row.CapturedAmount,
              NewStatus = row.Status,
              NewCaptured = row.CapturedAmount,
              Evidence = Describe(fact, capturedFromAmount),
              Verified = fact.Verified,
            }
          );
        }
      }

      // refund room is read against what the gateway holds; a row that is
      // about to be restored is judged at its restored captured amount
      var effectiveCaptured = arrived ? Math.Max(captured, row.CapturedAmount) : fact.CapturedAmount;
      if (effectiveCaptured > 0m)
        room[row.IntentId] = RefundRoom(effectiveCaptured, fact.Refunds);
    }

    return new PaymentSyncPlan { Repairs = repairs, RefundRoomByIntent = room };
  }

  private static string Describe(GatewayIntentFact fact, bool capturedFromAmount)
  {
    var attempts = fact.Attempts.Count == 0
      ? "none"
      : string.Join(
        ",",
        fact.Attempts.Select(a =>
          a.PaymentMethodType is null ? a.Status : $"{a.Status}({a.PaymentMethodType})"
        )
      );
    var captured = fact.CapturedAmount.ToString("0.00######", CultureInfo.InvariantCulture);
    var note = capturedFromAmount ? " captured-from-intent-amount" : string.Empty;
    var verified = fact.Verified ? string.Empty : " last-known-unverified";
    return $"intent={fact.Status} captured={captured} attempts={attempts}{note}{verified}";
  }

  // The token an apply must echo: a hash of exactly the writes a dry run
  // would make (verified restore-succeeded repairs) plus the scope. Any
  // change in the data — a new regression, a different captured figure, a
  // row already fixed — changes it, so a stale diff can never be applied.
  public static string ConfirmToken(string scope, IEnumerable<PaymentRepair> repairs)
  {
    var sb = new StringBuilder();
    sb.Append(scope.Trim().ToLowerInvariant()).Append('\n');
    foreach (var r in repairs.Where(x => x.IsApplicable).OrderBy(x => x.PaymentId))
      sb.Append(r.PaymentId)
        .Append('|')
        .Append(r.IntentId)
        .Append('|')
        .Append(r.OldStatus)
        .Append('|')
        .Append(r.OldCaptured.ToString("0.########", CultureInfo.InvariantCulture))
        .Append('|')
        .Append(r.NewStatus)
        .Append('|')
        .Append(r.NewCaptured.ToString("0.########", CultureInfo.InvariantCulture))
        .Append('\n');
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
    return Convert.ToHexString(hash)[..32].ToLowerInvariant();
  }
}
