using App.Modules.Bookings.Data;
using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Invoice;
using Domain.Payment;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Invoices.Data;

// Gathers every figure the partner invoice needs for one SGT month, so the
// month no longer has to be assembled by hand. Everything is aggregated
// DB-side in a single UNION ALL scan (no N+1, no per-booking fetches) and
// folded by the pure InvoiceInputCalculator.
//
// GRAIN: booking-sourced arms carry Bookings."Direction" (1 = JToW,
// 2 = WToJ) so the invoice can print per-route; every other source emits
// direction 0. This is the piece the existing analysis endpoints do not
// provide — they report gateway fees, terminations and withdrawals at month
// level only.
//
// AMOUNT SOURCE (authoritative): the booking's REQUEST transaction amount
// (Bookings.TransactionId -> Transactions.Amount), the same source
// BookingAnalysisRepository uses. Surcharges and discounts are already baked
// into it; the priority fee is NOT — it is its own ledger row — so it is
// summed separately and the engine decides whether to charge processing fee
// on it.
//
// TERMINATIONS: this reports what was COLLECTED. The refund share is applied
// by InvoiceInputCalculator.TerminationRefundRate so the policy lives in one
// place rather than being spread into SQL.
//
// BUCKETING: SGT calendar day on the source event — payment CreatedAt,
// booking CompletedAt, gateway-fee TransactedAt, withdrawal CompletedAt,
// top-up PostedAt. Identical to the P&L endpoints so the two reconcile.
//
// KTMB FARE: the completed-bookings arm also sums what tin actually paid
// KTMB per ticket (Bookings.KtmbAmount, MYR only) so the month's MEASURED
// fare comes out of the same scan. InvoiceInputCalculator.ResolveFare picks
// the fare: a KtmbCosts row in force at the month's last SGT instant
// (override) beats the measured average, which is used only for a closed
// month with enough priced tickets.
//
// TOP-UPS were the last invoice figure still collected by hand: an admin
// downloaded the Airwallex issuing ledger every month and transcribed the
// totals. With that arm here, nothing about a month is hand-assembled. They
// are reported as an MYR/SGD pair rather than a rate because the blend has to
// be sum-over-sum across the month — averaging per-day rates would weight a
// RM 500 day the same as a RM 10,000 one.
//
// FEES vs THE ISSUED INVOICES: this reports the FULL month. The Jun/Jul/Aug
// invoices were built from hand-downloaded Airwallex exports that turned out
// to be short — June's covers only 1,375 of 1,948 payments (it stops mid-day
// on 24 Jun), and July/August match no calendar window at all. Reproducing
// those exports was tried and abandoned; the gap is in the export, not here.
//
// GatewayFees themselves reconcile to the cent once the invoice's
// "refundFeesExcluded" line is added back to its "gateway" line:
// Jun 720.50+18.50, Jul 1682.35+35.50, Aug 1565.00+57.50 equal this query's
// AccountFee totals of 739.00 / 1717.85 / 1622.50. Those two figures are one
// number split for presentation, which is why RefundFees is reported
// separately here rather than being netted off.
public class InvoiceInputRepository(MainDbContext db, ILogger<InvoiceInputRepository> logger)
  : IInvoiceInputRepository
{
  // One daily subtotal from one source. UNION ALL emits sparse rows; the pure
  // calculator merges them.
  private sealed class InvoiceInputDayDto
  {
    public DateOnly Date { get; set; }

    public int Direction { get; set; }

    public decimal Deposits { get; set; }

    public decimal PaymentMethodFees { get; set; }

    public decimal GatewayFees { get; set; }

    public decimal RefundFees { get; set; }

    public int CompletedCount { get; set; }

    public decimal CompletedRevenue { get; set; }

    public int PriorityPaidCount { get; set; }

    public decimal PriorityFee { get; set; }

    public int PriorityFreeCount { get; set; }

    public int TerminatedCount { get; set; }

    public decimal TerminatedCollected { get; set; }

    public int WithdrawalCount { get; set; }

    public decimal WithdrawalTotal { get; set; }

    public decimal WithdrawalFeeIncome { get; set; }

    public int WithdrawalWithFeeCount { get; set; }

    public decimal TopupMyr { get; set; }

    public decimal TopupSgd { get; set; }

    public int PricedCount { get; set; }

    public decimal PricedMyr { get; set; }
  }

  public async Task<Result<InvoiceInputRow>> Gather(InvoiceInputQuery query)
  {
    try
    {
      logger.LogInformation("Gathering invoice inputs with {@Query}", query.ToJson());
      var sgt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
      var month = new DateOnly(query.Month.Year, query.Month.Month, 1);
      var after = (DateOnly?)month;
      var before = (DateOnly?)month.AddMonths(1);
      var afterUtc = after.ToUtcRangeStart(sgt);
      // exclusive upper bound: first instant of the following month
      var beforeUtc = before.ToUtcRangeStart(sgt);

      var completedBooking = (byte)BookStatus.Completed;
      var terminatedBooking = (byte)BookStatus.Terminated;
      var payment = (byte)GatewayFeeSourceType.Payment;
      var accountFee = (byte)GatewayFeeSourceType.AccountFee;
      var refund = (byte)GatewayFeeSourceType.Refund;
      var completedWithdrawal = (byte)Domain.Withdrawal.WithdrawStatus.Completed;

      var days = await db
        .Database.SqlQuery<InvoiceInputDayDto>(
          $"""
          SELECT
            CAST((p."CreatedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date) AS "Date",
            CAST(0 AS int) AS "Direction",
            SUM(p."CapturedAmount") AS "Deposits",
            CAST(0 AS numeric) AS "PaymentMethodFees",
            CAST(0 AS numeric) AS "GatewayFees",
            CAST(0 AS numeric) AS "RefundFees",
            CAST(0 AS int) AS "CompletedCount",
            CAST(0 AS numeric) AS "CompletedRevenue",
            CAST(0 AS int) AS "PriorityPaidCount",
            CAST(0 AS numeric) AS "PriorityFee",
            CAST(0 AS int) AS "PriorityFreeCount",
            CAST(0 AS int) AS "TerminatedCount",
            CAST(0 AS numeric) AS "TerminatedCollected",
            CAST(0 AS int) AS "WithdrawalCount",
            CAST(0 AS numeric) AS "WithdrawalTotal",
            CAST(0 AS numeric) AS "WithdrawalFeeIncome",
            CAST(0 AS int) AS "WithdrawalWithFeeCount",
            CAST(0 AS numeric) AS "TopupMyr",
            CAST(0 AS numeric) AS "TopupSgd",
            CAST(0 AS int) AS "PricedCount",
            CAST(0 AS numeric) AS "PricedMyr"
          FROM "Payments" p
          -- KNOWN GAP, left in place by owner decision (!A344, 22 Dec 2026).
          -- This filter leaves out 137 card top-ups that were paid and
          -- credited to wallets, then regressed by an out-of-order webhook to
          -- REQUIRES_* with CapturedAmount 0 (zinc #83, merged 17 Dec 2026,
          -- closed that). Their money sits in the Deposit ledger rows, not
          -- here, so Deposits -> GrossDeposits is LOW by, per SGT month of
          -- CreatedAt:
          --   2026-06 S$80 (2)     2026-07 S$215 (11)   2026-08 S$130 (8)
          --   2026-09 S$148 (8)    2026-10 S$738 (27)   2026-11 S$1,116 (49)
          --   2026-12 S$762 (30), plus 2024-06 S$24 (1) and 2025-11 S$10 (1).
          -- Do not loosen the filter to "fix" this: it would add 0 anyway,
          -- and the owner chose not to repair the rows. NOT affected: KTMB
          -- top-ups (TopupMyr / TopupSgd) and fees. One side effect: the
          -- invoice's fee rate (fees / GrossDeposits) is high by
          -- missing / gathered, at most 1.51% (2026-11). The same rows lower
          -- Deposits in BookingAnalysisRepository and PartnerEconomicsRepository:
          -- same filter, same sum.
          -- To count them: GET api/v1/Admin/payments/resync/credited/count
          -- (PaymentRepository.CountCreditedCandidates). To list them, the
          -- per-month table and a read-only SQL: docs/partner-invoice-known-gaps.md
          WHERE p."Status" = 'SUCCEEDED'
            AND p."CreatedAt" >= {afterUtc}
            AND p."CreatedAt" < {beforeUtc}
          GROUP BY 1

          UNION ALL

          SELECT
            CAST((g."TransactedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date) AS "Date",
            CAST(0 AS int) AS "Direction",
            CAST(0 AS numeric) AS "Deposits",
            COALESCE(SUM(g."Fee") FILTER (WHERE g."SourceType" = {payment}), 0)
              AS "PaymentMethodFees",
            COALESCE(SUM(g."Fee") FILTER (WHERE g."SourceType" = {accountFee}), 0)
              AS "GatewayFees",
            COALESCE(SUM(g."Fee") FILTER (WHERE g."SourceType" = {refund}), 0)
              AS "RefundFees",
            CAST(0 AS int) AS "CompletedCount",
            CAST(0 AS numeric) AS "CompletedRevenue",
            CAST(0 AS int) AS "PriorityPaidCount",
            CAST(0 AS numeric) AS "PriorityFee",
            CAST(0 AS int) AS "PriorityFreeCount",
            CAST(0 AS int) AS "TerminatedCount",
            CAST(0 AS numeric) AS "TerminatedCollected",
            CAST(0 AS int) AS "WithdrawalCount",
            CAST(0 AS numeric) AS "WithdrawalTotal",
            CAST(0 AS numeric) AS "WithdrawalFeeIncome",
            CAST(0 AS int) AS "WithdrawalWithFeeCount",
            CAST(0 AS numeric) AS "TopupMyr",
            CAST(0 AS numeric) AS "TopupSgd",
            CAST(0 AS int) AS "PricedCount",
            CAST(0 AS numeric) AS "PricedMyr"
          FROM "GatewayFees" g
          WHERE g."TransactedAt" >= {afterUtc} AND g."TransactedAt" < {beforeUtc}
          GROUP BY 1

          UNION ALL

          SELECT
            CAST((b."CompletedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date) AS "Date",
            b."Direction" AS "Direction",
            CAST(0 AS numeric) AS "Deposits",
            CAST(0 AS numeric) AS "PaymentMethodFees",
            CAST(0 AS numeric) AS "GatewayFees",
            CAST(0 AS numeric) AS "RefundFees",
            CAST(COUNT(*) AS int) AS "CompletedCount",
            SUM(t."Amount") AS "CompletedRevenue",
            CAST(
              COUNT(*) FILTER (WHERE b."Priority" AND COALESCE(b."PriorityFee", 0) > 0) AS int
            ) AS "PriorityPaidCount",
            COALESCE(
              SUM(CASE WHEN b."Priority" THEN COALESCE(b."PriorityFee", 0) ELSE 0 END), 0
            ) AS "PriorityFee",
            CAST(
              COUNT(*) FILTER (WHERE b."Priority" AND COALESCE(b."PriorityFee", 0) = 0) AS int
            ) AS "PriorityFreeCount",
            CAST(0 AS int) AS "TerminatedCount",
            CAST(0 AS numeric) AS "TerminatedCollected",
            CAST(0 AS int) AS "WithdrawalCount",
            CAST(0 AS numeric) AS "WithdrawalTotal",
            CAST(0 AS numeric) AS "WithdrawalFeeIncome",
            CAST(0 AS int) AS "WithdrawalWithFeeCount",
            CAST(0 AS numeric) AS "TopupMyr",
            CAST(0 AS numeric) AS "TopupSgd",
            CAST(
              COUNT(*) FILTER (WHERE b."KtmbAmount" IS NOT NULL AND b."KtmbCurrency" = 'MYR') AS int
            ) AS "PricedCount",
            COALESCE(
              SUM(b."KtmbAmount") FILTER (WHERE b."KtmbAmount" IS NOT NULL AND b."KtmbCurrency" = 'MYR'), 0
            ) AS "PricedMyr"
          FROM "Bookings" b
          JOIN "Transactions" t ON t."Id" = b."TransactionId"
          WHERE b."Status" = {completedBooking}
            AND b."CompletedAt" IS NOT NULL
            AND b."CompletedAt" >= {afterUtc}
            AND b."CompletedAt" < {beforeUtc}
          GROUP BY 1, 2

          UNION ALL

          SELECT
            CAST((b."CompletedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date) AS "Date",
            b."Direction" AS "Direction",
            CAST(0 AS numeric) AS "Deposits",
            CAST(0 AS numeric) AS "PaymentMethodFees",
            CAST(0 AS numeric) AS "GatewayFees",
            CAST(0 AS numeric) AS "RefundFees",
            CAST(0 AS int) AS "CompletedCount",
            CAST(0 AS numeric) AS "CompletedRevenue",
            CAST(0 AS int) AS "PriorityPaidCount",
            CAST(0 AS numeric) AS "PriorityFee",
            CAST(0 AS int) AS "PriorityFreeCount",
            CAST(COUNT(*) AS int) AS "TerminatedCount",
            SUM(t."Amount") AS "TerminatedCollected",
            CAST(0 AS int) AS "WithdrawalCount",
            CAST(0 AS numeric) AS "WithdrawalTotal",
            CAST(0 AS numeric) AS "WithdrawalFeeIncome",
            CAST(0 AS int) AS "WithdrawalWithFeeCount",
            CAST(0 AS numeric) AS "TopupMyr",
            CAST(0 AS numeric) AS "TopupSgd",
            CAST(0 AS int) AS "PricedCount",
            CAST(0 AS numeric) AS "PricedMyr"
          FROM "Bookings" b
          JOIN "Transactions" t ON t."Id" = b."TransactionId"
          WHERE b."Status" = {terminatedBooking}
            AND b."CompletedAt" IS NOT NULL
            AND b."CompletedAt" >= {afterUtc}
            AND b."CompletedAt" < {beforeUtc}
          GROUP BY 1, 2

          UNION ALL

          SELECT
            CAST((w."CompletedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date) AS "Date",
            CAST(0 AS int) AS "Direction",
            CAST(0 AS numeric) AS "Deposits",
            CAST(0 AS numeric) AS "PaymentMethodFees",
            CAST(0 AS numeric) AS "GatewayFees",
            CAST(0 AS numeric) AS "RefundFees",
            CAST(0 AS int) AS "CompletedCount",
            CAST(0 AS numeric) AS "CompletedRevenue",
            CAST(0 AS int) AS "PriorityPaidCount",
            CAST(0 AS numeric) AS "PriorityFee",
            CAST(0 AS int) AS "PriorityFreeCount",
            CAST(0 AS int) AS "TerminatedCount",
            CAST(0 AS numeric) AS "TerminatedCollected",
            CAST(COUNT(*) AS int) AS "WithdrawalCount",
            SUM(w."Amount") AS "WithdrawalTotal",
            SUM(COALESCE(w."Fee", 0)) AS "WithdrawalFeeIncome",
            CAST(COUNT(*) FILTER (WHERE COALESCE(w."Fee", 0) > 0) AS int)
              AS "WithdrawalWithFeeCount",
            CAST(0 AS numeric) AS "TopupMyr",
            CAST(0 AS numeric) AS "TopupSgd",
            CAST(0 AS int) AS "PricedCount",
            CAST(0 AS numeric) AS "PricedMyr"
          FROM "Withdrawals" w
          WHERE w."Status" = {completedWithdrawal}
            AND w."CompletedAt" IS NOT NULL
            AND w."CompletedAt" >= {afterUtc}
            AND w."CompletedAt" < {beforeUtc}
          GROUP BY 1

          UNION ALL

          SELECT
            CAST((k."PostedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours') AS date) AS "Date",
            CAST(0 AS int) AS "Direction",
            CAST(0 AS numeric) AS "Deposits",
            CAST(0 AS numeric) AS "PaymentMethodFees",
            CAST(0 AS numeric) AS "GatewayFees",
            CAST(0 AS numeric) AS "RefundFees",
            CAST(0 AS int) AS "CompletedCount",
            CAST(0 AS numeric) AS "CompletedRevenue",
            CAST(0 AS int) AS "PriorityPaidCount",
            CAST(0 AS numeric) AS "PriorityFee",
            CAST(0 AS int) AS "PriorityFreeCount",
            CAST(0 AS int) AS "TerminatedCount",
            CAST(0 AS numeric) AS "TerminatedCollected",
            CAST(0 AS int) AS "WithdrawalCount",
            CAST(0 AS numeric) AS "WithdrawalTotal",
            CAST(0 AS numeric) AS "WithdrawalFeeIncome",
            CAST(0 AS int) AS "WithdrawalWithFeeCount",
            SUM(k."AmountMyr") AS "TopupMyr",
            SUM(k."AmountSgd") AS "TopupSgd",
            CAST(0 AS int) AS "PricedCount",
            CAST(0 AS numeric) AS "PricedMyr"
          FROM "KtmbTopups" k
          WHERE k."PostedAt" >= {afterUtc}
            AND k."PostedAt" < {beforeUtc}
          GROUP BY 1
          """
        )
        .ToArrayAsync();

      var sums = days.Select(d => new InvoiceInputDailySum
      {
        Date = d.Date,
        Direction = d.Direction,
        Deposits = d.Deposits,
        PaymentMethodFees = d.PaymentMethodFees,
        GatewayFees = d.GatewayFees,
        RefundFees = d.RefundFees,
        CompletedCount = d.CompletedCount,
        CompletedRevenue = d.CompletedRevenue,
        PriorityPaidCount = d.PriorityPaidCount,
        PriorityFee = d.PriorityFee,
        PriorityFreeCount = d.PriorityFreeCount,
        TerminatedCount = d.TerminatedCount,
        TerminatedCollected = d.TerminatedCollected,
        WithdrawalCount = d.WithdrawalCount,
        WithdrawalTotal = d.WithdrawalTotal,
        WithdrawalFeeIncome = d.WithdrawalFeeIncome,
        WithdrawalWithFeeCount = d.WithdrawalWithFeeCount,
        TopupMyr = d.TopupMyr,
        TopupSgd = d.TopupSgd,
        PricedCount = d.PricedCount,
        PricedMyr = d.PricedMyr,
      });

      // the fare schedule is a handful of admin-entered rows; the calculator
      // picks the one in force at the month's end per direction
      var ktmbCosts = (await db.KtmbCosts.ToArrayAsync()).Select(x => x.ToChange());

      return InvoiceInputCalculator.Gather(sums, month, ktmbCosts, DateTime.UtcNow);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to gather invoice inputs with {@Query}", query.ToJson());
      throw;
    }
  }
}
