using Domain.Invoice;

namespace Domain.Booking;

// One month's KTMB card top-ups, added up.
public record KtmbMonthTopups
{
  // the first day of the SGT month
  public required DateOnly Month { get; init; }

  public required decimal Myr { get; init; }

  public required decimal Sgd { get; init; }
}

// The MYR -> SGD rate every page prices KTMB amounts at, from one SGT month until the next entry.
public record KtmbMonthRate
{
  // the first month priced at this rate
  public required DateOnly Month { get; init; }

  // SGD per 1 MYR
  public required decimal Rate { get; init; }

  // The month whose top-ups the rate was measured on. Earlier than Month when no top-up had landed yet.
  public required DateOnly MeasuredIn { get; init; }
}

// One exchange rate for the invoice and for every profit page, from December 2026 on: what the month's
// KTMB card top-ups really cost. Before that the profit pages keep the rate an admin typed (KtmbFxRates),
// so a settled month's profit does not move.
//
// A month with no top-up yet is priced at the latest earlier month that has one, and moves to its own rate
// when its first top-up lands. A month before December only ever lends its rate that way; it is never
// priced by this schedule itself.
public static class KtmbMonthRates
{
  public static DateOnly FirstMonth => InvoiceCutOver.FirstMonth;

  // Only the months where the rate changes; an entry stays in force until the next one.
  public static KtmbMonthRate[] Build(IEnumerable<KtmbMonthTopups> topups)
  {
    var measured = topups
      .Where(t => t.Myr > 0 && t.Sgd > 0)
      .OrderBy(t => t.Month)
      .Select(t => new KtmbMonthRate
      {
        Month = t.Month,
        // the invoice's own arithmetic, so the two cannot differ in the last digit
        Rate = InvoiceCalculator.FxRate(InvoiceRounding.R(t.Myr), InvoiceRounding.R(t.Sgd)),
        MeasuredIn = t.Month,
      })
      .ToArray();

    var own = measured.Where(r => r.Month >= FirstMonth).ToArray();
    if (own.Length > 0 && own[0].Month == FirstMonth)
      return own;
    return measured.LastOrDefault(r => r.Month < FirstMonth) is { } lent
      ? [lent with { Month = FirstMonth }, .. own]
      : own;
  }

  // The rate in force in a month; null before December 2026, or when no top-up was ever recorded.
  public static KtmbMonthRate? For(IEnumerable<KtmbMonthRate> rates, DateOnly month) =>
    rates.Where(r => r.Month <= InvoiceCutOver.First(month)).MaxBy(r => r.Month);
}
