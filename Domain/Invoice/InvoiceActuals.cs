using Domain.Booking;

namespace Domain.Invoice;

// The rules for terminated tickets from December 2026 on.
//
// Until November 2026 the invoice ASSUMED three things about a terminated ticket: we keep half of what the
// rider paid, KTMB gives half the fare back, and the ticket was in no earlier invoice. None of them holds.
// The termination fee has a maximum (a row in the Fees table), KTMB's real refund is recorded per ticket,
// and a ticket completed in one month and terminated after that month was invoiced earned its full profit
// once and its "kept" half again the month after.
//
// From December 2026 zinc states these figures from its own records, ticket by ticket. They travel as one
// block, InvoiceActuals, attached to the month's input on the SERVER. Its presence is what turns the new
// rules on, for the calculator, the document and a stored invoice alike, so an invoice frozen before
// December can never be re-read under them.
//
// Settled months are left alone (owner's decision, 23 Dec 2026).
public static class InvoiceCutOver
{
  // the first SGT month under the new rules
  public static readonly DateOnly FirstMonth = new(2026, 12, 1);

  // When November 2026's figures were taken: 4 Dec 2026, 08:00 SGT. November was sent and paid without a
  // stored document, so this instant is the only record of which November tickets had already been
  // terminated (and so were never in it). Rebuilding the month as of any moment from 00:19 to 13:59 SGT
  // that day reproduces what was paid, to the cent.
  public static readonly DateTime NovemberTakenAtUtc = new(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);

  public static bool UsesActuals(DateOnly month) => First(month) >= FirstMonth;

  // The instant after which a termination can no longer be missing from `month`'s own invoice: a ticket
  // completed in `month` and terminated at or after it WAS counted there at full profit.
  //
  //   December 2026 on  the end of the month. The month counts a ticket by how it stood when the month
  //                     ended, so its figures are the same whenever the invoice is made, and no stored
  //                     document is needed to know what it contained.
  //   November 2026     the moment its figures were taken (above).
  //   earlier           all invoiced before December began, so every December termination is after them.
  public static DateTime CountedUntilUtc(DateOnly month)
  {
    var m = First(month);
    if (m >= FirstMonth)
      return EndUtc(m);
    return m == FirstMonth.AddMonths(-1) ? NovemberTakenAtUtc : StartUtc(FirstMonth);
  }

  private static readonly TimeSpan Sgt = TimeSpan.FromHours(8);

  public static DateOnly First(DateOnly d) => new(d.Year, d.Month, 1);

  public static DateOnly DateOf(DateTime utc) => DateOnly.FromDateTime(utc + Sgt);

  // the SGT month an instant falls in
  public static DateOnly MonthOf(DateTime utc) => First(DateOf(utc));

  public static DateTime StartUtc(DateOnly month) =>
    DateTime.SpecifyKind(First(month).ToDateTime(TimeOnly.MinValue) - Sgt, DateTimeKind.Utc);

  // exclusive: the first instant of the next month
  public static DateTime EndUtc(DateOnly month) => StartUtc(First(month).AddMonths(1));
}

// One terminated ticket as the records hold it. Null means "not recorded", never zero.
public record InvoiceTerminatedTicket
{
  public required InvoiceDirection Direction { get; init; }

  public required DateTime TerminatedAt { get; init; }

  // when the ticket was completed (its BookingComplete ledger row). Null when no such row can be found (a
  // ticket an admin completed without collecting never wrote one) or it cannot be told which one it is.
  public DateTime? CompletedAt { get; init; }

  // the booking's request amount
  public required decimal Paid { get; init; }

  // the sum of its BookingTerminated ledger rows
  public decimal? Refunded { get; init; }

  public bool Boosted { get; init; }

  // 0 on a boost given free
  public decimal BoostFee { get; init; }

  public decimal? Fare { get; init; }

  public string? FareCurrency { get; init; }

  public decimal? KtmbRefund { get; init; }

  public string? KtmbRefundCurrency { get; init; }
}

// The records do not hold what an invoice needs, so there is no right figure to give. The message says what
// is missing, for the owner to read.
public sealed class InvoiceRecordsException(string message) : Exception(message);

// What KTMB charged for one direction's delivered tickets, as recorded per ticket.
public record InvoiceRecordedFares
{
  public required int RmTickets { get; init; }

  public required decimal Rm { get; init; }

