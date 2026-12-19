using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.System;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain;
using Domain.Payment;
using Domain.Transaction;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Wallets;

namespace UnitTest.Payments;

// A deposit credited LATE (the webhook was missed; the reconcile worker or the admin sync credits it hours
// or days on) is dated at the payment's PAID time: its WalletLots piece and its Deposit ledger row carry the
// gateway's capture time (clamped to [payment created, now]), so the pieces card-refund window and the
// customer's history are right. The credit marker keeps the real credit time, the deposit fee row is written
// at the credit time, and the card-refusal PayNow allowance walk places a late deposit at its credit time.
// Real Postgres (opt-in: ZINC_TEST_POSTGRES_BIN), the real PaymentService credit path. Synthetic rows only.
public class DepositPaidTimeLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  private static readonly TimeSpan Db = TimeSpan.FromMilliseconds(1);

  private sealed class Gateway : IPaymentIntentReader
  {
    public GatewayIntentState? Answer { get; set; }

    public Task<Result<GatewayIntentState?>> Read(string intentId, CancellationToken ct = default) =>
      Task.FromResult<Result<GatewayIntentState?>>(this.Answer);
  }

  private sealed class UnusedGateway : IPaymentGateway
  {
    public Task<Result<(PaymentReference, PaymentRecord, PaymentSecret)>> Create(Guid id, decimal amount, string currency) =>
      throw new InvalidOperationException("never creates an intent");
  }

  // a flat deposit fee, so the fee row is exercised too
  private sealed class DepositFee(decimal fee) : IFeeCalculator
  {
    public Task<Result<FeeSpec>> Current(FeeType type) => throw new NotSupportedException();

    public Task<Result<decimal>> Compute(FeeType type, decimal amount) =>
      Task.FromResult<Result<decimal>>(type == FeeType.Deposit ? Math.Min(fee, amount) : 0m);
  }

  private sealed record Rig(Guid Wallet, Guid Payment, string Intent, DateTime CreatedAt, Gateway Gateway);

  private static IOptions<AppOption> Pieces(bool on) => Options.Create(new AppOption { WalletPiecesEnabled = on });

  private static PaymentService Payments(MainDbContext db, bool pieces, decimal fee) => new(
    new PaymentRepository(db, NullLogger<PaymentRepository>.Instance), new UnusedGateway(),
    new WalletRepository(db, NullLogger<WalletRepository>.Instance, Pieces(pieces)),
    new TransactionRepository(db, NullLogger<TransactionRepository>.Instance), new TransactionGenerator(),
    new TransactionManager(NullLogger<TransactionManager>.Instance, db, Pieces(pieces)), new DepositFee(fee));

  private async Task<PaymentSyncResult> Sync(Rig rig, bool audited = false, bool pieces = true, decimal fee = 0.5m)
  {
    await using var db = postgres.Context();
    var svc = new PaymentReconcileService(new PaymentRepository(db, NullLogger<PaymentRepository>.Instance),
      Payments(db, pieces, fee), rig.Gateway, new TransactionManager(NullLogger<TransactionManager>.Instance, db, Pieces(pieces)));
    var r = await svc.SyncOne(rig.Payment, audited);
    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    return r.Get();
  }

  // what the payment_intent.succeeded webhook does with its event (AirwallexWebhookService: adapter -> CompleteById)
  private async Task Webhook(Rig rig, string? updatedAt, string? eventCreatedAt, bool pieces = true, decimal fee = 0.5m)
  {
    var json = $$"""
      {
        "id": "evt_{{rig.Payment:N}}", "name": "payment_intent.succeeded", "account_id": "acct_1",
        {{(eventCreatedAt == null ? "" : $"\"created_at\": \"{eventCreatedAt}\",")}}
        "data": { "object": {
          "id": "{{rig.Intent}}", "request_id": "{{rig.Payment}}", "amount": 5, "captured_amount": 5,
          "currency": "SGD", "status": "SUCCEEDED", "merchant_order_id": "{{rig.Payment}}"
          {{(updatedAt == null ? "" : $", \"updated_at\": \"{updatedAt}\"")}},
          "latest_payment_attempt": { "id": "att_1", "status": "PAID", "captured_amount": 5,
            "payment_method": { "type": "card", "card": { "brand": "visa", "last4": "4242", "fingerprint": "fp_paid" } } }
        } }
      }
      """;
    var evt = AirwallexEventAdapter.ParseWebhookEvent(json)!;
    var (id, record, complete) = new AirwallexEventAdapter().ProcessEvent(evt);
    complete.Should().BeTrue();
    await using var db = postgres.Context();
    var done = await Payments(db, pieces, fee).CompleteById(id, record);
    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
  }

  // a S$5 card top-up created `age` ago, still REQUIRES_PAYMENT_METHOD in zinc (its webhook never came)
  private async Task<Rig> NewRig(TimeSpan age, decimal usable = 0m, decimal bookingReserve = 0m)
  {
    await using var db = postgres.Context();
    var wallet = Guid.NewGuid();
    var user = $"paid-time-{wallet:N}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData { Id = wallet, UserId = user, Usable = usable, BookingReserve = bookingReserve });
    var payment = Guid.NewGuid();
    var intent = $"int_{payment:N}";
    var at = DateTime.UtcNow - age;
    db.Payments.Add(new PaymentData
    {
      Id = payment, WalletId = wallet, CreatedAt = at, LastUpdated = at, ExternalReference = intent, Gateway = "Airwallex",
      Currency = "SGD", Status = "REQUIRES_PAYMENT_METHOD", Amount = 5, CapturedAmount = 0,
      AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
    });
    await db.SaveChangesAsync();
    return new Rig(wallet, payment, intent, at, new Gateway());
  }

  private static void Paid(Rig rig, DateTime? paidAt, decimal amount = 5m) => rig.Gateway.Answer = new GatewayIntentState
  {
    IntentId = rig.Intent, Status = "SUCCEEDED", CapturedAmount = amount, Amount = amount, Currency = "SGD",
    Method = new CapturedMethod("card", "visa", "4242", "fp_paid"), PaidAt = paidAt,
  };

  private sealed record Books(TransactionData[] Deposits, TransactionData[] Fees, WalletLotData[] Lots, PaymentCreditData[] Markers,
    WalletData Wallet);

  private async Task<Books> Read(Rig rig)
  {
    await using var db = postgres.Context();
    var ledger = await db.Transactions.AsNoTracking().Where(t => t.WalletId == rig.Wallet).ToArrayAsync();
    return new Books(
      ledger.Where(t => t.TransactionType == (short)TransactionType.Deposit).ToArray(),
      ledger.Where(t => t.TransactionType == (short)TransactionType.DepositFee).ToArray(),
      await db.WalletLots.AsNoTracking().Where(l => l.WalletId == rig.Wallet).ToArrayAsync(),
      await db.PaymentCredits.AsNoTracking().Where(c => c.PaymentId == rig.Payment).ToArrayAsync(),
      await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == rig.Wallet));
  }

  [LocalPostgresFact]
  public async Task A_late_credit_by_the_worker_dates_the_lot_and_the_deposit_row_at_the_paid_time()
  {
    // the staging case: paid 06:03, credited 08:41 — here paid 2h40m ago, credited now
    var rig = await NewRig(TimeSpan.FromHours(3));
    var paidAt = DateTime.UtcNow.AddMinutes(-160);
    Paid(rig, paidAt);
    var before = DateTime.UtcNow;

    (await Sync(rig)).Outcome.Should().Be(PaymentSyncOutcome.Credited);

    var b = await Read(rig);
    b.Deposits.Should().ContainSingle().Which.CreatedAt.Should().BeCloseTo(paidAt, Db, "the Deposit ledger row carries the paid time");
    b.Deposits[0].PaymentId.Should().Be(rig.Payment);
    var lot = b.Lots.Should().ContainSingle().Subject;
    lot.CreatedAt.Should().Be(b.Deposits[0].CreatedAt, "the piece is dated like its ledger row");
    (lot.PaymentId, lot.Source, lot.Original).Should().Be((rig.Payment, (short)Domain.Wallet.Lots.LotSource.Card, 5m));
    // the credit marker and the fee row keep the real credit time
    b.Markers.Should().ContainSingle().Which.CreatedAt.Should().BeOnOrAfter(before.AddMilliseconds(-1));
    b.Fees.Should().ContainSingle().Which.CreatedAt.Should().BeOnOrAfter(before.AddMilliseconds(-1), "the fee left Usable at the credit");
    (b.Wallet.Usable, b.Fees[0].Amount).Should().Be((4.5m, 0.5m), "amounts unchanged");
  }

  [LocalPostgresFact]
  public async Task A_late_credit_by_the_admin_sync_is_dated_at_the_paid_time_too()
  {
    var rig = await NewRig(TimeSpan.FromDays(2));
    var paidAt = DateTime.UtcNow.AddDays(-2).AddMinutes(1);
    Paid(rig, paidAt);

    (await Sync(rig, audited: true)).Outcome.Should().Be(PaymentSyncOutcome.Credited);

    var b = await Read(rig);
    b.Deposits.Should().ContainSingle().Which.CreatedAt.Should().BeCloseTo(paidAt, Db);
    b.Lots.Should().ContainSingle().Which.CreatedAt.Should().BeCloseTo(paidAt, Db);
  }

  [LocalPostgresFact]
  public async Task A_webhook_on_time_is_dated_at_its_capture_seconds_ago_as_before()
  {
    var rig = await NewRig(TimeSpan.FromMinutes(2));
    var captured = DateTime.UtcNow.AddSeconds(-3);
    var before = DateTime.UtcNow;

    await Webhook(rig, captured.ToString("yyyy-MM-ddTHH:mm:ss.fff") + "+0000", DateTime.UtcNow.AddSeconds(-2).ToString("O"));

    var b = await Read(rig);
    var row = b.Deposits.Should().ContainSingle().Subject;
    row.CreatedAt.Should().BeCloseTo(captured, TimeSpan.FromMilliseconds(2));
    row.CreatedAt.Should().BeCloseTo(before, TimeSpan.FromSeconds(10), "a webhook is seconds late: nothing visible changes");
    b.Lots.Should().ContainSingle().Which.CreatedAt.Should().Be(row.CreatedAt);
  }

  [LocalPostgresFact]
  public async Task A_webhook_redelivered_hours_later_is_dated_by_the_events_original_time()
  {
    var rig = await NewRig(TimeSpan.FromHours(6));
    var eventAt = DateTime.UtcNow.AddHours(-5);

    // the payload carries no usable updated_at: the event's own created_at dates it
    await Webhook(rig, updatedAt: "not a date", eventCreatedAt: eventAt.ToString("O"));

    var b = await Read(rig);
    b.Deposits.Should().ContainSingle().Which.CreatedAt.Should().BeCloseTo(eventAt, Db);
    b.Lots.Should().ContainSingle().Which.CreatedAt.Should().BeCloseTo(eventAt, Db);
    b.Wallet.Usable.Should().Be(4.5m);
  }

  [LocalPostgresFact]
  public async Task No_gateway_time_dates_the_credit_now()
  {
    var rig = await NewRig(TimeSpan.FromHours(3));
    Paid(rig, paidAt: null);
    var before = DateTime.UtcNow;

    await Sync(rig);

    var after = DateTime.UtcNow;
    var b = await Read(rig);
    b.Deposits.Should().ContainSingle().Which.CreatedAt.Should().BeOnOrAfter(before.AddMilliseconds(-1)).And.BeOnOrBefore(after.AddMilliseconds(1));
    b.Lots.Should().ContainSingle().Which.CreatedAt.Should().Be(b.Deposits[0].CreatedAt);
  }

  [LocalPostgresFact]
  public async Task A_gateway_time_before_the_payment_was_created_is_clamped_to_the_payments_creation()
  {
    var rig = await NewRig(TimeSpan.FromHours(3));
    Paid(rig, rig.CreatedAt.AddHours(-1));

    await Sync(rig);

    var b = await Read(rig);
    b.Deposits.Should().ContainSingle().Which.CreatedAt.Should().BeCloseTo(rig.CreatedAt, Db);
    b.Lots.Should().ContainSingle().Which.CreatedAt.Should().BeCloseTo(rig.CreatedAt, Db);
  }

  [LocalPostgresFact]
  public async Task A_gateway_time_in_the_future_is_clamped_to_now()
  {
    var rig = await NewRig(TimeSpan.FromHours(3));
    Paid(rig, DateTime.UtcNow.AddDays(1));

    await Sync(rig);

    var b = await Read(rig);
    b.Deposits.Should().ContainSingle().Which.CreatedAt.Should().BeOnOrBefore(DateTime.UtcNow);
  }

  [LocalPostgresFact]
  public async Task The_card_refund_window_uses_the_paid_time_not_the_credit_time()
  {
    // network window 180 days, no safety margin: a clean day boundary for the test
    var settings = new PieceSettings { CardRefundMaxAgeDays = 180, CardRefundSafetyDays = 0 };
    var old = await NewRig(TimeSpan.FromDays(181) + TimeSpan.FromHours(1));
    Paid(old, DateTime.UtcNow.AddDays(-181));
    var young = await NewRig(TimeSpan.FromDays(179) + TimeSpan.FromHours(1));
    Paid(young, DateTime.UtcNow.AddDays(-179));

    await Sync(old);
    await Sync(young);

    var now = DateTime.UtcNow;
    var oldLot = (await Read(old)).Lots.Should().ContainSingle().Subject.ToDomain();
    var youngLot = (await Read(young)).Lots.Should().ContainSingle().Subject.ToDomain();
    WithdrawalQuoter.WholePieceReason(settings, oldLot, false, now).Should()
      .Be(PieceReason.TooOld, "paid 181 days ago, credited today: NOT refundable to the card");
    WithdrawalQuoter.WholePieceReason(settings, youngLot, false, now).Should()
      .BeNull("paid 179 days ago, credited today: still refundable to the card");
    // the legacy refundable pool (Withdrawal:RefundWindowDays) keys on the payment's own CreatedAt and agrees
    await using var db = postgres.Context();
    var refunds = new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance);
    (await refunds.ListFundingPayments(old.Wallet, now.AddDays(-180))).Get().Should().BeEmpty();
    (await refunds.ListFundingPayments(young.Wallet, now.AddDays(-180))).Get().Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task A_backdated_credit_still_credits_exactly_once()
  {
    var rig = await NewRig(TimeSpan.FromHours(3));
    var paidAt = DateTime.UtcNow.AddHours(-2);
    Paid(rig, paidAt);

    (await Sync(rig)).Outcome.Should().Be(PaymentSyncOutcome.Credited);
    (await Sync(rig, audited: true)).Outcome.Should().Be(PaymentSyncOutcome.AlreadyCredited);
    await Webhook(rig, paidAt.ToString("O"), paidAt.ToString("O"));

    var b = await Read(rig);
    (b.Deposits.Length, b.Fees.Length, b.Lots.Length, b.Markers.Length, b.Wallet.Usable).Should().Be((1, 1, 1, 1, 4.5m));
    b.Deposits[0].CreatedAt.Should().BeCloseTo(paidAt, Db);
  }

  // The legacy ledger replay (pieces activation / backfill, LegacyFunding) replays a late deposit at its
  // CREDIT time: a booking made between its paid time and its credit is funded by what the wallet really
  // held then, never by the later deposit; the replayed piece is still dated at the paid time.
  [LocalPostgresFact]
  public async Task The_legacy_replay_never_lets_a_late_deposit_fund_a_spend_made_before_it_was_credited()
  {
    var now = DateTime.UtcNow;
    var paidAt = now.AddHours(-3);
    // card top-up created 3h10m ago, paid 3h ago, credited only now; wallet: 10 booked, nothing usable
    var rig = await NewRig(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(10), usable: 0m, bookingReserve: 10m);
    var payNow = Guid.NewGuid();
    var payNowAt = now.AddMinutes(-150);
    var booking = Guid.NewGuid();
    await using (var seed = postgres.Context())
    {
      // a S$10 PayNow top-up credited on time 2h30m ago, then a S$10 booking 2h ago spent it
      seed.Payments.Add(new PaymentData
      {
        Id = payNow, WalletId = rig.Wallet, CreatedAt = payNowAt, LastUpdated = payNowAt, ExternalReference = $"int_{payNow:N}",
        Gateway = "Airwallex", Currency = "SGD", Status = "SUCCEEDED", Amount = 10, CapturedAmount = 10, Method = "paynow",
        AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
      });
      seed.Transactions.Add(new TransactionData
      {
        Id = Guid.NewGuid(), WalletId = rig.Wallet, CreatedAt = payNowAt, PaymentId = payNow, Name = "Deposit via Airwallex",
        Description = "synthetic", Amount = 10m, TransactionType = (short)TransactionType.Deposit,
        From = Accounts.BunnyBooker.DisplayName, To = Accounts.Usable.DisplayName,
      });
      seed.PaymentCredits.Add(new PaymentCreditData { PaymentId = payNow, WalletId = rig.Wallet, Amount = 10m, CreatedAt = payNowAt });
      seed.Transactions.Add(new TransactionData
      {
        Id = booking, WalletId = rig.Wallet, CreatedAt = now.AddHours(-2), Name = "Booking", Description = "synthetic",
        Amount = 10m, TransactionType = (short)TransactionType.BookingRequest,
        From = Accounts.Usable.DisplayName, To = Accounts.BookingReserve.DisplayName,
      });
      await seed.SaveChangesAsync();
    }
    Paid(rig, paidAt);
    await Sync(rig, pieces: false, fee: 0m);
    (await Read(rig)).Deposits.Should().HaveCount(2);

    await using var db = postgres.Context();
    var report = (await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [rig.Wallet] })).Get();
    report.Wallets.Should().ContainSingle().Which.Status.Should().Be("applied");

    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == rig.Wallet).ToArrayAsync();
    var card = lots.Single(l => l.PaymentId == rig.Payment);
    var paynow = lots.Single(l => l.PaymentId == payNow);
    card.CreatedAt.Should().BeCloseTo(paidAt, Db, "the replayed piece keeps the paid time");
    (card.Usable, card.BookingReserve).Should().Be((5m, 0m), "the card money arrived after the booking: it funded none of it");
    (paynow.Usable, paynow.BookingReserve).Should().Be((0m, 10m), "the booking was funded by the PayNow money the wallet held");
  }

  // Owner ruling #A: a late credit paid at T0 BEFORE a spend at T1 but credited at T2 AFTER it must leave the
  // card-refusal PayNow allowance exactly where an undated (credited-now) deposit leaves it.
  [LocalPostgresFact]
  public async Task A_backdated_credit_never_revives_a_card_refusal_PayNow_allowance_drained_by_an_earlier_spend()
  {
    async Task<(decimal Allowance, decimal Naive)> Scenario(bool backdated)
    {
      var now = DateTime.UtcNow;
      var proven = now.AddHours(-3);
      var spentAt = now.AddHours(-1);
      var withdrawal = Guid.NewGuid();
      // legacy flow (pieces off, as on production): S$50 the card refused came back at `proven`, then a S$50
      // booking spent it at `spentAt`; the wallet holds 0 usable, 50 in the booking reserve
      var rig = await NewRig(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(10), usable: 0m, bookingReserve: 50m);
      await using (var seed = postgres.Context())
      {
        seed.Transactions.Add(new TransactionData
        {
          Id = Guid.NewGuid(), WalletId = rig.Wallet, CreatedAt = proven, WithdrawalId = withdrawal, Name = "Withdrawal rejected",
          Description = "synthetic", Amount = 50m, TransactionType = (short)TransactionType.WithdrawRejected,
          From = Accounts.WithdrawReserve.DisplayName, To = Accounts.Usable.DisplayName,
        });
        seed.Transactions.Add(new TransactionData
        {
          Id = Guid.NewGuid(), WalletId = rig.Wallet, CreatedAt = spentAt, Name = "Booking", Description = "synthetic",
          Amount = 50m, TransactionType = (short)TransactionType.BookingRequest,
          From = Accounts.Usable.DisplayName, To = Accounts.BookingReserve.DisplayName,
        });
        await seed.SaveChangesAsync();
      }
      // a S$100 top-up paid at T0 = 2h ago (before the spend), credited now (after it); S$1 deposit fee
      Paid(rig, backdated ? now.AddHours(-2) : null, amount: 100m);
      await Sync(rig, pieces: false, fee: 1m);

      var refusal = new CardRefundRefusal
      {
        Id = Guid.NewGuid(), PaymentIntentId = "int_refused", PaymentId = Guid.NewGuid(), WalletId = rig.Wallet,
        WithdrawalId = withdrawal, FragmentId = Guid.NewGuid(), Amount = 50m, ReturnedAmount = 50m,
        GatewayRefundId = "rfd_refused", ProvenAt = proven, Source = CardRefundRefusalSource.Auto,
      };
      await using var db = postgres.Context();
      var usableNow = (await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == rig.Wallet)).Usable;
      usableNow.Should().Be(99m);
      var moves = (await new CardRefundRefusalRepository(db, NullLogger<CardRefundRefusalRepository>.Instance)
        .ListUsableMoves(rig.Wallet, proven.AddHours(-1))).Get();
      var allowance = CardRefundRefusalRules.Allowance(usableNow, [refusal], moves, new Dictionary<Guid, decimal>());
      // what the walk would say if it ordered by the ledger date alone
      var naiveMoves = (await db.Transactions.AsNoTracking().Where(t => t.WalletId == rig.Wallet).OrderBy(t => t.CreatedAt).ToArrayAsync())
        .Select(t => new UsableMove(t.CreatedAt, t.From == Accounts.Usable.DisplayName ? -t.Amount : t.Amount, t.WithdrawalId,
          (TransactionType)t.TransactionType)).ToList();
      var naive = CardRefundRefusalRules.Allowance(usableNow, [refusal], naiveMoves, new Dictionary<Guid, decimal>());
      return (allowance, naive);
    }

    var undated = await Scenario(backdated: false);
    var backdated = await Scenario(backdated: true);

    undated.Allowance.Should().Be(0m, "the spend drained the refused money; a later deposit never restores the allowance");
    backdated.Allowance.Should().Be(undated.Allowance, "a backdated deposit is placed at its credit time in the walk");
    backdated.Naive.Should().Be(50m, "ordering by the ledger date alone WOULD revive it (what the credit-time rule prevents)");
  }
}
