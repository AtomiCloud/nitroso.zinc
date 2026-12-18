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

  // the Amount of the linked Deposit ledger row (Transactions.PaymentId is
  // UNIQUE, so at most one); null when none exists: the wallet was never
  // credited for this payment
  public decimal? DepositAmount { get; init; }

  public bool HasDepositRow => this.DepositAmount is not null;
}

public record GatewayAttemptFact
{
  public required string Status { get; init; }

  // payment_method.type, e.g. card / paynow / googlepay; null when unknown
  public string? PaymentMethodType { get; init; }

  // the attempt's own captured_amount
  public decimal CapturedAmount { get; init; }

  // payment_method.card details, when the attempt paid by card (null otherwise)
  public string? CardBrand { get; init; }

  public string? CardLast4 { get; init; }

  public string? CardFingerprint { get; init; }
}

public record GatewayRefundFact
{
  public required decimal Amount { get; init; }

  public required string Status { get; init; }

  // the gateway's refund id and the merchant request id: let a refund room
  // recognise the zinc fragment that this refund IS (see RefundPool.Room).
  // Null = not known; the room then errs towards the smaller figure.
  public string? Id { get; init; }

  public string? RequestId { get; init; }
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
  // the wallet was credited, the gateway says the money arrived at exactly the
  // amount of the Deposit ledger row, but the stored row was regressed: put it
  // back to SUCCEEDED + captured. Applied.
  RestoreSucceeded,

  // the gateway says the money arrived but no Deposit row exists: the wallet
  // was never credited. REPORT ONLY — never applied, never auto-credited.
  MissedCredit,

  // the gateway says the money arrived and a Deposit row exists, but the
  // gateway's captured amount is unknown or differs from the Deposit amount.
  // REPORT ONLY — a manual-review matter.
  AmountMismatch,

  // the gateway says the money arrived and the amounts agree, but the stored
  // row is not a regressed REQUIRES_* row with captured 0 (e.g. CANCELLED, or
  // a partial captured figure). REPORT ONLY — outside what the resync repairs.
  UnexpectedState,

  // The kinds below are produced ONLY by the "credited" resync scope, for a
  // credited candidate (not SUCCEEDED, linked Deposit row) the plan above has
  // no row for. All REPORT ONLY, all flagged NeedsHumanLook.

  // the gateway definitively does not know the intent (HTTP 404)
  GatewayNotFound,

  // the gateway was read and does NOT show the money arriving, yet the
  // wallet holds a Deposit for it
  GatewayNotPaid,

  // the intent could not be read freshly (timeout, error, 429)
  Unverified,
}

// Why a credited-scope row needs a person to look at it (wire values)
public static class HumanLookReasons
{
  public const string GatewayNotFound = "gateway_not_found";
  public const string AmountMismatch = "amount_mismatch";
  public const string Unverified = "unverified";
  public const string UnexpectedState = "unexpected_state";
  public const string GatewayNotPaid = "gateway_not_paid";
  public const string MissedCredit = "missed_credit";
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
      PaymentRepairKind.AmountMismatch => "amount-mismatch",
      PaymentRepairKind.UnexpectedState => "unexpected-state",
      PaymentRepairKind.GatewayNotFound => "gateway-not-found",
      PaymentRepairKind.GatewayNotPaid => "gateway-not-paid",
      PaymentRepairKind.Unverified => "unverified",
      _ => this.Kind.ToString(),
    };

  // only a verified restore is ever written
  public bool IsApplicable => this.Kind == PaymentRepairKind.RestoreSucceeded && this.Verified;

  // set by the "credited" scope only (see HumanLookReasons): the row is
  // report-only and a person should look at it. Null = nothing to look at
  // (or a scope that does not classify).
  public string? HumanLookReason { get; init; }

  public bool NeedsHumanLook => this.HumanLookReason is not null;
}

public record PaymentSyncPlan
{
  public required IReadOnlyList<PaymentRepair> Repairs { get; init; }

  // intent id -> authoritative captured minus every non-FAILED refund, floored at 0
  public required IReadOnlyDictionary<string, decimal> RefundRoomByIntent { get; init; }

  // intents that hold (or may hold) money but whose captured amount the
  // gateway did not state unambiguously: their refund room is unknown
  public required IReadOnlyList<string> UnknownRoomIntents { get; init; }
}