  public required int SgdTickets { get; init; }

  public required decimal Sgd { get; init; }
}

// One direction's delivered tickets.
public record InvoiceActualCompleted
{
  public required int Tickets { get; init; }

  public required decimal Revenue { get; init; }

  public required int BoostPaid { get; init; }

  public required decimal BoostFees { get; init; }

  public required int BoostFree { get; init; }

  // the fares of all of them, added up ticket by ticket; the P&L page adds up the same ones
  public required decimal FareRm { get; init; }

  public required decimal FareSgd { get; init; }

  // tickets with no recorded fare, priced at MonthFareRm; already inside FareRm
  public required int AssumedFares { get; init; }

  // the month's own RM fare: the owner's override, else the average recorded one. Null when there is neither.
  public decimal? MonthFareRm { get; init; }
}

// One direction's terminated tickets, added up.
public record InvoiceActualRoute
{
  public required string Key { get; init; }

  public required InvoiceActualCompleted Completed { get; init; }

  public required int Count { get; init; }

  // what the riders had paid, and what went back to their wallets
  public required decimal Paid { get; init; }

  public required decimal Refunded { get; init; }

  // Paid - Refunded
  public required decimal Kept { get; init; }

  // tickets with no refund row, whose refund is ESTIMATED at the old half
  public required int EstimatedRefunds { get; init; }

  // KTMB: fares paid, and what KTMB gave back. The two currencies are never added together.
  public required decimal FareRm { get; init; }

  public required decimal FareSgd { get; init; }

  public required decimal KtmbRefundRm { get; init; }

  public required decimal KtmbRefundSgd { get; init; }

  // tickets with no recorded KTMB refund, ESTIMATED at half the fare; already inside KtmbRefundRm/Sgd
  public required int EstimatedKtmbRefunds { get; init; }

  // tickets with no recorded fare, priced at the month's own fare; already inside FareRm
  public required int AssumedFares { get; init; }

  // boost fees on these tickets. The boost was used, so it is not refunded.
  public required int BoostCount { get; init; }

  public required decimal BoostFees { get; init; }
}

// Tickets that were in an earlier month's invoice at full profit and terminated in this one, with that
// month's own rates: what was booked there is what comes back out here.
public record InvoiceTakeBack
{
  // the month they were counted in
  public required DateOnly Month { get; init; }

  public required string Key { get; init; }

  public required int Tickets { get; init; }

  public required decimal Revenue { get; init; }

  public required int BoostCount { get; init; }

  public required decimal BoostFees { get; init; }

  public required decimal FareRm { get; init; }

  // What these tickets' own fares came to, for a month that was invoiced ticket by ticket (December 2026
  // on). Null for an earlier one: it was invoiced at Tickets x FareRm.
  public decimal? RecordedFaresRm { get; init; }

  public decimal? RecordedFaresSgd { get; init; }

  public required decimal FxRate { get; init; }

  public required decimal FeeRatePct { get; init; }
}

public record InvoiceActuals
{
  public required DateOnly Month { get; init; }

  // the month's KTMB card top-ups; their ratio is its exchange rate
  public required InvoiceInputTopups Topups { get; init; }

  public required InvoiceActualRoute[] Routes { get; init; }

  public required InvoiceTakeBack[] TakeBacks { get; init; }

  // terminated tickets whose completion month is unknown; none of them is taken back
  public required int UnknownCompletions { get; init; }
}

// what one month priced a ticket at
public record InvoiceMonthRates
{
  public required decimal FxRate { get; init; }

  public required decimal FeeRatePct { get; init; }

  // RM per ticket, by route key; a route is left out when the month had none
  public required IReadOnlyDictionary<string, decimal> FareRm { get; init; }
}

// ---- computed ----

// The card fee on what terminated tickets left us, boost fees included.
public record InvoiceKeptFee
{
  public required decimal Kept { get; init; }

  public required decimal Fee { get; init; }
}

public record InvoiceTakenBackLine
{
  public required DateOnly Month { get; init; }

  public required string Key { get; init; }

  public required int Tickets { get; init; }

  // price + boost fees that month booked
  public required decimal Income { get; init; }

  public required decimal TicketFaresSgd { get; init; }

  public required decimal ProcessingFee { get; init; }

  // Income - fares - fee: the profit that month booked, taken back now
  public required decimal Profit { get; init; }
}

