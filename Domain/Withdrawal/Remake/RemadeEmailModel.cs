namespace Domain.Withdrawal;

public record RemadeCardLine(string Label, string Net, string Gross, string Fee, bool HasFee);

// What the "your withdrawal was upgraded" email says, computed once and independent of the template
// engine (display strings only; HTML escaping is the renderer's job).
public record RemadeEmailModel
{
  public const string CardRefundTime = "Card refunds can take up to 10 days.";
  public const string NothingToDo = "You do not need to do anything for the card part.";

  public required string Amount { get; init; }
  public required IReadOnlyList<RemadeCardLine> CardLegs { get; init; }
  public required string Fee { get; init; }
  public required bool HasFee { get; init; }
  public required string Remainder { get; init; }
  public required bool HasRemainder { get; init; }

  public bool HasCardLegs => this.CardLegs.Count > 0;

  // original: the amount of the withdrawal that was cancelled. legs: the card legs of the new withdrawal
  // (a leg the fee swallowed whole is not listed: its money is the fee). remainder: what stayed in the wallet.
  public static RemadeEmailModel From(decimal original, IEnumerable<RemakeLeg> legs, decimal remainder)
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
    };
  }

  // The same sentences the template renders, one per line (used by the golden tests)
  public IReadOnlyList<string> Lines()
  {
    var lines = new List<string> { $"We've upgraded your withdrawal of SGD {this.Amount}." };
    if (this.HasCardLegs) lines.Add(NothingToDo);
    foreach (var l in this.CardLegs)
      lines.Add($"SGD {l.Net} goes back to {l.Label}." + (l.HasFee ? $" (SGD {l.Gross} less a SGD {l.Fee} fee)" : string.Empty));
    if (this.HasCardLegs) lines.Add(CardRefundTime);
    if (this.HasRemainder)
      lines.Add($"SGD {this.Remainder} is back in your wallet: add your PayNow name and mobile number to withdraw it.");
    return lines;
  }
}
