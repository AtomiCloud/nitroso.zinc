using System.Text.Json;
using App.Modules.Bookings.Data;
using App.Modules.Payments.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace UnitTest.Wallets;

// D1 synthetic histories on real PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN), shaped like the prod
// wallets the replay used to refuse: legacy close rows with no BookingId, linked through the Bookings
// table. Synthetic rows only.
internal static class D1Seed
{
  public const string Direction = "JB Sentral to Woodlands Checkpoint";

  public sealed record Booking(LedgerRow Request, Guid Id, BookStatus Status, DateTime? CompletedAt = null, decimal? PriorityFee = null);

  // a wallet as the old code left it: no BookingId / ReversesTransactionId / WithdrawalId on any row,
  // the descriptions in TransactionGenerator's text ("at 5:00 AM"), payment methods backfilled
  public static async Task<string> Wallet(MainDbContext db, LedgerReplayTests.Ledger l, decimal usableOffBy = 0, params Booking[] bookings)
  {
    var user = $"d1-{l.WalletId:N}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData
    {
      Id = l.WalletId, UserId = user, Usable = l.Balance.Usable + usableOffBy,
      BookingReserve = l.Balance.BookingReserve, WithdrawReserve = l.Balance.WithdrawReserve,
    });
    foreach (var (id, source) in l.Payments)
      db.Payments.Add(new PaymentData
      {
        Id = id, WalletId = l.WalletId, CreatedAt = l.Rows[0].CreatedAt, LastUpdated = l.Rows[0].CreatedAt,
        ExternalReference = $"int_{id:N}", Gateway = "Airwallex", Currency = "SGD", Status = "SUCCEEDED", CapturedAmount = 0,
        Method = source.Source == LotSource.Card ? "card" : "pay_now",
        AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
      });
    foreach (var row in l.Rows)
      db.Transactions.Add(new()
      {
        Id = row.Id, WalletId = l.WalletId, CreatedAt = row.CreatedAt, Amount = row.Amount, TransactionType = (short)row.Type,
        From = row.From, To = row.To, Description = row.Description.Replace(" at 05:00 AM", " at 5:00 AM"), PaymentId = row.PaymentId,
      });
    foreach (var b in bookings)
      db.Bookings.Add(new BookingData
      {
        Id = b.Id, UserId = user, TransactionId = b.Request.Id, CreatedAt = b.Request.CreatedAt, Status = (byte)b.Status,
        CompletedAt = b.CompletedAt, Date = new(2026, 1, 1), Time = new(5, 0), Direction = 0,
        Priority = b.PriorityFee != null, PriorityFee = b.PriorityFee,
        Passenger = new() { FullName = "Synthetic", PassportNumber = "synthetic", Gender = 0, PassportExpiry = new(2030, 1, 1) },
      });
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    return user;
  }

  public static DateTime Soon(LedgerRow row) => row.CreatedAt.AddMilliseconds(40);

  // 2 seats, same train, same price; the second cancelled, the first still Pending (its money in reserve)
  public static async Task<(LedgerReplayTests.Ledger L, Guid Kept, Guid Cancelled, LedgerRow Cancel)> TwoSeatsOneCancelled(
    MainDbContext db, int seed, decimal usableOffBy = 0, bool withBookings = true)
  {
    var l = new LedgerReplayTests.Ledger(seed);
    l.Deposit(10, "card");
    l.Deposit(10, "pay_now");
    Guid kept = Guid.NewGuid(), cancelled = Guid.NewGuid();
    var r1 = l.Add(TransactionType.BookingRequest, 6, Direction);
    var r2 = l.Add(TransactionType.BookingRequest, 6, Direction);
    var cancel = l.Add(TransactionType.BookingCancel, 6, Direction);
    await Wallet(db, l, usableOffBy, withBookings
      ? [new(r1, kept, BookStatus.Pending), new(r2, cancelled, BookStatus.Cancelled, Soon(cancel))]
      : []);
    return (l, kept, cancelled, cancel);
  }
}

