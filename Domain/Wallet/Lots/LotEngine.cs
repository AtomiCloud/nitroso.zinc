using System.Collections.Immutable;
using CSharp_Result;

namespace Domain.Wallet.Lots;

// All transitions return a new state; failed operations leave their input untouched.
// Amounts retain decimal precision. API/gateway boundaries own cent rounding.
public static class LotEngine
{
  public static bool Withdrawable(WalletLot lot) => lot.Source != LotSource.Promo;

  public static bool Matches(LotState state, WalletRecord wallet) =>
    state.Lots.All(l => l.WalletId == state.WalletId && l.Original >= 0 && l.Usable >= 0 && l.BookingReserve >= 0 && l.WithdrawReserve >= 0)
    && state.Lots.Select(l => l.Id).Distinct().Count() == state.Lots.Length
    && state.Lots.Sum(l => l.Usable) == wallet.Usable
    && state.Lots.Sum(l => l.BookingReserve) == wallet.BookingReserve
    && state.Lots.Sum(l => l.WithdrawReserve) == wallet.WithdrawReserve;

  private static Result<LotChange> Fail(string message) => new InvalidOperationException(message);
  private static decimal In(WalletLot l, LotContainer? c) => c switch
  {
    LotContainer.Usable => l.Usable,
    LotContainer.BookingReserve => l.BookingReserve,
    LotContainer.WithdrawReserve => l.WithdrawReserve,
    _ => 0,
  };
  private static WalletLot Add(WalletLot l, LotContainer? c, decimal a) => c switch
  {
    LotContainer.Usable => l with { Usable = l.Usable + a },
    LotContainer.BookingReserve => l with { BookingReserve = l.BookingReserve + a },
    LotContainer.WithdrawReserve => l with { WithdrawReserve = l.WithdrawReserve + a },
    _ => l,
  };
  private static WalletRecord Add(WalletRecord w, LotContainer? c, decimal a) => c switch
  {
    LotContainer.Usable => w with { Usable = w.Usable + a },
    LotContainer.BookingReserve => w with { BookingReserve = w.BookingReserve + a },
    LotContainer.WithdrawReserve => w with { WithdrawReserve = w.WithdrawReserve + a },
    _ => w,
  };

  private static Result<LotChange> Move(LotState state, Guid tx, ImmutableArray<LotSlice> slices, LotContainer? from, LotContainer? to)
  {
    if (!Matches(state, state.Balance)) return Fail("Lot balances do not match the wallet");
    var lots = state.Lots.ToBuilder();
    var balance = state.Balance;
    var movements = ImmutableArray.CreateBuilder<LotMovement>();
    foreach (var slice in slices)
    {
      var i = Enumerable.Range(0, lots.Count).FirstOrDefault(i => lots[i].Id == slice.LotId, -1);
      if (i < 0 || slice.Amount < 0 || (from != null && In(lots[i], from) < slice.Amount))
        return Fail("Invalid slice or insufficient lot balance");
      if (slice.Amount == 0) continue;
      lots[i] = Add(Add(lots[i], from, -slice.Amount), to, slice.Amount);
      balance = Add(Add(balance, from, -slice.Amount), to, slice.Amount);
      movements.Add(new(slice.LotId, tx, from, to, slice.Amount));
    }
    var next = state with { Lots = lots.ToImmutable(), Balance = balance };
    return Matches(next, balance) ? new LotChange(next, movements.ToImmutable()) : Fail("Lot invariant failed");
  }

