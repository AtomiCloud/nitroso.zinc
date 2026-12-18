using CSharp_Result;
using Domain.Wallet.Lots;

namespace Domain.Withdrawal;

// What backs a legacy (whole-withdrawal) reserve, read inside the money
// transaction. Promotional is every promotional credit the wallet's ledger
// ever received (promotional credit is never reversed). ReservedFromPromo is
// the exact promotional part of one withdrawal's reserve when provenance is
// known: the lot movements pieces recorded for its WithdrawRequest, else a
// clean ledger replay. Replayed is the wallet's replayed pieces (the same
// pure LedgerReplay the pieces cutover uses) when that replay is clean and
// matches the wallet's balances exactly; null when it is not.
public record LegacyFunding(decimal Promotional, decimal Usable, decimal WithdrawReserve, decimal? ReservedFromPromo,
  LotState? Replayed = null);

// Legacy withdrawals predate per-piece provenance. Promotional credit must
// never leave the wallet as money, on either rail (a card refund of a promo
// balance is promo cash-out too). Rules:
//   - Known provenance: a reserve holding ANY promotional slice is never
//     approved. A new reserve is created only if the slices the ledger replay
//     (and later the pieces cutover) will attribute to it — oldest pieces
//     first, promotional included, exactly as LedgerReplay replays every
//     legacy WithdrawRequest — contain no promotional piece.
//   - Unknown provenance (the replay reports an issue or does not match the
//     wallet): promotional credit is assumed spent LAST and assumed to sit in
//     Usable/WithdrawReserve (the worst place for a withdrawal):
//       cashBacking = Usable + WithdrawReserve - min(Promotional, Usable + WithdrawReserve)
//     and every legacy withdrawal reserve together must fit inside it:
//       create:  WithdrawReserve + amount <= cashBacking   (amount <= Usable - promo still held)
//       approve: WithdrawReserve          <= cashBacking
//     Conservative: such a wallet may be refused until an admin resolves it by
//     hand, but promotional credit is never paid out.
// Only a FIRST approval (Pending) is gated: a re-drive resends a payout that
// was already approved, and refusing it would strand money already in flight.
public static class LegacyPromoRule
{
  public static decimal CashBacking(LegacyFunding f)
  {
    var held = f.Usable + f.WithdrawReserve;
    return held - Math.Min(Math.Max(0m, f.Promotional), Math.Max(0m, held));
  }

  public static bool CanCreate(LegacyFunding f, decimal amount)
  {
    if (f.Replayed is not { } state)
      return f.WithdrawReserve + amount <= CashBacking(f);
    var change = LotEngine.PrepareWithdrawFifo(state, Guid.NewGuid(), Guid.NewGuid(), amount, legacy: true);
    if (change.IsFailure())
      return false;
    var promo = state.Lots.Where(l => l.Source == LotSource.Promo).Select(l => l.Id).ToHashSet();
    return change.SuccessOrDefault()!.Movements.All(m => !promo.Contains(m.LotId));
  }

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
