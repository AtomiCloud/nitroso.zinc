using CSharp_Result;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

namespace Domain.Withdrawal;

public enum WithdrawalFlow { Legacy = 0, Pieces = 1 }
public enum WithdrawalLegRail { Card = 0, PayNow = 1 }
// ReturnedToWallet (single-source, contract v2.0): a card leg whose refund definitively failed;
// its gross went back to the wallet on the same pieces. Terminal: never executed again.
public enum WithdrawalLegStatus { Pending = 0, Processing = 1, Completed = 2, Failed = 3, SwitchedToPayNow = 4, Cancelled = 5, Skipped = 6, ReturnedToWallet = 7 }

public enum WithdrawalSourceKind { Card = 0, PayNow = 1 }

// Where a single-source withdrawal (contract v2.0) sends its money: one card
// (key card:<fingerprint> | card:<brand>-<last4> | intent:<intentId>) or PayNow
// (key "paynow"). Null on legacy and v1 (picks) withdrawals.
public record WithdrawalSource(string Key, WithdrawalSourceKind Kind, PieceCard? Card = null)
{
  public const string PayNowKey = "paynow";
}

public record WithdrawalSyncDiff(Guid LotId, string Field, decimal Before, decimal After);

// Relational slices retain the exact funding lineage and the fee allocation.
// Neither later rail-policy changes nor FIFO may choose different money.
// TopUpAmount is read-only display data (the whole top-up this slice was cut from: its lot's original amount);
// null when the slice has no payment behind it, or when the read did not load the lot. Never persisted.
public record WithdrawalLegSlice(Guid LotId, decimal Amount, decimal Fee, LotSource Source,
  DateTime PieceCreatedAt, Guid? PaymentId = null, string? PaymentIntentId = null,
  decimal? TopUpAmount = null);

public record WithdrawalLeg
{
  public required Guid Id { get; init; }
  public required Guid WithdrawalId { get; init; }
  public int LegNo { get; init; }
  public bool RailChanged { get; init; }
  public string? RailChangedReason { get; init; }
  public required WithdrawalLegRail Rail { get; init; }
  public required decimal Gross { get; init; }
  public required decimal Fee { get; init; }
  public required decimal Net { get; init; }
  public bool AbsorbedByFee { get; init; }
  public bool Verified { get; init; }
  public WithdrawalLegStatus Status { get; init; } = WithdrawalLegStatus.Pending;
  public int Attempt { get; init; }
  public IReadOnlyList<WithdrawalLegSlice> Slices { get; init; } = [];
  public PieceCard? Card { get; init; }
  // card legs: the phone wallet ("googlepay" / "applepay") the refunded payment was made with;
  // null for a plain card, for PayNow legs and for legs created before it was recorded
  public string? CardVia { get; init; }
  public Guid? RefundFragmentId { get; init; }

  // card legs: the recorded wallet, else (a leg created before CardVia was recorded) the wallet its
  // withdrawal's wallet:<method>:<brand> source groups; null for a plain card and for PayNow legs
  public string? ViaFor(WithdrawalSource? source) =>
    this.Rail != WithdrawalLegRail.Card ? null
      : this.CardVia ?? (source is { Kind: WithdrawalSourceKind.Card } ? WithdrawalSources.WalletVia(source.Key) : null);
  public WithdrawalRefundFragment? Refund { get; init; }
  public WithdrawalPayout? Payout { get; init; }
  public DateTime? CompletedAt { get; init; }
  public string? CompleterId { get; init; }
  public string? Receipt { get; init; }
  // how an admin paid this leg OUTSIDE Airwallex (HandPaidVia.*): null on every leg paid by the gateway
  // and on a leg MarkPaid completed. Set together with Receipt, Status Completed and CompleterId.
  public string? HandPaidVia { get; init; }
  public bool HandPaid => Status == WithdrawalLegStatus.Completed && HandPaidVia != null;
  // pay-by-hand step 1: ONE admin durably holds this leg BEFORE paying it outside Airwallex. While held, Approve,
  // a customer cancel, a reject, the automatic return, a PayNow-details change and every other admin refuse the
  // leg (decided under the same wallet + withdrawal lock). Only the holder (or an owner) may release it.
  public string? HandHoldBy { get; init; }
  public DateTime? HandHoldAt { get; init; }
  // N6: "this PayNow part is funded by card money", decided at START (fresh) and kept in the hold: the submit uses it. null = a hold
  // taken before this existed (the submit then decides fresh, as before). Only read while held; Start always overwrites it.
  public bool? HandHoldCardMoney { get; init; }
  // round 4 (8): the method the holder DECLARED at Start (paynow / bank / card_manual_refund). The gates that depend on it (owner + acknowledgement + note
  // for a cash-out of card money, the funding backing, the frozen wallet) were decided at Start, before anything was paid, so the submit must use the
  // same method. null = a hold taken before this existed (the submit then decides on its own, as before).
  public string? HandHoldPaidVia { get; init; }
  public bool HandHeld => HandHoldBy != null;

