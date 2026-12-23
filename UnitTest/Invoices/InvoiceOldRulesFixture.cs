using Domain.Invoice;

namespace UnitTest.Invoices;

// Made-up months in the shape argon sends today, for proving that a period before December 2026 still
// computes and prints exactly as it did before the December rules existed. The golden files next to the
// other fixtures (old-rules-*.json / *.html) were written by the code as it stood BEFORE that change
// (commit 6564169), so they are the old behaviour itself, not this code's opinion of it.
public static class InvoiceOldRulesFixture
{
  public static readonly string[] Months = ["2026-09", "2026-10", "2026-11"];

  public static InvoiceMonthInput Input(string month)
  {
    var (name, label, n) = month switch
    {
      "2026-09" => ("September 2026", "1–30 Sep 2026", 1),
      "2026-10" => ("October 2026", "1–31 Oct 2026", 2),
      "2026-11" => ("November 2026", "1–30 Nov 2026", 3),
      _ => throw new ArgumentOutOfRangeException(nameof(month)),
    };
    return new InvoiceMonthInput
    {
      Period = new InvoicePeriod { Label = label, MonthName = name, Seq = month[5..] + "01" },
      IssueDate = "02-12-2026",
      DueDate = "16-12-2026",
      Topups = [new InvoiceTopup { Date = "", Rm = 1000m * n, Sgd = 317.77m * n }],
      Fees = new InvoiceFeesInput { Gateway = 31.5m * n, PaymentMethod = 12.34m },
      GrossDeposits = 987.6m * n,
      RefundFeesExcluded = 1.5m,
      Routes =
      [
        Route("jbw", "JB → WOODLANDS", "JB→W", 40 * n, 415m * n, 5m, 7 * n, 38.5m * n, 5.56m * n),
        Route("wjb", "WOODLANDS → JB", "W→JB", 30 * n, 321m * n, 16.13m, 5 * n, 27.5m * n, 12.81m * n),
      ],
      Withdrawals = new InvoiceWithdrawalsInput { Count = 2 * n, Total = 61m * n },
      Infrastructure = 50m,
      MarketingSharePct = 50m,
      Partners =
      [
        new InvoicePartner { Suffix = "A", Name = "ALPHA", RoundingPreference = InvoiceRoundingPreference.Down },
        new InvoicePartner { Suffix = "B", Name = "BRAVO", RoundingPreference = InvoiceRoundingPreference.Up },
      ],
      Priority = new InvoicePriorityInput
      {
        PerRoute = new Dictionary<string, InvoicePriorityRouteInput>
        {
          ["jbw"] = new() { Paid = 2 * n, Fee = 20m * n, Free = 1 },
          ["wjb"] = new() { Paid = 1 * n, Fee = 10m * n, Free = 0 },
        },
        KeptOnCancelled = n == 1 ? 0m : 10m,
        KeptOnCancelledCount = n == 1 ? 0 : 1,
      },
      Surcharge = new InvoiceSurchargeInput
      {
        Coverage = new InvoiceSurchargeCoverage { WithBreakdown = 70 * n, Total = 70 * n },
        PerRoute = new Dictionary<string, InvoicePriceLine[]>
        {
          ["jbw"] = [new() { Kind = InvoicePriceLineKind.Policy, Name = "Late", Count = 3, Delta = 6m }],
        },
      },
      WithdrawalFee = new InvoiceWithdrawalFeeInput { Income = 2.44m * n, WithFee = 2 * n, Count = 2 * n },
      Promotional = new InvoicePromotionalInput { Count = 1, Amount = 3m },
      NetTransfers = n == 2 ? -4m : 5m,
      Duplicates = new InvoiceDuplicatesInput { Count = 1, Refunded = 10m },
      PartnerRecovery = n == 3 ? new InvoiceRecoveryInput { FreeBoosts = 1, Tickets = 4, PerBoost = 10m, PerTicket = 3m } : null,
    };
  }

  private static InvoiceRouteInput Route(string key, string label, string shortName, int tickets, decimal revenue,
    decimal fare, int terminated, decimal kept, decimal halfFare) => new()
  {
    Key = key, Label = label, Short = shortName, Tickets = tickets, Revenue = revenue, FareRm = fare,
    Terminated = new InvoiceTerminatedInput { Count = terminated, KeptRevenue = kept, HalfFareSgd = halfFare },
  };
}
