namespace Domain.Withdrawal;

// Pure refundable-pool arithmetic. Per funding payment:
//
//   refundable = captured − (gateway non-failed refunds
//                            + zinc active fragments the gateway does not show yet)
//
// The gateway's own record is the authority on what already went back to the
// card: refunds an admin issued by hand on the dashboard (the PayNow-era
// practice) exist ONLY there, and planning a fragment against such an intent
// produces a refund the gateway can never create. zinc's fragments are added
// on top only while the gateway does not list them yet (planned but not sent,
// or sent with the response lost), so a fragment that is already at the
// gateway is never counted twice. A fragment is "at the gateway" when one of
// the gateway's non-failed refunds carries its refund id or its request id;
// matching against a FAILED gateway refund deliberately does not count — the
// fragment then still holds its claim until zinc records the failure, which
// errs towards a smaller pool, never a larger one.
// a gateway refund that is not FAILED (in flight and settled both hold the money)
public record LiveRefund(string? Id, string? RequestId, decimal Amount);

public static class RefundPool
{
  // The refund room of ONE payment intent (never pooled across intents):
  // captured minus the gateway's live refunds minus the active zinc fragments
  // the gateway does not list yet. Shared by the pool above and the
  // withdrawal-by-pieces rail rules (WithdrawalPiecesService), so both agree.
  // May be negative when the books disagree; callers clamp.
  public static decimal Room(
    decimal captured,
    IEnumerable<WithdrawalRefundFragment> activeFragments,
    IReadOnlyCollection<LiveRefund> liveGatewayRefunds
  )
  {
    var liveIds = liveGatewayRefunds
      .Where(r => r.Id != null)
      .Select(r => r.Id!)
      .ToHashSet(StringComparer.Ordinal);
    var liveRequestIds = liveGatewayRefunds
      .Where(r => r.RequestId != null)
      .Select(r => r.RequestId!)
      .ToHashSet(StringComparer.Ordinal);
    var notYetAtGateway = activeFragments
      .Where(f => f.Status != RefundFragmentStatus.Failed)
      .Where(f =>
        !(f.AirwallexRefundId != null && liveIds.Contains(f.AirwallexRefundId))
        && !liveRequestIds.Contains(f.RequestId)
      )
      .Sum(f => f.Amount);
    return captured - liveGatewayRefunds.Sum(r => r.Amount) - notYetAtGateway;
  }

  // refusedByIntent (legacy only): money the CARD refused on an intent
  // (CardRefundRefusal). A failed refund releases its claim on the intent, so
  // without this the same money would be offered to the same card again — and
  // under PayNowMode.FallbackOnly PayNow would stay closed for it. It is taken
  // off that intent's room (oldest payment of the intent first), never off any
  // other intent: no other card money is unlocked.
  public static List<RefundablePayment> Compute(
    IEnumerable<FundingPayment> payments,
    IEnumerable<WithdrawalRefundFragment> activeFragments,
    IReadOnlyDictionary<string, List<GatewayRefund>> gatewayRefundsByIntent,
    IReadOnlyDictionary<string, decimal>? refusedByIntent = null
  )
  {
    var refusedLeft = new Dictionary<string, decimal>(
      refusedByIntent ?? new Dictionary<string, decimal>(),
      StringComparer.Ordinal
    );
    var fragmentsByPayment = activeFragments
      .Where(f => f.Status != RefundFragmentStatus.Failed)
      .ToLookup(f => f.PaymentId);
    return payments
      .OrderBy(p => p.CreatedAt)
      .Select(p =>
      {
        var live = gatewayRefundsByIntent
          .GetValueOrDefault(p.PaymentIntentId, [])
          .Where(r => r.Outcome != PayoutOutcome.Failed)
          .Select(r => new LiveRefund(r.Id, r.RequestId, r.Amount))
          .ToList();
        var room = Room(p.CapturedAmount, fragmentsByPayment[p.PaymentId], live);
        if (room > 0 && refusedLeft.TryGetValue(p.PaymentIntentId, out var refused) && refused > 0)
        {
          var taken = Math.Min(room, refused);
          room -= taken;
          refusedLeft[p.PaymentIntentId] = refused - taken;
        }
        return new RefundablePayment
        {
          PaymentId = p.PaymentId,
          PaymentIntentId = p.PaymentIntentId,
          CreatedAt = p.CreatedAt,
          Refundable = room,
          Method = p.Method,
          CardBrand = p.CardBrand,
          CardLast4 = p.CardLast4,
        };
      })
      .Where(p => p.Refundable > 0)
      .OrderBy(p => p.CreatedAt)
      .ToList();
  }
}