  // round 3: the request key of a retained LIVE card refund that was asked for but has no gateway id and is not listed at Airwallex (yet): the part
  // is flagged late and the refund's existence is UNKNOWN. Null otherwise. The owner types this key to resolve past it.
  public string? UnknownRefundRequestKey =>
    Rail == WithdrawalLegRail.Card && LateSettledAt != null && Attempt > 0
    && Refund is { Status: RefundFragmentStatus.Created or RefundFragmentStatus.Failed } f && string.IsNullOrWhiteSpace(f.AirwallexRefundId)
    && !f.RequestId.StartsWith(WithdrawalLegService.HandFragmentPrefix, StringComparison.Ordinal) ? f.RequestId : null;
  // held for a manual payment, by the older #13 claim or by a pay-by-hand hold: nothing else may move this leg
  public bool HeldForManual => ManualClaimed || HandHeld;
  public string? PayoutReceipt { get; init; }
  public string? PayNowFullName { get; init; }
  public string? PayNowPhone { get; init; }
  public bool PostSettlementFailure { get; init; }
  // Set only for a proven synchronous refusal of the first create request;
  // an ambiguous error is not durable evidence that no transfer exists.
  public bool CreateRefused { get; init; }
  public DateTime? DispatchStartedAt { get; init; }
  // when the leg's gross went back to the wallet (status ReturnedToWallet)
  public DateTime? ReturnedAt { get; init; }
  // Fair-share fee (single-source card): money of a RETURNED leg that stays in WithdrawReserve as
  // fee because a fee-carrying leg failed (see WithdrawalLegService.ReturnLegs). 0 on every other leg.
  public decimal FeeRetained { get; init; }
  // #13 manual-resolution claim (single-source card): an admin durably takes over a FAILED card leg BEFORE paying
  // it by hand. While held, the automatic return to the wallet refuses the leg and MarkPaid becomes possible.
  public string? ManualClaimedBy { get; init; }
  public DateTime? ManualClaimedAt { get; init; }
  public string? ManualClaimNote { get; init; }
  public bool ManualClaimed => ManualClaimedBy != null;
  // #14 a refund observed SETTLED after this leg was returned to the wallet (or cancelled with its withdrawal):
  // money left the card AND went back to the wallet. A finance incident until an admin resolves it.
  public DateTime? LateSettledAt { get; init; }
  public DateTime? LateResolvedAt { get; init; }
  public string? LateResolvedBy { get; init; }
  public string? LateResolutionNote { get; init; }
  public bool LateSettlementOpen => LateSettledAt != null && LateResolvedAt == null;
  public bool DefinitivelyFailed => Status == WithdrawalLegStatus.Failed && !PostSettlementFailure && (Rail == WithdrawalLegRail.Card
    ? Refund?.Status == RefundFragmentStatus.Failed
    : Payout is { PostSettlementFailure: false } p && p.GatewayStatus?.ToUpperInvariant() is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED");
  public string? RequestId => LegNo > 0 && Attempt > 0 ? GetRequestId() : null;
  public string GetRequestId() => WithdrawalLegRequestId.Format(WithdrawalId, LegNo, Attempt);
}

public static class WithdrawalLegRequestId
{
  public static string Format(Guid id, int legNo, int attempt)
  {
    if (id == Guid.Empty) throw new ArgumentException("A withdrawal identity is required.", nameof(id));
    if (legNo <= 0) throw new ArgumentOutOfRangeException(nameof(legNo));
    if (attempt <= 0) throw new ArgumentOutOfRangeException(nameof(attempt));
    return $"{id:D}-L{legNo}-{attempt}";
  }
  public static bool TryParse(string? value, out Guid id, out int legNo, out int attempt)
  {
    id = default; legNo = default; attempt = default;
    if (value == null || value.Length < 41 || value[36] != '-' || value[37] != 'L'
      || !Guid.TryParseExact(value[..36], "D", out id) || id == Guid.Empty) return false;
    var separator = value.IndexOf('-', 38);
    return separator > 38 && int.TryParse(value[38..separator], out legNo) && legNo > 0
      && int.TryParse(value[(separator + 1)..], out attempt) && attempt > 0
      && value == Format(id, legNo, attempt);
  }
}

public interface IWithdrawalLegRepository
{
  // Both methods require an enclosing money transaction. Lock order is
  // wallet, then withdrawal; gateway calls must happen outside these locks.
  Task<Result<WalletPrincipal?>> LockWallet(string userId);
  Task<Result<Withdrawal?>> Lock(Guid id, string? userId = null);
  // Requires the caller's money transaction and an already-held wallet lock.
  // Returns the original stored aggregate, including all leg/refund evidence.
  Task<Result<Withdrawal?>> FindByClientRequestId(Guid walletId, Guid key);
  // true while any withdrawal of this wallet holds an unresolved late settlement (#14): money-out is frozen.
  // Requires the caller's money transaction and an already-held wallet lock.
  Task<Result<bool>> HasOpenLateSettlement(Guid walletId);
  Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalPrincipal principal);
  Task<Result<WithdrawalPrincipal>> Save(WithdrawalPrincipal principal);
}
