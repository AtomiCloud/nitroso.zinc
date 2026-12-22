using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;


namespace UnitTest.Withdrawals;

// Z6b on real Postgres: create / cancel / reject / stale quote / same-piece race / feature-off
// through the real service and all real repositories (shared rig: WithdrawalLegLiveRig.cs).
public class WithdrawalLegLiveServiceTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Create_reserves_exact_picks_with_the_owner_example_fee_split_and_persists_the_legs()
  {
    var rig = await NewRig();
    var card = await rig.Card(30);
    var payNow = await rig.PayNow(26);
    var p = await rig.Create((card, 30), (payNow, 26));
    await kit.AssertInvariant(rig.Wallet);

    p.Legs.Select(l => (l.Rail, l.Gross, l.Fee, l.Net)).Should().Equal(
      (WithdrawalLegRail.Card, 30m, 0m, 30m), (WithdrawalLegRail.PayNow, 26m, 1.4m, 24.6m));
    p.Record.PayNowNumber.Should().Be("+65-91234567");
    p.Record.PayeeName.Should().Be("TAN AH KOW");
    var books = await kit.Books(rig.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((0m, 56m));
    books.Rows.Should().ContainSingle(t => t.TransactionType == (short)TransactionType.WithdrawRequest && t.Amount == 56);
    var read = await rig.Read(p.Id);
    read.Legs.SelectMany(l => l.Slices).Select(s => (s.LotId, s.Amount, s.Fee)).Should().BeEquivalentTo(
      new[] { (card.Lot, 30m, 0m), (payNow.Lot, 26m, 1.4m) });
    read.Legs.Single(l => l.Rail == WithdrawalLegRail.Card).Slices.Single().PaymentIntentId.Should().Be(card.Intent);
  }

  [LocalPostgresFact]
  public async Task Cancel_and_reject_return_the_original_non_fifo_pieces_and_never_twice()
  {
    var rig = await NewRig();
    var oldest = await rig.Card(20);
    var card = await rig.Card(30);
    var payNow = await rig.PayNow(10);
    var before = (await kit.Lots(rig.Wallet)).Select(l => (l.Id, l.Usable, l.WithdrawReserve)).ToArray();

    var p = await rig.Create((card, 12), (payNow, 4));
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[oldest.Lot].Usable, lots[card.Lot].WithdrawReserve, lots[payNow.Lot].WithdrawReserve).Should().Be((20m, 12m, 4m));

    (await rig.Run(s => s.Cancel(p.Id, "someone-else", "x"))).IsFailure().Should().BeTrue();
    var cancelled = await rig.Do(s => s.Cancel(p.Id, rig.User, "changed my mind"));
    cancelled.Status.Status.Should().Be(WithdrawStatus.Cancel);
    (await kit.Lots(rig.Wallet)).Select(l => (l.Id, l.Usable, l.WithdrawReserve)).Should().Equal(before);
    (await rig.Run(s => s.Cancel(p.Id, rig.User, "again"))).IsFailure().Should().BeTrue();
    (await rig.Run(s => s.Reject(p.Id, rig.User, "again"))).IsFailure().Should().BeTrue();
    (await kit.Books(rig.Wallet)).Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawCancelled).Should().Be(1);

    var second = await rig.Create((payNow, 5));
    var rejected = await rig.Do(s => s.Reject(second.Id, rig.User, "no"));
    rejected.Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await kit.Lots(rig.Wallet)).Select(l => (l.Id, l.Usable, l.WithdrawReserve)).Should().Equal(before);
    (await kit.Books(rig.Wallet)).Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRejected).Should().Be(1);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Stale_quote_reserves_nothing_in_the_database()
  {
    var rig = await NewRig();
    var card = await rig.Card(30);
    var other = await rig.Card(5);
    var (svc, pieces, db) = rig.Build();
    await using (db)
    {
      var quote = (await pieces.Quote(rig.User, [new QuotePick(card.Lot, 10)], true)).Get();
      var r = await svc.Create(rig.User, new CreatePiecesWithdrawal([new QuotePick(card.Lot, 11)], quote.QuoteHash, null, null, Guid.NewGuid()));
      var problem = r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject;
      (problem.Code, problem.Status).Should().Be(("quote_changed", 409));
      problem.Quote.Should().NotBeNull();
    }
    (await rig.TryCreate(null, (card, 10), (other, 5))).IsSuccess().Should().BeTrue();
    var books = await kit.Books(rig.Wallet);
    books.Wallet.WithdrawReserve.Should().Be(15);
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(1);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Racing_creates_of_the_same_piece_through_the_service_reserve_it_once()
  {
    var rig = await NewRig();
    var card = await rig.Card(10);
    var asked = new[] { new QuotePick(card.Lot, 10) };
    string hash;
    {
      var (_, pieces, db) = rig.Build();
      await using (db) hash = (await pieces.Quote(rig.User, asked, true)).Get().QuoteHash;
    }
    var firstHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    // The settings read happens inside Create AFTER the wallet FOR UPDATE, so the
    // first create sleeps while holding the lock and the second must park behind it.
    rig.BeforeSettings = async () =>
    {
      if (Interlocked.Increment(ref calls) != 1) return;
      firstHolds.TrySetResult();
      await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
      await Task.Delay(500);
    };
    var order = new List<string>();
    async Task<Result<WithdrawalPrincipal>> Create(string tag)
    {
      if (tag == "second")
      {
        await firstHolds.Task.WaitAsync(TimeSpan.FromSeconds(30));
        secondStarted.TrySetResult();
      }
      var r = await rig.Run(s => s.Create(rig.User, new CreatePiecesWithdrawal(asked, hash, null, null, Guid.NewGuid())));
      lock (order) order.Add(tag);
      return r;
    }
    var results = await Task.WhenAll(Task.Run(() => Create("first")), Task.Run(() => Create("second"))).WaitAsync(TimeSpan.FromSeconds(60));

    results.Count(r => r.IsSuccess()).Should().Be(1);
    foreach (var r in results.Where(r => r.IsFailure())) LegLiveKit.Is(r.FailureOrDefault(), PostgresErrorCodes.DeadlockDetected).Should().BeFalse();
    order.Should().Equal("first", "second");
    var books = await kit.Books(rig.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((0m, 10m));
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(1);
    await using var verify = postgres.Context();
    (await verify.Withdrawals.CountAsync(w => w.WalletId == rig.Wallet)).Should().Be(1);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Feature_off_refuses_pieces_create_and_leaves_the_legacy_withdrawal_flow_untouched()
  {
    var rig = await NewRig();
    var card = await rig.Card(30);
    var asked = new[] { new QuotePick(card.Lot, 10) };
    string hash;
    {
      var (_, pieces, db) = rig.Build();
      await using (db) hash = (await pieces.Quote(rig.User, asked, true)).Get().QuoteHash;
    }
    rig.Config.Enabled = false;
    Code(await rig.Run(s => s.Create(rig.User, new CreatePiecesWithdrawal(asked, hash, null, null, Guid.NewGuid())))).Should().Be("pieces_not_enabled");
    var books = await kit.Books(rig.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((30m, 0m));
    books.Rows.Should().NotContain(t => t.TransactionType == (short)TransactionType.WithdrawRequest);

    // legacy withdrawal created and cancelled through the untouched legacy service,
    // with the wallet-pieces switch OFF: no piece or leg rows are ever written.
    var (legacyWallet, legacyUser) = await kit.NewWallet();
    await using (var seed = postgres.Context())
    {
      var row = await seed.Wallets.SingleAsync(w => w.Id == legacyWallet);
      row.Usable = 10;
      await seed.SaveChangesAsync();
    }
    await using var db2 = postgres.Context();
    var edges = rig.Gateway;
    var legacy = new WithdrawalService(
      new WithdrawalRepository(db2, NullLogger<WithdrawalRepository>.Instance),
      new App.Modules.Wallets.Data.WalletRepository(db2, NullLogger<App.Modules.Wallets.Data.WalletRepository>.Instance,
        Microsoft.Extensions.Options.Options.Create(new App.StartUp.Options.AppOption { WalletPiecesEnabled = false })),
      kit.Txs(db2), LegLiveKit.Generator, edges, kit.Manager,
      new App.Modules.Withdrawals.FeeCalculator(new FakeFees(PieceFixtures.TwoAndHalf)), edges,
      new WithdrawalRefundRepository(db2, NullLogger<WithdrawalRefundRepository>.Instance), edges, new LegSettings(rig.Settings),
      new PayNowRoomReader(db2, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance));
    var created = await legacy.Create(legacyUser, new WithdrawalRecord { Amount = 5, Method = WithdrawalMethod.PayNow, PayNowNumber = "+65-91234567", PayeeName = "Jane Tan" });
    created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
    created.Get().Flow.Should().Be(WithdrawalFlow.Legacy);
    created.Get().Legs.Should().BeEmpty();
    var legacyBooks = await kit.Books(legacyWallet);
    (legacyBooks.Wallet.Usable, legacyBooks.Wallet.WithdrawReserve).Should().Be((5m, 5m));

    // the leg service must refuse to touch it
    (await rig.Run(s => s.Cancel(created.Get().Id, legacyUser, "x"))).IsFailure().Should().BeTrue();
    (await rig.Run(s => s.Reject(created.Get().Id, "admin", "x"))).IsFailure().Should().BeTrue();
    (await kit.Books(legacyWallet)).Wallet.WithdrawReserve.Should().Be(5);

    var cancelled = await legacy.Cancel(created.Get().Id, legacyUser, "changed mind");
    cancelled.IsSuccess().Should().BeTrue(cancelled.FailureOrDefault()?.ToString());
    var after = await kit.Books(legacyWallet);
    (after.Wallet.Usable, after.Wallet.WithdrawReserve).Should().Be((10m, 0m));
    await using var verify = postgres.Context();
    (await verify.WalletLots.CountAsync(l => l.WalletId == legacyWallet)).Should().Be(0);
    (await verify.WithdrawalLegs.CountAsync(l => l.WithdrawalId == created.Get().Id)).Should().Be(0);
  }
}