public class PiecesD1BackfillLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task The_count_and_the_backfill_convert_the_ambiguous_histories_and_still_refuse_the_unclear()
  {
    await using var db = postgres.Context();
    var dir = D1Seed.Direction;

    // W1: 2 seats same train same price, one cancelled
    var (L, Kept, Cancelled, Cancel) = await D1Seed.TwoSeatsOneCancelled(db, 301);

    // W2: refunds + priority fees: two prioritized seats, one refunded (fee back), one completed (fee kept)
    var l2 = new LedgerReplayTests.Ledger(302);
    l2.Deposit(20, "card");
    Guid refunded = Guid.NewGuid(), completed = Guid.NewGuid();
    var r21 = l2.Add(TransactionType.BookingRequest, 5, dir);
    l2.Add(TransactionType.PriorityFee, 1, dir);
    var r22 = l2.Add(TransactionType.BookingRequest, 5, dir);
    l2.Add(TransactionType.PriorityFee, 1, dir);
    var refund = l2.Add(TransactionType.BookingRefund, 5, dir);
    var feeBack = l2.Add(TransactionType.PriorityFee, 1, dir, inflow: true);
    var complete = l2.Add(TransactionType.BookingComplete, 5, dir);
    await D1Seed.Wallet(db, l2, 0,
      new(r21, refunded, BookStatus.Refunded, D1Seed.Soon(feeBack), 1), new(r22, completed, BookStatus.Completed, D1Seed.Soon(complete), 1));

    // W3: duplicates: a duplicate-passport refund and a completion of the same train and price
    var l3 = new LedgerReplayTests.Ledger(303);
    l3.Deposit(15, "pay_now");
    Guid dup = Guid.NewGuid(), ok = Guid.NewGuid();
    var r31 = l3.Add(TransactionType.BookingRequest, 6, dir);
    var r32 = l3.Add(TransactionType.BookingRequest, 6, dir);
    var dupRow = l3.Add(TransactionType.BookingDuplicate, 6, dir);
    var okRow = l3.Add(TransactionType.BookingComplete, 6, dir);
    await D1Seed.Wallet(db, l3, 0, new(r31, ok, BookStatus.Completed, D1Seed.Soon(okRow)), new(r32, dup, BookStatus.Duplicate, D1Seed.Soon(dupRow)));

    // W4: interchangeable: both seats cancelled, no end time recorded (old rows)
    var l4 = new LedgerReplayTests.Ledger(304);
    l4.Deposit(12, "card");
    Guid i1 = Guid.NewGuid(), i2 = Guid.NewGuid();
    var r41 = l4.Add(TransactionType.BookingRequest, 4, dir);
    var r42 = l4.Add(TransactionType.BookingRequest, 4, dir);
    var c41 = l4.Add(TransactionType.BookingCancel, 4, dir);
    l4.Add(TransactionType.BookingCancel, 4, dir);
    await D1Seed.Wallet(db, l4, 0, new(r41, i1, BookStatus.Cancelled), new(r42, i2, BookStatus.Cancelled));

    // W5: like W1 but the wallet row is a cent off its ledger: never invented, still refused
    var w5 = await D1Seed.TwoSeatsOneCancelled(db, 305, usableOffBy: 0.01m);
    // W6: like W1 but its bookings are gone from the Bookings table: nothing to link with, still refused
    var w6 = await D1Seed.TwoSeatsOneCancelled(db, 306, withBookings: false);

    // --- the read-only count: before (the previous release's replay, which has D1 already: the proof
    // pass changes none of these) vs after, and it writes nothing
    var count = await new WalletPiecesConversionCount(postgres.Context()).Run(pageSize: 4);
    count.Wallets.Should().Be(6);
    count.Before.Convertible.Wallets.Should().Be(4);
    count.Before.Refused.Wallets.Should().Be(2);
    count.After.Convertible.Wallets.Should().Be(4);
    count.After.Convertible.Money.Should().Be(new[] { L, l2, l3, l4 }.Sum(l => l.Balance.Usable + l.Balance.BookingReserve));
    count.NewlyConvertible.Wallets.Should().Be(0);
    count.ConvertibleViaIdentical.Wallets.Should().Be(0);
    count.NewlyRefused.Wallets.Should().Be(0);
    count.AcceptedDiffers.Wallets.Should().Be(0);
    count.ConvertibleViaInterchangeable.Wallets.Should().Be(1);
    count.After.RefusedByReason.Keys.Should().BeEquivalentTo(
      ["mismatch: usable", "lineage: Ambiguous booking key and amount"]);
    // the lineage-refused wallet (W6) is grouped by its shape: counts and enum words only
    count.RefusedShapes.Should().ContainSingle().Which.Key.Should().Be(
      "BookingCancel; candidates 2; statuses NoBooking; ended none; compatible 0; own row 0; holdings different; pieces different");
    count.After.RefusedByReason["mismatch: usable"].Money.Should().Be(w5.L.Balance.Usable + 0.01m + w5.L.Balance.BookingReserve);
    (await db.WalletLots.CountAsync()).Should().Be(0);
    (await db.Transactions.CountAsync(t => t.BookingId != null || t.ReversesTransactionId != null || t.WithdrawalId != null)).Should().Be(0);
    (await db.Wallets.CountAsync(w => w.PiecesVersion != 0 || w.PiecesBroken)).Should().Be(0);

    // --- the admin backfill: dry run, then apply
    var runner = new WalletPiecesBackfill(db, UnitTest.Admin.AdminAuditKit.Log(db, new UnitTest.Admin.TestAuditActor()));
    var dry = (await runner.Run(new())).SuccessOrDefault();
    string Status(WalletPiecesBackfillReport r, Guid w) => r.Wallets.Single(x => x.WalletId == w).Status;
    foreach (var w in new[] { L.WalletId, l2.WalletId, l3.WalletId, l4.WalletId }) Status(dry, w).Should().Be("would-apply");
    Status(dry, w5.L.WalletId).Should().Be("mismatch");
    Status(dry, w6.L.WalletId).Should().Be("ambiguous");
    db.ChangeTracker.Clear();
    var applied = (await runner.Run(new() { DryRun = false })).SuccessOrDefault();
    foreach (var w in new[] { L.WalletId, l2.WalletId, l3.WalletId, l4.WalletId }) Status(applied, w).Should().Be("applied");
    db.ChangeTracker.Clear();

    // the links persisted are the Bookings table's truth
    async Task<Guid?> BookingOf(Guid tx) => (await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == tx)).BookingId;
    (await BookingOf(Cancel.Id)).Should().Be(Cancelled);
    (await BookingOf(refund.Id)).Should().Be(refunded);
    (await BookingOf(feeBack.Id)).Should().BeNull("its charge was paired with a booking by order alone (no prioritized time): replayed, not persisted");
    (await BookingOf(complete.Id)).Should().Be(completed);
    (await BookingOf(dupRow.Id)).Should().Be(dup);
    (await BookingOf(okRow.Id)).Should().Be(ok);
    (await BookingOf(c41.Id)).Should().Be(i1, "interchangeable: FIFO");

    // every activated wallet's pieces add up to its numbers to the cent; the refused ones have none
    foreach (var l in new[] { L, l2, l3, l4 })
    {
      var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == l.WalletId);
      var lots = await db.WalletLots.AsNoTracking().Where(x => x.WalletId == l.WalletId).ToArrayAsync();
      (lots.Sum(x => x.Usable), lots.Sum(x => x.BookingReserve), lots.Sum(x => x.WithdrawReserve))
        .Should().Be((wallet.Usable, wallet.BookingReserve, wallet.WithdrawReserve));
      wallet.PiecesVersion.Should().Be(1);
    }
    (await db.WalletLots.CountAsync(x => x.WalletId == w5.L.WalletId || x.WalletId == w6.L.WalletId)).Should().Be(0);
    // W1: the Pending seat's 6 stay in reserve on the card piece it took
    var w1Lots = await db.WalletLots.AsNoTracking().Where(x => x.WalletId == L.WalletId).ToArrayAsync();
    w1Lots.Single(x => x.Source == (short)LotSource.Card).BookingReserve.Should().Be(6);
    w1Lots.Single(x => x.Source == (short)LotSource.PayNow).Usable.Should().Be(10);
  }
}
