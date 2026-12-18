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
    p.Flow == WithdrawalFlow.Pieces && p.Source is { Kind: WithdrawalSourceKind.Card } && p.ReserveCollectedAt == null
    && p.Status.Status is not (WithdrawStatus.Completed or WithdrawStatus.Rejected or WithdrawStatus.Cancel);

  private static bool ReturnableLeg(WithdrawalLeg l) =>
    l.Rail == WithdrawalLegRail.Card && l.Status == WithdrawalLegStatus.Failed && l.DefinitivelyFailed
    && !l.PostSettlementFailure && l.Payout?.PostSettlementFailure != true && l.Receipt == null;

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
    var amount = all.Sum(l => l.Gross);
    var slices = SumSlices(all.SelectMany(l => l.Slices).Select(s => new LotSlice(s.LotId, s.Amount)));
    if (amount <= 0 || slices.Sum(s => s.Amount) != amount)
      return Problem(PiecesProblem.PiecesUnavailable, 409, "The failed card legs do not match their reserved slices.");

    var destination = string.Join(", ", returning.Select(l => WithdrawalCompletedEmailModel.CardLabel(l.Card?.Brand, l.Card?.Last4)));
    var ledger = generator.ReturnWithdrawalPart(p.Record, amount, destination) with { WithdrawalId = p.Id };
    var moved = await walletRepo.CancelWithdraw(w.Wallet.Id, amount, new WalletMutation(ledger) { Slices = slices })
      .NullToError(w.Wallet.Id.ToString());
    if (moved.IsFailure()) return moved.FailureOrDefault();
    var recorded = await transactions.Create(w.Wallet.Id, ledger);
    if (recorded.IsFailure()) return recorded.FailureOrDefault();

    var now = Now;
    var allIds = all.Select(l => l.Id).ToHashSet();
    var legs = p.Legs.Select(l => allIds.Contains(l.Id)
      ? l with { Status = WithdrawalLegStatus.ReturnedToWallet, ReturnedAt = now }
      : l).ToArray();
    return await SaveAndRollup(w, legs);
  }
}
