using App.Modules.Discounts.API.V1;
using App.Modules.Passengers.API.V1;
using App.Modules.Timings.API.V1;
using App.Modules.Users.API.V1;
using App.Utility;
using Domain.Booking;
using Domain.Passenger;
using Domain.Timings;

namespace App.Modules.Bookings.API.V1;

public static class BookingMapper
{
  // DOMAIN -> RES

  public static string ToRes(this BookStatus status) =>
    status switch
    {
      BookStatus.Pending => "Pending",
      BookStatus.Buying => "Buying",
      BookStatus.Completed => "Completed",
      BookStatus.Cancelled => "Cancelled",
      BookStatus.Refunded => "Refunded",
      BookStatus.Terminated => "Terminated",
      BookStatus.Recovering => "Recovering",
      BookStatus.Duplicate => "Duplicate",
      BookStatus.RequireManualIntervention => "RequireManualIntervention",
      _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

  public static BookingPassengerRes ToRes(this PassengerRecord p) =>
    new(p.FullName, p.Gender.ToRes(), p.PassportExpiry.ToStandardDateFormat(), p.PassportNumber);

  public static BookingPrincipalRes ToRes(this BookingPrincipal p)
  {
    return new BookingPrincipalRes(
      p.Id,
      p.UserId,
      p.Record.Date.ToStandardDateFormat(),
      p.Record.Time.ToStandardTimeFormat(),
      p.Record.Direction.ToRes(),
      p.Record.Passenger.ToRes(),
      p.CreatedAt,
      p.Status.CompletedAt,
      p.Complete.Ticket,
      p.Complete.TicketNumber,
      p.Complete.BookingNumber,
      p.Status.Status.ToRes(),
      p.Priority,
      p.RecoveryRetries,
      p.Status.FirstRecoveringAt,
      p.Status.PaymentStartedAt,
      p.Status.EndReason
    );
  }

  public static BookingRes ToRes(this Booking p) => new(p.Principal.ToRes(), p.User.ToRes());

  public static BookingCountRes ToRes(this BookingCount p) =>
    new(
      p.Date.ToStandardDateFormat(),
      p.Time.ToStandardTimeFormat(),
      p.Direction.ToRes(),
      p.TicketsNeeded,
      p.Priority,
      p.Normal
    );

  public static BookingQueuePositionRes ToRes(this BookingQueuePosition p) =>
    new(p.Status.ToRes(), p.Position, p.Total, p.PriorityTotal, p.NormalTotal);

  public static BookingTicketHealthRes ToRes(this BookingTicketHealth h) =>
    new(h.HasRef, h.RefValid);

  public static BookingStatRes ToRes(this BookingStatRow r) =>
    new(
      r.DayOfWeek.ToString(),
      r.Time.ToStandardTimeFormat(),
      r.Direction.ToRes(),
      r.Bucket,
      r.Priority,
      r.DemandBucket,
      r.DeliveryBucket,
      r.Total,
      r.Completed,
      r.Refunded,
      r.Cancelled,
      r.Terminated,
      r.Other
    );

  public static BookingStatsQuery ToDomain(this BookingStatsQueryReq req) =>
    new() { After = req.After?.ToDate(), Before = req.Before?.ToDate() };

  // Sales/revenue analysis
  public static BookingAnalysisQuery ToDomain(this BookingAnalysisQueryReq req) =>
    new()
    {
      After = req.After?.ToDate(),
      Before = req.Before?.ToDate(),
      Estimate = req.Estimate ?? false,
    };

  // `owner` gates every money field (owner decision !A174): false => null, never 0. Deliberately a required
  // parameter so no caller can forget to decide.
  public static BookingAnalysisRowRes ToRes(this BookingAnalysisRow r, bool owner) =>
    new(
      r.Date.ToStandardDateFormat(),
      r.Direction.ToRes(),
      r.Time.ToStandardTimeFormat(),
      r.TicketsCompleted,
      owner ? r.GrossRevenue : null,
      owner ? r.KtmbCost : null
    );

  public static DirectionBreakdownRes ToRes(this DirectionBreakdown d, bool owner) =>
    new(d.Direction.ToRes(), d.Tickets, owner ? d.Gross : null, owner ? d.KtmbCost : null);

  public static MonthlyAnalysisRes ToRes(this MonthlyAnalysisRow m, bool owner) =>
    new(
      m.Month,
      owner ? m.Gross : null,
      owner ? m.KtmbCost : null,
      owner ? m.GatewayPaymentFees : null,
      owner ? m.GatewayPayoutFees : null,
      owner ? m.InternalFees : null,
      owner ? m.Net : null,
      m.ByDirection.Select(d => d.ToRes(owner))
    );

  public static BookingAnalysisRes ToRes(this BookingAnalysis a, bool owner) =>
    new(
      a.Rows.Select(r => r.ToRes(owner)),
      new BookingAnalysisSummaryRes(
        a.Summary.TotalTickets,
        owner ? a.Summary.TotalGross : null,
        owner ? a.Summary.TotalKtmbCost : null,
        new DepositSummaryRes(a.Summary.Deposits.Count, owner ? a.Summary.Deposits.Captured : null),
        new InternalFeesRes(
          owner ? a.Summary.InternalFees.Deposit : null,
          owner ? a.Summary.InternalFees.Withdrawal : null,
          owner ? a.Summary.InternalFees.Priority : null,
          owner ? a.Summary.InternalFees.Termination : null
        ),
        new GatewayFeesRes(
          owner ? a.Summary.GatewayFees.Payments : null,
          owner ? a.Summary.GatewayFees.Payouts : null,
          new GatewayFeeCoverageRes(
            a.Summary.GatewayFees.Coverage.PaymentsWithFee,
            a.Summary.GatewayFees.Coverage.PaymentsTotal
          )
        ),
        new KtmbActualCoverageRes(
          a.Summary.KtmbActualCoverage.WithActual,
          a.Summary.KtmbActualCoverage.Total
        ),
        a.Summary.ByDirection.Select(d => d.ToRes(owner))
      ),
      a.Monthly.Select(m => m.ToRes(owner)),
      a.Components.Select(c => new PriceComponentRes(
        c.Kind,
        c.Name,
        c.TimesApplied,
        owner ? c.TotalDelta : null
      )),
      new ComponentsCoverageRes(a.ComponentsCoverage.WithBreakdown, a.ComponentsCoverage.Total)
    );

  // travel-date demand view
  public static TravelAnalysisQuery ToDomain(this BookingTravelAnalysisQueryReq req) =>
    new() { After = req.After?.ToDate(), Before = req.Before?.ToDate() };

  public static BookingTravelAnalysisRowRes ToRes(this TravelAnalysisRow r) =>
    new(r.Date.ToStandardDateFormat(), r.Direction.ToRes(), r.QuarterStartHour, r.Tickets);

  // travel-day profit view
  public static ProfitAnalysisQuery ToDomain(this BookingProfitAnalysisQueryReq req) =>
    new() { After = req.After?.ToDate(), Before = req.Before?.ToDate() };

  public static BookingProfitAnalysisRowRes ToRes(this ProfitAnalysisRow r) =>
    new(
      r.Date.ToStandardDateFormat(),
      r.QuarterStartHour,
      r.Tickets,
      r.Revenue,
      r.Cost,
      r.WithActualCost
    );

  // monthly P&L view
  public static PnlAnalysisQuery ToDomain(this BookingPnlAnalysisQueryReq req) =>
    new() { After = req.After?.ToDate(), Before = req.Before?.ToDate() };

  public static BookingPnlAnalysisRowRes ToRes(this PnlAnalysisRow r) =>
    new(
      r.Month,
      r.Deposits,
      r.WithdrawalCount,
      r.WithdrawalTotal,
      r.WithdrawalFeeIncome,
      r.GatewayFees,
      r.TicketRevenue,
      r.KtmbCost
    );

  // terminal-event P&L view
  public static PnlTerminalQuery ToDomain(this BookingPnlTerminalQueryReq req) =>
    new() { After = req.After?.ToDate(), Before = req.Before?.ToDate() };

  public static BookingPnlTerminalRowRes ToRes(this PnlTerminalRow r) =>
    new(
      r.Month,
      r.Deposits,
      r.PaymentFees,
      r.GwRate,
      new BookingPnlTerminalCompletedRes(
        r.Completed.Count,
        r.Completed.Collected,
        r.Completed.KtmbCost,
        r.Completed.WithActual
      ),
      new BookingPnlTerminalTerminatedRes(
        r.Terminated.Count,
        r.Terminated.Kept,
        r.Terminated.KtmbCostNet,
        r.Terminated.WithExactRefund
      ),
      new BookingPnlTerminalWithdrawalsRes(
        r.Withdrawals.Count,
        r.Withdrawals.Gross,
        r.Withdrawals.FeeIncome,
        r.Withdrawals.PayoutFees
      ),
      new BookingPnlTerminalInfrastructureRes(
        r.Infrastructure.Amount,
        r.Infrastructure.Days,
        r.Infrastructure.DaysInMonth,
        r.Infrastructure.Source
      ),
      r.KtmbRate is null
        ? null
        : new BookingPnlTerminalKtmbRateRes(
          r.KtmbRate.Rate,
          r.KtmbRate.MeasuredIn.ToString("MM-yyyy")
        )
    );

  // boost ledger
  public static BookingBoostQuery ToDomain(this BookingBoostQueryReq req) =>
    new()
    {
      After = req.After?.ToDate(),
      Before = req.Before?.ToDate(),
      Limit = req.Limit ?? 50,
      Skip = req.Skip ?? 0,
    };

  public static BookingBoostRes ToRes(this BookingBoost b, bool owner) =>
    new(
      b.BookingId,
      b.UserId,
      b.UserIdentity,
      b.Date.ToStandardDateFormat(),
      b.Time.ToStandardTimeFormat(),
      b.Direction.ToRes(),
      owner ? b.Fee : null,
      b.Free,
      b.BoostedAt,
      b.GrantedBy
    );

  public static BookingBoostPageRes ToRes(this BookingBoostPage p, bool owner) =>
    new(p.Total, p.Items.Select(b => b.ToRes(owner)));

  // waiting bookings whose train does not run
  public static NotRunningBookingRes ToRes(this NotRunningBooking n)
  {
    var b = n.Booking;
    return new NotRunningBookingRes(
      b.Id,
      b.UserId,
      b.Date.ToStandardDateFormat(),
      b.Time.ToStandardTimeFormat(),
      b.Direction.ToRes(),
      b.Status.ToRes(),
      b.CreatedAt,
      n.State.ToString(),
      n.Evidence?.Since,
      n.Evidence?.Reads ?? 0,
      n.Evidence?.LastReadAt,
      n.RefundFrom,
      n.Weekly
    );
  }

  public static NotRunningBookingPageRes ToRes(this NotRunningPage p, bool autoRefund, bool adminMailNobody = false) =>
    new(p.Total, p.Items.Select(b => b.ToRes()), autoRefund, adminMailNobody);

  // KTMB ticket cost
  public static KtmbCostChangeRes ToRes(this KtmbCostChange c) =>
    new(c.Id, c.Direction.ToRes(), c.Cost, c.EffectiveAt, c.CreatedAt);

  public static KtmbCostRes ToRes(this KtmbCostView v) =>
    new(
      v.Current.ToDictionary(kv => kv.Key.ToRes(), kv => kv.Value),
      v.Upcoming.Select(c => c.ToRes())
    );

  // actual KTMB-paid cost (completion capture + backfill)
  public static BookingKtmbCost? ToDomain(this CompleteKtmbCostReq req) =>
    req.KtmbAmount == null || req.KtmbCurrency == null
      ? null
      : new BookingKtmbCost { Amount = req.KtmbAmount.Value, Currency = req.KtmbCurrency };

  public static BookingKtmbCost ToDomain(this SetBookingKtmbCostReq req) =>
    new() { Amount = req.Amount, Currency = req.Currency };

  public static BookingKtmbCostRes ToRes(this BookingKtmbCost c, Guid id) =>
    new(id, c.Amount, c.Currency);

  // actual KTMB termination refund (terminator capture + backfill)
  public static BookingKtmbRefund ToDomain(this SetBookingKtmbRefundReq req) =>
    new() { Amount = req.RefundAmount, Currency = req.RefundCurrency };

  public static BookingKtmbRefundRes ToRes(this BookingKtmbRefund r, Guid id) =>
    new(id, r.Amount, r.Currency);

  public static KtmbCostMissingRes ToRes(this BookingKtmbCostMissing m) =>
    new(m.Id, m.BookingNo, m.TicketNo, m.CompletedAt);

  // KTMB MYR -> SGD FX rate
  public static KtmbFxRateRowRes ToRes(this KtmbFxRateChange c) =>
    new(c.Rate, c.EffectiveAt, c.CreatedAt);

  public static KtmbFxRateRes ToRes(this KtmbFxRateView v) =>
    new(v.Current?.ToRes(), v.Recent.Select(c => c.ToRes()));

  // REQ -> DOMAIN
  public static BookingCountSearch ToDomain(this BookingCountQuery q) =>
    new() { Date = q.Date.ToDate(), Direction = q.Direction.DirectionToDomain() };

  // Trim name + passport BEFORE validation, otherwise whitespace-padded values
  // are rejected by the field regex in BookingValidator before ToRecord trims
  // them. Null-safe so a missing field still hits the validator's NotNull rule.
  public static BookingPassengerReq Normalize(this BookingPassengerReq req) =>
    req with
    {
      FullName = req.FullName?.Trim() ?? req.FullName,
      PassportNumber = req.PassportNumber?.Trim() ?? req.PassportNumber,
    };

  public static CreateBookingReq Normalize(this CreateBookingReq req) =>
    req.Passenger is null ? req : req with { Passenger = req.Passenger.Normalize() };

  public static PassengerRecord ToRecord(this BookingPassengerReq req) =>
    new()
    {
      Gender = req.Gender.GenderToDomain(),
      FullName = req.FullName.Trim(),
      PassportExpiry = req.PassportExpiry.ToDate(),
      PassportNumber = req.PassportNumber.Trim(),
    };

  public static BookingRecord ToRecord(this CreateBookingReq req) =>
    new()
    {
      Date = req.Date.ToDate(),
      Time = req.Time.ToTime(),
      Direction = req.Direction.DirectionToDomain(),
      Passenger = req.Passenger.ToRecord(),
    };

  public static BookingRecord ToRecord(this UpdateBookingReq req) =>
    new()
    {
      Date = req.Date.ToDate(),
      Time = req.Time.ToTime(),
      Direction = req.Direction.DirectionToDomain(),
      Passenger = req.Passenger.ToRecord(),
    };

  public static BookStatus ToBookStatus(this string status) =>
    status switch
    {
      "Pending" => BookStatus.Pending,
      "Buying" => BookStatus.Buying,
      "Completed" => BookStatus.Completed,
      "Cancelled" => BookStatus.Cancelled,
      "Refunded" => BookStatus.Refunded,
      "Terminated" => BookStatus.Terminated,
      "Recovering" => BookStatus.Recovering,
      "Duplicate" => BookStatus.Duplicate,
      "RequireManualIntervention" => BookStatus.RequireManualIntervention,
      _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

  public static BookingSearch ToDomain(this SearchBookingQuery query) =>
    new()
    {
      Date = query.Date?.ToDate(),
      Time = query.Time?.ToTime(),
      Status = query.Status?.ToBookStatus(),
      Direction = query.Direction?.DirectionToDomain(),
      UserId = query.UserId,
      PassportNumber = query.PassportNumber,
      PassengerName = query.PassengerName,
      // resolved to an absolute cutoff server-side so callers (e.g. the
      // reverter cron) need no clock agreement with zinc
      BuyingBefore =
        query.StuckForMinutes != null
          ? DateTime.UtcNow.AddMinutes(-query.StuckForMinutes.Value)
          : null,
      MissingTicket = query.MissingTicket,
      Sort = query.SortBy?.ToBookingSort(),
      Limit = query.Limit ?? 20,
      Skip = query.Skip ?? 0,
    };

  public static BookingSort ToBookingSort(this string sort) =>
    sort switch
    {
      "Timing" => BookingSort.Timing,
      "PassengerName" => BookingSort.PassengerName,
      "PassportNumber" => BookingSort.PassportNumber,
      "BuyTime" => BookingSort.BuyTime,
      "FulfilTime" => BookingSort.FulfilTime,
      _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, null),
    };

  // Priority queue (target shapes reuse the Discounts API mapper)
  public static PrioritySettingsRes ToRes(this PrioritySettingsRecord r) =>
    new(r.Policies.Select(p => p.ToRes()).ToList());

  public static PriorityPolicyRes ToRes(this PriorityPolicyRecord p) =>
    new(
      p.Name,
      p.Allow,
      p.Target?.ToRes(),
      p.WindowStartSgt?.ToStandardTimeFormat(),
      p.WindowEndSgt?.ToStandardTimeFormat(),
      p.MinHoursToDeparture,
      p.MaxHoursToDeparture,
      p.FeeKind == PriorityFeeKind.Percent ? "Percent" : "Flat",
      p.FeeValue,
      p.SlotCap
    );

  public static PriorityAccessRes ToRes(this PriorityAccess a) => new(a.UserId, a.CreatedAt);

  public static PriorityEligibilityRes ToRes(this PriorityEligibility e) =>
    new(e.Eligible, e.Fee, e.Free, e.SlotCap, e.SlotsLeft, e.PolicyName);

  // null unless the full slot context was sent (the validator rejects a
  // partial one before this runs)
  public static (TrainDirection Direction, DateOnly Date, TimeOnly Time)? ToSlot(
    this PriorityEligibilityQuery q
  ) =>
    q.Direction == null || q.Date == null || q.Time == null
      ? null
      : (q.Direction.DirectionToDomain(), q.Date.ToDate(), q.Time.ToTime());

  public static PrioritySettingsRecord ToDomain(this SetPrioritySettingsReq req) =>
    new() { Policies = req.Policies.Select(p => p.ToDomain()).ToList() };

  public static PriorityPolicyRecord ToDomain(this PriorityPolicyReq req) =>
    new()
    {
      Name = req.Name,
      Allow = req.Allow,
      Target = req.Target?.ToDomain(),
      WindowStartSgt = req.WindowStartSgt?.ToTime(),
      WindowEndSgt = req.WindowEndSgt?.ToTime(),
      MinHoursToDeparture = req.MinHoursToDeparture,
      MaxHoursToDeparture = req.MaxHoursToDeparture,
      FeeKind = req.FeeKind == "Percent" ? PriorityFeeKind.Percent : PriorityFeeKind.Flat,
      FeeValue = req.FeeValue,
      SlotCap = req.SlotCap,
    };
}

public static class BookingKtmbCheckApiMapper
{
  public static BookingKtmbCheckRes ToRes(this BookingKtmbCheck c) =>
    new(
      c.Id,
      c.BookingId,
      c.Status.ToString(),
      c.RequestedAt,
      c.RequestedBy,
      c.CheckedAt,
      c.KtmbBookingNo,
      c.KtmbTicketNo,
      c.ClaimedByBookingId,
      c.ClaimedByBookingId != null && c.ClaimedByBookingId == c.BookingId,
      c.Error
    );

  public static BookingTicketAfterRefundRes ToRes(this BookingTicketAfterRefund t) =>
    new(
      t.BookingId,
      t.Date.ToStandardDateFormat(),
      t.Time.ToStandardTimeFormat(),
      t.Direction.ToRes(),
      t.Status.ToRes(),
      t.KtmbBookingNo,
      t.KtmbTicketNo,
      t.CheckedAt
    );

  public static BookingKtmbCheckResult ToDomain(this BookingKtmbCheckResultReq r) =>
    new()
    {
      Status = Enum.Parse<KtmbCheckStatus>(r.Status),
      KtmbBookingNo = r.KtmbBookingNo,
      KtmbTicketNo = r.KtmbTicketNo,
      ClaimedByBookingId = r.ClaimedByBookingId,
      Error = r.Error,
    };
}
