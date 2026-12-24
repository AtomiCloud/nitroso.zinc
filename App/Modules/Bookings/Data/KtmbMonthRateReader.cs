using App.StartUp.Database;
using Domain.Booking;
using Domain.Invoice;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

// The measured rates (KtmbMonthRates) in the shape the profit queries take them: two arrays of equal
// length, the instant a rate starts and the rate. Each query joins them in the same LATERAL, which picks
// the newest entry at or before a booking's CompletedAt and falls back to KtmbFxRates when there is none.
// That fallback is every booking completed before December 2026.
public sealed record KtmbRateTable(KtmbMonthRate[] Months)
{
  public DateTime[] Since { get; } = Months.Select(m => InvoiceCutOver.StartUtc(m.Month)).ToArray();

  // To 12 decimals: a rate that never ends (SGD 1 for RM 3) has 28, and Postgres keeps them all when it adds up amounts
  // times rate, which no longer fits a decimal. On RM 1,000,000 this moves less than a ten-thousandth of a cent.
  public decimal[] Rates { get; } = Months.Select(m => Math.Round(m.Rate, 12)).ToArray();
}

// From December 2026: each month's own RM fare per direction, for a ticket whose fare was never recorded.
// The partner invoice prices such a ticket the same way. Four arrays of equal length, one entry per month
// and direction; no entry before December, where a ticket with no recorded fare still costs 0.
public sealed record KtmbFareTable(DateTime[] Since, DateTime[] Until, int[] Directions, decimal[] Fares);

public static class KtmbMonthRateReader
{
  private sealed class FareDto
  {
    public DateOnly Month { get; set; }

    public int Direction { get; set; }

    public int Priced { get; set; }

    public decimal Myr { get; set; }
  }

  public static async Task<KtmbFareTable> KtmbMonthFares(this MainDbContext db)
  {
    var firstUtc = InvoiceCutOver.StartUtc(InvoiceCutOver.FirstMonth);
    var completed = (byte)BookStatus.Completed;
    var terminated = (byte)BookStatus.Terminated;
    // averaged over completed tickets, but a month that has only terminated ones needs its override too
    var months = await db
      .Database.SqlQuery<FareDto>(
        $"""
        SELECT
          CAST(date_trunc(
            'month', b."CompletedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours'
          ) AS date) AS "Month",
          b."Direction" AS "Direction",
          CAST(COUNT(b."KtmbAmount") FILTER (
            WHERE b."KtmbCurrency" = 'MYR' AND b."Status" = {completed}
          ) AS int) AS "Priced",
          COALESCE(SUM(b."KtmbAmount") FILTER (
            WHERE b."KtmbCurrency" = 'MYR' AND b."Status" = {completed}
          ), 0) AS "Myr"
        FROM "Bookings" b
        WHERE b."Status" IN ({completed}, {terminated}) AND b."CompletedAt" >= {firstUtc}
        GROUP BY 1, b."Direction"
        """
      )
      .ToArrayAsync();
    var overrides = (await db.KtmbCosts.AsNoTracking().ToArrayAsync()).Select(x => x.ToChange()).ToArray();

    var fares = months
      .Select(m => (
        m.Month,
        m.Direction,
        Fare: InvoiceInputCalculator.MonthFare(
          overrides, (InvoiceDirection)m.Direction, m.Month, m.Priced, m.Myr)
      ))
      .Where(m => m.Fare is not null)
      .ToArray();
    return new KtmbFareTable(
      fares.Select(m => InvoiceCutOver.StartUtc(m.Month)).ToArray(),
      fares.Select(m => InvoiceCutOver.EndUtc(m.Month)).ToArray(),
      fares.Select(m => m.Direction).ToArray(),
      fares.Select(m => m.Fare!.Value).ToArray()
    );
  }

  private sealed class MonthDto
  {
    public DateOnly Month { get; set; }

    public decimal Myr { get; set; }

    public decimal Sgd { get; set; }
  }

  public static async Task<KtmbRateTable> KtmbRates(this MainDbContext db)
  {
    // SGT months, like the invoice's own gather
    var months = await db
      .Database.SqlQuery<MonthDto>(
        $"""
        SELECT
          CAST(date_trunc(
            'month', k."PostedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours'
          ) AS date) AS "Month",
          SUM(k."AmountMyr") AS "Myr",
          SUM(k."AmountSgd") AS "Sgd"
        FROM "KtmbTopups" k
        GROUP BY 1
        """
      )
      .ToArrayAsync();

    return new KtmbRateTable(
      KtmbMonthRates.Build(
        months.Select(m => new KtmbMonthTopups { Month = m.Month, Myr = m.Myr, Sgd = m.Sgd })
      )
    );
  }
}
