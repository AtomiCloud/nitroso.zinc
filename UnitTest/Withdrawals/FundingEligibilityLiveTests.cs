using App.Modules.Payments.Data;
using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Payment;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Review 2026-12-18 #2, #3, #6 on real Postgres: the REAL leg / pieces services and every real repository
// (wallet FOR UPDATE, pieces snapshot, legs, refunds, the new funding-loss ledger, the payment-method
// backfill write). Interleavings are forced with row locks held on a separate connection and observed through
// pg_stat_activity, never with sleeps. Opt-in with ZINC_TEST_POSTGRES_BIN; synthetic rows only, no gateway.
public class FundingEligibilityLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private static readonly WithdrawalSettingsRecord CardRefundsOff = new() { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };

  private async Task<WithdrawablePiece> Piece(Rig rig, Guid lot)
  {
    var (_, pieces, db) = rig.Build();
    await using var _ = db;
    return (await pieces.Pieces(rig.User, true)).Get().Pieces.Single(p => p.LotId == lot);
  }

  // waits until `count` other sessions are blocked on a lock whose query matches `like`
  private async Task WaitForLockWaiters(int count, string like)
  {
    await using var db = pg.Context();
    await using var monitor = new NpgsqlConnection(db.Database.GetConnectionString());
    await monitor.OpenAsync();
    for (var i = 0; i < 600; i++)
    {
      await using var cmd = new NpgsqlCommand(
        "SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock' AND query ILIKE @q", monitor);
      cmd.Parameters.AddWithValue("q", like);
      if ((int)(await cmd.ExecuteScalarAsync())! >= count) return;
      await Task.Delay(25);
    }
    throw new TimeoutException($"expected {count} session(s) waiting on a lock for '{like}'");
  }

  private async Task<NpgsqlConnection> Open()
  {
    await using var db = pg.Context();
    var c = new NpgsqlConnection(db.Database.GetConnectionString());
    await c.OpenAsync();
    return c;
  }

  private static async Task Exec(NpgsqlConnection c, string sql, NpgsqlTransaction? tx = null, params (string Name, object Value)[] args)
  {
    await using var cmd = new NpgsqlCommand(sql, c, tx);
    foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
    await cmd.ExecuteNonQueryAsync();
  }

  // ------------------------------------------------------------------ #2

  [LocalPostgresFact]
  public async Task F2_live_card_money_with_no_gateway_fact_is_neither_quoted_nor_reserved_as_paynow()
  {
    var rig = await NewRig();
    var card = await rig.Card(100m);
    rig.Unread.Add(card.Intent!);

    var piece = await Piece(rig, card.Lot);
    (piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason).Should().Be((0m, 100m, PieceReason.FundingUnverified));
    var (svc, pieces, db) = rig.Build();
    await using (db)
    {
      var quote = await pieces.Quote(rig.User, [new QuotePick(card.Lot, 100m)], true);
      quote.FailureOrDefault().Should().BeOfType<Domain.Exceptions.WithdrawalPiecesException>()
        .Which.Code.Should().Be(PiecesProblem.PieceNotWithdrawable);
      var created = await svc.Create(rig.User, new CreatePiecesWithdrawal([new QuotePick(card.Lot, 100m)], "none", "TAN AH KOW", "+65 9123 4567", Guid.NewGuid()));
      created.IsFailure().Should().BeTrue();
    }
    (await kit.Books(rig.Wallet)).Wallet.WithdrawReserve.Should().Be(0m);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task F2_live_approve_does_not_vouch_for_a_card_funded_paynow_leg_it_could_not_check()
  {
    var rig = await NewRig();
    rig.Settings = CardRefundsOff; // the card piece legitimately goes PayNow, but it is card money
    var card = await rig.Card(50m);
    var p = await rig.Create((card, 50m));
    p.Legs.Single().Rail.Should().Be(WithdrawalLegRail.PayNow);

    rig.Unread.Add(card.Intent!);
    Code(await rig.Approve(p.Id)).Should().Be("sync_unverified");
    (await rig.Read(p.Id)).Legs.Single().Verified.Should().BeFalse();
    await rig.Do(s => s.Sync(p.Id)); // the admin re-sync still cannot read it: still not verified
    (await rig.Read(p.Id)).Legs.Single().Verified.Should().BeFalse();
    rig.Gateway.PayoutCalls.Should().BeEmpty();

    rig.Settings = new() { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    rig.Unread.Clear();
    Code(await rig.Approve(p.Id)).Should().Be("leg_rail_changed"); // the card rail is open again: re-quote
    (await rig.Read(p.Id)).Legs.Single().RailChangedReason.Should().Be(PieceReason.CardRailAvailable);
    rig.Gateway.PayoutCalls.Should().BeEmpty();

    rig.Settings = CardRefundsOff;
    await rig.ApproveOk(p.Id);
    rig.Gateway.PayoutCalls.Should().ContainSingle();
    await kit.AssertInvariant(rig.Wallet);
  }

  // ------------------------------------------------------------------ #3 (a)

  [LocalPostgresFact]
  public async Task F3_live_card_money_refunded_on_the_dashboard_is_quarantined_and_its_pending_paynow_leg_refused()
  {
    var rig = await NewRig();
    rig.Settings = CardRefundsOff;
    var card = await rig.Card(80m);
    var p = await rig.Create((card, 50m));
    rig.External[card.Intent!] = 80m; // support refunds the whole deposit by hand

    Code(await rig.Approve(p.Id)).Should().Be("leg_rail_changed");
    (await rig.Read(p.Id)).Legs.Single().RailChangedReason.Should().Be(PieceReason.FundingReversed);
    var rest = await Piece(rig, card.Lot);
    (rest.PayNowAmount, rest.BlockedAmount, rest.BlockedReason).Should().Be((0m, 30m, PieceReason.FundingReversed));
    rig.Gateway.PayoutCalls.Should().BeEmpty();
    await kit.AssertInvariant(rig.Wallet);
  }

  // ------------------------------------------------------------------ #3 (b)

  private FundingLossRepository Losses(App.StartUp.Database.MainDbContext db) => new(db, NullLogger<FundingLossRepository>.Instance);

  private static FundingLossObservation Refund(string id, string intent, string status) => new() {
    Kind = FundingLossKind.Refund, GatewayObjectId = id, PaymentIntentId = intent, Amount = 40m, Currency = "SGD",
    Status = status, EventName = $"refund.{status.ToLowerInvariant()}", EventId = $"evt_{Guid.NewGuid():N}", ObservedAt = DateTime.UtcNow,
  };

  [LocalPostgresFact]
  public async Task F3_live_a_foreign_refund_is_recorded_once_under_concurrent_redelivery_and_freezes_the_wallet()
  {
    var rig = await NewRig();
    var card = await rig.Card(40m);
    var payNow = await rig.PayNow(10m);
    var p = await rig.Create((payNow, 10m)); // pending before the loss arrives
    var objectId = $"rfd_manual_{Guid.NewGuid():N}";

    // Interleave: a first delivery's row is inserted but not committed; two redeliveries race behind it
    await using var holder = await Open();
    await using (var tx = await holder.BeginTransactionAsync())
    {
      await Exec(holder, @"INSERT INTO ""FundingLosses"" (""Id"",""Kind"",""GatewayObjectId"",""PaymentIntentId"",""Amount"",""Currency"",""Status"",""LastEventName"",""FirstSeenAt"",""LastSeenAt"",""Freezes"")
        VALUES (@id, 0, @obj, @intent, 40, 'SGD', 'RECEIVED', 'refund.received', now(), now(), true)", tx,
        ("id", Guid.NewGuid()), ("obj", objectId), ("intent", card.Intent!));
      var a = Task.Run(async () => { await using var db = pg.Context(); return await Losses(db).Record(Refund(objectId, card.Intent!, "SETTLED")); });
      var b = Task.Run(async () => { await using var db = pg.Context(); return await Losses(db).Record(Refund(objectId, card.Intent!, "RECEIVED")); });
      await WaitForLockWaiters(2, "%FundingLosses%");
      await tx.CommitAsync();
      var results = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(30));
      foreach (var r in results) r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    }

    await using (var db = pg.Context())
    {
      var rows = await db.FundingLosses.AsNoTracking().Where(x => x.GatewayObjectId == objectId).ToArrayAsync();
      var row = rows.Should().ContainSingle().Subject;
      (row.Status, row.Freezes, row.ResolvedAt).Should().Be(("SETTLED", true, (DateTime?)null), "a terminal status is never undone by a late RECEIVED");
      // the first (raw) delivery had no wallet; a redelivery bound it to the deposit's wallet
      (row.WalletId, row.PaymentId).Should().Be(((Guid?)rig.Wallet, card.Payment));
      (await Losses(db).IsWalletFrozen(rig.Wallet)).Get().Should().BeTrue();
    }

    // the wallet is frozen everywhere: nothing quoted, nothing approved
    (await Piece(rig, card.Lot)).Should().Match<WithdrawablePiece>(x => x.BlockedReason == PieceReason.FundingFrozen && x.CardAmount == 0m && x.PayNowAmount == 0m);
    Code(await rig.Approve(p.Id)).Should().Be(PieceReason.FundingFrozen);
    rig.Gateway.PayoutCalls.Should().BeEmpty();

    // an admin resolves it: money may move again
    await using (var db = pg.Context())
    {
      var id = await db.FundingLosses.Where(x => x.GatewayObjectId == objectId).Select(x => x.Id).SingleAsync();
      (await Losses(db).Resolve(id, "admin-1", "debited by hand")).Get()!.Active.Should().BeFalse();
    }
    await rig.ApproveOk(p.Id);
    rig.Gateway.PayoutCalls.Should().ContainSingle();
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task F3_live_unbound_losses_freeze_by_intent_reconciled_refunds_do_not_and_resolve_waits_for_the_row_lock()
  {
    var rig = await NewRig();
    var card = await rig.Card(40m);
    var payNow = await rig.PayNow(10m);
    var withdrawal = await rig.Create((payNow, 10m));

    // a dispute recorded before its deposit row was found: bound to no wallet, still freezes it by intent
    var unbound = Guid.NewGuid();
    await using (var c = await Open())
      await Exec(c, @"INSERT INTO ""FundingLosses"" (""Id"",""Kind"",""GatewayObjectId"",""PaymentIntentId"",""Amount"",""Currency"",""Status"",""LastEventName"",""FirstSeenAt"",""LastSeenAt"",""Freezes"")
        VALUES (@id, 1, @obj, @intent, 40, 'SGD', 'REQUIRES_RESPONSE', 'payment_dispute.requires_response', now(), now(), true)", null,
        ("id", unbound), ("obj", $"dsp_{Guid.NewGuid():N}"), ("intent", card.Intent!));
    await using (var db = pg.Context())
      (await Losses(db).IsWalletFrozen(rig.Wallet)).Get().Should().BeTrue();

    // resolving takes the row lock: it waits for a concurrent redelivery holding the row, never overwrites it
    await using (var holder = await Open())
    await using (var tx = await holder.BeginTransactionAsync())
    {
      await Exec(holder, @"SELECT 1 FROM ""FundingLosses"" WHERE ""Id"" = @id FOR UPDATE", tx, ("id", unbound));
      var resolve = Task.Run(async () => { await using var db = pg.Context(); return await Losses(db).Resolve(unbound, "admin-1", "won, closed"); });
      await WaitForLockWaiters(1, "%FundingLosses%");
      resolve.IsCompleted.Should().BeFalse();
      await tx.CommitAsync();
      (await resolve.WaitAsync(TimeSpan.FromSeconds(30))).Get()!.Active.Should().BeFalse();
    }
    await using (var db = pg.Context())
      (await Losses(db).IsWalletFrozen(rig.Wallet)).Get().Should().BeFalse();

    // a refund made by hand that ops later reconciled to a withdrawal (a zinc fragment carries its id) is no loss
    var refundId = $"rfd_{Guid.NewGuid():N}"[..30];
    await using (var db = pg.Context())
      (await Losses(db).Record(Refund(refundId, card.Intent!, "SETTLED"))).Get().Active.Should().BeTrue();
    await using (var db = pg.Context())
      (await Losses(db).IsWalletFrozen(rig.Wallet)).Get().Should().BeTrue();
    WithdrawalRefundData Recon(decimal amount, string intent, RefundFragmentStatus status, string tag) => new() {
      Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Status = (byte)status, Amount = amount,
      PaymentIntentId = intent, AirwallexRefundId = refundId, RequestId = $"{withdrawal.Id}-recon-{tag}",
      WithdrawalId = withdrawal.Id, PaymentId = card.Payment!.Value, SettledAt = DateTime.UtcNow,
    };
    // contradictory evidence never lifts the freeze: another amount, another intent, or a failed fragment
    foreach (var (bad, tag) in new[] {
      (Recon(10m, card.Intent!, RefundFragmentStatus.Settled, "a"), "amount"),
      (Recon(40m, "int_someone_else", RefundFragmentStatus.Settled, "b"), "intent"),
      (Recon(40m, card.Intent!, RefundFragmentStatus.Failed, "c"), "failed"),
    })
    {
      await using var db = pg.Context();
      db.WithdrawalRefunds.Add(bad);
      await db.SaveChangesAsync();
      (await Losses(db).IsWalletFrozen(rig.Wallet)).Get().Should().BeTrue($"a fragment with the wrong {tag} explains nothing");
    }
    // the refund ops reconciled to the withdrawal it fulfilled: same refund id, intent and amount (40)
    await using (var db = pg.Context())
    {
      db.WithdrawalRefunds.Add(Recon(40m, card.Intent!, RefundFragmentStatus.Settled, "ok"));
      await db.SaveChangesAsync();
      (await Losses(db).IsWalletFrozen(rig.Wallet)).Get().Should().BeFalse();
    }
  }

  // ------------------------------------------------------------------ #6

  // a card deposit credited while its method was unknown: method null, lot Unknown, pieces active (v1)
  private async Task<LegLiveKit.Fund> UnknownCard(Rig rig, decimal amount)
  {
    var fund = await rig.Card(amount);
    await using var db = pg.Context();
    await db.Payments.Where(x => x.Id == fund.Payment).ExecuteUpdateAsync(s => s
      .SetProperty(x => x.Method, (string?)null).SetProperty(x => x.CardBrand, (string?)null)
      .SetProperty(x => x.CardLast4, (string?)null).SetProperty(x => x.CardFingerprint, (string?)null));
    await db.WalletLots.Where(l => l.Id == fund.Lot).ExecuteUpdateAsync(s => s.SetProperty(l => l.Source, (short)LotSource.Unknown));
    (await db.Wallets.Where(w => w.Id == rig.Wallet).Select(w => w.PiecesVersion).SingleAsync()).Should().BeGreaterThanOrEqualTo(1);
    return fund;
  }

  private PaymentRepository Payments(App.StartUp.Database.MainDbContext db) => new(db, NullLogger<PaymentRepository>.Instance);
  private static readonly CapturedMethod Visa = new("card", "visa", "4242", "fp_live");

  [LocalPostgresFact]
  public async Task F6_live_unknown_funding_is_blocked_then_the_backfill_reclassifies_its_active_lot_under_the_wallet_lock()
  {
    var rig = await NewRig();
    var fund = await UnknownCard(rig, 40m);
    var before = await Piece(rig, fund.Lot);
    (before.Source, before.PayNowAmount, before.BlockedAmount, before.BlockedReason).Should().Be((LotSource.Unknown, 0m, 40m, PieceReason.UnknownSource));

    // Interleave: a money path holds the wallet row lock; the backfill must wait for it (same order as the credit)
    await using var holder = await Open();
    await using var tx = await holder.BeginTransactionAsync();
    await Exec(holder, @"SELECT 1 FROM ""Wallets"" WHERE ""Id"" = @w FOR UPDATE", tx, ("w", rig.Wallet));
    var backfill = Task.Run(async () => { await using var db = pg.Context(); return await Payments(db).WriteMethodIfNull(fund.Payment!.Value, fund.Intent!, Visa); });
    await WaitForLockWaiters(1, "%Wallets%");
    await using (var read = new NpgsqlCommand(@"SELECT ""Source"" FROM ""WalletLots"" WHERE ""Id"" = @l", holder, tx))
    {
      read.Parameters.AddWithValue("l", fund.Lot);
      ((short)(await read.ExecuteScalarAsync())!).Should().Be((short)LotSource.Unknown, "the lock holder never sees a half-written reclassification");
    }
    await tx.CommitAsync();
    var written = await backfill.WaitAsync(TimeSpan.FromSeconds(30));
    written.Get().Written.Should().BeTrue();

    await using (var db = pg.Context())
      (await db.WalletLots.Where(l => l.Id == fund.Lot).Select(l => l.Source).SingleAsync()).Should().Be((short)LotSource.Card);
    var after = await Piece(rig, fund.Lot);
    (after.Source, after.CardAmount, after.PayNowAmount).Should().Be((LotSource.Card, 40m, 0m));
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task F6_live_a_money_path_holding_an_older_snapshot_conflicts_with_the_reclassification()
  {
    var rig = await NewRig();
    var fund = await UnknownCard(rig, 25m);
    await using var stale = await Open();
    await using var tx = await stale.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
    await Exec(stale, @"SELECT ""Source"" FROM ""WalletLots"" WHERE ""WalletId"" = @w", tx, ("w", rig.Wallet)); // snapshot: Unknown

    await using (var db = pg.Context())
      (await Payments(db).WriteMethodIfNull(fund.Payment!.Value, fund.Intent!, Visa)).Get().Written.Should().BeTrue();

    var locking = async () => await Exec(stale, @"SELECT 1 FROM ""Wallets"" WHERE ""Id"" = @w FOR UPDATE", tx, ("w", rig.Wallet));
    (await locking.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("40001",
      "the backfill moved the wallet tuple, so the stale snapshot must retry instead of acting on the old class");
  }

  [LocalPostgresFact]
  public async Task F6_live_a_lot_left_unknown_by_an_earlier_backfill_follows_its_payments_method()
  {
    var rig = await NewRig();
    var fund = await UnknownCard(rig, 30m);
    // the method was backfilled BEFORE this fix: the payment says card, the active lot still says Unknown
    await using (var db = pg.Context())
      await db.Payments.Where(x => x.Id == fund.Payment).ExecuteUpdateAsync(s => s.SetProperty(x => x.Method, "card"));

    var piece = await Piece(rig, fund.Lot);
    (piece.Source, piece.CardAmount, piece.PayNowAmount, piece.BlockedAmount).Should().Be((LotSource.Card, 30m, 0m, 0m));

    // a lot whose stored class contradicts the known method is not trusted
    await using (var db = pg.Context())
      await db.Payments.Where(x => x.Id == fund.Payment).ExecuteUpdateAsync(s => s.SetProperty(x => x.Method, "pay_now"));
    await using (var db = pg.Context())
      await db.WalletLots.Where(l => l.Id == fund.Lot).ExecuteUpdateAsync(s => s.SetProperty(l => l.Source, (short)LotSource.Card));
    var conflicted = await Piece(rig, fund.Lot);
    (conflicted.Source, conflicted.PayNowAmount, conflicted.BlockedReason).Should().Be((LotSource.Unknown, 0m, PieceReason.UnknownSource));
  }

  // ------------------------------------------------------------------ #6 an intent the gateway lost

  // Backdates a lot (the pieces carry their own CreatedAt; the ledger keeps its own)
  private async Task Age(Guid lot, int days)
  {
    await using var raw = pg.Context();
    await raw.Database.ExecuteSqlInterpolatedAsync(
      $"UPDATE \"WalletLots\" SET \"CreatedAt\" = {DateTime.UtcNow.AddDays(-days)} WHERE \"Id\" = {lot}");
  }

  [LocalPostgresFact]
  public async Task F6_live_unknown_funding_past_the_card_window_is_listed_quoted_created_and_paid_by_paynow()
  {
    // Night 2 rehearsal: top-ups whose Airwallex intent answers 404 stay Method NULL for good (Unknown pieces)
    var rig = await NewRig();
    var lost = await UnknownCard(rig, 40m);
    var payNow = await rig.PayNow(10m);
    await Age(lost.Lot, 200);
    rig.Unread.Add(lost.Intent!); // the gateway cannot answer for this intent (404): nothing may depend on it

    var piece = await Piece(rig, lost.Lot);
    (piece.Source, piece.PayNowAmount, piece.PayNowReason, piece.BlockedAmount).Should().Be((LotSource.Unknown, 40m, PieceReason.UnknownSource, 0m));
    var view = await rig.Sources();
    var row = view.Sources.Single(s => s.Key == WithdrawalSource.PayNowKey);
    (row.Available, row.Reasons).Should().BeEquivalentTo((50m, new[] { PieceReason.PayNowDeposit, PieceReason.UnknownSource }));
    view.AllCards!.Available.Should().Be(0m);

    var p = await rig.CreateSource(WithdrawalSource.PayNowKey, 50m);
    var leg = (await rig.Read(p.Id)).Legs.Single();
    leg.Rail.Should().Be(WithdrawalLegRail.PayNow);
    leg.Slices.Select(s => (s.LotId, s.Source)).Should().BeEquivalentTo(new[] { (lost.Lot, LotSource.Unknown), (payNow.Lot, LotSource.PayNow) });

    await rig.ApproveOk(p.Id);
    rig.Gateway.PayoutCalls.Should().ContainSingle();
    (await rig.Read(p.Id)).Legs.Single().RailChangedReason.Should().BeNull();
    rig.Gateway.RefundCalls.Should().BeEmpty();
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task F6_live_young_unknown_funding_is_still_refused_and_card_promo_paynow_keep_their_rails()
  {
    var rig = await NewRig();
    var young = await UnknownCard(rig, 30m);
    await Age(young.Lot, 176); // one day short of the card window (177 days): could still be card money
    var card = await rig.Card(20m);
    var payNow = await rig.PayNow(10m);
    var promo = await kit.Deposit(rig.Wallet, 5m, LotSource.Promo);
    var oldCard = await rig.Card(7m);
    await Age(oldCard.Lot, 200);

    var y = await Piece(rig, young.Lot);
    (y.PayNowAmount, y.BlockedAmount, y.BlockedReason).Should().Be((0m, 30m, PieceReason.UnknownSource));
    (await Piece(rig, card.Lot)).Should().Match<WithdrawablePiece>(x => x.CardAmount == 20m && x.PayNowAmount == 0m);
    (await Piece(rig, payNow.Lot)).Should().Match<WithdrawablePiece>(x => x.PayNowAmount == 10m && x.PayNowReason == PieceReason.PayNowDeposit);
    (await Piece(rig, promo.Lot)).Should().Match<WithdrawablePiece>(x => x.BlockedAmount == 5m && x.BlockedReason == PieceReason.Promo);
    (await Piece(rig, oldCard.Lot)).Should().Match<WithdrawablePiece>(x => x.PayNowAmount == 7m && x.PayNowReason == PieceReason.TooOld);
    (await rig.Sources()).Sources.Single(s => s.Key == WithdrawalSource.PayNowKey).Available.Should().Be(17m);

    var (_, pieces, db) = rig.Build();
    await using (db)
      (await pieces.Quote(rig.User, [new QuotePick(young.Lot, 30m)], true)).FailureOrDefault()
        .Should().BeOfType<Domain.Exceptions.WithdrawalPiecesException>().Which.Code.Should().Be(PiecesProblem.PieceNotWithdrawable);

    // a PayNow leg reserved while the lot looked like PayNow money; its payment then turns out to be a card
    // payment: the stored class contradicts the method, so the lot reads as Unknown, and it is young: refused
    var p = await rig.Create((payNow, 10m));
    await using (var raw = pg.Context())
      await raw.Payments.Where(x => x.Id == payNow.Payment).ExecuteUpdateAsync(s => s.SetProperty(x => x.Method, "card"));
    Code(await rig.Approve(p.Id)).Should().Be("leg_rail_changed");
    (await rig.Read(p.Id)).Legs.Single().RailChangedReason.Should().Be(PieceReason.UnknownSource);
    rig.Gateway.PayoutCalls.Should().BeEmpty();
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task F6_live_the_backfill_never_relabels_a_lot_a_withdrawal_already_holds()
  {
    // an old Unknown piece is withdrawn by PayNow; a later backfill run then finds its method after all
    var rig = await NewRig();
    var lost = await UnknownCard(rig, 40m);
    await Age(lost.Lot, 200);
    rig.Unread.Add(lost.Intent!);
    var p = await rig.Create((lost, 20m)); // half of it: the rest stays on the piece
    (await rig.Read(p.Id)).Legs.Single().Slices.Single().Source.Should().Be(LotSource.Unknown);

    await using (var db = pg.Context())
      (await Payments(db).WriteMethodIfNull(lost.Payment!.Value, lost.Intent!, Visa)).Get().Written.Should().BeTrue();
    await using (var db = pg.Context())
      (await db.WalletLots.Where(l => l.Id == lost.Lot).Select(l => l.Source).SingleAsync())
        .Should().Be((short)LotSource.Unknown, "the withdrawal's slices recorded Unknown and must keep matching the stored lot");

    // reads follow the method: the rest of the piece reads as an old card piece (PayNow, its intent must back
    // it) and can still be reserved, although its new slice's class differs from the stored lot's
    rig.Unread.Clear();
    var rest = await Piece(rig, lost.Lot);
    (rest.Source, rest.PayNowAmount, rest.PayNowReason).Should().Be((LotSource.Card, 20m, PieceReason.TooOld));
    var second = await rig.Create((lost, 20m));
    (await rig.Read(second.Id)).Legs.Single().Slices.Single().Source.Should().Be(LotSource.Card);

    // both legs are judged as old card money and paid
    await rig.ApproveOk(p.Id);
    await rig.ApproveOk(second.Id);
    rig.Gateway.PayoutCalls.Should().HaveCount(2);
    rig.Gateway.RefundCalls.Should().BeEmpty();
    await kit.AssertInvariant(rig.Wallet);
  }
}
