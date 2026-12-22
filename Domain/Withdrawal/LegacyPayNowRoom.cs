namespace Domain.Withdrawal;

// How much of a wallet's money a CLASSIC (legacy) PayNow withdrawal may take under PayNowMode.FallbackOnly: only
// the money the cards cannot take. Pure arithmetic; WithdrawalService gathers the inputs.
//
//   cardCapacity = max(0, pool - openCardNet) + youngUnknown
//   room         = max(0, cashUsable - cardCapacity)
//
//   pool          the refundable CARD pool (WithdrawalService.ComputePool): already minus refunds that exist at the
//                 gateway and minus the fragments of withdrawals that were planned
//   openCardNet   the net of Pending / Processing / RequireManualIntervention legacy card refunds that has NO fragment yet. Such a withdrawal's
//                 amount is already out of the wallet's usable money, but it does not shrink the pool until it is
//                 approved and planned, so without this the pool would count that card money twice
//   youngUnknown  unknown-method money still HELD (usable, from the ledger replay; the captured amount when the replay cannot be
//                 trusted) in lots younger than the card rail window
//                 (the same age rule as WithdrawalQuoter / Piece: young unknown money may be card money that must go
//                 back to its card; once old enough a card piece goes PayNow too, so the missing method no longer matters)
//   cashUsable    usable money that is not promotional credit (LegacyPromoRule.MaxNewReserve; at approve the
//                 withdrawal's own reserve is added back first)
public static class LegacyPayNowRoom
{
  public static decimal CardCapacity(decimal pool, decimal openCardNet, decimal youngUnknown) =>
    Math.Max(0m, pool - Math.Max(0m, openCardNet)) + Math.Max(0m, youngUnknown);

  public static decimal Room(decimal cashUsable, decimal cardCapacity) => Math.Max(0m, cashUsable - cardCapacity);

  // the money a card refund (or card-looking money) may still take, for the error message
  public static bool Fits(decimal amount, decimal room) => amount <= room;
}

// What the room arithmetic reads from the database, taken in ONE RepeatableRead snapshot (the slow gateway reads are
// NOT in it): the wallet's funding and its open card refunds must describe the same instant, or a card refund
// created while an approval is being checked could leave the old, higher usable figure next to the new open refund.
// YoungUnknownHeld: usable money still held in lots whose payment method is unknown and that are younger than the
// card rail; null when the ledger replay cannot be trusted (the caller then falls back to the captured amounts).
public record PayNowRoomInputs(
  LegacyFunding Funding,
  IReadOnlyList<WithdrawalCandidate> Candidates,
  decimal? YoungUnknownHeld
);

public interface IPayNowRoomReader
{
  Task<CSharp_Result.Result<PayNowRoomInputs>> Read(Guid walletId, Guid? withdrawalId, TimeSpan cardRailWindow, DateTime now);
}
