using Domain.Withdrawal.Pieces;

namespace Domain.Withdrawal;

public enum RemakeOutcome
{
  // dry run only: this id would be re-made on apply
  WouldRemake,
  // cancelled, and the card part created as a new card withdrawal; nothing stayed in the wallet
  Remade,
  // cancelled and re-made, but some money stayed in the wallet (the PayNow part, or what the card refused)
  RemadeCardOnly,
  // cancelled; nothing of it can go back to a card: it all stays in the wallet
  WalletOnly,
  // an earlier run of this tool already finished this withdrawal
  AlreadyRemade,
  NotEligible,
  AmbiguousLineage,
  NotFound,
  // the withdrawal or its plan moved since the plan was confirmed: nothing was changed
  Changed,
  // the old withdrawal is cancelled (its money is back in the wallet, usable) but the new one could not
  // be created. No email was sent: the owner decides. Re-running the tool retries the create.
  CancelledNotRemade,
  Failed,
}

// One card leg of the new withdrawal (planned or created)
public record RemakeLeg(string? Brand, string? Last4, string? Via, decimal Gross, decimal Fee, decimal Net,
  DateTime? TopUpAt, bool AbsorbedByFee)
{
  public string Label => WithdrawalCompletedEmailModel.CardLabel(this.Brand, this.Last4, this.Via);
}

// What the split of one withdrawal's money is: the card part and what stays in the wallet.
public record RemakePlan
{
  // what the "card" source takes of THIS withdrawal's money (never more than the original amount)
  public required decimal CardAmount { get; init; }
  public required IReadOnlyList<RemakeLeg> Legs { get; init; }
  public required decimal Fee { get; init; }
  public required decimal Net { get; init; }
  // original amount - card amount: stays in the wallet
  public required decimal Remainder { get; init; }
  // why part of it stays (distinct reason codes: paynow_deposit, too_old, no_refund_room, ...)
  public required IReadOnlyList<string> RemainderReasons { get; init; }
  // every part that stays in the wallet is held by the PayNow rail of its piece: "add your PayNow details" really
  // releases it. false = some of it is card money (older card money first, a closed minimum or fee) or blocked
  // (an unknown source younger than 177 days, PayNow off): the notice would tell the customer the wrong thing
  public bool RemainderPayNowable { get; init; } = true;
  // the card source refused the whole card part (code of the refusal), when it did
  public string? CardRefusal { get; init; }
  // the gateway reads behind the card part were fresh
  public bool Verified { get; init; } = true;
}

public record RemakeEntry
{
  public required Guid WithdrawalId { get; init; }
  public required RemakeOutcome Outcome { get; init; }
  public WithdrawStatus? Status { get; init; }
  public decimal? Amount { get; init; }
  public bool UserEmailPresent { get; init; }
  public bool Eligible { get; init; }
  public string? Reason { get; init; }
  public RemakePlan? Plan { get; init; }
  // apply only: the card withdrawal that was created (or replayed)
  public Guid? NewWithdrawalId { get; init; }
  // apply only: what the notice email did (null = no email attempted)
  public EmailSendOutcome? Email { get; init; }
  public string? EmailError { get; init; }
}

public record RemakeReport
{
  public required bool DryRun { get; init; }
  public required string ConfirmToken { get; init; }
  public required IReadOnlyList<RemakeEntry> Entries { get; init; }
}

public static class RemakeReasons
{
  // older (or same-piece) card money that is not part of this withdrawal comes first in the card
  // source's oldest-first order: taking the card part would draw money the customer did not ask for
  public const string OtherCardMoneyFirst = "other_card_money_first";
  public const string NotWithdrawable = "not_withdrawable";
  public const string NotOnCardRail = "not_on_card_rail";
  public const string ReserveMismatch = "reserve_mismatch";
  public const string AllocationMismatch = "allocation_mismatch";
}
