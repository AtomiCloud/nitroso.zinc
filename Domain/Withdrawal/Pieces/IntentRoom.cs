using Domain.Payment;

namespace Domain.Withdrawal.Pieces;

// What is known about the refund room of ONE gateway intent
public record IntentRoomResult
{
  // what can still be refunded to the card on this intent (never negative)
  public required decimal Room { get; init; }

  // the figures behind it were read fresh and unambiguously from the gateway
  public required bool Verified { get; init; }

  // a card refund on this intent has definitively failed: zinc recorded a Failed
  // fragment, or the gateway shows a FAILED refund that is one of ours (even if
  // zinc has not recorded it yet)
  public required bool CardRefundFailed { get; init; }

  // Review #3: money that left this intent OUTSIDE zinc's books, measured directly (never inferred
  // from room vs remaining money, which spending or earlier payouts would hide): the gateway's
  // non-failed refunds that match no zinc fragment (by request id or refund id; reconciled
  // hand-made refunds are fragments too), plus a capture the gateway states smaller than
  // zinc's. Any of it means the wallet balance overstates what this card funded: none of the
  // intent's money may leave on any rail until it is resolved.
  public decimal ForeignLoss { get; init; }
}

// The ONE pure rule for the refund room of an intent, shared by the pieces /
// quote read path and (Z6) approve under the wallet lock, so both always agree.
//
// The room belongs to the gateway INTENT, never to a payment row or a lot: pass
// EVERY payment row of the wallet on that intent (lot or not) with ALL its refund
// fragments (any status; for approve, the fresh lists read under the lock).
//
//   captured  the smallest positive SUCCEEDED stored capture of the rows,
//             lowered to the smallest POSITIVE figure the gateway states (its
//             authoritative one, the intent's own, the sum of its paid
//             attempts). No positive gateway figure: nothing to vouch for, 0.
//   room      captured - gateway refunds that are not FAILED - active zinc
//             fragments the gateway does not list yet (RefundPool.Room)
//   verified  the gateway fact is fresh AND its figure was unambiguous
//             (e.g. not two attempts that both took money)
//   no fact   (never read) no room at all, unverified: zinc's books cannot see a
//             refund an admin issued by hand on the dashboard
public static class IntentRoom
{
  public static IntentRoomResult Evaluate(
    string intentId,
    IEnumerable<PiecePayment> sameIntentRows,
    PiecesSyncResult synced
  )
  {
    var rows = sameIntentRows.ToArray();
    var fragments = rows.SelectMany(r => r.Fragments).DistinctBy(f => f.Id).ToArray();
    var storedFailed = fragments.Any(f => f.Status == RefundFragmentStatus.Failed);
    if (!synced.Facts.TryGetValue(intentId, out var fact))
      return new IntentRoomResult { Room = 0m, Verified = false, CardRefundFailed = storedFailed };

    // only rows that really hold the captured money state it: a duplicate row
    // still at REQUIRES_PAYMENT_METHOD (captured 0) says nothing
    var stored = rows
      .Where(p => string.Equals(p.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase) && p.CapturedAmount > 0m)
      .Select(p => p.CapturedAmount)
      .DefaultIfEmpty(0m)
      .Min();

    var ours = fragments.Select(f => f.RequestId).ToHashSet(StringComparer.Ordinal);
    var ourRefundIds = fragments.Where(f => f.AirwallexRefundId != null).Select(f => f.AirwallexRefundId!).ToHashSet(StringComparer.Ordinal);
    var gatewayFailed = fact.Refunds.Any(r =>
      IsFailed(r) && ((r.RequestId != null && ours.Contains(r.RequestId)) || (r.Id != null && ourRefundIds.Contains(r.Id))));
    var failed = storedFailed || gatewayFailed;

    if (!PaymentSync.GatewayShowsMoneyArrived(fact))
      return new IntentRoomResult { Room = 0m, Verified = fact.Verified, CardRefundFailed = failed };

    var authoritative = PaymentSync.AuthoritativeCaptured(fact);
    var paid = fact.Attempts.Where(a => PaymentSync.AttemptTookMoney(a.Status) && a.CapturedAmount > 0m).Sum(a => a.CapturedAmount);
    var stated = new[] { authoritative ?? 0m, fact.CapturedAmount, paid }.Where(v => v > 0m).ToArray();
    var captured = stated.Length == 0 ? 0m : Math.Min(stored, stated.Min());
    // a live gateway refund is zinc's only on CONSISTENT evidence: a fragment that is not Failed, names
    // it (request id or refund id) and claims the same amount. A Failed fragment against a live refund,
    // or a mismatched amount, is contradictory and counts as money gone outside zinc (fail closed).
    var claims = fragments.Where(f => f.Status != RefundFragmentStatus.Failed).ToArray();
    var foreign = fact
      .Refunds.Where(r => !IsFailed(r) && !claims.Any(f => f.Amount == r.Amount
        && ((r.RequestId != null && string.Equals(f.RequestId, r.RequestId, StringComparison.Ordinal))
          || (r.Id != null && string.Equals(f.AirwallexRefundId, r.Id, StringComparison.Ordinal)))))
      .Sum(r => r.Amount);
    var shortCapture = stated.Length == 0 ? 0m : Math.Max(0m, stored - stated.Min());
    var live = fact
      .Refunds.Where(r => !IsFailed(r))
      .Select(r => new LiveRefund(r.Id, r.RequestId, r.Amount))
      .ToArray();
    return new IntentRoomResult
    {
      Room = Math.Max(0m, RefundPool.Room(captured, fragments, live)),
      Verified = fact.Verified && authoritative != null,
      CardRefundFailed = failed,
      ForeignLoss = foreign + shortCapture,
    };
  }

  // FAILED and CANCELLED hold no money: the same classification as the existing
  // refund adapter (AirwallexRefundStatuses.Failed) that the refund planner uses
  private static bool IsFailed(GatewayRefundFact r) =>
    string.Equals(r.Status, PaymentSync.FailedRefund, StringComparison.OrdinalIgnoreCase)
    || string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
}