public record InvoiceTakenBack
{
  public required int Tickets { get; init; }

  public required decimal Total { get; init; }

  public required InvoiceTakenBackLine[] Lines { get; init; }
}

public static class InvoiceActualsCalculator
{
  // the old assumption, now only a fallback for a ticket whose figure was never recorded
  public const decimal EstimatedRefundRate = 0.50m;

  private const string Rm = "MYR";
  private const string Sgd = "SGD";

  // The tickets `month` still counts as completed although they are Terminated today: completed in the
  // month and terminated once it no longer mattered to its invoice.
  public static IEnumerable<InvoiceTerminatedTicket> StillCounted(
    IEnumerable<InvoiceTerminatedTicket> tickets,
    DateOnly month
  ) =>
    tickets.Where(t =>
      t.CompletedAt is { } at
      && InvoiceCutOver.MonthOf(at) == InvoiceCutOver.First(month)
      && t.TerminatedAt >= InvoiceCutOver.CountedUntilUtc(month)
    );

  // The tickets terminated in `month` that an earlier invoice already counted.
  public static IEnumerable<InvoiceTerminatedTicket> CountedBefore(
    IEnumerable<InvoiceTerminatedTicket> tickets,
    DateOnly month
  ) =>
    TerminatedIn(tickets, month)
      .Where(t =>
        t.CompletedAt is { } at
        && InvoiceCutOver.MonthOf(at) < InvoiceCutOver.First(month)
        && t.TerminatedAt >= InvoiceCutOver.CountedUntilUtc(InvoiceCutOver.MonthOf(at))
      );

  public static IEnumerable<InvoiceTerminatedTicket> TerminatedIn(
    IEnumerable<InvoiceTerminatedTicket> tickets,
    DateOnly month
  ) => tickets.Where(t => InvoiceCutOver.MonthOf(t.TerminatedAt) == InvoiceCutOver.First(month));

  // One such ticket as the completed ticket its month counts it as.
  public static InvoiceInputDailySum AsCompleted(InvoiceTerminatedTicket t)
  {
    var priced = t.Fare is not null && string.Equals(t.FareCurrency, Rm, StringComparison.Ordinal);
    return new InvoiceInputDailySum
    {
      Date = InvoiceCutOver.DateOf(t.CompletedAt!.Value),
      Direction = (int)t.Direction,
      Deposits = 0,
      PaymentMethodFees = 0,
      GatewayFees = 0,
      RefundFees = 0,
      CompletedCount = 1,
      CompletedRevenue = t.Paid,
      PriorityPaidCount = PaidBoost(t) ? 1 : 0,
      PriorityFee = t.Boosted ? t.BoostFee : 0,
      PriorityFreeCount = t.Boosted && t.BoostFee == 0 ? 1 : 0,
      TerminatedCount = 0,
      TerminatedCollected = 0,
      WithdrawalCount = 0,
      WithdrawalTotal = 0,
      WithdrawalFeeIncome = 0,
      WithdrawalWithFeeCount = 0,
      TopupMyr = 0,
      TopupSgd = 0,
      PricedCount = priced ? 1 : 0,
      PricedMyr = priced ? t.Fare!.Value : 0,
    };
  }

  // One direction's delivered tickets: `route` as the month gathered it, `recorded` the fares of those still
  // Completed today, `stillCounted` the ones the month counts although they ended since.
  public static InvoiceActualCompleted Completed(
    InvoiceInputRoute route,
    InvoiceRecordedFares recorded,
    IEnumerable<InvoiceTerminatedTicket> stillCounted
  )
  {
    var fares = stillCounted
      .Where(t => t.Direction == route.Direction)
      .Select(t => Known(t.Fare, t.FareCurrency))
      .ToArray();
    var rm = fares.Where(f => f?.Currency == Rm).ToArray();
    var sgd = fares.Where(f => f?.Currency == Sgd).ToArray();
    var assumed = route.Tickets - recorded.RmTickets - recorded.SgdTickets - rm.Length - sgd.Length;
    var monthFare = route.KtmbFare ?? route.MeasuredFare;
    return new InvoiceActualCompleted
    {
      Tickets = route.Tickets,
      Revenue = route.Revenue,
      BoostPaid = route.Priority.Paid,
      BoostFees = route.Priority.Fee,
      BoostFree = route.Priority.Free,
      FareRm =
        recorded.Rm
        + rm.Sum(f => f!.Value.Amount)
        + (assumed == 0 ? 0m : assumed * (monthFare ?? throw NoFare(route.Key))),
      FareSgd = recorded.Sgd + sgd.Sum(f => f!.Value.Amount),
      AssumedFares = assumed,
      MonthFareRm = monthFare,
    };
  }

