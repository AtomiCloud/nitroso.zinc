using CSharp_Result;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

namespace Domain.Withdrawal;

// Contract v2.0 (single-source withdrawals): NO cross-rail failover. When a card
// leg definitively fails, its gross goes back to the wallet on exactly its own
// pieces (WithdrawReserve -> Usable), the leg ends ReturnedToWallet, and the
// failed refund fragment on that intent turns those pieces into PayNow money
// (reason card_refund_failed), so they now show under the PayNow source.
//
// Safety, like switch-to-paynow / mark-paid before it:
//   * the gateway must confirm THIS exact attempt is no longer moving money
//     (ProveFailure, a fresh read outside every lock);
//   * the money move runs in one money transaction under the per-withdrawal send
//     lock, the wallet row lock and the withdrawal lock, re-checks that the leg is
//     still the same failed attempt, and goes through the wallet repository
//     (exact slices; any piece/wallet mismatch aborts the transaction);
//   * a leg is returned at most once: ReturnedToWallet is terminal and nothing
//     executes, re-drives, reconciles or collects it again.
public partial class WithdrawalLegService
{
  private static bool ReturnableWithdrawal(WithdrawalPrincipal p) =>
    p.Flow == WithdrawalFlow.Pieces && p.Source is { Kind: WithdrawalSourceKind.Card } && p.ReserveCollectedAt == null && p.Complete == null
    && p.Status.Status is not (WithdrawStatus.Completed or WithdrawStatus.Rejected or WithdrawStatus.Cancel);

  private static bool ReturnableLeg(WithdrawalLeg l) =>
    l.Rail == WithdrawalLegRail.Card && l.Status == WithdrawalLegStatus.Failed && l.DefinitivelyFailed
    && !l.PostSettlementFailure && l.Payout?.PostSettlementFailure != true && l.Receipt == null
    // #13: a durable manual-resolution claim suppresses the automatic return (the claim and the return are
    // both decided under the wallet + withdrawal lock, so exactly one of them wins)
    // a pay-by-hand hold does the same: the admin may already have paid it outside Airwallex
    && !l.HeldForManual
    // an open late settlement (the customer may already be paid by a hand refund that settled late): never returned to the wallet
    && !l.LateSettlementOpen;

  // Failed card legs of this withdrawal go back to the wallet (single-source card, reserve
  // not yet collected) instead of waiting for a human.
  private static bool ReturnsFailedCardLegs(WithdrawalPrincipal p) =>
    p.Flow == WithdrawalFlow.Pieces && p.Source is { Kind: WithdrawalSourceKind.Card } && p.ReserveCollectedAt == null;

  // A returnable failed card leg that has not gone back yet (proof or money move outstanding).
  private static bool ReturnPending(WithdrawalPrincipal p, IEnumerable<WithdrawalLeg> legs) =>
    ReturnsFailedCardLegs(p) && legs.Any(ReturnableLeg);

  // How long the periodic sweep keeps retrying a return before a human is asked.
  public static readonly TimeSpan ReturnStuckAfter = TimeSpan.FromDays(3);

  private bool ReturnStuck(WithdrawalPrincipal p, IEnumerable<WithdrawalLeg> legs) =>
    legs.Where(ReturnableLeg).Any(l => Now - (l.Payout?.GatewayCheckedAt ?? p.CreatedAt) >= ReturnStuckAfter);

  // null = nothing to return. A return that does not complete (the gateway proof failed,
  // the money move was refused or threw) leaves the leg Failed and the withdrawal
  // Processing, so the next sync / reconcile retries; past ReturnStuckAfter it is parked
  // for a human (card_refund_return_stuck), whatever the cause.
  private async Task<Result<WithdrawalPrincipal?>> ReturnFailedCardLegs(Guid id)
  {
    Result<WithdrawalPrincipal?> outcome;
    try { outcome = await TryReturnFailedCardLegs(id); }
    catch (Exception error) { outcome = error; }
    if (outcome.IsSuccess() && (outcome.Get() is null || !ReturnPending(outcome.Get()!, outcome.Get()!.Legs)))
      return outcome;
    var parked = await ParkStuckReturn(id);
    if (parked.IsFailure()) return parked.FailureOrDefault()!;
    return outcome.IsSuccess() && parked.Get() is { } after ? after : outcome;
  }