  private static ImmutableArray<LotSlice> Take(IEnumerable<LotSlice> slices, decimal amount, bool newest = false)
  {
    var result = ImmutableArray.CreateBuilder<LotSlice>();
    foreach (var s in newest ? slices.Reverse() : slices)
    {
      if (amount <= 0) break;
      var a = Math.Min(s.Amount, amount);
      if (a > 0) result.Add(s with { Amount = a });
      amount -= a;
    }
    return result.ToImmutable();
  }
  private static ImmutableArray<LotSlice> Remaining(ImmutableArray<LotSlice> slices, ImmutableArray<LotSlice> taken) =>
    slices.Select(s => s with { Amount = s.Amount - taken.Where(t => t.LotId == s.LotId).Sum(t => t.Amount) }).Where(s => s.Amount > 0).ToImmutableArray();
  private static ImmutableArray<LotSlice> Fifo(LotState state, decimal amount, bool withdrawable = false) =>
    Take(state.Lots.Where(l => !withdrawable || Withdrawable(l)).OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).Select(l => new LotSlice(l.Id, l.Usable)), amount);
  private static bool Covers(ImmutableArray<LotSlice> slices, decimal amount) => amount >= 0 && slices.Sum(s => s.Amount) == amount;

  public static Result<LotChange> Deposit(LotState state, Guid tx, DateTime at, decimal amount, LotSource source, Guid? paymentId = null)
  {
    if (amount < 0 || state.Lots.Any(l => l.Id == tx)) return Fail("Invalid or duplicate deposit");
    return Move(state with { Lots = state.Lots.Add(new(tx, state.WalletId, source, paymentId, at, amount, 0, 0, 0)) }, tx, [new(tx, amount)], null, LotContainer.Usable);
  }
  public static Result<LotChange> Collect(LotState state, Guid tx, decimal amount)
  {
    var slices = Fifo(state, amount);
    return Covers(slices, amount) ? Move(state, tx, slices, LotContainer.Usable, null) : Fail("Insufficient usable funds");
  }
  public static Result<LotChange> BookStart(LotState state, Guid tx, Guid bookingId, decimal amount)
  {
    var slices = Fifo(state, amount);
    if (state.Bookings.ContainsKey(bookingId) || state.CollectedBookings.ContainsKey(bookingId) || !Covers(slices, amount)) return Fail("Duplicate booking or insufficient funds");
    return Move(state, tx, slices, LotContainer.Usable, LotContainer.BookingReserve)
      .Then(c => c with { State = c.State with { Bookings = state.Bookings.Add(bookingId, slices) } }, Errors.MapAll);
  }
  public static Result<LotChange> BookEnd(LotState state, Guid tx, Guid bookingId, decimal revert, decimal collect)
  {
    if (revert < 0 || collect < 0 || !state.Bookings.TryGetValue(bookingId, out var slices) || slices.Sum(s => s.Amount) != revert + collect)
      return Fail("Booking reserve does not match settlement");
    var kept = Take(slices, collect);
    var restored = Remaining(slices, kept);
    return Move(state, tx, kept, LotContainer.BookingReserve, null).Then(c =>
      Move(c.State, tx, restored, LotContainer.BookingReserve, LotContainer.Usable).Then(d =>
        new LotChange(d.State with { Bookings = state.Bookings.Remove(bookingId), CollectedBookings = state.CollectedBookings.SetItem(bookingId, kept) }, c.Movements.AddRange(d.Movements)), Errors.MapAll), Errors.MapAll);
  }
  public static Result<LotChange> Terminate(LotState state, Guid tx, Guid bookingId, decimal amount)
  {
    if (!state.CollectedBookings.TryGetValue(bookingId, out var slices)) return Fail("Collected booking not found");
    var restored = Take(slices, amount, newest: true);
    if (!Covers(restored, amount)) return Fail("Refund exceeds collected booking");
    return Move(state, tx, restored, null, LotContainer.Usable).Then(c => c with { State = c.State with { CollectedBookings = state.CollectedBookings.SetItem(bookingId, Remaining(slices, restored)) } }, Errors.MapAll);
  }
  public static Result<LotChange> ChargePriorityFee(LotState state, Guid tx, Guid key, decimal amount)
  {
    var slices = Fifo(state, amount);
    if (state.PriorityFees.ContainsKey(key) || !Covers(slices, amount)) return Fail("Duplicate priority fee or insufficient funds");
    return Move(state, tx, slices, LotContainer.Usable, null).Then(c => c with { State = c.State with { PriorityFees = state.PriorityFees.Add(key, slices) } }, Errors.MapAll);
  }
  public static Result<LotChange> RefundPriorityFee(LotState state, Guid tx, Guid key)
  {
    if (!state.PriorityFees.TryGetValue(key, out var slices)) return Fail("Priority charge not found");
    return Move(state, tx, slices, null, LotContainer.Usable).Then(c => c with { State = c.State with { PriorityFees = state.PriorityFees.Remove(key) } }, Errors.MapAll);
  }
  public static Result<LotChange> PrepareWithdraw(LotState state, Guid tx, Guid withdrawalId, IEnumerable<LotPick> picks) =>
    ReserveWithdrawal(state, tx, withdrawalId, picks.Select(p => new LotSlice(p.LotId, p.Amount)).ToImmutableArray(), allowPromo: false);
  // Historical withdrawals could include promo; preserve that history during replay only.
  public static Result<LotChange> PrepareWithdrawFifo(LotState state, Guid tx, Guid withdrawalId, decimal amount, bool legacy = false)
  {
    var slices = Fifo(state, amount, withdrawable: !legacy);
    return Covers(slices, amount) ? ReserveWithdrawal(state, tx, withdrawalId, slices, legacy) : Fail("Insufficient withdrawable funds");
  }
  private static Result<LotChange> ReserveWithdrawal(LotState state, Guid tx, Guid id, ImmutableArray<LotSlice> slices, bool allowPromo)
  {
    if (state.Withdrawals.ContainsKey(id) || slices.IsEmpty || slices.Any(s => s.Amount <= 0) || slices.Select(s => s.LotId).Distinct().Count() != slices.Length
      || slices.Any(s => !state.Lots.Any(l => l.Id == s.LotId && (allowPromo || Withdrawable(l))))) return Fail("Invalid withdrawal picks");
    return Move(state, tx, slices, LotContainer.Usable, LotContainer.WithdrawReserve).Then(c => c with { State = c.State with { Withdrawals = state.Withdrawals.Add(id, slices) } }, Errors.MapAll);
  }
  public static Result<LotChange> Withdraw(LotState state, Guid tx, Guid id, decimal amount)
  {
    if (!state.Withdrawals.TryGetValue(id, out var slices)) return Fail("Withdrawal reserve not found");
    var taken = Take(slices, amount);
    if (!Covers(taken, amount)) return Fail("Insufficient withdrawal reserve");
    var remaining = Remaining(slices, taken);
    return Move(state, tx, taken, LotContainer.WithdrawReserve, null).Then(c => c with { State = c.State with { Withdrawals = remaining.IsEmpty ? state.Withdrawals.Remove(id) : state.Withdrawals.SetItem(id, remaining) } }, Errors.MapAll);
  }
  // Consumes exactly the named slices of this withdrawal's reservation (e.g. the net
  // payout, then the fee). Other ownership stays reserved. Invalid input changes nothing.
  public static Result<LotChange> WithdrawSlices(LotState state, Guid tx, Guid withdrawalId, IEnumerable<LotSlice> slices)
  {
    if (!state.Withdrawals.TryGetValue(withdrawalId, out var owned)) return Fail("Withdrawal reserve not found");
    var taken = slices.ToImmutableArray();
    if (taken.IsEmpty || taken.Any(s => s.Amount <= 0) || taken.Select(s => s.LotId).Distinct().Count() != taken.Length
      || taken.Any(s => owned.Where(o => o.LotId == s.LotId).Sum(o => o.Amount) < s.Amount))
      return Fail("Invalid withdrawal slices");
    var remaining = Remaining(owned, taken);
    return Move(state, tx, taken, LotContainer.WithdrawReserve, null).Then(c => c with { State = c.State with { Withdrawals = remaining.IsEmpty ? state.Withdrawals.Remove(withdrawalId) : state.Withdrawals.SetItem(withdrawalId, remaining) } }, Errors.MapAll);
  }
  // Single-source withdrawals: returns exactly the named slices of this withdrawal's
  // reservation to Usable on the SAME pieces (a card leg whose refund definitively
  // failed). The rest stays reserved. Invalid input changes nothing.
  public static Result<LotChange> ReturnWithdrawSlices(LotState state, Guid tx, Guid withdrawalId, IEnumerable<LotSlice> slices)
  {
    if (!state.Withdrawals.TryGetValue(withdrawalId, out var owned)) return Fail("Withdrawal reserve not found");
    var returned = slices.ToImmutableArray();
    if (returned.IsEmpty || returned.Any(s => s.Amount <= 0) || returned.Select(s => s.LotId).Distinct().Count() != returned.Length
      || returned.Any(s => owned.Where(o => o.LotId == s.LotId).Sum(o => o.Amount) < s.Amount))
      return Fail("Invalid withdrawal return slices");
    var remaining = Remaining(owned, returned);
    return Move(state, tx, returned, LotContainer.WithdrawReserve, LotContainer.Usable).Then(c => c with { State = c.State with { Withdrawals = remaining.IsEmpty ? state.Withdrawals.Remove(withdrawalId) : state.Withdrawals.SetItem(withdrawalId, remaining) } }, Errors.MapAll);
  }
  // Ledger replay of a return whose exact slices are not in the ledger: `amount` of the
  // withdrawal's reservation (oldest slices first, as Withdraw) goes back to Usable.
  public static Result<LotChange> ReturnWithdraw(LotState state, Guid tx, Guid id, decimal amount)
  {
    if (!state.Withdrawals.TryGetValue(id, out var slices)) return Fail("Withdrawal reserve not found");
    var taken = Take(slices, amount);
    if (amount <= 0 || !Covers(taken, amount)) return Fail("Insufficient withdrawal reserve");
    return ReturnWithdrawSlices(state, tx, id, taken);
  }
  public static Result<LotChange> CancelWithdraw(LotState state, Guid tx, Guid id)
  {
    if (!state.Withdrawals.TryGetValue(id, out var slices)) return Fail("Withdrawal reserve not found");
    return Move(state, tx, slices, LotContainer.WithdrawReserve, LotContainer.Usable).Then(c => c with { State = c.State with { Withdrawals = state.Withdrawals.Remove(id) } }, Errors.MapAll);
  }
}
