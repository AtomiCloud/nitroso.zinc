namespace Domain.Withdrawal;

// The card-refund deadline the admin withdrawals list shows. Pure; the same rule argon's list card used (list-card.ts):
//   new style (pieces)   Pending card legs: oldest top-up + the card rail window (CardRefundMaxAgeDays - CardRefundSafetyDays,
//                        177 days); a leg already flagged RailChanged counts as closed
//   old style (card)     Pending back-to-card withdrawal: oldest card payment + Withdrawal:RefundWindowDays (180 days)
// Urgent = closed, or less than UrgentDays left, judged on the unrounded time (6.5 days left is urgent).
public record CardDeadline(DateTime At, int DaysLeft, bool Urgent, bool Closed, int WindowDays, string Basis);

public static class AdminListDeadline
{
  public const int UrgentDays = 7;
  public const string BasisPieces = "pieces";
  public const string BasisLegacy = "legacy";

  public static CardDeadline? Compute(IEnumerable<DateTime> topUps, int windowDays, DateTime now, string basis)
  {
    var times = topUps.ToArray();
    if (times.Length == 0)
      return null;
    var at = times.Min().AddDays(windowDays);
    var remaining = at - now;
    var closed = remaining <= TimeSpan.Zero;
    return new CardDeadline(
      DateTime.SpecifyKind(at, DateTimeKind.Utc),
      (int)Math.Ceiling(remaining.TotalDays),
      closed || remaining < TimeSpan.FromDays(UrgentDays),
      closed,
      windowDays,
      basis
    );
  }

  // the legs decide, not the withdrawal status: a Processing withdrawal can still hold a Pending card leg
  public static CardDeadline? ForPieces(WithdrawalPrincipal p, int railWindowDays, DateTime now)
  {
    if (p.Flow != WithdrawalFlow.Pieces)
      return null;
    var waiting = p.Legs
      .Where(l => l.Rail == WithdrawalLegRail.Card && l.Status == WithdrawalLegStatus.Pending && !l.AbsorbedByFee)
      .ToArray();
    if (waiting.Length == 0)
      return null;
    var d = Compute(waiting.SelectMany(l => l.Slices.Select(s => s.PieceCreatedAt)), railWindowDays, now, BasisPieces);
    if (!waiting.Any(l => l.RailChanged))
      return d;
    return (d ?? new CardDeadline(now, 0, true, true, railWindowDays, BasisPieces)) with { Urgent = true, Closed = true };
  }

  public static CardDeadline? ForLegacyCard(IEnumerable<DateTime> cardTopUps, int refundWindowDays, DateTime now) =>
    Compute(cardTopUps, refundWindowDays, now, BasisLegacy);
}
