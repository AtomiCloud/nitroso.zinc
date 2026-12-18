namespace Domain.Withdrawal;

// What backs a legacy (whole-withdrawal) reserve, read inside the money
// transaction. Promotional is every promotional credit the wallet's ledger
// ever received (promotional credit is never reversed). ReservedFromPromo is
// the exact provenance of one withdrawal's reserve when wallet pieces recorded
// it (lot movements of its WithdrawRequest): null when no such record exists.
public record LegacyFunding(decimal Promotional, decimal Usable, decimal WithdrawReserve, decimal? ReservedFromPromo);

// Legacy withdrawals predate per-piece provenance. Promotional credit must
// never leave the wallet as money, on either rail (a card refund of a promo
// balance is promo cash-out too). Rules:
//   - With provenance (pieces recorded this reserve's lots): a reserve holding
//     ANY promotional slice is never approved.
//   - Without provenance (App:WalletPiecesEnabled off, or a wallet never
//     backfilled): promotional credit is assumed spent LAST and assumed to sit
//     in Usable/WithdrawReserve (the worst place for a withdrawal). The
//     non-promo money that may back withdrawal reserves is then
//       cashBacking = Usable + WithdrawReserve - min(Promotional, Usable + WithdrawReserve)
//     and every legacy withdrawal reserve together must fit inside it:
//       create:  WithdrawReserve + amount <= cashBacking   (amount <= Usable - promo still held)
//       approve: WithdrawReserve          <= cashBacking
//   This is conservative: a wallet that spent its promo on bookings may be
//   refused until an admin resolves it by hand, but promo is never paid out.
public static class LegacyPromoRule
{
  public static decimal CashBacking(LegacyFunding f)
  {
    var held = f.Usable + f.WithdrawReserve;
    return held - Math.Min(Math.Max(0m, f.Promotional), Math.Max(0m, held));
  }

  public static bool CanCreate(LegacyFunding f, decimal amount) =>
    f.WithdrawReserve + amount <= CashBacking(f);

  public static bool CanApprove(LegacyFunding f) =>
    f.ReservedFromPromo is { } promo ? promo <= 0m : f.WithdrawReserve <= CashBacking(f);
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