  // Re-rolls the status of a withdrawal whose return is still pending past the window, so it
  // leaves the Processing sweep (RequireManualIntervention, card_refund_return_stuck).
  // Moves no money. null = not stuck (nothing changed).
  private async Task<Result<WithdrawalPrincipal?>> ParkStuckReturn(Guid id)
  {
    var peek = await withdrawals.Get(id, null);
    if (peek.IsFailure()) return peek.FailureOrDefault()!;
    if (peek.Get() is not { } w0 || !StuckReturn(w0.Principal)) return (WithdrawalPrincipal?)null;
    Result<WithdrawalPrincipal> parked;
    await using (var held = payoutLock != null ? await payoutLock.Lock(id) : null)
      parked = await Locked<WithdrawalPrincipal>(id, w0.Wallet.UserId, w => StuckReturn(w.Principal)
        ? SaveAndRollup(w, w.Principal.Legs) : Task.FromResult<Result<WithdrawalPrincipal>>(w.Principal));
    if (parked.IsFailure()) return parked.FailureOrDefault()!;
    return parked.Get();
  }

  private bool StuckReturn(WithdrawalPrincipal p) =>
    ReturnableWithdrawal(p) && p.Status.Status == WithdrawStatus.Processing && ReturnPending(p, p.Legs) && ReturnStuck(p, p.Legs);

  private async Task<Result<WithdrawalPrincipal?>> TryReturnFailedCardLegs(Guid id)
  {
    var peek = await withdrawals.Get(id, null);
    if (peek.IsFailure()) return peek.FailureOrDefault()!;
    if (peek.Get() is not { } w0 || !ReturnableWithdrawal(w0.Principal)) return (WithdrawalPrincipal?)null;
    var candidates = w0.Principal.Legs.Where(ReturnableLeg).ToArray();
    if (candidates.Length == 0) return (WithdrawalPrincipal?)null;

    var proven = new List<WithdrawalLeg>();
    Exception? unproven = null;
    foreach (var leg in candidates)
    {
      var proof = await ProveFailure(leg);
      if (proof.IsSuccess()) proven.Add(leg);
      else unproven ??= proof.FailureOrDefault();
    }
    if (proven.Count == 0) return unproven!;

    Result<WithdrawalPrincipal> done;
    await using (var held = payoutLock != null ? await payoutLock.Lock(id) : null)
      done = await Locked<WithdrawalPrincipal>(id, w0.Wallet.UserId, w => ReturnLegs(w, proven));
    if (done.IsFailure()) return done.FailureOrDefault()!;
    return done.Get();
  }

  // ---------------------------------------------------------------- fair-share fee
  //
  // OWNER RULE: the withdrawal fee is always the configured rate (FeeSpec) of what was actually
  // paid out. The fee was quoted on the whole amount and allocated newest card leg first, so when
  // a leg fails the quoted fee no longer matches what is paid. Each time legs go back to the wallet
  // the fee is recomputed on the legs that stay (K, absorbed-by-fee legs included, so an
  // all-succeed withdrawal pays exactly the quoted fee):
  //     target   = max(0, FeeSpec.Fee(sum K.Gross) - sum K.Fee)       fee still owed beyond K's own fees
  //     delta    = target - sum(returned legs' FeeRetained)           how much more to hold back now
  // The returning legs go back to the wallet EXCEPT `delta`, which stays in WithdrawReserve on their
  // own slices as FeeRetained (a negative delta releases earlier holds). At settlement
  // (SaveAndRollup) the fee collected is FeeSpec.Fee(kept gross) and any surplus goes back too.
  // Why delta <= the returning legs' own fee: every leg fee sums to Fee(total gross) and Fee() never
  // decreases with the amount, so target <= the fee of the returned legs; the check below is a fence.

  // the slices of a returned leg that stay reserved as fee, newest piece first
  private static IReadOnlyList<LotSlice> RetainedSlices(WithdrawalLeg leg)
  {
    var left = leg.FeeRetained;
    var held = new List<LotSlice>();
    foreach (var s in leg.Slices.OrderByDescending(s => s.PieceCreatedAt).ThenBy(s => s.LotId))
    {
      if (left <= 0) break;
      var take = Math.Min(left, s.Amount);
      held.Add(new LotSlice(s.LotId, take));
      left -= take;
    }
    return held;
  }

  // newest funding first, then the later leg
  private static IOrderedEnumerable<WithdrawalLeg> NewestFirst(IEnumerable<WithdrawalLeg> legs) =>
    legs.OrderByDescending(l => l.Slices.Count == 0 ? DateTime.MinValue : l.Slices.Max(s => s.PieceCreatedAt)).ThenByDescending(l => l.LegNo);

