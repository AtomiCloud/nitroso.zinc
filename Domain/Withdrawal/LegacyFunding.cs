namespace Domain.Withdrawal;

// What backs a legacy (whole-withdrawal) reserve, read inside the money
// transaction. Promotional is the promotional credit still counted against
// withdrawals: from a clean replay of the wallet's ledger (the same pure
// LedgerReplay the pieces cutover uses; persisted lots are never trusted for
// this) it is every promo piece still in the wallet plus promo the replay
// shows paid out through a withdrawal — only promo a booking, fee or outflow
// consumed stops counting; when the replay cannot be trusted, EVERY
// promotional credit the ledger ever received (promo is never reversed).
// FromPieces says which. ReservedFromPromo is the exact promotional part of
// one withdrawal's reserve when pieces RECORDED its lots (null otherwise): a
// veto only.
public record LegacyFunding(decimal Promotional, decimal Usable, decimal WithdrawReserve, decimal? ReservedFromPromo,
  bool FromPieces = false);

// Legacy withdrawals predate per-piece provenance. Promotional credit must
// never leave the wallet as money, on either rail (a card refund of a promo
// balance is promo cash-out too). Rules:
//   - Recorded provenance: a reserve holding ANY promotional slice is never
//     approved (a veto only — never an exemption from the rule below).
//   - Always an aggregate rule, never an attribution of pieces to one
//     withdrawal: promotional credit still held is assumed to sit in Usable /
//     WithdrawReserve (the worst place for a withdrawal), so the non-promo
//     money that may back withdrawal reserves is
//       cashBacking = Usable + WithdrawReserve - min(Promotional, Usable + WithdrawReserve)
//     and every legacy withdrawal reserve of the wallet together must fit:
//       create:  WithdrawReserve + amount <= cashBacking   (amount <= Usable - promo still held)
//       approve: WithdrawReserve          <= cashBacking
//     With a trusted replay, promo spent on bookings no longer counts; with
//     the lifetime total (fallback) the wallet may be refused until an admin
//     resolves it by hand. Either way promotional credit is never paid out.
// Only a FIRST approval (Pending) is gated: a re-drive resends a payout that
// was already approved, and refusing it would strand money already in flight.
public static class LegacyPromoRule
{
  public static decimal CashBacking(LegacyFunding f)
  {
    var held = f.Usable + f.WithdrawReserve;
    return held - Math.Min(Math.Max(0m, f.Promotional), Math.Max(0m, held));
  }

  public static decimal MaxNewReserve(LegacyFunding f) => Math.Max(0m, CashBacking(f) - f.WithdrawReserve);

  public static bool CanCreate(LegacyFunding f, decimal amount) =>
    f.WithdrawReserve + amount <= CashBacking(f);

  // BOTH: recorded provenance can veto a reserve, but never exempt it from
  // the wallet-wide rule (promo a past payout carried still counts there)
  public static bool CanApprove(LegacyFunding f) =>
    (f.ReservedFromPromo is not { } promo || promo <= 0m) && f.WithdrawReserve <= CashBacking(f);
}

// Airwallex documents request-id deduplication for seven days on transfers;
// refund retention was not independently verified, so the card rail uses the
// same bound the pieces flow applies to both rails (LegExecutability). Past it
// a legacy attempt is never re-sent: reconcile or resolve it manually.
public static class LegacyRedrive
{
  public static readonly TimeSpan Window = TimeSpan.FromDays(6);

  public static DateTime RequestedAt(WithdrawalPrincipal p) => p.Payout?.RequestedAt ?? p.CreatedAt;

  public static bool InsideWindow(WithdrawalPrincipal p, DateTime now) => now - RequestedAt(p) < Window;
}
