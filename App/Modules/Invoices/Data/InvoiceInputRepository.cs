using System.Data;
using App.Error;
using App.Error.V1;
using App.Modules.Bookings.Data;
using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Invoice;
using Domain.Payment;
using Domain.Transaction;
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
// TERMINATIONS until November 2026: this reports what was COLLECTED. The refund share is applied
// by InvoiceInputCalculator.TerminationRefundRate so the policy lives in one
// place rather than being spread into SQL. From December 2026 they are read
// ticket by ticket instead, from the ledger and the recorded KTMB refund: see
// TerminatedTickets below and Domain/Invoice/InvoiceActuals.cs.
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

  // One terminated booking with the ledger rows that settled it.
  private sealed class TerminatedTicketDto
  {
    public int Direction { get; set; }

    public DateTime TerminatedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public decimal Paid { get; set; }

    public decimal? Refunded { get; set; }

    public bool Boosted { get; set; }

    public decimal BoostFee { get; set; }

    public decimal? Fare { get; set; }

    public string? FareCurrency { get; set; }

    public decimal? KtmbRefund { get; set; }

    public string? KtmbRefundCurrency { get; set; }
  }

  public async Task<Result<InvoiceInputRow>> Gather(InvoiceInputQuery query)
  {
    try
    {
      logger.LogInformation("Gathering invoice inputs with {@Query}", query.ToJson());
      var month = InvoiceCutOver.First(query.Month);

      // settled months: today's statuses and the flat half, as they were invoiced
      if (!InvoiceCutOver.UsesActuals(month))
        return await this.Row(month, []);

      var (row, actuals) = await this.WithActuals(month);
      return row with
      {
        Actuals = actuals,
        Routes = row.Routes.Select(r =>
          {
            var a = actuals.Routes.Single(x => x.Key == r.Key);
            return r with
            {
              Terminated = new InvoiceInputTerminated { Count = a.Count, KeptRevenue = a.Kept },
            };
          })
          .ToArray(),
      };
    }
    catch (InvoiceRecordsException e)
    {
      return Incomplete(e);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to gather invoice inputs with {@Query}", query.ToJson());
      throw;
    }
  }

  public async Task<Result<InvoiceActuals?>> Actuals(DateOnly month)
  {
    try
    {
      if (!InvoiceCutOver.UsesActuals(month))
        return (InvoiceActuals?)null;
      var actuals = (await this.WithActuals(InvoiceCutOver.First(month))).Actuals;
      // Refused here and not while gathering: the page shows a month before its first top-up lands.
      if (actuals.Topups.Myr <= 0 || actuals.Topups.Sgd <= 0)
        throw new InvoiceRecordsException(
          $"No KTMB top-up is recorded for {month:MM-yyyy}, so its ringgit amounts have no exchange rate"
        );
      return actuals;
    }
    catch (InvoiceRecordsException e)
    {
      return Incomplete(e);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to gather the terminated tickets of {Month}", month);
      throw;
    }
  }

  // The owner can act on this (enter a fare, load the top-ups), so it is a refusal that says why.
  private static DomainProblemException Incomplete(InvoiceRecordsException e) =>
    new ValidationError(
      "The records do not hold what this invoice needs",
      new Dictionary<string, string[]> { ["Records"] = [e.Message] }
    ).ToException();

  private async Task<(InvoiceInputRow Row, InvoiceActuals Actuals)> WithActuals(DateOnly month)
  {
    // One snapshot for every read. A ticket terminated between the two would otherwise be in neither: not
    // terminated yet for the first, no longer completed for the second. Read-only, so nothing to commit.
    await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);

    var tickets = await this.TerminatedTickets(month);
    var row = await this.Row(month, InvoiceActualsCalculator.StillCounted(tickets, month));

    var rates = new Dictionary<DateOnly, InvoiceMonthRates>();
    var earlier = InvoiceActualsCalculator.CountedBefore(tickets, month)
      .Select(t => InvoiceCutOver.MonthOf(t.CompletedAt!.Value))
      .Distinct();
    foreach (var m in earlier)
      rates[m] = await this.Rates(m);

    var recorded = await this.RecordedFares(month);
    var stillCounted = InvoiceActualsCalculator.StillCounted(tickets, month).ToArray();
    var completed = row.Routes.ToDictionary(
      r => r.Key,
      r => InvoiceActualsCalculator.Completed(r, recorded[r.Direction], stillCounted)
    );

    return (row, InvoiceActualsCalculator.Build(month, tickets, completed, rates, row.Topups));
  }

  private sealed class RecordedFaresDto
  {
    public int Direction { get; set; }

    public int RmTickets { get; set; }

    public decimal Rm { get; set; }

    public int SgdTickets { get; set; }

    public decimal Sgd { get; set; }
  }

  // The recorded fares of the tickets completed in the month and still Completed, per direction.
  private async Task<Dictionary<InvoiceDirection, InvoiceRecordedFares>> RecordedFares(DateOnly month)
  {
    var startUtc = InvoiceCutOver.StartUtc(month);
    var endUtc = InvoiceCutOver.EndUtc(month);
    var completed = (byte)BookStatus.Completed;
    var rows = await db
      .Database.SqlQuery<RecordedFaresDto>(
        $"""
        SELECT
          b."Direction" AS "Direction",
          CAST(COUNT(b."KtmbAmount") FILTER (WHERE b."KtmbCurrency" = 'MYR') AS int) AS "RmTickets",
          COALESCE(SUM(b."KtmbAmount") FILTER (WHERE b."KtmbCurrency" = 'MYR'), 0) AS "Rm",
          CAST(COUNT(b."KtmbAmount") FILTER (WHERE b."KtmbCurrency" = 'SGD') AS int) AS "SgdTickets",
          COALESCE(SUM(b."KtmbAmount") FILTER (WHERE b."KtmbCurrency" = 'SGD'), 0) AS "Sgd"
        FROM "Bookings" b
        WHERE b."Status" = {completed}
          AND b."CompletedAt" >= {startUtc}
          AND b."CompletedAt" < {endUtc}
        GROUP BY b."Direction"
        """
      )
      .ToArrayAsync();
    return new[] { InvoiceDirection.JbToWoodlands, InvoiceDirection.WoodlandsToJb }.ToDictionary(
      d => d,
      d =>
      {
        var r = rows.SingleOrDefault(x => x.Direction == (int)d) ?? new RecordedFaresDto();
        return new InvoiceRecordedFares { RmTickets = r.RmTickets, Rm = r.Rm, SgdTickets = r.SgdTickets, Sgd = r.Sgd };
      }
    );
  }

  // What `month` priced its tickets at. An issued invoice says so itself; without one the rates are
  // worked out again from the records, with the tickets that month still counted put back in.
  private async Task<InvoiceMonthRates> Rates(DateOnly month)
  {
    var issued = await db.InvoiceDocuments.AsNoTracking().FirstOrDefaultAsync(x =>
      x.PeriodMonth == month && x.Status == (byte)InvoiceStatus.Issued
    );
    if (issued is not null)
    {
      var c = issued.ToDomain().ToComputed();
      return new InvoiceMonthRates
      {
        FxRate = c.Fx.FxRate,
        FeeRatePct = c.Fee.FeeRatePct,
        FareRm = c.Routes.Where(r => r.FareRm > 0).ToDictionary(r => r.Key, r => r.FareRm),
      };
    }

    // a later month is asking, so this one is over
    var row = await this.Row(
      month,
      InvoiceActualsCalculator.StillCounted(await this.TerminatedTickets(month), month),
      InvoiceCutOver.EndUtc(month)
    );

    // Taking a profit back at a rate of zero, or at a fare averaged over a few tickets, would take back the
    // wrong amount. Only what that month's invoice could itself have used will do.
    if (row.Topups.Myr <= 0 || row.Topups.Sgd <= 0)
      throw new InvoiceRecordsException(
        $"No KTMB top-up is recorded for {month:MM-yyyy}, so its tickets cannot be taken back"
      );
    // A month invoiced ticket by ticket used its own fare only where none was recorded, and then the average
    // did too: see InvoiceActualsCalculator.Completed.
    decimal? Fare(InvoiceInputRoute r) =>
      InvoiceCutOver.UsesActuals(month) ? r.KtmbFare ?? r.MeasuredFare : r.KtmbFare;
    if (
      !InvoiceCutOver.UsesActuals(month)
      && row.Routes.FirstOrDefault(r => r.Tickets > 0 && r.KtmbFare is null) is { } unpriced
    )
      throw new InvoiceRecordsException(
        $"No KTMB fare is known for route '{unpriced.Key}' in {month:MM-yyyy}, so its tickets cannot be taken back"
      );

    return new InvoiceMonthRates
    {
      FxRate = InvoiceCalculator.FxRate(row.Topups.Myr, row.Topups.Sgd),
      FeeRatePct = InvoiceCalculator.FeeRatePct(
        InvoiceRounding.R(row.Fees.Gateway + row.Fees.PaymentMethod),
        row.GrossDeposits
      ),
      FareRm = row.Routes.Where(r => Fare(r) is not null).ToDictionary(r => r.Key, r => Fare(r)!.Value),
    };
  }

  // Every ticket Terminated today that was terminated in the month or completed in it.
  //
  // Completion time: the BookingComplete ledger row, because terminating overwrites CompletedAt.
  // Refund: the booking's own BookingTerminated rows.
  // Older ledger rows carry no BookingId. A refund is written together with the termination, so it is matched
  // by wallet and moment; a completion is matched by InvoiceCompletionMatch.
  private async Task<InvoiceTerminatedTicket[]> TerminatedTickets(DateOnly month)
  {
    var startUtc = InvoiceCutOver.StartUtc(month);
    var endUtc = InvoiceCutOver.EndUtc(month);
    var terminated = (byte)BookStatus.Terminated;
    var completeLedger = (short)TransactionType.BookingComplete;
    var refundLedger = (short)TransactionType.BookingTerminated;
    var matched = await this.MatchedCompletions();
    var matchedIds = matched.Keys.ToArray();
    var matchedAts = matchedIds.Select(id => matched[id]).ToArray();

    var rows = await db
      .Database.SqlQuery<TerminatedTicketDto>(
        $"""
        SELECT
          b."Direction" AS "Direction",
          b."CompletedAt" AS "TerminatedAt",
          COALESCE(done."At", bought."At") AS "CompletedAt",
          t."Amount" AS "Paid",
          COALESCE(linked."Amount", nearby."Amount") AS "Refunded",
          b."Priority" AS "Boosted",
          COALESCE(b."PriorityFee", 0) AS "BoostFee",
          b."KtmbAmount" AS "Fare",
          b."KtmbCurrency" AS "FareCurrency",
          b."KtmbRefundAmount" AS "KtmbRefund",
          b."KtmbRefundCurrency" AS "KtmbRefundCurrency"
        FROM "Bookings" b
        JOIN "Transactions" t ON t."Id" = b."TransactionId"
        LEFT JOIN LATERAL (
          SELECT MAX(x."CreatedAt") AS "At"
          FROM "Transactions" x
          WHERE x."BookingId" = b."Id" AND x."TransactionType" = {completeLedger}
        ) done ON TRUE
        LEFT JOIN unnest({matchedIds}, {matchedAts}) AS bought("Id", "At") ON bought."Id" = b."Id"
        LEFT JOIN LATERAL (
          SELECT SUM(x."Amount") AS "Amount"
          FROM "Transactions" x
          WHERE x."BookingId" = b."Id" AND x."TransactionType" = {refundLedger}
        ) linked ON TRUE
        LEFT JOIN LATERAL (
          SELECT x."Amount" AS "Amount"
          FROM "Transactions" x
          WHERE linked."Amount" IS NULL
            AND x."BookingId" IS NULL
            AND x."WalletId" = t."WalletId"
            AND x."TransactionType" = {refundLedger}
            AND x."CreatedAt" BETWEEN b."CompletedAt" - INTERVAL '5 seconds'
              AND b."CompletedAt" + INTERVAL '5 seconds'
          ORDER BY ABS(EXTRACT(EPOCH FROM (x."CreatedAt" - b."CompletedAt"))), x."Id"
          LIMIT 1
        ) nearby ON TRUE
        WHERE b."Status" = {terminated}
          AND b."CompletedAt" >= {startUtc}
          AND (
            b."CompletedAt" < {endUtc}
            OR (
              COALESCE(done."At", bought."At") >= {startUtc}
              AND COALESCE(done."At", bought."At") < {endUtc}
            )
          )
        """
      )
      .ToArrayAsync();

    return rows.Select(r => new InvoiceTerminatedTicket
      {
        Direction = (InvoiceDirection)r.Direction,
        TerminatedAt = r.TerminatedAt,
        CompletedAt = r.CompletedAt,
        Paid = r.Paid,
        Refunded = r.Refunded,
        Boosted = r.Boosted,
        BoostFee = r.BoostFee,
        Fare = r.Fare,
        FareCurrency = r.FareCurrency,
        KtmbRefund = r.KtmbRefund,
        KtmbRefundCurrency = r.KtmbRefundCurrency,
      })
      .ToArray();
  }

  private sealed class UnlinkedTicketDto
  {
    public Guid Id { get; set; }

    public Guid WalletId { get; set; }

    public decimal Paid { get; set; }

    public bool Held { get; set; }

    public DateTime CompletedAt { get; set; }

    public DateTime? BoughtAt { get; set; }
  }

  // Not limited to one month: every ticket that could own a row has to be there, or two months would give
  // the same row to two tickets.
  private async Task<IReadOnlyDictionary<Guid, DateTime>> MatchedCompletions()
  {
    var held = (byte)BookStatus.Completed;
    var terminated = (byte)BookStatus.Terminated;
    var completeLedger = (short)TransactionType.BookingComplete;
    var tickets = await db
      .Database.SqlQuery<UnlinkedTicketDto>(
        $"""
        SELECT
          b."Id" AS "Id",
          t."WalletId" AS "WalletId",
          t."Amount" AS "Paid",
          b."Status" = {held} AS "Held",
          b."CompletedAt" AS "CompletedAt",
          b."LastBuyingAt" AS "BoughtAt"
        FROM "Bookings" b
        JOIN "Transactions" t ON t."Id" = b."TransactionId"
        WHERE b."Status" IN ({held}, {terminated})
          AND b."CompletedAt" IS NOT NULL
          AND NOT EXISTS (
            SELECT 1 FROM "Transactions" x
            WHERE x."BookingId" = b."Id" AND x."TransactionType" = {completeLedger}
          )
        """
      )
      .ToArrayAsync();
    var wallets = tickets.Where(t => !t.Held).Select(t => t.WalletId).Distinct().ToArray();
    if (wallets.Length == 0)
      return new Dictionary<Guid, DateTime>();

    var completions = await db
      .Transactions.AsNoTracking()
      .Where(x => x.BookingId == null && x.TransactionType == completeLedger && wallets.Contains(x.WalletId))
      .Select(x => new InvoiceUnlinkedCompletion { WalletId = x.WalletId, Amount = x.Amount, At = x.CreatedAt })
      .ToArrayAsync();
    return InvoiceCompletionMatch.Match(
      tickets.Select(t => new InvoiceUnlinkedTicket
      {
        Id = t.Id,
        WalletId = t.WalletId,
        Paid = t.Paid,
        Held = t.Held,
        CompletedAt = t.CompletedAt,
        BoughtAt = t.BoughtAt,
      }),
      completions
    );
  }

  // The month's aggregates. `stillCounted`: tickets that are Terminated today but that the month counts as
  // completed; empty for a settled month, which then reads exactly as it always has.
  private async Task<InvoiceInputRow> Row(
    DateOnly month,
    IEnumerable<InvoiceTerminatedTicket> stillCounted,
    DateTime? now = null
  )
  {
    var sgt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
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

    return InvoiceInputCalculator.Gather(
      sums.Concat(stillCounted.Select(InvoiceActualsCalculator.AsCompleted)),
      month,
      ktmbCosts,
      now ?? DateTime.UtcNow
    );
  }
}
