using System.Security.Claims;
using System.Text.Json;
using App.Error;
using App.Modules.Bookings.Data;
using App.Modules.Invoices.API.V1;
using App.Modules.Invoices.Data;
using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Booking;
using Domain.Invoice;
using Domain.Payment;
using Domain.Transaction;
using Domain.User;
using Domain.Withdrawal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Invoices;

// The invoice and the P&L page built from the SAME rows on a real Postgres (opt-in:
// ZINC_TEST_POSTGRES_BIN). Everything here is made up: fares of RM 5 and RM 16, a November at 0.32 and
// 4%, a December at 0.31 and 3%, so every expected figure can be checked by hand.
public class InvoiceFromRecordsLiveTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private static readonly DateOnly Nov = new(2026, 11, 1);
  private static readonly DateOnly Dec = new(2026, 12, 1);
  private static readonly DateOnly Jan = new(2027, 1, 1);

  private const int Jbw = 1;
  private const int Wjb = 2;

  private static DateTime Sgt(int y, int mo, int d, int h = 12) =>
    new DateTimeOffset(y, mo, d, h, 0, 0, TimeSpan.FromHours(8)).UtcDateTime;

  // ---- rows ----

  private Guid wallet;
  private string user = string.Empty;

  private sealed record T(int Direction, decimal Paid, DateTime Completed)
  {
    public DateTime? Terminated { get; init; }
    public decimal[] Refunds { get; init; } = [];
    public bool RefundLinked { get; init; } = true;
    public bool CompletionRow { get; init; } = true;
    public bool CompletionLinked { get; init; } = true;
    public DateTime? Bought { get; init; }
    public bool Boosted { get; init; }
    public decimal BoostFee { get; init; }
    public decimal? Fare { get; init; } = Direction == Jbw ? 5m : 16m;
    public string? FareCurrency { get; init; } = "MYR";
    public decimal? KtmbRefund { get; init; }
    public string? KtmbRefundCurrency { get; init; } = "MYR";
  }

  private static TransactionData Ledger(Guid wallet, TransactionType type, decimal amount, DateTime at, Guid? booking) => new()
  {
    Id = Guid.NewGuid(), WalletId = wallet, TransactionType = (short)type, Amount = amount, CreatedAt = at,
    BookingId = booking, Name = type.ToString(), Description = "made up", From = "a", To = "b",
  };

  private async Task Add(params T[] tickets)
  {
    await using var db = pg.Context();
    foreach (var t in tickets)
    {
      var request = Ledger(this.wallet, TransactionType.BookingRequest, t.Paid, t.Completed.AddHours(-2), null);
      var id = Guid.NewGuid();
      db.Transactions.Add(request);
      db.Bookings.Add(new BookingData
      {
        Id = id, UserId = this.user, CreatedAt = t.Completed.AddHours(-2), TransactionId = request.Id,
        Status = (byte)(t.Terminated is null ? BookStatus.Completed : BookStatus.Terminated),
        CompletedAt = t.Terminated ?? t.Completed, LastBuyingAt = t.Bought ?? t.Completed.AddMinutes(-1), Direction = t.Direction, Date = new DateOnly(2027, 2, 1), Time = new TimeOnly(9, 0),
        Priority = t.Boosted, PriorityFee = t.Boosted ? t.BoostFee : null,
        KtmbAmount = t.Fare, KtmbCurrency = t.Fare is null ? null : t.FareCurrency,
        KtmbRefundAmount = t.KtmbRefund, KtmbRefundCurrency = t.KtmbRefund is null ? null : t.KtmbRefundCurrency,
        Passenger = new BookingPassengerData { FullName = "Made Up", Gender = 0, PassportExpiry = new DateOnly(2030, 1, 1), PassportNumber = "X0" },
      });
      if (t.CompletionRow)
        db.Transactions.Add(Ledger(this.wallet, TransactionType.BookingComplete, t.Paid, t.Completed, t.CompletionLinked ? id : null));
      foreach (var r in t.Refunds)
        db.Transactions.Add(Ledger(this.wallet, TransactionType.BookingTerminated, r, t.Terminated!.Value.AddMilliseconds(-4),
          t.RefundLinked ? id : null));
    }
    await db.SaveChangesAsync();
  }

  private async Task Money(DateOnly month, decimal deposits, decimal methodFees, decimal accountFees, decimal rm, decimal sgd,
    decimal withdrawn, decimal withdrawFee)
  {
    var at = Sgt(month.Year, month.Month, 5);
    await using var db = pg.Context();
    db.Payments.Add(new PaymentData
    {
      Id = Guid.NewGuid(), WalletId = this.wallet, CreatedAt = at, LastUpdated = at, ExternalReference = Guid.NewGuid().ToString(),
      Gateway = "Airwallex", Currency = "SGD", Status = "SUCCEEDED", Amount = deposits, CapturedAmount = deposits,
      AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
    });
    foreach (var (type, fee) in new[] { (GatewayFeeSourceType.Payment, methodFees), (GatewayFeeSourceType.AccountFee, accountFees) })
      db.GatewayFees.Add(new GatewayFeeData
      {
        Id = Guid.NewGuid(), CreatedAt = at, TransactedAt = at, SourceId = Guid.NewGuid().ToString(), SourceType = (byte)type,
        FinancialTransactionId = Guid.NewGuid().ToString(), Amount = 0, Fee = fee, Net = 0, Currency = "SGD",
      });
    db.KtmbTopups.Add(new KtmbTopupData
    {
      Id = Guid.NewGuid(), CreatedAt = at, PostedAt = at, IssuingTransactionId = Guid.NewGuid().ToString(), AmountMyr = rm,
      AmountSgd = sgd, MerchantName = "made up", Source = 0,
    });
    db.Set<WithdrawalData>().Add(new WithdrawalData
    {
      Id = Guid.NewGuid(), WalletId = this.wallet, CreatedAt = at, CompletedAt = at, Amount = withdrawn, Fee = withdrawFee,
      Status = (byte)WithdrawStatus.Completed,
    });
    await db.SaveChangesAsync();
  }

  // One wallet; November and December money; the tickets still held; and four terminated in December.
  private async Task Seed(bool withTerminations = true)
  {
    this.wallet = Guid.NewGuid();
    this.user = $"invoice-{this.wallet:N}";
    await using (var db = pg.Context())
    {
      await db.Database.ExecuteSqlRawAsync(
        """
        TRUNCATE "Bookings", "Transactions", "Payments", "GatewayFees", "KtmbTopups", "Withdrawals", "KtmbFxRates",
          "InvoiceDocuments", "InvoiceSettings", "KtmbCosts" CASCADE
        """);
      db.Users.Add(new UserData { Id = this.user, Username = this.user });
      db.Wallets.Add(new WalletData { Id = this.wallet, UserId = this.user });
      // the typed exchange rate, far from what any month's top-ups cost: right until November, unused after
      db.KtmbFxRates.Add(new KtmbFxRateData { Id = Guid.NewGuid(), CreatedAt = Sgt(2026, 1, 1), EffectiveAt = Sgt(2026, 1, 1), Rate = 0.40m });
      db.InvoiceSettings.Add(new InvoiceSettingsData
      {
        Id = Guid.NewGuid(), CreatedAt = Sgt(2026, 1, 1), EffectiveAt = Sgt(2026, 1, 1), MarketingSharePct = 50m, Infrastructure = 50m,
      });
      await db.SaveChangesAsync();
    }

    await this.Money(Nov, 1000m, 30m, 10m, 1000m, 320m, 50m, 2m);
    await this.Money(Dec, 2000m, 50m, 10m, 2000m, 620m, 100m, 4m);

    await this.Add(Enumerable.Range(0, 4).SelectMany(_ => new[]
    {
      new T(Jbw, 10m, Sgt(2026, 11, 10)), new T(Wjb, 10m, Sgt(2026, 11, 10)),
    }).ToArray());
    // terminated inside November, over the S$5.00 maximum: kept 5, the old invoice says 7
    await this.Add(new T(Wjb, 14m, Sgt(2026, 11, 12)) { Terminated = Sgt(2026, 11, 20), Refunds = [9m], KtmbRefund = 10m });

    await this.Add(Enumerable.Range(0, 10).SelectMany(i => new[]
    {
      new T(Jbw, 10m, Sgt(2026, 12, 10)) { Boosted = i == 0, BoostFee = 10m },
      new T(Wjb, 12m, Sgt(2026, 12, 10)) { Boosted = i == 0, BoostFee = 0m },
    }).ToArray());

    if (!withTerminations)
      return;
    await this.Add(
      new T(Jbw, 10m, Sgt(2026, 12, 3)) { Terminated = Sgt(2026, 12, 8), Refunds = [5m], KtmbRefund = 3m },
      new T(Wjb, 14m, Sgt(2026, 12, 3)) { Terminated = Sgt(2026, 12, 8), Refunds = [9m], KtmbRefund = 10m, Boosted = true, BoostFee = 10m },
      // paid for in November's invoice, ended after it
      new T(Wjb, 12m, Sgt(2026, 11, 25)) { Terminated = Sgt(2026, 12, 10), Refunds = [7m], KtmbRefund = 11m, Boosted = true, BoostFee = 10m },
      // ended before November's figures were taken, so never in November's invoice
      new T(Jbw, 10m, Sgt(2026, 11, 26)) { Terminated = Sgt(2026, 12, 2), Refunds = [5m], KtmbRefund = 2m });
  }

  // ---- reading ----

  private static InvoiceInputRepository Inputs(MainDbContext db) => new(db, NullLogger<InvoiceInputRepository>.Instance);

  private async Task<InvoiceInputRow> Gather(DateOnly month)
  {
    await using var db = pg.Context();
    return (await Inputs(db).Gather(new InvoiceInputQuery { Month = month })).Get();
  }

  private async Task<InvoiceActuals?> Actuals(DateOnly month)
  {
    await using var db = pg.Context();
    return (await Inputs(db).Actuals(month)).Get();
  }

  private sealed class Owner : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => true;
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => true;
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => [AuthRoles.Owner];
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private static InvoiceController Controller(MainDbContext db) =>
    new(
      Inputs(db), new InvoiceSettingsRepository(db, NullLogger<InvoiceSettingsRepository>.Instance),
      new InvoiceInputQueryReqValidator(), new SetInvoiceSettingsReqValidator(), new SetInvoicePartnerReqValidator(),
      new PreviewInvoiceReqValidator(), new SaveInvoiceDraftReqValidator(), new VoidInvoiceReqValidator(),
      new TranscribeInvoiceReqValidator(), new InvoiceDocumentRepository(db, NullLogger<InvoiceDocumentRepository>.Instance),
      new Owner()
    )
    {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

  // What argon sends: the gathered month, plus its own idea of the terminated lines (half of what was
  // paid, half a fare) and a boost figure somebody typed.
  private static PreviewInvoiceReq Request(InvoiceInputRow row, string monthName, string? typedKept = null)
  {
    var fares = new Dictionary<string, decimal> { ["jbw"] = 5m, ["wjb"] = 16m };
    return new PreviewInvoiceReq(
      new PreviewPeriodReq("the month", monthName, "0101"), "02-01-2027", "16-01-2027",
      [new PreviewTopupReq("", row.Topups.Myr, row.Topups.Sgd)], null,
      new PreviewFeesReq(row.Fees.Gateway, row.Fees.PaymentMethod), row.GrossDeposits, row.RefundFeesExcluded,
      row.Routes.Select(r => new PreviewRouteReq(r.Key, r.Key, r.Key, r.Tickets, r.Revenue, fares[r.Key],
        new PreviewTerminatedReq(99, 999m, 9m))).ToArray(),
      new PreviewWithdrawalsReq(row.Withdrawals.Count, row.Withdrawals.Total), 50m, 50m,
      [new PreviewPartnerReq("A", "ALPHA", "down"), new PreviewPartnerReq("B", "BRAVO", "up")],
      new PreviewPriorityReq(
        row.Routes.ToDictionary(r => r.Key, r => new PreviewPriorityRouteReq(r.Priority.Paid, r.Priority.Fee, r.Priority.Free)),
        typedKept is null ? 777m : decimal.Parse(typedKept), 7),
      new PreviewSurchargeReq(new PreviewCoverageReq(1, 1), []),
      new PreviewWithdrawalFeeReq(row.Withdrawals.Income, row.Withdrawals.WithFee, row.Withdrawals.Count),
      new PreviewPromotionalReq(0, 0m), 0m, new PreviewDuplicatesReq(0, 0m), null, null, null);
  }

  private async Task<ActionResult<InvoiceComputedRes>> Preview(PreviewInvoiceReq req)
  {
    await using var db = pg.Context();
    return await Controller(db).Preview(req);
  }

  private static TRes Ok<TRes>(ActionResult<TRes> r) =>
    r.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<TRes>().Subject;

  private async Task<InvoiceComputedRes> December() => Ok(await this.Preview(Request(await this.Gather(Dec), "December 2026")));

  // ---- a settled month ----

  [LocalPostgresFact]
  public async Task November_still_gathers_todays_statuses_and_the_flat_half()
  {
    await this.Seed();
    var row = await this.Gather(Nov);
    row.Actuals.Should().BeNull();
    (await this.Actuals(Nov)).Should().BeNull();
    row.Routes.Select(r => (r.Key, r.Tickets, r.Revenue, r.Terminated.Count, r.Terminated.KeptRevenue)).Should().Equal(
      ("jbw", 4, 40m, 0, 0m),
      ("wjb", 4, 40m, 1, 7m));
    JsonSerializer.Serialize(row.ToRes(), new JsonSerializerOptions(JsonSerializerDefaults.Web)).Should().NotContain("actuals");
  }

  [LocalPostgresFact]
  public async Task A_november_preview_uses_the_callers_figures_as_it_always_has()
  {
    await this.Seed();
    var c = Ok(await this.Preview(Request(await this.Gather(Nov), "November 2026")));
    c.Routes.Should().OnlyContain(r => r.Terminated.KeptRevenue == 999m && r.Terminated.HalfFareSgd == 9m);
    c.Ancillary.Priority.Kept.Should().Be(777m);
    c.TakenBack.Should().BeNull();
  }

  // ---- December ----

  [LocalPostgresFact]
  public async Task December_reads_what_was_kept_what_ktmb_gave_back_and_the_boosts_from_the_records()
  {
    await this.Seed();
    var a = (await this.Actuals(Dec))!;
    a.Routes.Select(r => (r.Key, r.Count, r.Paid, r.Refunded, r.Kept, r.FareRm, r.KtmbRefundRm, r.BoostCount, r.BoostFees)).Should().Equal(
      ("jbw", 2, 20m, 10m, 10m, 10m, 5m, 0, 0m),
      ("wjb", 2, 26m, 16m, 10m, 32m, 21m, 2, 20m));
    a.Routes.Should().OnlyContain(r => r.EstimatedRefunds == 0 && r.EstimatedKtmbRefunds == 0 && r.AssumedFares == 0);
    a.UnknownCompletions.Should().Be(0);

    var gathered = await this.Gather(Dec);
    gathered.Routes.Select(r => (r.Tickets, r.Revenue, r.Terminated.Count, r.Terminated.KeptRevenue))
      .Should().Equal((10, 100m, 2, 10m), (10, 120m, 2, 10m));
    gathered.ToRes().Actuals!.TakeBacks.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task December_takes_back_only_the_ticket_novembers_invoice_paid_for_at_novembers_rates()
  {
    await this.Seed();
    var t = (await this.Actuals(Dec))!.TakeBacks.Should().ContainSingle().Subject;
    t.Should().Be(new InvoiceTakeBack
    {
      Month = Nov, Key = "wjb", Tickets = 1, Revenue = 12m, BoostCount = 1, BoostFees = 10m, FareRm = 16m, FxRate = 0.32m, FeeRatePct = 4m,
    });
  }

  [LocalPostgresFact]
  public async Task An_issued_invoice_says_what_rates_it_booked()
  {
    await this.Seed();
    await using (var db = pg.Context())
    {
      var repo = new InvoiceDocumentRepository(db, NullLogger<InvoiceDocumentRepository>.Instance);
      var inputs = InvoiceOldRulesFixture.Input("2026-11") with { FeeRateOverride = 5m };
      var draft = (await repo.SaveDraft(new InvoiceDocumentDraft
      {
        PeriodMonth = Nov, Seq = "1101", TicketBasis = InvoiceTicketBasis.StatusToday, IssueDate = Dec, DueDate = Dec, Inputs = inputs,
      }, "o")).Get();
      (await repo.Issue(draft.Id, "o")).IsSuccess().Should().BeTrue();
    }
    var t = (await this.Actuals(Dec))!.TakeBacks.Single();
    (t.FareRm, t.FxRate, t.FeeRatePct).Should().Be((16.13m, 0.31777m, 5m));
  }

  [LocalPostgresFact]
  public async Task A_december_preview_ignores_what_was_sent_for_the_recorded_lines()
  {
    await this.Seed();
    var c = await this.December();
    c.Routes.Select(r => (r.Terminated.Count, r.Terminated.KeptRevenue, r.Terminated.HalfFareSgd, r.TerminatedNet))
      .Should().Equal((2, 10m, 1.55m, 8.45m), (2, 10m, 3.41m, 6.59m));
    (c.Ancillary.Priority.Kept, c.Ancillary.Priority.KeptCount).Should().Be((20m, 2));
    (c.TakenBack!.Tickets, c.TakenBack.Total).Should().Be((1, 16m), "22.00 - 5.12 fare - 0.88 card fee");
    c.KeptFee.Should().Be(new InvoiceKeptFeeRes(40m, 1.20m), "3% of 20.00 kept and 20.00 of boosts");
    c.Result.NetProfit.Should().Be(126.84m);
    c.Result.Shares.Select(s => s.Amount).Should().Equal(31.71m, 31.71m);
  }

  [LocalPostgresFact]
  public async Task A_saved_december_draft_freezes_the_records_and_shows_no_drift()
  {
    await this.Seed();
    var req = Request(await this.Gather(Dec), "December 2026");
    await using var db = pg.Context();
    var saved = Ok(await Controller(db).SaveDraft(new SaveInvoiceDraftReq("01-12-2026", "1201", "status_today", "02-01-2027", "16-01-2027", req)));
    saved.Computed.Result.NetProfit.Should().Be(126.84m);

    await this.Add(new T(Wjb, 12m, Sgt(2026, 12, 20)) { Terminated = Sgt(2026, 12, 21), Refunds = [7m], KtmbRefund = 11m });

    await using var later = pg.Context();
    var again = Ok(await Controller(later).Get(saved.Id));
    again.Computed.Result.NetProfit.Should().Be(126.84m);
    again.Computed.TakenBack!.Total.Should().Be(16m);
    Ok(await Controller(later).Drift(saved.Id)).HasDrift.Should().BeFalse();
    var html = (await Controller(later).Document(saved.Id, "A")).Should().BeOfType<ContentResult>().Subject.Content;
    html.Should().Contain("Taken back").And.NotContain("Assumes 50%");
  }

  [LocalPostgresFact]
  public async Task A_december_request_that_cannot_be_placed_is_refused()
  {
    await this.Seed();
    var req = Request(await this.Gather(Dec), "December 2026");

    static void Refused(IActionResult? r) => r.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(400);
    var missing = (await this.Preview(req with { Routes = req.Routes[..1] })).Result;
    Refused(missing);
    var unreadable = (await this.Preview(req with { Period = req.Period with { MonthName = "Dec" } })).Result;
    Refused(unreadable);

    // the draft's date says November, its text December: neither set of rules can be right
    await using var db = pg.Context();
    var mixed = (await Controller(db).SaveDraft(
      new SaveInvoiceDraftReq("01-11-2026", "1101", "status_today", "02-01-2027", "16-01-2027", req))).Result;
    Refused(mixed);
  }

  [LocalPostgresFact]
  public async Task The_preview_document_and_a_transcription_read_the_records_too()
  {
    await this.Seed();
    var req = Request(await this.Gather(Dec), "December 2026");
    await using var db = pg.Context();

    var html = (await Controller(db).PreviewDocument(req, "A")).Should().BeOfType<ContentResult>().Subject.Content;
    html.Should().Contain("Taken back").And.Contain("126.84").And.NotContain("777.00");

    var stored = Ok(await Controller(db).Transcribe(new TranscribeInvoiceReq(
      "01-12-2026", "1201", "02-01-2027", "16-01-2027", DateTime.UtcNow.AddMinutes(-1), req,
      new TranscribeAttestReq(20, 220m, 126.84m, new Dictionary<string, decimal> { ["A"] = 31.71m, ["B"] = 31.71m }))));
    stored.Computed.TakenBack!.Total.Should().Be(16m);
  }

  [LocalPostgresFact]
  public async Task Odd_rows_are_read_for_what_they_are()
  {
    await this.Seed(withTerminations: false);
    var done = Sgt(2026, 12, 3);
    await this.Add(
      // refunded in two steps
      new T(Jbw, 10m, done) { Terminated = Sgt(2026, 12, 8), Refunds = [3m, 2.5m], KtmbRefund = 3m },
      // an old refund row with no booking on it
      new T(Jbw, 12m, done) { Terminated = Sgt(2026, 12, 9), Refunds = [7m], RefundLinked = false, KtmbRefund = 3m },
      // no refund row at all, no KTMB refund, no fare
      new T(Jbw, 10m, done) { Terminated = Sgt(2026, 12, 11), Fare = null },
      // completed by an admin without collecting: no completion row
      new T(Jbw, 10m, done) { Terminated = Sgt(2026, 12, 13), Refunds = [5m], KtmbRefund = 3m, CompletionRow = false });
    var a = (await this.Actuals(Dec))!;
    var r = a.Routes.Single(x => x.Key == "jbw");
    (r.Count, r.Refunded, r.Kept, r.EstimatedRefunds).Should().Be((4, 5.5m + 7m + 5m + 5m, 19.5m, 1));
    (r.FareRm, r.AssumedFares, r.KtmbRefundRm, r.EstimatedKtmbRefunds).Should().Be((20m, 1, 11.5m, 1));
    a.UnknownCompletions.Should().Be(1);
    a.TakeBacks.Should().BeEmpty();
  }

  // Ledger rows from before the wallet-pieces migration carry no booking id.
  [LocalPostgresFact]
  public async Task A_ticket_whose_completion_row_names_no_booking_is_still_taken_back()
  {
    await this.Seed(withTerminations: false);
    var sold = new T(Wjb, 12m, Sgt(2026, 11, 25)) { Terminated = Sgt(2026, 12, 10), Refunds = [7m], KtmbRefund = 11m, CompletionLinked = false };
    await this.Add(sold);
    await using (var db = pg.Context())
    {
      // same wallet, same price: one bought before it, one after, and another price at the same moment
      db.Transactions.AddRange(
        Ledger(this.wallet, TransactionType.BookingComplete, 12m, Sgt(2026, 10, 3), null),
        Ledger(this.wallet, TransactionType.BookingComplete, 12m, Sgt(2026, 12, 5), null),
        Ledger(this.wallet, TransactionType.BookingComplete, 11m, Sgt(2026, 11, 25), null));
      await db.SaveChangesAsync();
    }
    var a = (await this.Actuals(Dec))!;
    a.UnknownCompletions.Should().Be(0);
    a.TakeBacks.Should().ContainSingle().Which.Should().Match<InvoiceTakeBack>(t => t.Month == Nov && t.Tickets == 1 && t.Revenue == 12m);

    // never collected: no row of its own, and the nearest one is days away
    await this.Seed(withTerminations: false);
    await this.Add(sold with { CompletionRow = false });
    await using (var db = pg.Context())
    {
      db.Transactions.Add(Ledger(this.wallet, TransactionType.BookingComplete, 12m, Sgt(2026, 11, 28), null));
      await db.SaveChangesAsync();
    }
    a = (await this.Actuals(Dec))!;
    (a.UnknownCompletions, a.TakeBacks.Length).Should().Be((1, 0));

    // bought half a minute before December, completed in it; another ticket at another price came between
    await this.Seed(withTerminations: false);
    var midnight = Sgt(2026, 12, 1, 0);
    await this.Add(sold with { Completed = midnight.AddSeconds(30) });
    await using (var db = pg.Context())
    {
      db.Transactions.Add(Ledger(this.wallet, TransactionType.BookingComplete, 11m, midnight.AddSeconds(-15), null));
      await db.SaveChangesAsync();
    }
    a = (await this.Actuals(Dec))!;
    (a.UnknownCompletions, a.TakeBacks.Length).Should().Be((0, 0), "it is December's own ticket");
  }

  // Two tickets of one wallet and price, bought together around midnight: A completed at 23:58 on 30 November,
  // B at 00:03 on 1 December. No row names either.
  [LocalPostgresFact]
  public async Task Two_unlinked_completions_around_the_month_edge_never_take_back_a_ticket_november_did_not_count()
  {
    var midnight = Sgt(2026, 12, 1, 0);
    var a = new T(Wjb, 12m, midnight.AddMinutes(-2)) { Refunds = [7m], KtmbRefund = 11m, CompletionLinked = false };
    var b = a with { Completed = midnight.AddMinutes(3), Bought = midnight.AddMinutes(-4) };
    async Task<(int Unknown, int TakenBack)> Taken(DateOnly month, params T[] tickets)
    {
      await this.Seed(withTerminations: false);
      await this.Money(Jan, 500m, 5m, 0m, 100m, 33m, 10m, 1m);
      await this.Add(new T(Wjb, 10m, Sgt(2027, 1, 5)));
      await this.Add(tickets.Select(t => t.Terminated is null ? t with { Refunds = [], KtmbRefund = null } : t).ToArray());
      var x = (await this.Actuals(month))!;
      return (x.UnknownCompletions, x.TakeBacks.Sum(t => t.Tickets));
    }

    var ended = Sgt(2026, 12, 10);
    // nothing says which of the two is November's: both are printed as unknown, none is taken back twice
    (await Taken(Dec, a with { Terminated = ended }, b with { Terminated = ended })).Should().Be((2, 0));
    // A is still held, so the November row is A's and B is December's own ticket
    (await Taken(Dec, a, b with { Terminated = ended })).Should().Be((0, 0));
    // and with B held, A is November's
    (await Taken(Dec, a with { Terminated = ended }, b)).Should().Be((0, 1));
    // B ends in January while A is held: December keeps it, January takes it back
    (await Taken(Jan, a, b with { Terminated = Sgt(2027, 1, 9) })).Should().Be((0, 1));
    (await this.Gather(Dec)).Routes.Single(r => r.Key == "wjb").Tickets.Should().Be(11);
  }

  [LocalPostgresFact]
  public async Task Two_unlinked_tickets_of_one_day_are_taken_back_once_each()
  {
    await this.Seed(withTerminations: false);
    var sold = new T(Wjb, 12m, Sgt(2026, 11, 25)) { Terminated = Sgt(2026, 12, 10), Refunds = [7m], KtmbRefund = 11m, CompletionLinked = false };
    await this.Add(sold, sold with { Completed = sold.Completed.AddSeconds(30) }, sold with { CompletionRow = false });
    var a = (await this.Actuals(Dec))!;
    (a.UnknownCompletions, a.TakeBacks.Single().Tickets).Should().Be((1, 2), "there are two rows for three tickets");
  }

  // A typed fare used to replace every ticket's cost. From December it only fills in for one never recorded.
  [LocalPostgresFact]
  public async Task From_december_an_override_prices_only_a_ticket_with_no_recorded_fare()
  {
    await this.Seed();
    await this.Add(new T(Wjb, 12m, Sgt(2026, 12, 11)) { Fare = null });
    await using var db = pg.Context();
    db.KtmbCosts.Add(new KtmbCostData
    {
      Id = Guid.NewGuid(), Direction = Wjb, Cost = 21m, EffectiveAt = Sgt(2026, 11, 1, 0), CreatedAt = Sgt(2026, 11, 1),
    });
    await db.SaveChangesAsync();

    var done = (await this.Actuals(Dec))!.Routes.Single(r => r.Key == "wjb").Completed;
    (done.Tickets, done.FareRm, done.AssumedFares).Should().Be((11, 10 * 16m + 21m, 1));
    var invoice = await this.December();
    invoice.Totals.TicketFaresRm.Should().Be(10 * 5m + 10 * 16m + 21m);
    (await this.SharedLinesAgree()).Invoice.Totals.TicketFaresSgd.Should().Be(invoice.Totals.TicketFaresSgd);

    var nov = (await this.Gather(Nov)).Routes.Single(r => r.Key == "wjb");
    (nov.KtmbFare, nov.KtmbFareSource).Should().Be((21m, InvoiceFareSource.Override), "November still replaces them all");
  }

  // Without a rate every ringgit cost would be 0 and the whole fare bill would read as profit.
  [LocalPostgresFact]
  public async Task A_december_with_no_top_up_is_shown_but_not_computed_and_a_sent_rate_is_ignored()
  {
    await this.Seed();
    var req = Request(await this.Gather(Dec), "December 2026");
    var right = Ok(await this.Preview(req));
    Ok(await this.Preview(req with { Topups = [new PreviewTopupReq("", 1m, 99m)] })).Fx.Should().Be(right.Fx);

    await using (var db = pg.Context())
      (await db.Database.ExecuteSqlRawAsync("""DELETE FROM "KtmbTopups" WHERE "PostedAt" >= '2026-11-30T16:00:00Z'""")).Should().Be(1);
    (await this.Preview(req)).Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(400);
    await using (var db = pg.Context())
    {
      var problem = ((DomainProblemException)(await Inputs(db).Actuals(Dec)).FailureOrDefault()!).Problem;
      JsonSerializer.Serialize(problem, problem.GetType()).Should().Contain("No KTMB top-up is recorded for 12-2026");
    }
    (await this.Gather(Dec)).Topups.Myr.Should().Be(0m, "the page still shows the month so far");
  }

  // December's own invoice does not move when a ticket ends in January, and January gives it back.
  [LocalPostgresFact]
  public async Task December_stands_still_and_january_takes_back()
  {
    await this.Seed();
    await this.Money(Jan, 500m, 5m, 0m, 100m, 33m, 10m, 1m);
    var held = new T(Wjb, 13m, Sgt(2026, 12, 28));
    await this.Add(held);
    var before = await this.Gather(Dec);

    await this.Seed();
    await this.Money(Jan, 500m, 5m, 0m, 100m, 33m, 10m, 1m);
    await this.Add(held with { Terminated = Sgt(2027, 1, 3), Refunds = [8m], KtmbRefund = 11m });
    var after = await this.Gather(Dec);

    after.Should().BeEquivalentTo(before);
    after.Routes.Single(r => r.Key == "wjb").Tickets.Should().Be(11);

    var jan = (await this.Actuals(Jan))!;
    jan.TakeBacks.Should().ContainSingle().Which.Should().Be(new InvoiceTakeBack
    {
      RecordedFaresRm = 16m, RecordedFaresSgd = 0m,
      Month = Dec, Key = "wjb", Tickets = 1, Revenue = 13m, BoostCount = 0, BoostFees = 0m, FareRm = 16m, FxRate = 0.31m, FeeRatePct = 3m,
    });
    jan.Routes.Single(r => r.Key == "wjb").Kept.Should().Be(5m);

    // one of December's fares missing: December's own invoice accepts that, so January must too
    await using (var db = pg.Context())
      (await db.Database.ExecuteSqlRawAsync(
        """
        UPDATE "Bookings" SET "KtmbAmount" = NULL, "KtmbCurrency" = NULL WHERE "Id" = (SELECT "Id" FROM "Bookings"
          WHERE "Status" = 2 AND "Direction" = 2 AND "CompletedAt" >= '2026-11-30T16:00:00Z' LIMIT 1)
        """)).Should().Be(1);
    (await this.Actuals(Dec))!.Routes.Single(r => r.Key == "wjb").Completed.AssumedFares.Should().Be(1);
    (await this.Actuals(Jan))!.TakeBacks.Should().ContainSingle().Which.RecordedFaresRm.Should().Be(16m);

    // and the ticket's own: back out at the average December priced it at (January's is another)
    await this.Add(new T(Wjb, 10m, Sgt(2027, 1, 5)) { Fare = 18m });
    await using (var db = pg.Context())
      (await db.Database.ExecuteSqlRawAsync(
        """
        UPDATE "Bookings" SET "KtmbAmount" = NULL, "KtmbCurrency" = NULL
        WHERE "Status" = 5 AND "CompletedAt" >= '2026-12-31T16:00:00Z'
        """)).Should().Be(1);
    (await this.Actuals(Jan))!.TakeBacks.Should().ContainSingle().Which.RecordedFaresRm.Should().Be(16m);
  }

  // January has one ticket, and it was terminated: no completed one to say which fares the month needs.
  [LocalPostgresFact]
  public async Task A_month_with_only_terminated_tickets_still_prices_a_missing_fare_at_the_override()
  {
    await this.Seed();
    await this.Money(Jan, 500m, 5m, 0m, 100m, 33m, 10m, 1m);
    await this.Add(new T(Jbw, 10m, Sgt(2027, 1, 3)) { Terminated = Sgt(2027, 1, 9), Refunds = [5m], Fare = null, KtmbRefund = 2m });
    await using var db = pg.Context();
    db.KtmbCosts.Add(new KtmbCostData
    {
      Id = Guid.NewGuid(), Direction = Jbw, Cost = 5m, EffectiveAt = Sgt(2027, 1, 1), CreatedAt = Sgt(2027, 1, 1),
    });
    await db.SaveChangesAsync();

    var route = (await this.Actuals(Jan))!.Routes.Single(r => r.Key == "jbw");
    (route.FareRm, route.KtmbRefundRm).Should().Be((5m, 2m));
    var pnl = await new BookingAnalysisRepository(db, NullLogger<BookingAnalysisRepository>.Instance)
      .PnlTerminal(new PnlTerminalQuery { After = Jan, Before = new DateOnly(2027, 1, 31) });
    pnl.Get().Single().Terminated.KtmbCostNet.Should().Be(3m * 0.33m);
  }

  // Runs `then` once, right after the first command whose SQL contains `marker`.
  private sealed class After(string marker, Action then) : ILoggerFactory, ILogger
  {
    private bool done;
    public void AddProvider(ILoggerProvider provider) { }
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
    {
      if (this.done || id.Id != Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted.Id
        || !format(state, e).Contains(marker))
        return;
      this.done = true;
      then();
    }
  }

  // A ticket terminated between the read of the terminated tickets and the read of the month's totals.
  [LocalPostgresFact]
  public async Task A_ticket_terminated_while_the_invoice_is_being_read_is_still_counted()
  {
    await this.Seed();
    var fired = false;
    await using var db = pg.Context(new After("nearby", () =>
    {
      using var other = pg.Context();
      other.Database.ExecuteSqlRaw(
        """
        UPDATE "Bookings" SET "Status" = 5, "CompletedAt" = '2027-01-03T04:00:00Z'
        WHERE "Id" = (SELECT "Id" FROM "Bookings" WHERE "Status" = 2 AND "Direction" = 2 AND "CompletedAt" >= '2026-12-01' LIMIT 1)
        """).Should().Be(1);
      fired = true;
    }));
    var row = (await Inputs(db).Gather(new InvoiceInputQuery { Month = Dec })).Get();
    fired.Should().BeTrue();
    row.Routes.Single(r => r.Key == "wjb").Tickets.Should().Be(10);
  }

  // Without a real rate for the month that booked the ticket there is no right amount to take back.
  [LocalPostgresFact]
  public async Task An_earlier_month_without_a_real_rate_is_refused()
  {
    await Refused(
      """DELETE FROM "KtmbTopups" WHERE "PostedAt" < '2026-11-30T16:00:00Z'""", "*top-up*11-2026*");
    // one of November's Woodlands to JB tickets unpriced: under the 99% a measured fare needs
    await Refused(
      """
      UPDATE "Bookings" SET "KtmbAmount" = NULL, "KtmbCurrency" = NULL WHERE "Id" = (SELECT "Id" FROM "Bookings"
        WHERE "Status" = 2 AND "Direction" = 2 AND "CompletedAt" < '2026-11-30T16:00:00Z' LIMIT 1)
      """, "*fare*wjb*11-2026*");

    async Task Refused(string spoil, string message)
    {
      await this.Seed();
      await using (var db = pg.Context())
        (await db.Database.ExecuteSqlRawAsync(spoil)).Should().Be(1);
      async Task<object> act()
      {
        await using var db = pg.Context();
        return ((DomainProblemException)(await Inputs(db).Actuals(Dec)).FailureOrDefault()!).Problem;
      }
      var refused = await act();
      // the 400 a validator gives, naming what is missing
      refused.GetType().Name.Should().Be("ValidationError");
      JsonSerializer.Serialize(refused, refused.GetType()).Should().Contain("Records").And.Match(message);
    }
  }

  // ---- the P&L page ----

  // The invoice and the P&L page read the same rows, so every line they share must be the same number, to
  // the cent, the card fee on money kept included, and both convert ringgit at the month's top-up rate. Their
  // bottom lines differ by one named thing here: the invoice takes back November's tickets, the P&L lowers
  // November itself instead. (docs/partner-invoice-rules.md lists what else can differ on real data.)
  [LocalPostgresFact]
  public async Task The_december_invoice_and_the_pnl_page_agree_to_the_cent()
  {
    await this.Seed();
    var (invoice, contribution) = await this.SharedLinesAgree();

    // the page charges an unfinished month its infrastructure by the day; compare before it
    invoice.TakenBack!.Total.Should().Be(16m);
    invoice.KeptFee!.Fee.Should().Be(1.20m);
    Math.Round(contribution, 2).Should().Be(invoice.Result.NetProfit + invoice.Adjustments.Infrastructure + 16m);
  }

  // Nothing round: every fare different, some in SGD, some never recorded, odd prices, odd refunds, a fee
  // rate with four decimals and an exchange rate that never ends. Every shared line is still the same number.
  [LocalPostgresFact]
  public async Task They_still_agree_on_every_line_when_no_figure_is_round()
  {
    await this.Seed();
    await this.Money(Dec, 1033.37m, 13.01m, 7.77m, 777.77m, 251.13m, 33.33m, 1.17m);
    var done = Sgt(2026, 12, 11);
    var ended = Sgt(2026, 12, 14);
    await this.Add(Enumerable.Range(0, 13).SelectMany(i => new[]
    {
      new T(Jbw, 9.99m + 0.01m * i, done) { Fare = 5.01m + 0.07m * i, Boosted = i % 5 == 0, BoostFee = 3.33m },
      new T(Wjb, 11.37m + 0.03m * i, done) { Fare = 15.77m + 0.13m * i, Boosted = i % 4 == 0, BoostFee = 7.77m },
    }).ToArray());
    await this.Add(
      new T(Jbw, 10.01m, done) { Fare = 1.77m, FareCurrency = "SGD" },
      new T(Wjb, 12.03m, done) { Fare = null },
      new T(Wjb, 12.03m, done) { Fare = null },
      new T(Jbw, 9.99m, done) { Terminated = ended, Refunds = [4.99m], Fare = 5.03m, KtmbRefund = 2.51m },
      new T(Wjb, 13.33m, done) { Terminated = ended, Refunds = [8.33m], Fare = 16.17m, KtmbRefund = 11.29m, Boosted = true, BoostFee = 7.77m },
      // the KTMB refund, the fare, or both never recorded
      new T(Wjb, 11.11m, done) { Terminated = ended, Refunds = [6.11m], Fare = 16.33m },
      new T(Jbw, 9.97m, done) { Terminated = ended, Refunds = [4.97m], Fare = null, KtmbRefund = 2.03m },
      new T(Wjb, 11.13m, done) { Terminated = ended, Refunds = [6.13m], Fare = null });

    var (invoice, contribution) = await this.SharedLinesAgree();
    invoice.Routes.Sum(r => r.Terminated.Count).Should().Be(9);
    // seven rounded lines against one unrounded sum: a few cents, never more
    Math.Abs(contribution - (invoice.Result.NetProfit + invoice.Adjustments.Infrastructure + invoice.TakenBack!.Total))
      .Should().BeLessThanOrEqualTo(0.04m);
  }

  // Compares every line both show; returns the invoice and the P&L's three profit lines added up.
  private async Task<(InvoiceComputedRes Invoice, decimal Contribution)> SharedLinesAgree()
  {
    var invoice = await this.December();
    PnlTerminalRow pnl;
    await using (var db = pg.Context())
      pnl = (await new BookingAnalysisRepository(db, NullLogger<BookingAnalysisRepository>.Instance)
        .PnlTerminal(new PnlTerminalQuery { After = Dec, Before = new DateOnly(2026, 12, 31) })).Get().Single();

    static decimal Cents(decimal d) => Math.Round(d, 2, MidpointRounding.AwayFromZero);
    var priority = invoice.Ancillary.Priority;

    pnl.Completed.Count.Should().Be(invoice.Totals.Tickets);
    Cents(pnl.Completed.Collected).Should().Be(invoice.Totals.Revenue + priority.Gross);
    Cents(pnl.Completed.KtmbCost).Should().Be(invoice.Totals.TicketFaresSgd);
    (pnl.GwRate * 100m).Should().Be(invoice.Fee.FeeRatePct);
    Cents(pnl.Completed.Collected * pnl.GwRate).Should().Be(invoice.Totals.ProcessingFee + priority.FeeCost);
    pnl.PaymentFees.Should().Be(invoice.Fee.TotalPaymentFees);

    pnl.Terminated.Count.Should().Be(invoice.Adjustments.TerminatedCount);
    Cents(pnl.Terminated.Kept).Should().Be(invoice.Routes.Sum(r => r.Terminated.KeptRevenue) + priority.Kept);
    Cents(pnl.Terminated.KtmbCostNet).Should().Be(invoice.Routes.Sum(r => r.Terminated.HalfFareSgd));

    pnl.Withdrawals.FeeIncome.Should().Be(invoice.Ancillary.WithdrawalFee.Income);
    Cents(pnl.Withdrawals.Gross * pnl.GwRate).Should().Be(invoice.Adjustments.WastedFee);

    // argon's formula for the page's three profit lines (src/lib/pnl/terminal.ts)
    var contribution =
      pnl.Completed.Collected * (1 - pnl.GwRate) - pnl.Completed.KtmbCost
      + pnl.Terminated.Kept * (1 - pnl.GwRate) - pnl.Terminated.KtmbCostNet
      + pnl.Withdrawals.FeeIncome - pnl.Withdrawals.Gross * pnl.GwRate - pnl.Withdrawals.PayoutFees;
    Cents(pnl.Terminated.Kept * pnl.GwRate).Should().Be(invoice.KeptFee!.Fee);
    pnl.KtmbRate!.Rate.Should().Be(invoice.Fx.FxRate);
    if (pnl.Infrastructure.Days == pnl.Infrastructure.DaysInMonth)
      pnl.Infrastructure.Amount.Should().Be(invoice.Adjustments.Infrastructure);
    return (invoice, contribution);
  }

  // Every page that shows a KTMB cost, for one month.
  private async Task<decimal[]> KtmbCosts(DateOnly month)
  {
    var last = month.AddMonths(1).AddDays(-1);
    await using var db = pg.Context();
    var analysis = new BookingAnalysisRepository(db, NullLogger<BookingAnalysisRepository>.Instance);
    var partner = new PartnerEconomicsRepository(db, NullLogger<PartnerEconomicsRepository>.Instance);
    var terminal = (await analysis.PnlTerminal(new PnlTerminalQuery { After = month, Before = last })).Get().Single();
    return
    [
      (await analysis.Analyze(new BookingAnalysisQuery { After = month, Before = last })).Get().Rows.Sum(r => r.KtmbCost),
      (await analysis.PnlAnalysis(new PnlAnalysisQuery { After = month, Before = last })).Get().Single().KtmbCost,
      (await partner.Pnl(this.user, new PartnerPnlQuery { After = month, Before = last })).Get().Single().KtmbCost,
      terminal.Completed.KtmbCost,
      terminal.Terminated.KtmbCostNet,
    ];
  }

  // RM 84 for November's tickets still held, RM 210 for December's; lost to KTMB on ended tickets: RM 6 and RM 16.
  [LocalPostgresFact]
  public async Task Every_profit_page_prices_december_at_its_top_ups_and_november_at_the_typed_rate()
  {
    await this.Seed();
    (await this.KtmbCosts(Nov)).Should().Equal(84m * 0.40m, 84m * 0.40m, 84m * 0.40m, 84m * 0.40m, 6m * 0.40m);
    (await this.KtmbCosts(Dec)).Should().Equal(210m * 0.31m, 210m * 0.31m, 210m * 0.31m, 210m * 0.31m, 16m * 0.31m);

    await using var db = pg.Context();
    var travel = (await new BookingAnalysisRepository(db, NullLogger<BookingAnalysisRepository>.Instance)
      .ProfitAnalysis(new ProfitAnalysisQuery())).Get();
    travel.Sum(r => r.Cost).Should().Be(84m * 0.40m + 210m * 0.31m);
  }

  [LocalPostgresFact]
  public async Task Until_decembers_first_top_up_the_profit_pages_use_novembers_rate_and_say_so()
  {
    await this.Seed();
    await using (var db = pg.Context())
      (await db.Database.ExecuteSqlRawAsync("""DELETE FROM "KtmbTopups" WHERE "PostedAt" >= '2026-11-30T16:00:00Z'""")).Should().Be(1);

    (await this.KtmbCosts(Dec)).Should().Equal(210m * 0.32m, 210m * 0.32m, 210m * 0.32m, 210m * 0.32m, 16m * 0.32m);
    await using var read = pg.Context();
    var rows = (await new BookingAnalysisRepository(read, NullLogger<BookingAnalysisRepository>.Instance)
      .PnlTerminal(new PnlTerminalQuery { After = Nov, Before = new DateOnly(2026, 12, 31) })).Get();
    rows.Select(r => r.KtmbRate).Should().Equal(null, new KtmbMonthRate { Month = Dec, Rate = 0.32m, MeasuredIn = Nov });
  }

  // ...and the taken-back amount is exactly what the P&L page's November lost when the ticket ended.
  [LocalPostgresFact]
  public async Task What_december_takes_back_is_what_the_pnl_page_took_off_november()
  {
    async Task<decimal> NovemberCompletedProfit()
    {
      await using var db = pg.Context();
      db.KtmbFxRates.Add(new KtmbFxRateData { Id = Guid.NewGuid(), CreatedAt = Sgt(2026, 1, 1), EffectiveAt = Sgt(2026, 11, 1, 0), Rate = 0.32m });
      await db.SaveChangesAsync();
      var p = (await new BookingAnalysisRepository(db, NullLogger<BookingAnalysisRepository>.Instance)
        .PnlTerminal(new PnlTerminalQuery { After = Nov, Before = new DateOnly(2026, 11, 30) })).Get().Single();
      return p.Completed.Collected * (1 - p.GwRate) - p.Completed.KtmbCost;
    }

    await this.Seed(withTerminations: false);
    await this.Add(new T(Wjb, 12m, Sgt(2026, 11, 25)) { Boosted = true, BoostFee = 10m });
    var asInvoiced = await NovemberCompletedProfit();

    await this.Seed(withTerminations: false);
    await this.Add(new T(Wjb, 12m, Sgt(2026, 11, 25))
      { Boosted = true, BoostFee = 10m, Terminated = Sgt(2026, 12, 10), Refunds = [7m], KtmbRefund = 11m });
    var today = await NovemberCompletedProfit();

    (await this.December()).TakenBack!.Total.Should().Be(asInvoiced - today);
  }
}
