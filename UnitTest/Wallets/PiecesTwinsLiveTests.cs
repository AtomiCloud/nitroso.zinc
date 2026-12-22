using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Audit;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using UnitTest.Admin;
using UnitTest.Withdrawals;

namespace UnitTest.Wallets;

// Twins rule on real PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN): the prod shapes it converts, the
// count's before/after, and the backfill over wallets a money operation already marked PiecesBroken
// (with pieces ON, any money operation on a refused wallet marks it, e.g. a classic withdrawal).
// Synthetic rows only.
public class PiecesTwinsLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  private const string Admin = "twins-admin";

  private static string User(Guid wallet) => $"d1-{wallet:N}";

  // the prod shape: two seats on one train at different prices, each with a S$2 priority fee from the
  // same top-up, one refunded with its fee; no Bookings rows (2024), so nothing says which fee came back
  private static LedgerReplayTests.Ledger FeeTwins(int seed, decimal topUp)
  {
    var l = new LedgerReplayTests.Ledger(seed);
    l.Deposit(topUp, "card");
    l.Add(TransactionType.BookingRequest, 5, D1Seed.Direction);
    l.Add(TransactionType.PriorityFee, 2, D1Seed.Direction);
    l.Add(TransactionType.BookingRequest, 7, D1Seed.Direction);
    l.Add(TransactionType.PriorityFee, 2, D1Seed.Direction);
    l.Add(TransactionType.BookingRefund, 5, D1Seed.Direction);
    l.Add(TransactionType.PriorityFee, 2, D1Seed.Direction, inflow: true);
    l.Add(TransactionType.BookingComplete, 7, D1Seed.Direction);
    return l;
  }

  private async Task<Guid> ClassicWithdrawal(Guid wallet, decimal amount)
  {
    await using var db = postgres.Context();
    var created = await PiecesD1FallbackLiveTests.Service(db, new LegGateway()).Create(User(wallet), PiecesD1FallbackLiveTests.PayNow(amount));
    created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
    created.Get().Flow.Should().Be(WithdrawalFlow.Legacy);
    return created.Get().Id;
  }

  private async Task Complete(Guid withdrawal)
  {
    await using var db = postgres.Context();
    var done = await PiecesD1FallbackLiveTests.Service(db, new LegGateway()).Complete(withdrawal, Admin, "paid by hand", new MemoryStream([1]));
    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
  }

  private static async Task MarkBroken(MainDbContext db, Guid wallet) =>
    await db.Wallets.Where(w => w.Id == wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.PiecesBroken, true));

  [LocalPostgresFact]
  public async Task Twins_convert_broken_wallets_wait_for_reactivation_and_a_final_withdrawal_and_everything_matches_to_the_cent()
  {
    await using var db = postgres.Context();
    var dir = D1Seed.Direction;
    db.Users.Add(new App.Modules.Users.Data.UserData { Id = Admin, Username = Admin });
    await db.SaveChangesAsync();

    // W1: the prod fee shape
    var w1 = FeeTwins(601, 20);
    await D1Seed.Wallet(db, w1);
    var feeBack = w1.Rows.Single(r => r.Type == TransactionType.PriorityFee && r.To == Accounts.Usable.DisplayName);
    // W2: two identical seats, no Bookings rows, one cancelled (the other still in reserve)
    var w2 = new LedgerReplayTests.Ledger(602);
    w2.Deposit(12, "card");
    w2.Deposit(5, "pay_now");
    w2.Add(TransactionType.BookingRequest, 4, dir);
    w2.Add(TransactionType.BookingRequest, 4, dir);
    w2.Add(TransactionType.BookingCancel, 4, dir);
    await D1Seed.Wallet(db, w2);
    // W3: both seats paid by card, but from different top-ups: still refused
    var w3 = new LedgerReplayTests.Ledger(603);
    w3.Deposit(10, "card");
    w3.Add(TransactionType.BookingRequest, 4, dir);
    w3.Add(TransactionType.Transfer, 6);
    w3.Deposit(10, "card");
    w3.Add(TransactionType.BookingRequest, 4, dir);
    w3.Add(TransactionType.BookingCancel, 4, dir);
    await D1Seed.Wallet(db, w3);
    // W4, W5: the fee shape, broken by an earlier money operation, then a classic withdrawal of S$5
    // (completed for W4, still pending for W5)
    var w4 = FeeTwins(604, 30);
    var w5 = FeeTwins(605, 30);
    await D1Seed.Wallet(db, w4);
    await D1Seed.Wallet(db, w5);
    await MarkBroken(db, w4.WalletId);
    await MarkBroken(db, w5.WalletId);

    // with pieces ON, a refused wallet withdraws the classic way and is marked PiecesBroken by it
    var w3Withdrawal = await ClassicWithdrawal(w3.WalletId, 5);
    (await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == w3.WalletId)).PiecesBroken.Should().BeTrue();
    await Complete(w3Withdrawal);
    await Complete(await ClassicWithdrawal(w4.WalletId, 5));
    var w5Withdrawal = await ClassicWithdrawal(w5.WalletId, 5);
    db.ChangeTracker.Clear();
    (await db.WalletLots.CountAsync()).Should().Be(0);

    // --- the read-only count: the replay before the twins rule refuses all five; this one converts four
    var count = await new WalletPiecesConversionCount(postgres.Context()).Run(pageSize: 2, earlier: ReplayRules.Bookings);
    count.Wallets.Should().Be(5);
    count.Before.Refused.Wallets.Should().Be(5);
    count.After.Convertible.Wallets.Should().Be(4);
    count.NewlyConvertible.Wallets.Should().Be(4);
    count.NewlyRefused.Wallets.Should().Be(0);
    count.ConvertibleViaIdentical.Wallets.Should().Be(4);
    count.TwinChoiceDiffers.Wallets.Should().Be(0);
    count.NewlyConvertibleBroken.Wallets.Should().Be(2);
    count.NewlyConvertibleOpenWithdrawal.Wallets.Should().Be(1);
    const string shape = "candidates 2; statuses NoBooking; ended none; compatible 0; own row 0; holdings same";
    count.ShapesBefore.Should().HaveCount(3);
    count.ShapesBefore[$"PriorityFee; {shape}; pieces same"]
      .Should().Be(new ShapeOutcome { Refused = Bucket(3, 3, 11 + 16 + 21), NowConvertible = Bucket(3, 3, 11 + 16 + 21) });
    count.ShapesBefore[$"BookingCancel; {shape}; pieces same"]
      .Should().Be(new ShapeOutcome { Refused = Bucket(1, 1, 17), NowConvertible = Bucket(1, 1, 17) });
    // W3: the same kind of money (card) on different pieces: not converted
    count.ShapesBefore[$"BookingCancel; {shape}; pieces different"]
      .Should().Be(new ShapeOutcome { Refused = Bucket(1, 1, 9), NowConvertible = new() });
    count.RefusedShapes.Keys.Should().Equal($"BookingCancel; {shape}; pieces different");
    // and with every wallet replayed (here: the same, nothing has pieces yet)
    (await new WalletPiecesConversionCount(postgres.Context()).Run(replayAll: true, earlier: ReplayRules.Bookings)).NewlyRefused.Wallets.Should().Be(0);
    // the proof pass changes none of these (no Bookings rows, so nothing to prove)
    var twins = await new WalletPiecesConversionCount(postgres.Context()).Run();
    (twins.Before.Convertible.Wallets, twins.ConvertibleViaProofs.Wallets, twins.AcceptedDiffers.Wallets).Should().Be((4, 0, 0));

    // --- the backfill, default: twins activate, broken wallets are skipped and nothing is written for them
    var runner = new WalletPiecesBackfill(db, AdminAuditKit.Log(db, new TestAuditActor()));
    string Status(WalletPiecesBackfillReport r, LedgerReplayTests.Ledger l) => r.Wallets.Single(x => x.WalletId == l.WalletId).Status;
    var dry = (await runner.Run(new())).Get();
    (Status(dry, w1), Status(dry, w2), Status(dry, w3), Status(dry, w4), Status(dry, w5))
      .Should().Be(("would-apply", "would-apply", "broken", "broken", "broken"));
    db.ChangeTracker.Clear();
    var applied = (await runner.Run(new() { DryRun = false })).Get();
    (Status(applied, w1), Status(applied, w2), Status(applied, w3), Status(applied, w4), Status(applied, w5))
      .Should().Be(("applied", "applied", "broken", "broken", "broken"));
    db.ChangeTracker.Clear();
    (await db.WalletLots.CountAsync(l => l.WalletId == w3.WalletId || l.WalletId == w4.WalletId || l.WalletId == w5.WalletId)).Should().Be(0);
    // a twin's lineage is unknown: no link persisted for the fee refund
    var back = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == feeBack.Id);
    (back.BookingId, back.ReversesTransactionId).Should().Be((null, null));

    // --- ReactivateBroken: W4 (its classic withdrawal is final) activates; W5 waits; W3 is still refused
    var reDry = (await runner.Run(new() { ReactivateBroken = true })).Get();
    (Status(reDry, w1), Status(reDry, w3), Status(reDry, w4), Status(reDry, w5))
      .Should().Be(("already-has-lots", "ambiguous", "would-reactivate", "broken-withdrawal-open"));
    db.ChangeTracker.Clear();
    var re = (await runner.Run(new() { DryRun = false, ReactivateBroken = true, WalletIds = [w3.WalletId, w4.WalletId, w5.WalletId] })).Get();
    (Status(re, w3), Status(re, w4), Status(re, w5)).Should().Be(("ambiguous", "reactivated", "broken-withdrawal-open"));
    db.ChangeTracker.Clear();
    // W5's classic withdrawal completes: now it reactivates too
    await Complete(w5Withdrawal);
    var later = (await runner.Run(new() { DryRun = false, ReactivateBroken = true, WalletIds = [w5.WalletId] })).Get();
    Status(later, w5).Should().Be("reactivated");
    db.ChangeTracker.Clear();

    // every activated wallet: pieces add up to the wallet to the cent, not broken, hydrates, and gets the
    // pieces form (not the classic one)
    foreach (var l in new[] { w1, w2, w4, w5 })
    {
      var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == l.WalletId);
      var lots = await db.WalletLots.AsNoTracking().Where(x => x.WalletId == l.WalletId).ToArrayAsync();
      (lots.Sum(x => x.Usable), lots.Sum(x => x.BookingReserve), lots.Sum(x => x.WithdrawReserve))
        .Should().Be((wallet.Usable, wallet.BookingReserve, wallet.WithdrawReserve));
      (wallet.PiecesVersion, wallet.PiecesBroken).Should().Be((1, false));
      (await new WalletPiecesFallback(db).LegacyWithdrawalAllowed(l.WalletId)).Get().Should().BeFalse();
    }
    // W4: 30 - 5 - 2 - 7 - 2 + 5 + 2 - 5 (withdrawn) = 16, all on its card piece
    var w4Lots = await db.WalletLots.AsNoTracking().Where(x => x.WalletId == w4.WalletId).ToArrayAsync();
    w4Lots.Should().ContainSingle().Which.Usable.Should().Be(16);
    (await db.WalletLots.CountAsync(l => l.WalletId == w3.WalletId)).Should().Be(0);
    (await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == w3.WalletId)).PiecesBroken.Should().BeTrue();
    // each reactivation is on the admin audit trail
    var audit = await AdminAuditKit.Rows(db, q => q.Where(a => a.Type == AdminAuditTypes.WalletPiecesBackfill));
    audit.Where(a => a.Outcome == "reactivated").Select(a => a.WalletId).Should().BeEquivalentTo(new Guid?[] { w4.WalletId, w5.WalletId });
    audit.Where(a => a.Outcome == "applied").Select(a => a.WalletId).Should().BeEquivalentTo(new Guid?[] { w1.WalletId, w2.WalletId });
  }

  private static ConversionBucket Bucket(int wallets, int withMoney, decimal money) =>
    new() { Wallets = wallets, WalletsWithMoney = withMoney, Money = money };
}

