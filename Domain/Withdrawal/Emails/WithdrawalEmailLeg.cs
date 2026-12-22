namespace Domain.Withdrawal;

public enum WithdrawalEmailLegRail
{
  Card,
  PayNow,
}

// Mirrors the leg statuses of the API contract so the pieces flow only maps
// its own leg onto WithdrawalEmailLeg.
public enum WithdrawalEmailLegStatus
{
  Pending,
  Processing,
  Completed,
  Failed,
  SwitchedToPayNow,
  Cancelled,
  Skipped,
  ReturnedToWallet,
}

// The only thing the email layer needs to know about a leg. A withdrawal can
// have several PayNow legs after a card-leg failover: each is its own line and
// carries its own receipt.
public record WithdrawalEmailLeg
{
  public string? Id { get; init; }
  public required WithdrawalEmailLegRail Rail { get; init; }

  // Card legs only: the Acquirer Reference Number of this refund (what the customer's bank traces it by), null until
  // the network publishes it, and when the refund settled (null = unknown)
  public string? CardArn { get; init; }
  public DateTime? SettledAt { get; init; }

  // card legs only; free text from the payment gateway, sanitised on render
  public string? CardBrand { get; init; }
  public string? CardLast4 { get; init; }
  // the phone wallet ("googlepay" / "applepay") of the refunded payment; null for a plain card
  public string? CardVia { get; init; }

  // PayNow legs only: stored phone (+65-91234567) is masked on render. When
  // null the withdrawal record's PayeeName / PayNowNumber are used.
  public string? PayNowFullName { get; init; }
  public string? PayNowPhone { get; init; }

  // PayNow legs only: this leg's own PayNow payout receipt, attached to the email
  public byte[]? ReceiptPdf { get; init; }

  // PayNow legs only: true for a leg an admin paid by hand (mark-paid), which has
  // no generated receipt. Every other completed PayNow leg MUST carry its
  // ReceiptPdf: if one is missing the completed email is neither sent nor
  // claimed (SkippedReceiptPending), so the caller retries once the PDF exists
  // instead of burning the once-only claim on an email that misses its receipt.
  public bool PaidByHand { get; init; }

  // Card legs only: the part of a legacy card refund withdrawal that an admin paid by hand when completing it
  // manually (no card of ours behind it), so the receipt shows it without a card or statement note.
  public bool ManualRemainder { get; init; }

  public decimal Gross { get; init; }
  public required decimal Fee { get; init; }
  public required decimal Net { get; init; }
  public required WithdrawalEmailLegStatus Status { get; init; }

  // the fee swallowed the whole leg: it is never executed and not listed
  public bool AbsorbedByFee { get; init; }
}

public enum EmailSendOutcome
{
  Sent,
  SkippedOptOut,
  SkippedNoEmail,
  SkippedAlreadySent,
  SkippedNothingToSend,
  SkippedReceiptPending,
  // the withdrawal is not Completed yet, or a non-absorbed leg is still Pending/Processing
  SkippedNotFinal,
  // a settled card refund has no ARN yet: the email waits (WithdrawalEmailArnHold) and the retry job asks again
  SkippedHeldForArn,
}

// Called by the pieces flow (Z6) after the money has committed. Failures are
// returned (never thrown): the financial transaction is already final.
public interface IWithdrawalEmailService
{
  // Once every non-absorbed leg is final. Idempotent per withdrawal. An empty
  // leg list is refused (SkippedNothingToSend): the legacy single-method email
  // is sent by the existing settlement path. Each PayNow leg's ReceiptPdf is
  // attached.
  Task<CSharp_Result.Result<EmailSendOutcome>> SendWithdrawalCompleted(
    Withdrawal withdrawal,
    IReadOnlyList<WithdrawalEmailLeg> legs
  );

  // A card refund could not go through: ask the customer for PayNow details.
  Task<CSharp_Result.Result<EmailSendOutcome>> SendPayNowDetailsRequired(Withdrawal withdrawal);

  // One-off cut-over notice: the request was cancelled and the money is back.
  Task<CSharp_Result.Result<EmailSendOutcome>> SendCancelledUpgrade(Withdrawal withdrawal);

  // Single-source (contract v2.0): this card leg's refund failed, its money is back in
  // the wallet, withdraw it by PayNow. Idempotent per leg; respects the opt-out.
  Task<CSharp_Result.Result<EmailSendOutcome>> SendCardRefundReturned(Withdrawal withdrawal, WithdrawalLeg leg);

  // Legacy flow: every refund of this card withdrawal failed at Airwallex;
  // `returned` is back in the wallet and can be withdrawn by
  // PayNow. Once per withdrawal; respects the opt-out.
  Task<CSharp_Result.Result<EmailSendOutcome>> SendCardRefundRejected(Withdrawal withdrawal, decimal returned, string cardLabel) =>
    Task.FromResult<CSharp_Result.Result<EmailSendOutcome>>(EmailSendOutcome.SkippedNothingToSend);

  // A legacy withdrawal was re-made as a new-style withdrawal by an admin: the card legs that go
  // back to the cards and the money that stayed in the wallet. Sent for the CANCELLED original
  // (the once-only claim lives on its row). Always sent (it is about their money).
  Task<CSharp_Result.Result<EmailSendOutcome>> SendRemade(Withdrawal original, RemadeEmailModel model) =>
    Task.FromResult<CSharp_Result.Result<EmailSendOutcome>>(EmailSendOutcome.SkippedNothingToSend);
}

// Is this withdrawal a legacy-flow (single-method) one? The pieces flow (Z6)
// owns the flow flag; until it lands every withdrawal is legacy.
// !! Z6 MUST replace AlwaysLegacyFlowProbe in DI with Flow == Legacy before the
// pieces flow can create withdrawals: otherwise the cut-over tool would treat a
// pieces-flow withdrawal as legacy and send it the "upgrade" notice.
public interface IWithdrawalFlowProbe
{
  bool IsLegacy(Withdrawal withdrawal);
}

public class AlwaysLegacyFlowProbe : IWithdrawalFlowProbe
{
  public bool IsLegacy(Withdrawal withdrawal) => true;
}