  private async Task<Result<WithdrawalPrincipal>> ReturnLegs(Withdrawal w, IReadOnlyList<WithdrawalLeg> proven)
  {
    var p = w.Principal;
    if (!ReturnableWithdrawal(p)) return p;
    var returning = p.Legs.Where(l => ReturnableLeg(l)
      && proven.Any(before => before.Id == l.Id && SameFailedAttempt(before, l))).ToArray();
    if (returning.Length == 0) return p;
    var ids = returning.Select(l => l.Id).ToHashSet();
    // When nothing is left to pay, a fee-absorbed leg would charge a fee on a
    // withdrawal that paid nothing: its reserve goes back too.
    var stillPaying = p.Legs.Any(l => !l.AbsorbedByFee && !ids.Contains(l.Id) && l.Status != WithdrawalLegStatus.ReturnedToWallet);
    var absorbed = stillPaying ? [] : p.Legs.Where(l => l.AbsorbedByFee && l.Status == WithdrawalLegStatus.Skipped).ToArray();
    var all = returning.Concat(absorbed).ToArray();
    var allIds = all.Select(l => l.Id).ToHashSet();
    var slices = SumSlices(all.SelectMany(l => l.Slices).Select(s => new LotSlice(s.LotId, s.Amount)));
    if (all.Sum(l => l.Gross) <= 0 || slices.Sum(s => s.Amount) != all.Sum(l => l.Gross))
      return Problem(PiecesProblem.PiecesUnavailable, 409, "The failed card legs do not match their reserved slices.");

    // fair-share fee (see the block comment above); rows created before the fee spec was
    // persisted (FeeSpec == null) keep the old behaviour: the whole gross goes back
    var earlier = p.Legs.Where(l => l.Status == WithdrawalLegStatus.ReturnedToWallet).ToArray();
    var kept = p.Legs.Where(l => !allIds.Contains(l.Id) && l.Status != WithdrawalLegStatus.ReturnedToWallet).ToArray();
    var delta = p.FeeSpec is { } spec
      ? Math.Max(0m, spec.Fee(kept.Sum(l => l.Gross)) - kept.Sum(l => l.Fee)) - earlier.Sum(l => l.FeeRetained)
      : 0m;
    if (delta > all.Sum(l => l.Fee) || delta > all.Sum(l => l.Gross))
      return Problem(PiecesProblem.PiecesUnavailable, 409, "The fair-share fee exceeds the returned legs' own fee.");
    var retained = p.Legs.ToDictionary(l => l.Id, l => l.FeeRetained);
    if (delta > 0)
    {
      var left = delta;
      foreach (var l in NewestFirst(all)) { var hold = Math.Min(left, l.Gross); retained[l.Id] = hold; left -= hold; }
    }
    else if (delta < 0)
    {
      var left = -delta;
      foreach (var l in NewestFirst(earlier.Where(x => x.FeeRetained > 0)))
      { var release = Math.Min(left, l.FeeRetained); retained[l.Id] = l.FeeRetained - release; left -= release; }
      if (left > 0) return Problem(PiecesProblem.PiecesUnavailable, 409, "The held fee does not cover the release.");
    }
    var now = Now;
    var legs = p.Legs.Select(l => allIds.Contains(l.Id)
      ? l with { Status = WithdrawalLegStatus.ReturnedToWallet, ReturnedAt = now, FeeRetained = retained[l.Id] }
      : retained[l.Id] != l.FeeRetained ? l with { FeeRetained = retained[l.Id] } : l).ToArray();

    // what goes back = the returning legs' whole slices + what earlier legs no longer hold,
    // minus what is held now (always on the legs' own pieces)
    var moveByLot = new Dictionary<Guid, decimal>();
    void Add(IEnumerable<LotSlice> parts, int sign) { foreach (var s in parts) moveByLot[s.LotId] = moveByLot.GetValueOrDefault(s.LotId) + sign * s.Amount; }
    Add(slices, 1);
    foreach (var l in earlier) Add(RetainedSlices(l), 1);
    foreach (var l in legs.Where(l => allIds.Contains(l.Id) || l.Status == WithdrawalLegStatus.ReturnedToWallet)) Add(RetainedSlices(l), -1);
    var move = moveByLot.Where(x => x.Value > 0).Select(x => new LotSlice(x.Key, x.Value)).ToArray();
    var amount = move.Sum(s => s.Amount);
    if (moveByLot.Any(x => x.Value < 0) || amount != all.Sum(l => l.Gross) - delta)
      return Problem(PiecesProblem.PiecesUnavailable, 409, "The failed card legs do not match their reserved slices.");

    // a leg whose whole gross is held as fee has nothing to move; it is still returned
    if (amount > 0)
    {
      var destination = string.Join(", ", returning.Select(l => WithdrawalCompletedEmailModel.CardLabel(l.Card?.Brand, l.Card?.Last4, l.ViaFor(p.Source))));
      var ledger = generator.ReturnWithdrawalPart(p.Record, amount, destination) with { WithdrawalId = p.Id };
      var moved = await walletRepo.CancelWithdraw(w.Wallet.Id, amount, new WalletMutation(ledger) { Slices = move })
        .NullToError(w.Wallet.Id.ToString());
      if (moved.IsFailure()) return moved.FailureOrDefault();
      var recorded = await transactions.Create(w.Wallet.Id, ledger);
      if (recorded.IsFailure()) return recorded.FailureOrDefault();
    }
    return await SaveAndRollup(w, legs);
  }
}