// Review S1: twins persist no link, so after activation the live hydrator attributes their unlinked
// closes from the persisted movements. It must not give one to a LIVE booking on another train that
// holds the same slices: that booking's next live operation would find no reserve and break the wallet.
public class PiecesTwinsHydrationLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  private static TransactionRecord Row(TransactionType type, string from, string to, Guid booking, Guid request) => new()
  {
    Name = "synthetic", Description = "synthetic", Type = type, Amount = 4, From = from, To = to,
    BookingId = booking, ReversesTransactionId = request,
  };

  // the live operation, the way BookingService settles a booking: the wallet move, then its ledger row
  private async Task Live(Guid wallet, Func<WalletRepository, Task<Result<Domain.Wallet.WalletPrincipal?>>> move, TransactionRecord row)
  {
    await using var op = postgres.Context();
    await using var tx = await op.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
    var wallets = new WalletRepository(op, Microsoft.Extensions.Logging.Abstractions.NullLogger<WalletRepository>.Instance,
      Microsoft.Extensions.Options.Options.Create(new App.StartUp.Options.AppOption { WalletPiecesEnabled = true }));
    (await move(wallets)).IsSuccess().Should().BeTrue();
    (await new App.Modules.Transactions.Data.TransactionRepository(op,
      Microsoft.Extensions.Logging.Abstractions.NullLogger<App.Modules.Transactions.Data.TransactionRepository>.Instance)
      .Create(wallet, row)).IsSuccess().Should().BeTrue();
    await tx.CommitAsync();
  }

  // Z: the OLDEST hold, on another train, same price and top-up, still Pending (live); X, Y: twins (no
  // Bookings rows), one cancelled by an unlinked legacy row
  private async Task<(LedgerReplayTests.Ledger L, LedgerRow Z, Guid Live)> Seed(MainDbContext db, int seed)
  {
    var l = new LedgerReplayTests.Ledger(seed);
    l.Deposit(20, "card");
    var z = l.Add(TransactionType.BookingRequest, 4, "Woodlands Checkpoint to JB Sentral");
    l.Add(TransactionType.BookingRequest, 4, D1Seed.Direction);
    l.Add(TransactionType.BookingRequest, 4, D1Seed.Direction);
    l.Add(TransactionType.BookingCancel, 4, D1Seed.Direction);
    var live = Guid.NewGuid();
    await D1Seed.Wallet(db, l, 0, new D1Seed.Booking(z, live, Domain.Booking.BookStatus.Pending));
    var run = (await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [l.WalletId] })).Get();
    run.Wallets.Single().Status.Should().Be("applied");
    db.ChangeTracker.Clear();
    return (l, z, live);
  }

  private static async Task Healthy(MainDbContext db, Guid id)
  {
    db.ChangeTracker.Clear();
    var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == id);
    var lots = await db.WalletLots.AsNoTracking().Where(x => x.WalletId == id).ToArrayAsync();
    wallet.PiecesBroken.Should().BeFalse("the hydrator must not give the twin's unlinked cancel to the live booking on another train");
    (lots.Sum(x => x.Usable), lots.Sum(x => x.BookingReserve)).Should().Be((wallet.Usable, wallet.BookingReserve));
  }

  [LocalPostgresFact]
  public async Task A_live_booking_on_another_train_is_cancelled_after_a_twin_activation_and_the_wallet_stays_healthy()
  {
    await using var db = postgres.Context();
    var (l, z, live) = await Seed(db, 9701);
    var cancel = Row(TransactionType.BookingCancel, Accounts.BookingReserve.DisplayName, Accounts.Usable.DisplayName, live, z.Id);
    await Live(l.WalletId, w => w.BookEnd(l.WalletId, 4, 0, new WalletMutation(cancel)), cancel);
    await Healthy(db, l.WalletId);
  }

  [LocalPostgresFact]
  public async Task A_live_booking_on_another_train_completes_then_terminates_after_a_twin_activation_and_the_wallet_stays_healthy()
  {
    await using var db = postgres.Context();
    var (l, z, live) = await Seed(db, 9702);
    var complete = Row(TransactionType.BookingComplete, Accounts.BookingReserve.DisplayName, Accounts.BunnyBooker.DisplayName, live, z.Id);
    await Live(l.WalletId, w => w.BookEnd(l.WalletId, 0, 4, new WalletMutation(complete)), complete);
    await Healthy(db, l.WalletId);
    var terminate = Row(TransactionType.BookingTerminated, Accounts.BunnyBooker.DisplayName, Accounts.Usable.DisplayName, live, z.Id) with { Amount = 2 };
    await Live(l.WalletId, w => w.Deposit(l.WalletId, 2, new WalletMutation(terminate)), terminate);
    await Healthy(db, l.WalletId);
  }

  // Z's Bookings row on Z's own train (the seed helper writes direction 0)
  private static Task OnTheOtherTrain(MainDbContext db, Guid booking) =>
    db.Bookings.Where(b => b.Id == booking).ExecuteUpdateAsync(s => s.SetProperty(b => b.Direction, 1));

  [LocalPostgresFact]
  public async Task A_twins_wallet_whose_unlinked_close_reads_back_as_a_live_booking_is_not_activated()
  {
    // the safety net's own case: X and Y's request rows are in an older text, so the refund is matched to Y
    // through the Bookings table (outcome), not by text, and stays unlinked (Y is a twin). The hydrator
    // cannot find a same-train hold by text and falls back to the oldest hold with the same slices: the
    // live Z. The read-back differs, so the wallet is refused instead of activated.
    await using var db = postgres.Context();
    var l = new LedgerReplayTests.Ledger(9703);
    l.Deposit(20, "card");
    var z = l.Add(TransactionType.BookingRequest, 4, "Woodlands Checkpoint to JB Sentral");
    var x = l.Add(TransactionType.BookingRequest, 4, "OLD TEXT");
    var y = l.Add(TransactionType.BookingRequest, 4, "OLD TEXT");
    l.Add(TransactionType.BookingCancel, 4, "OLD TEXT");
    l.Add(TransactionType.BookingRefund, 4, D1Seed.Direction);
    var live = Guid.NewGuid();
    await D1Seed.Wallet(db, l, 0,
      new D1Seed.Booking(z, live, Domain.Booking.BookStatus.Pending),
      new D1Seed.Booking(x, Guid.NewGuid(), Domain.Booking.BookStatus.Refunded),
      new D1Seed.Booking(y, Guid.NewGuid(), Domain.Booking.BookStatus.Refunded));
    await OnTheOtherTrain(db, live);
    var run = (await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [l.WalletId] })).Get();
    var wallet = run.Wallets.Single();
    wallet.Issues.Should().Contain(i => i.Reason == LedgerReplay.IdenticalReason);
    wallet.Issues.Should().Contain(i => i.Reason == LedgerReplay.OutcomeReason);
    wallet.Status.Should().Be("ambiguous");
    (await db.WalletLots.CountAsync(w => w.WalletId == l.WalletId)).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task A_live_bookings_fee_on_another_train_is_refunded_after_a_fee_twin_activation_and_the_wallet_stays_healthy()
  {
    // S1's fee variant: Z's own S$2 charge is the oldest with those slices; the twins' unlinked fee refund
    // must not be read back as Z's, or Z's live fee refund would find no charge
    await using var db = postgres.Context();
    var l = new LedgerReplayTests.Ledger(9704);
    l.Deposit(20, "card");
    var z = l.Add(TransactionType.BookingRequest, 4, "Woodlands Checkpoint to JB Sentral");
    var fee = l.Add(TransactionType.PriorityFee, 2, "Woodlands Checkpoint to JB Sentral");
    l.Add(TransactionType.PriorityFee, 2, D1Seed.Direction);
    l.Add(TransactionType.PriorityFee, 2, D1Seed.Direction);
    l.Add(TransactionType.PriorityFee, 2, D1Seed.Direction, inflow: true);
    var live = Guid.NewGuid();
    await D1Seed.Wallet(db, l, 0, new D1Seed.Booking(z, live, Domain.Booking.BookStatus.Pending, PriorityFee: 2));
    await OnTheOtherTrain(db, live);
    // the live code stamps the booking on its charge; the seed helper does not
    await db.Transactions.Where(t => t.Id == fee.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.BookingId, live));
    var run = (await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [l.WalletId] })).Get();
    run.Wallets.Single().Status.Should().Be("applied");
    db.ChangeTracker.Clear();
    var cancel = Row(TransactionType.BookingCancel, Accounts.BookingReserve.DisplayName, Accounts.Usable.DisplayName, live, z.Id);
    await Live(l.WalletId, w => w.BookEnd(l.WalletId, 4, 0, new WalletMutation(cancel)), cancel);
    var back = Row(TransactionType.PriorityFee, Accounts.PriorityFee.DisplayName, Accounts.Usable.DisplayName, live, fee.Id) with { Amount = 2 };
    await Live(l.WalletId, w => w.Deposit(l.WalletId, 2, new WalletMutation(back)), back);
    await Healthy(db, l.WalletId);
  }
}