// Pure reconciliation of stored payments against the gateway's facts.
//
// A payment "really succeeded" when its intent is SUCCEEDED, or any attempt
// reached PAID / SETTLED / CAPTURE_REQUESTED — an intent can read CANCELLED
// (or REQUIRES_*) afterwards while the attempt already took the money.
//
// The captured amount is the PAID attempt's captured_amount, else the
// intent's captured_amount; it is NEVER guessed from the stored intent
// Amount. A row is only restored when that figure equals the Deposit ledger
// row the wallet was actually credited with.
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

  // The captured amount the gateway states, or null when it does not (or
  // states it ambiguously):
  //   1. two or more attempts that took money (whatever amount they state) =
  //      a double capture: ambiguous, null
  //   2. the one attempt that took money, when it reports a captured_amount
  //   3. else the intent's own captured_amount when positive
  //   4. else unknown — never the stored intent Amount
  public static decimal? AuthoritativeCaptured(GatewayIntentFact fact)
  {
    var paid = fact.Attempts.Where(a => AttemptTookMoney(a.Status)).ToArray();
    if (paid.Length > 1)
      return null;
    if (paid.Length == 1 && paid[0].CapturedAmount > 0m)
      return paid[0].CapturedAmount;
    return fact.CapturedAmount > 0m ? fact.CapturedAmount : null;
  }

  // Stricter evidence for a WRITE (RestoreSucceeded): exactly one attempt
  // that took money AND states its own positive captured_amount. The
  // intent-level figure is fine for display / refund room, but never alone
  // authorises a production restore (an intent with no listed attempts, or a
  // paid attempt with no stated amount, is report-only).
  public static decimal? RestoreEvidence(GatewayIntentFact fact)
  {
    var paid = fact.Attempts.Where(a => AttemptTookMoney(a.Status)).ToArray();
    return paid.Length == 1 && paid[0].CapturedAmount > 0m ? paid[0].CapturedAmount : null;
  }

  // The only rows the resync repairs: the incident shape, an out-of-order
  // webhook regressing a credited payment to REQUIRES_* with captured 0.
  public static bool IsRegressed(string status, decimal captured) =>
    status.StartsWith("REQUIRES_", StringComparison.OrdinalIgnoreCase) && captured == 0m;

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
    var unknown = new SortedSet<string>(StringComparer.Ordinal);

    foreach (var row in stored.OrderBy(x => x.IntentId, StringComparer.Ordinal).ThenBy(x => x.PaymentId))
    {
      if (!facts.TryGetValue(row.IntentId, out var fact))
        continue;

      var arrived = GatewayShowsMoneyArrived(fact);
      var captured = AuthoritativeCaptured(fact);

      if (arrived)
      {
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
          if (!alreadySucceeded)
          {
            // labels follow the authoritative figure (unchanged report shape);
            // the WRITE additionally needs attempt-level evidence
            var matches = captured is not null && captured.Value == row.DepositAmount;
            var evidence = RestoreEvidence(fact);
            var regressed = IsRegressed(row.Status, row.CapturedAmount);
            if (!matches || (regressed && evidence != row.DepositAmount))
              repairs.Add(
                Repair(PaymentRepairKind.AmountMismatch, row, fact, captured, row.CapturedAmount)
              );
            else if (
              regressed
              && PaymentStatusGuard.ShouldApply(
                row.Status,
                row.CapturedAmount,
                PaymentStatusGuard.Succeeded,
                evidence!.Value
              )
            )
              repairs.Add(
                Repair(PaymentRepairKind.RestoreSucceeded, row, fact, evidence, evidence.Value)
              );
            else
              repairs.Add(
                Repair(PaymentRepairKind.UnexpectedState, row, fact, captured, row.CapturedAmount)
              );
          }
        }
        else
        {
          repairs.Add(
            Repair(PaymentRepairKind.MissedCredit, row, fact, captured, row.CapturedAmount)
          );
        }
      }

      // refund room reads only what the gateway states as captured
      if (captured is not null)
        room[row.IntentId] = RefundRoom(captured.Value, fact.Refunds);
      else if (arrived || row.HasDepositRow || row.CapturedAmount > 0m)
        unknown.Add(row.IntentId);
    }

    return new PaymentSyncPlan
    {
      Repairs = repairs,
      RefundRoomByIntent = room,
      UnknownRoomIntents = unknown.ToArray(),
    };
  }

  private static PaymentRepair Repair(
    PaymentRepairKind kind,
    StoredPaymentFact row,
    GatewayIntentFact fact,
    decimal? captured,
    decimal newCaptured
  ) =>
    new()
    {
      Kind = kind,
      PaymentId = row.PaymentId,
      IntentId = row.IntentId,
      OldStatus = row.Status,
      OldCaptured = row.CapturedAmount,
      NewStatus = kind == PaymentRepairKind.RestoreSucceeded ? PaymentStatusGuard.Succeeded : row.Status,
      NewCaptured = newCaptured,
      Evidence = Describe(fact, captured, row.DepositAmount),
      Verified = fact.Verified,
    };

  private static string Describe(GatewayIntentFact fact, decimal? captured, decimal? deposit)
  {
    static string Money(decimal v) => v.ToString("0.00######", CultureInfo.InvariantCulture);

    var attempts = fact.Attempts.Count == 0
      ? "none"
      : string.Join(
        ",",
        fact.Attempts.Select(a =>
          $"{a.Status}({(a.PaymentMethodType is null ? string.Empty : a.PaymentMethodType + ":")}{Money(a.CapturedAmount)})"
        )
      );
    var verified = fact.Verified ? string.Empty : " last-known-unverified";
    return $"intent={fact.Status} intent-captured={Money(fact.CapturedAmount)} "
      + $"captured={(captured is null ? "unknown" : Money(captured.Value))} "
      + $"deposit={(deposit is null ? "none" : Money(deposit.Value))} attempts={attempts}{verified}";
  }

  // A hash of exactly the writes a dry run would make (verified
  // restore-succeeded repairs). Any change in the data — a new regression, a
  // different captured figure, a row already fixed — changes it, so a stale
  // diff can never be applied.
  public static string PlanHash(IEnumerable<PaymentRepair> repairs)
  {
    var sb = new StringBuilder();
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