  // A fare of zero would book the whole ticket price as profit, so there is no default.
  private static InvoiceRecordsException NoFare(string key) =>
    new($"A ticket on route '{key}' has no recorded KTMB fare and the month has none to use instead");

  // `completed`: each route's delivered tickets, whose MonthFareRm also prices a terminated ticket with no
  // recorded fare.
  // `rates`: what each earlier month named by a take-back priced its tickets at.
  public static InvoiceActuals Build(
    DateOnly month,
    IReadOnlyCollection<InvoiceTerminatedTicket> tickets,
    IReadOnlyDictionary<string, InvoiceActualCompleted> completed,
    IReadOnlyDictionary<DateOnly, InvoiceMonthRates> rates,
    InvoiceInputTopups topups
  )
  {
    var terminated = TerminatedIn(tickets, month).ToArray();
    return new InvoiceActuals
    {
      Month = InvoiceCutOver.First(month),
      Topups = topups,
      Routes = new[] { InvoiceDirection.JbToWoodlands, InvoiceDirection.WoodlandsToJb }
        .Select(d => Route(d, terminated.Where(t => t.Direction == d).ToArray(), completed))
        .ToArray(),
      TakeBacks = CountedBefore(tickets, month)
        .GroupBy(t => (Month: InvoiceCutOver.MonthOf(t.CompletedAt!.Value), t.Direction))
        .OrderBy(g => g.Key.Month)
        .ThenBy(g => g.Key.Direction)
        .Select(g =>
        {
          var key = InvoiceInputCalculator.RouteKey(g.Key.Direction);
          var r = rates[g.Key.Month];
          var byTicket = InvoiceCutOver.UsesActuals(g.Key.Month);
          decimal MonthFare() => r.FareRm.TryGetValue(key, out var fare) ? fare : throw NoFare(key);
          // ticket by ticket, the month's own fare matters only to a ticket with none recorded
          var fares = byTicket
            ? g.Select(t => Known(t.Fare, t.FareCurrency) ?? (MonthFare(), Rm)).ToArray()
            : [];
          return new InvoiceTakeBack
          {
            RecordedFaresRm = byTicket ? fares.Where(f => f.Item2 == Rm).Sum(f => f.Item1) : null,
            RecordedFaresSgd = byTicket ? fares.Where(f => f.Item2 == Sgd).Sum(f => f.Item1) : null,
            Month = g.Key.Month,
            Key = key,
            Tickets = g.Count(),
            Revenue = g.Sum(t => t.Paid),
            BoostCount = g.Count(PaidBoost),
            BoostFees = g.Where(PaidBoost).Sum(t => t.BoostFee),
            FareRm = byTicket ? r.FareRm.GetValueOrDefault(key) : MonthFare(),
            FxRate = r.FxRate,
            FeeRatePct = r.FeeRatePct,
          };
        })
        .ToArray(),
      UnknownCompletions = terminated.Count(t => t.CompletedAt is null),
    };
  }

  private static bool PaidBoost(InvoiceTerminatedTicket t) => t.Boosted && t.BoostFee > 0;

