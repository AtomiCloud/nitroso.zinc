namespace Domain.Withdrawal;

public record RemadeCardLine(string Label, string Net, string Gross, string Fee, bool HasFee);

// What the "your withdrawal was upgraded" email says, computed once and independent of the template
// engine (display strings only; HTML escaping is the renderer's job).
public record RemadeEmailModel
{
  public const string CardRefundTime = "Card refunds can take up to 10 days.";
  public const string NothingToDo = "You do not need to do anything for the card part.";
  public const string UpgradedTitle = "Your withdrawal was upgraded";
  public const string WalletOnlyTitle = "Your withdrawal was cancelled and the money is back in your wallet";
  public const string WalletOnlyNext = "Add your PayNow name and mobile number, then request a withdrawal again.";

  public required string Amount { get; init; }
  public required IReadOnlyList<RemadeCardLine> CardLegs { get; init; }
  public required string Fee { get; init; }
  public required bool HasFee { get; init; }
  public required string Remainder { get; init; }
  public required bool HasRemainder { get; init; }
  // The id of the new Pending withdrawal the customer sees in the app; null when no new withdrawal was made
  // (the money just went back to the wallet).
  public required Guid? NewWithdrawalId { get; init; }

  public bool HasCardLegs => this.CardLegs.Count > 0;

  // wallet_only: the old withdrawal is cancelled, nothing replaces it, the money is in the wallet
  public bool WalletOnly => this.NewWithdrawalId == null;
  // remade_card_only: a new card withdrawal, and part of the money stayed in the wallet
  public bool Split => this.NewWithdrawalId != null && this.HasRemainder;

  public string Title => this.WalletOnly ? WalletOnlyTitle : UpgradedTitle;
  public string Subject => $"BunnyBooker - {this.Title}";

  // The first sentence(s): says what happened to the withdrawal, so a customer whose money only went back
  // to the wallet is not told it was "upgraded".
  public string FirstLine =>
    this.WalletOnly
      ? $"We cancelled your withdrawal of SGD {this.Amount} and put the money back in your wallet. To get it out by PayNow, add your PayNow details and request a withdrawal again."
      : this.Split
        ? $"We've upgraded your withdrawal of SGD {this.Amount}. Part of it goes back to your card and the rest is back in your wallet."
        : $"We've upgraded your withdrawal of SGD {this.Amount}.";

  // original: the amount of the withdrawal that was cancelled. legs: the card legs of the new withdrawal
  // (a leg the fee swallowed whole is not listed: its money is the fee). remainder: what stayed in the wallet.
  // newWithdrawalId: the new withdrawal, null when the money only went back to the wallet.
  public static RemadeEmailModel From(decimal original, IEnumerable<RemakeLeg> legs, decimal remainder, Guid? newWithdrawalId)
  {
    var all = legs.ToArray();
    var paid = all.Where(l => !l.AbsorbedByFee && l.Net > 0m)
      .Select(l => new RemadeCardLine(
        l.Label, WithdrawalCompletedEmailModel.Money(l.Net), WithdrawalCompletedEmailModel.Money(l.Gross),
        WithdrawalCompletedEmailModel.Money(l.Fee), l.Fee > 0m))
      .ToArray();
    var fee = all.Sum(l => l.Fee);
    return new RemadeEmailModel
    {
      Amount = WithdrawalCompletedEmailModel.Money(original),
      CardLegs = paid,
      Fee = WithdrawalCompletedEmailModel.Money(fee),
      HasFee = fee > 0m,
      Remainder = WithdrawalCompletedEmailModel.Money(remainder),
      HasRemainder = remainder > 0m,
      NewWithdrawalId = newWithdrawalId,
    };
  }

  // The same sentences the template renders, one per line (used by the golden tests)
  public IReadOnlyList<string> Lines()
  {
    var lines = new List<string> { this.FirstLine };
    if (this.HasCardLegs) lines.Add(NothingToDo);
    foreach (var l in this.CardLegs)
      lines.Add($"SGD {l.Net} goes back to {l.Label}." + (l.HasFee ? $" (SGD {l.Gross} less a SGD {l.Fee} fee)" : string.Empty));
    if (this.HasCardLegs) lines.Add(CardRefundTime);
    if (this.WalletOnly) { if (this.HasRemainder) lines.Add(WalletOnlyNext); }
    else if (this.HasRemainder)
      lines.Add($"SGD {this.Remainder} is back in your wallet: add your PayNow name and mobile number to withdraw it.");
    if (this.NewWithdrawalId is { } id) lines.Add($"New withdrawal ID: {id}");
    return lines;
  }
}
