using App.Modules.Bookings.Data;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Audit;
using Domain.Booking;
using Domain.Timings;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Admin;
using static UnitTest.Wallets.PiecesProofLiveTests;

namespace UnitTest.Wallets;

// The proof pass on real PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN): the prod shapes it converts, the
// count's before/after, the backfill (and ReactivateBroken), and live money operations on the bookings whose
// lineage it proved. Bookings carry what the live code stores: direction 1 or 2, the passenger, CompletedAt,
// LastBuyingAt, PrioritizedAt. Synthetic rows only.
public class PiecesProofLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  internal const string Ann = "ANN TESTER", Ben = "BEN O'TEST";

  internal static async Task Seed(MainDbContext db, LedgerProofTests.Wallet w, bool broken = false)
  {
    var user = await D1Seed.Wallet(db, w.Ledger);
    foreach (var s in w.Seats.Where(s => !s.Deleted))
      db.Bookings.Add(new BookingData
      {
        Id = s.Id, UserId = user, TransactionId = s.Request.Id, CreatedAt = s.Request.CreatedAt, Status = (byte)s.Status,
        CompletedAt = s.Finished, LastBuyingAt = s.Buying, PrioritizedAt = s.Prioritized,
        Date = s.Record.Date, Time = s.Record.Time, Direction = s.Record.Direction.ToData(),
        Priority = s.Fee != null, PriorityFee = s.Fee,
        Passenger = new() { FullName = s.Record.Passenger.FullName, PassportNumber = "synthetic", Gender = 0, PassportExpiry = new(2030, 1, 1) },
      });
    if (broken) (await db.Wallets.SingleAsync(x => x.Id == w.Ledger.WalletId)).PiecesBroken = true;
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
  }

  // type A: two passengers on one train, each fee paid from its own top-up; the second is cancelled
  internal static LedgerProofTests.Wallet Fees(int seed, string second = Ben, bool stamped = true)
  {
    var w = new LedgerProofTests.Wallet(seed);
    w.Deposit(12);
    var a = w.Book(10, LedgerProofTests.Train(Ann));
    w.Prioritize(a, 2, stamped);
    w.Later(5).Deposit(12, "pay_now");
    var b = w.Later(15).Book(10, LedgerProofTests.Train(second));
    w.Prioritize(b, 2, stamped);
    w.Later(600).Cancel(b);
    return w;
  }

  // two seats of one train from two top-ups, bought one after the other, both cancelled after completion
  internal static LedgerProofTests.Wallet Purchases(int seed)
  {
    var w = new LedgerProofTests.Wallet(seed);
    w.Deposit(10);
    var a = w.Book(10, LedgerProofTests.Train(Ann, TrainDirection.JToW));
    w.Later(5).Deposit(10, "pay_now");
    var b = w.Book(10, LedgerProofTests.Train(Ben, TrainDirection.JToW));
    w.Later(3600).Buy(b);
    w.Later(8).Complete(b);
    w.Later(2).Buy(a);
    w.Later(8).Complete(a);
    w.Later(86400).Terminate(a);
    w.Later(60).Terminate(b);
    return w;
  }

  // two seats on two trains, both refunded as duplicates and put back by hand: the first is completed (what
  // the plain replay refuses), the second still waits
  internal static LedgerProofTests.Wallet Restored(int seed)
  {
    var w = new LedgerProofTests.Wallet(seed);
    w.Deposit(10, "pay_now");
    var s = w.Book(10, LedgerProofTests.Train(Ann));
    w.Later(9).Deposit(10);
    var open = w.Book(10, LedgerProofTests.Train(Ben, TrainDirection.JToW, day: 25));
    w.Later(3600).Duplicate(s);
    w.Later(60).Duplicate(open);
    w.Later(3600).Restore(s);
    w.Later(2).Restore(open);
    w.Later(60).Buy(s);
    w.Later(8).Complete(s);
    return w;
  }

  internal static LedgerProofTests.Wallet DeletedBooking(int seed)
  {
    var w = new LedgerProofTests.Wallet(seed);
    w.Deposit(10);
    var a = w.Book(10, LedgerProofTests.Train(Ann));
    w.Deposit(10, "pay_now");
    var gone = w.Later(3600).Book(10, LedgerProofTests.Train(Ann), deleted: true);
    w.Later(12).Cancel(gone);
    w.Later(3600).Complete(a);
    return w;
  }

  internal static async Task<WalletLotData[]> Healthy(MainDbContext db, Guid id)
  {
    db.ChangeTracker.Clear();
    var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == id);
    var lots = await db.WalletLots.AsNoTracking().Where(x => x.WalletId == id).ToArrayAsync();
    (wallet.PiecesVersion > 0, wallet.PiecesBroken).Should().Be((true, false));
    (lots.Sum(x => x.Usable), lots.Sum(x => x.BookingReserve), lots.Sum(x => x.WithdrawReserve))
      .Should().Be((wallet.Usable, wallet.BookingReserve, wallet.WithdrawReserve));
    (await new WalletPiecesFallback(db).LegacyWithdrawalAllowed(id)).Get().Should().BeFalse("it gets the pieces form");
    return lots;
  }

  [LocalPostgresFact]
  public async Task The_count_and_the_backfill_convert_the_proven_histories_and_persist_their_true_lineage()
  {
    await using var db = postgres.Context();
    var fees = Fees(801);
    var purchases = Purchases(802);
    var restored = Restored(803);
    var deleted = DeletedBooking(804);
    var broken = Fees(805);
    // one passenger twice, no prioritized stamps: nothing says whose fee came back
    var unclear = Fees(806, second: Ann, stamped: false);
    // accepted by every release: one seat, cancelled
    var plain = new LedgerProofTests.Wallet(807);
    plain.Deposit(10);
    plain.Cancel(plain.Book(10, LedgerProofTests.Train(Ann)));
    foreach (var w in new[] { fees, purchases, restored, deleted, unclear, plain }) await Seed(db, w);
    await Seed(db, broken, broken: true);
    var proven = new[] { fees, purchases, restored, deleted, broken };

    // --- the read-only count
    var count = await new WalletPiecesConversionCount(postgres.Context()).Run(pageSize: 3, replayAll: true);
    count.Wallets.Should().Be(7);
    count.Before.Refused.Wallets.Should().Be(6);
    count.NewlyConvertible.Wallets.Should().Be(5);
    count.ConvertibleViaProofs.Should().Be(count.NewlyConvertible);
    count.NewlyConvertibleBroken.Wallets.Should().Be(1);
    count.NewlyRefused.Wallets.Should().Be(0);
    count.AcceptedDiffers.Wallets.Should().Be(0);
    count.TwinChoiceDiffers.Wallets.Should().Be(0);
    count.ProvenBy.ToDictionary(p => p.Key, p => p.Value.Wallets).Should().Equal(new Dictionary<string, int>
    {
      [LedgerReplay.FeeProofReason] = 2, [LedgerReplay.PurchaseProofReason] = 1,
      [LedgerReplay.RestoredProofReason] = 1, [LedgerReplay.EliminationProofReason] = 1,
    });
    (await db.WalletLots.CountAsync()).Should().Be(0);

    // --- the backfill
    var runner = new WalletPiecesBackfill(db, AdminAuditKit.Log(db, new TestAuditActor()));
    string Status(WalletPiecesBackfillReport r, LedgerProofTests.Wallet w) => r.Wallets.Single(x => x.WalletId == w.Ledger.WalletId).Status;
    var dry = (await runner.Run(new() { ReactivateBroken = true })).Get();
    foreach (var w in new[] { fees, purchases, restored, deleted, plain }) Status(dry, w).Should().Be("would-apply");
    Status(dry, broken).Should().Be("would-reactivate");
    Status(dry, unclear).Should().Be("ambiguous");
    db.ChangeTracker.Clear();
    (await db.WalletLots.CountAsync()).Should().Be(0);
    var applied = (await runner.Run(new() { DryRun = false, ReactivateBroken = true })).Get();
    foreach (var w in new[] { fees, purchases, restored, deleted, plain }) Status(applied, w).Should().Be("applied");
    Status(applied, broken).Should().Be("reactivated");
    Status(applied, unclear).Should().Be("ambiguous");
    db.ChangeTracker.Clear();

    foreach (var w in proven)
    {
      var id = w.Ledger.WalletId;
      var lots = await Healthy(db, id);
      // what is stored is the true lineage: its pieces, its movements, and links that name what each row closed
      var real = w.Real();
      lots.Select(l => (l.Id, l.Usable, l.BookingReserve)).Should().BeEquivalentTo(real.State.Lots.Select(l => (l.Id, l.Usable, l.BookingReserve)));
      (await db.LotMovements.AsNoTracking().Where(m => m.Transaction.WalletId == id).ToArrayAsync())
        .Select(m => (m.TransactionId, m.LotId, m.Amount, m.FromContainer, m.ToContainer))
        .Should().BeEquivalentTo(real.Movements.Select(m => (m.TransactionId, m.LotId, m.Amount, (short?)m.From, (short?)m.To)));
      foreach (var t in await db.Transactions.AsNoTracking().Where(t => t.WalletId == id).ToArrayAsync())
      {
        if (!w.Truth.TryGetValue(t.Id, out var truth)) continue;
        (t.BookingId ?? truth.Booking).Should().Be(truth.Booking);
        (t.ReversesTransactionId ?? truth.Row).Should().Be(truth.Row);
      }
    }
    (await db.WalletLots.CountAsync(l => l.WalletId == unclear.Ledger.WalletId)).Should().Be(0);
    (await db.Transactions.CountAsync(t => t.WalletId == unclear.Ledger.WalletId && (t.BookingId != null || t.ReversesTransactionId != null))).Should().Be(0);
    var audit = await AdminAuditKit.Rows(db, q => q.Where(a => a.Type == AdminAuditTypes.WalletPiecesBackfill));
    audit.Where(a => a.Outcome == "reactivated").Select(a => a.WalletId).Should().Equal(broken.Ledger.WalletId);

    // a second run finds nothing left to do, and the stored links replay to the same pieces
    var again = (await runner.Run(new() { DryRun = false, ReactivateBroken = true })).Get();
    foreach (var w in proven) Status(again, w).Should().Be("already-has-lots");
    (await new WalletPiecesConversionCount(postgres.Context()).Run(replayAll: true)).After.Refused.Wallets.Should().Be(1);
  }
}

public class PiecesProofLiveOperationTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  // the live operation, the way BookingService settles a booking: the wallet move, then its ledger row
  private async Task Live(Guid wallet, Func<WalletRepository, Task<Result<WalletPrincipal?>>> move, TransactionRecord row)
  {
    await using var op = postgres.Context();
    await using var tx = await op.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
    var wallets = new WalletRepository(op, NullLogger<WalletRepository>.Instance, Options.Create(new AppOption { WalletPiecesEnabled = true }));
    (await move(wallets)).IsSuccess().Should().BeTrue();
    (await new TransactionRepository(op, NullLogger<TransactionRepository>.Instance).Create(wallet, row)).IsSuccess().Should().BeTrue();
    await tx.CommitAsync();
  }

  private static TransactionRecord Op(TransactionType type, Account from, Account to, decimal amount, Guid booking, Guid reverses) => new()
  {
    Name = "synthetic", Description = "synthetic", Type = type, Amount = amount, From = from.DisplayName, To = to.DisplayName,
    BookingId = booking, ReversesTransactionId = reverses,
  };

  private static async Task Activate(MainDbContext db, LedgerProofTests.Wallet w)
  {
    await Seed(db, w);
    var run = (await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [w.Ledger.WalletId] })).Get();
    run.Wallets.Single().Status.Should().Be("applied");
    db.ChangeTracker.Clear();
  }

  [LocalPostgresFact]
  public async Task A_proven_wallet_whose_row_reads_back_as_a_live_bookings_is_not_activated()
  {
    // the safety net (WalletPiecesReplay.HydrationAgrees): a live booking and a later one whose Bookings row is
    // gone, same train, same top-up, same amount. The proof pass gives the completion to the deleted one (the
    // live one is still waiting), but there is no booking id to store, so the live hydrator would read it back
    // as the older, live hold: its next cancel would find no money. Refused instead of activated.
    await using var db = postgres.Context();
    var w = new LedgerProofTests.Wallet(815);
    w.Deposit(20);
    w.Book(10, LedgerProofTests.Train(Ann));
    var gone = w.Later(60).Book(10, LedgerProofTests.Train(Ben), deleted: true);
    w.Later(60).Complete(gone);
    w.Proven().Proven.Should().BeTrue("the proof pass itself settles it");
    await Seed(db, w);
    var run = (await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [w.Ledger.WalletId] })).Get();
    var wallet = run.Wallets.Single();
    wallet.Issues.Should().Contain(i => i.Reason == LedgerReplay.EliminationProofReason);
    wallet.Status.Should().Be("ambiguous");
    (await db.WalletLots.CountAsync(l => l.WalletId == w.Ledger.WalletId)).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task A_restored_booking_is_cancelled_live_and_the_wallet_stays_healthy()
  {
    await using var db = postgres.Context();
    var w = Restored(811);
    await Activate(db, w);
    var (id, s) = (w.Ledger.WalletId, w.Seats[1]);
    // the live code names the booking and its ORIGINAL request row
    var cancel = Op(TransactionType.BookingCancel, Accounts.BookingReserve, Accounts.Usable, 10, s.Id, s.Request.Id);
    await Live(id, x => x.BookEnd(id, 10, 0, new WalletMutation(cancel)), cancel);
    (await Healthy(db, id)).Single(l => l.Source == (short)LotSource.Card).Usable.Should().Be(10);
  }

  [LocalPostgresFact]
  public async Task A_restored_booking_is_completed_live_then_terminated_and_the_wallet_stays_healthy()
  {
    await using var db = postgres.Context();
    var w = Restored(812);
    await Activate(db, w);
    var (id, s) = (w.Ledger.WalletId, w.Seats[1]);
    var complete = Op(TransactionType.BookingComplete, Accounts.BookingReserve, Accounts.BunnyBooker, 10, s.Id, s.Request.Id);
    await Live(id, x => x.BookEnd(id, 0, 10, new WalletMutation(complete)), complete);
    await Healthy(db, id);
    var terminate = Op(TransactionType.BookingTerminated, Accounts.BunnyBooker, Accounts.Usable, 5, s.Id, s.Request.Id);
    await Live(id, x => x.Deposit(id, 5, new WalletMutation(terminate)), terminate);
    (await Healthy(db, id)).Single(l => l.Source == (short)LotSource.Card).Usable.Should().Be(5);
  }

  [LocalPostgresFact]
  public async Task A_restored_booking_completed_before_the_activation_is_terminated_live()
  {
    await using var db = postgres.Context();
    var w = Restored(813);
    await Activate(db, w);
    var (id, s) = (w.Ledger.WalletId, w.Seats[0]);
    var terminate = Op(TransactionType.BookingTerminated, Accounts.BunnyBooker, Accounts.Usable, 5, s.Id, s.Request.Id);
    await Live(id, x => x.Deposit(id, 5, new WalletMutation(terminate)), terminate);
    (await Healthy(db, id)).Single(l => l.Source == (short)LotSource.PayNow).Usable.Should().Be(5);
  }

  [LocalPostgresFact]
  public async Task The_other_passengers_booking_is_cancelled_live_with_its_own_fee()
  {
    // the live cancel finds the fee charge by its booking: the proof pass stored it on the legacy charge row
    await using var db = postgres.Context();
    var w = Fees(814);
    await Activate(db, w);
    var (id, s) = (w.Ledger.WalletId, w.Seats[0]);
    var charge = await db.Transactions.AsNoTracking().SingleAsync(t => t.BookingId == s.Id && t.TransactionType == (short)TransactionType.PriorityFee);
    charge.Id.Should().Be(s.Charge!.Id);
    var cancel = Op(TransactionType.BookingCancel, Accounts.BookingReserve, Accounts.Usable, 10, s.Id, s.Request.Id);
    await Live(id, x => x.BookEnd(id, 10, 0, new WalletMutation(cancel)), cancel);
    var back = Op(TransactionType.PriorityFee, Accounts.PriorityFee, Accounts.Usable, 2, s.Id, charge.Id);
    await Live(id, x => x.Deposit(id, 2, new WalletMutation(back)), back);
    (await Healthy(db, id)).Select(l => (l.Source, l.Usable)).Should().BeEquivalentTo(new[] { ((short)LotSource.Card, 12m), ((short)LotSource.PayNow, 12m) });
  }
}