  private static InvoiceActualRoute Route(
    InvoiceDirection direction,
    InvoiceTerminatedTicket[] tickets,
    IReadOnlyDictionary<string, InvoiceActualCompleted> completed
  )
  {
    var key = InvoiceInputCalculator.RouteKey(direction);
    decimal refunded = 0, fareRm = 0, fareSgd = 0, backRm = 0, backSgd = 0;
    int estRefunds = 0, estKtmb = 0, assumedFares = 0;

    foreach (var t in tickets)
    {
      if (t.Refunded is { } r)
        refunded += r;
      else
      {
        refunded += t.Paid * EstimatedRefundRate;
        estRefunds++;
      }

      var fare = Known(t.Fare, t.FareCurrency);
      if (fare is null)
        assumedFares++;
      var (amount, currency) = fare ?? (completed[key].MonthFareRm ?? throw NoFare(key), Rm);
      if (currency == Sgd)
        fareSgd += amount;
      else
        fareRm += amount;

      var back = Known(t.KtmbRefund, t.KtmbRefundCurrency);
      if (back is null)
        estKtmb++;
      var (returned, backCurrency) = back ?? (amount * EstimatedRefundRate, currency);
      if (backCurrency == Sgd)
        backSgd += returned;
      else
        backRm += returned;
    }

    var paid = tickets.Sum(t => t.Paid);
    return new InvoiceActualRoute
    {
      Key = key,
      Completed = completed[key],
      Count = tickets.Length,
      Paid = paid,
      Refunded = refunded,
      Kept = paid - refunded,
      EstimatedRefunds = estRefunds,
      FareRm = fareRm,
      FareSgd = fareSgd,
      KtmbRefundRm = backRm,
      KtmbRefundSgd = backSgd,
      EstimatedKtmbRefunds = estKtmb,
      AssumedFares = assumedFares,
      BoostCount = tickets.Count(PaidBoost),
      BoostFees = tickets.Where(PaidBoost).Sum(t => t.BoostFee),
    };
  }

  // an amount in a currency the invoice cannot convert is as good as not recorded
  private static (decimal Amount, string Currency)? Known(decimal? amount, string? currency) =>
    amount is not { } a ? null
    : string.Equals(currency, Rm, StringComparison.OrdinalIgnoreCase) ? (a, Rm)
    : string.Equals(currency, Sgd, StringComparison.OrdinalIgnoreCase) ? (a, Sgd)
    : null;

  // Why the recorded figures cannot be placed on this input, or null. A route the caller left out (or
  // sent twice) would drop (or double) real money without a trace, and one zinc has no records for would
  // carry the caller's own terminated figures into the profit.
  public static string? Mismatch(InvoiceMonthInput input, InvoiceActuals actuals)
  {
    var keys = input.Routes.Select(r => r.Key).ToArray();
    if (keys.Distinct().Count() != keys.Length)
      return "Each route may be sent only once";
    var known = actuals.Routes.Select(r => r.Key).ToArray();
    var missing = known.Except(keys).ToArray();
    if (missing.Length > 0)
      return $"The month needs every route; missing: {string.Join(", ", missing)}";
    var unknown = keys.Except(known).ToArray();
    return unknown.Length == 0 ? null : $"Unknown route: {string.Join(", ", unknown)}";
  }

  // Put the recorded figures in place of whatever the caller sent for the lines they own. The caller's
  // half, half-fare and hand-typed boost figures are DISCARDED, not merged: from December on these lines
  // cannot be typed. The delivered tickets come from the records too, because their fares do: tickets
  // counted a minute apart would not belong together.
  public static InvoiceMonthInput Apply(InvoiceMonthInput input, InvoiceActuals actuals)
  {
    InvoiceTopup[] topups = [new InvoiceTopup { Date = "", Rm = actuals.Topups.Myr, Sgd = actuals.Topups.Sgd }];
    var fx = InvoiceCalculator.FxRate(topups);
    var byKey = actuals.Routes.ToDictionary(r => r.Key);
    // every route is there, once: see Mismatch
    var records = input.Routes.Select(rt => byKey[rt.Key]).ToArray();
    var lost = InvoiceRounding.Split(
      records.Select(a => (a.FareRm - a.KtmbRefundRm) * fx + a.FareSgd - a.KtmbRefundSgd)
    );
    return input with
    {
      Topups = topups,
      Routes = input.Routes.Select((rt, i) => rt with
        {
          Tickets = records[i].Completed.Tickets,
          Revenue = records[i].Completed.Revenue,
          FareRm = records[i].Completed.MonthFareRm ?? 0m,
          Terminated = new InvoiceTerminatedInput
          {
            Count = records[i].Count,
            KeptRevenue = records[i].Kept,
            HalfFareSgd = lost[i],
          },
        })
        .ToArray(),
      Priority = input.Priority with
      {
        PerRoute = records.ToDictionary(
          a => a.Key,
          a => new InvoicePriorityRouteInput
          {
            Paid = a.Completed.BoostPaid,
            Fee = a.Completed.BoostFees,
            Free = a.Completed.BoostFree,
          }
        ),
        KeptOnCancelled = actuals.Routes.Sum(r => r.BoostFees),
        KeptOnCancelledCount = actuals.Routes.Sum(r => r.BoostCount),
      },
      Actuals = actuals,
    };
  }
}
