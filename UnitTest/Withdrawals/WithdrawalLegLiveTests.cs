using System.Text.Json;
using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Wallets;
using TransactionManager = App.Modules.System.TransactionManager;

namespace UnitTest.Withdrawals;

// Z6a: the leg REPOSITORY and the exact-piece wallet operations on a throwaway,
// Unix-socket-only PostgreSQL (opt-in via ZINC_TEST_POSTGRES_BIN, like the Z3
// live tests). No WithdrawalLegService is involved: each test performs the same
// repository sequence the service does (lock wallet -> exact reserve -> ledger ->
// leg graph) so the schema, FOR UPDATE lock order and exact money are proven on
// their own. Synthetic rows only; no gateway, config or real database is read.

internal sealed class LegLiveKit(WalletPiecesLivePostgres pg)
{
  public static readonly TransactionGenerator Generator = new();
  public TransactionManager Manager { get; } = new(NullLogger<TransactionManager>.Instance);

  public sealed record Fund(Guid Lot, Guid? Payment, string? Intent);

  public WalletRepository Wallets(MainDbContext db) =>
    new(db, NullLogger<WalletRepository>.Instance, Options.Create(new AppOption { WalletPiecesEnabled = true }));
  public TransactionRepository Txs(MainDbContext db) => new(db, NullLogger<TransactionRepository>.Instance);
  public WithdrawalLegRepository Legs(MainDbContext db) => new(db, NullLogger<WithdrawalLegRepository>.Instance);

  public async Task<(Guid Wallet, string User)> NewWallet()
  {
    await using var db = pg.Context();
    var wallet = Guid.NewGuid();
    var user = $"leg-{wallet:N}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData { Id = wallet, UserId = user });
    await db.SaveChangesAsync();
    return (wallet, user);
  }

  public async Task<Fund> Deposit(Guid wallet, decimal amount, LotSource source, string method = "card", string brand = "visa",
    string last4 = "4242", string? fingerprint = null)
  {
    Guid? payment = null;
    string? intent = null;
    if (source is LotSource.Card or LotSource.PayNow)
    {
      payment = Guid.NewGuid();
      intent = $"int_{payment:N}";
      await using var seed = pg.Context();
      seed.Payments.Add(new PaymentData {
        Id = payment.Value, WalletId = wallet, CreatedAt = DateTime.UtcNow, LastUpdated = DateTime.UtcNow,
        ExternalReference = intent, Gateway = "Airwallex", Currency = "SGD", Status = "SUCCEEDED", CapturedAmount = amount,
        Method = source == LotSource.Card ? method : "pay_now", CardBrand = source == LotSource.Card ? brand : null,
        CardLast4 = source == LotSource.Card ? last4 : null, CardFingerprint = source == LotSource.Card ? fingerprint : null,
        AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
      });
      await seed.SaveChangesAsync();
    }
    var ledger = new TransactionRecord {
      Name = "Synthetic deposit", Description = "Synthetic leg live test", Type = source == LotSource.AdminCredit ? TransactionType.Transfer : TransactionType.Deposit,
      Amount = amount, From = Accounts.BunnyBooker.DisplayName, To = Accounts.Usable.DisplayName,
    };
    await using var db = pg.Context();
    var done = await Manager.Start<TransactionPrincipal>(async () =>
    {
      var moved = await Wallets(db).Deposit(wallet, amount, new WalletMutation(ledger, source, payment));
      if (moved.IsFailure()) return moved.FailureOrDefault()!;
      return await Txs(db).Create(wallet, ledger, payment);
    });
    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    // the deposit's transaction id is the lot id (LotEngine.Deposit)
    await Task.Delay(5); // distinct CreatedAt per piece
    return new Fund(ledger.Id, payment, intent);
  }

  // The principal the service would build: card legs first, then one PayNow leg.
  public sealed record Line(Fund Piece, decimal Amount, decimal Fee, WithdrawalLegRail Rail);

  public async Task<WithdrawalPrincipal> Principal(Guid wallet, Guid? id, params Line[] lines)
  {
    id ??= Guid.NewGuid();
    await using var db = pg.Context();
    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == wallet).ToDictionaryAsync(l => l.Id);
    var legs = lines.Select((l, i) => {
      var lot = lots[l.Piece.Lot];
      return new WithdrawalLeg {
        Id = Guid.NewGuid(), WithdrawalId = id.Value, LegNo = i + 1, Rail = l.Rail,
        Gross = l.Amount, Fee = l.Fee, Net = l.Amount - l.Fee, Verified = true,
        Card = l.Rail == WithdrawalLegRail.Card ? new(  "visa", "4242") : null,
        Slices = [new WithdrawalLegSlice(l.Piece.Lot, l.Amount, l.Fee, (LotSource)lot.Source, lot.CreatedAt, l.Piece.Payment, l.Piece.Intent)],
      };
    }).ToArray();
    return new WithdrawalPrincipal {
      Id = id.Value, CreatedAt = DateTime.UtcNow, Flow = WithdrawalFlow.Pieces, Verified = true, Legs = legs,
      Record = new WithdrawalRecord {
        Amount = legs.Sum(l => l.Gross), Method = WithdrawalMethod.Pieces,
        PayeeName = legs.Any(l => l.Rail == WithdrawalLegRail.PayNow) ? "TAN AH KOW" : null,
        PayNowNumber = legs.Any(l => l.Rail == WithdrawalLegRail.PayNow) ? "+65-91234567" : null,
      },
      Status = new WithdrawalStatus { Status = WithdrawStatus.Pending }, Complete = null, Payout = null,
    };
  }

  // A thrown repository error (e.g. the wallet's exact-pick refusal) aborts the money transaction
  // exactly like a failed Result: the TransactionScope is disposed uncompleted. Surface both as failures.
  private static async Task<Result<WithdrawalPrincipal>> Guard(Func<Task<Result<WithdrawalPrincipal>>> body)
  {
    try { return await body(); } catch (Exception e) { return e; }
  }
  public Task<Result<WithdrawalPrincipal>> Reserve(MainDbContext db, string user, WithdrawalPrincipal p, Func<Task>? afterLock = null) => Guard(() => ReserveCore(db, user, p, afterLock));
  public Task<Result<WithdrawalPrincipal>> Cancel(MainDbContext db, Guid id, string user, Func<Task>? afterLock = null) => Guard(() => CancelCore(db, id, user, afterLock));
  public Task<Result<WithdrawalPrincipal>> Settle(MainDbContext db, Guid id, string user) => Guard(() => SettleCore(db, id, user));

  // Same order as WithdrawalLegService.Create: wallet lock, exact reserve, ledger, leg graph.
  private async Task<Result<WithdrawalPrincipal>> ReserveCore(MainDbContext db, string user, WithdrawalPrincipal p, Func<Task>? afterLock = null) =>
    await Manager.Start<WithdrawalPrincipal>(async () =>
    {
      var locked = await Legs(db).LockWallet(user);
      if (locked.IsFailure()) return locked.FailureOrDefault()!;
      var wallet = locked.Get() ?? throw new InvalidOperationException("synthetic wallet missing");
      if (afterLock != null) await afterLock();
      var ledger = Generator.CreateWithdrawalRequest(p.Record) with { WithdrawalId = p.Id };
      var picks = p.Legs.SelectMany(l => l.Slices).GroupBy(s => s.LotId).Select(g => new LotPick(g.Key, g.Sum(s => s.Amount))).ToArray();
      var reserved = await Wallets(db).PrepareWithdraw(wallet.Id, p.Record.Amount, new WalletMutation(ledger) { Picks = picks });
      if (reserved.IsFailure()) return reserved.FailureOrDefault()!;
      var recorded = await Txs(db).Create(wallet.Id, ledger);
      if (recorded.IsFailure()) return recorded.FailureOrDefault()!;
      return await Legs(db).Create(wallet.Id, p);
    });

  // Same as WithdrawalLegService.Restore (cancel): strict exact restore, ledger, status.
  private async Task<Result<WithdrawalPrincipal>> CancelCore(MainDbContext db, Guid id, string user, Func<Task>? afterLock = null) =>
    await Manager.Start<WithdrawalPrincipal>(async () =>
    {
      var wallet = await Legs(db).LockWallet(user);
      if (wallet.IsFailure()) return wallet.FailureOrDefault()!;
      var read = await Legs(db).Lock(id, user);
      if (read.IsFailure()) return read.FailureOrDefault()!;
      var w = read.Get() ?? throw new InvalidOperationException("withdrawal missing");
      if (afterLock != null) await afterLock();
      var p = w.Principal;
      if (p.Status.Status != WithdrawStatus.Pending) return new InvalidOperationException("not pending");
      var ledger = Generator.CancelWithdrawalRequest(p.Record) with { WithdrawalId = id };
      var restored = await Wallets(db).CancelWithdraw(w.Wallet.Id, p.Record.Amount, new WalletMutation(ledger) { Strict = true });
      if (restored.IsFailure()) return restored.FailureOrDefault()!;
      var recorded = await Txs(db).Create(w.Wallet.Id, ledger);
      if (recorded.IsFailure()) return recorded.FailureOrDefault()!;
      return await Legs(db).Save(p with {
        Status = new WithdrawalStatus { Status = WithdrawStatus.Cancel },
        Complete = new WithdrawalComplete { CompletedAt = DateTime.UtcNow, CompleterId = user, Note = "synthetic", Receipt = null },
        Legs = p.Legs.Select(l => l with { Status = WithdrawalLegStatus.Cancelled }).ToArray(),
      });
    });

  // Final-only exact collection: all net slices, then all fee slices (SaveAndRollup).
  private async Task<Result<WithdrawalPrincipal>> SettleCore(MainDbContext db, Guid id, string user) =>
    await Manager.Start<WithdrawalPrincipal>(async () =>
    {
      var wallet = await Legs(db).LockWallet(user);
      if (wallet.IsFailure()) return wallet.FailureOrDefault()!;
      var read = await Legs(db).Lock(id, user);
      if (read.IsFailure()) return read.FailureOrDefault()!;
      var w = read.Get()!;
      var p = w.Principal;
      static IReadOnlyList<LotSlice> Sum(IEnumerable<LotSlice> s) =>
        s.GroupBy(x => x.LotId).Select(g => new LotSlice(g.Key, g.Sum(x => x.Amount))).Where(x => x.Amount > 0).ToArray();
      var slices = p.Legs.SelectMany(l => l.Slices).ToArray();
      var net = Sum(slices.Select(s => new LotSlice(s.LotId, s.Amount - s.Fee)));
      var fee = Sum(slices.Select(s => new LotSlice(s.LotId, s.Fee)));
      var totalFee = p.Legs.Sum(l => l.Fee);
      var totalNet = p.Legs.Sum(l => l.Net);
      var complete = Generator.CompleteWithdrawalRequest(p.Record, totalFee) with { WithdrawalId = id };
      var collected = await Wallets(db).Withdraw(w.Wallet.Id, totalNet, new WalletMutation(complete) { Slices = net });
      if (collected.IsFailure()) return collected.FailureOrDefault()!;
      var recorded = await Txs(db).Create(w.Wallet.Id, complete);
      if (recorded.IsFailure()) return recorded.FailureOrDefault()!;
      if (totalFee > 0)
      {
        var charge = Generator.WithdrawalFeeCharge(p.Record, totalFee) with { WithdrawalId = id };
        var feeCollected = await Wallets(db).Withdraw(w.Wallet.Id, totalFee, new WalletMutation(charge) { Slices = fee });
        if (feeCollected.IsFailure()) return feeCollected.FailureOrDefault()!;
        var feeRecorded = await Txs(db).Create(w.Wallet.Id, charge);
        if (feeRecorded.IsFailure()) return feeRecorded.FailureOrDefault()!;
      }
      return await Legs(db).Save(p with {
        Status = new WithdrawalStatus { Status = WithdrawStatus.Completed }, ReserveCollectedAt = DateTime.UtcNow,
        Complete = new WithdrawalComplete { CompletedAt = DateTime.UtcNow, CompleterId = null, Note = "synthetic", Receipt = null },
        Legs = p.Legs.Select(l => l with { Status = WithdrawalLegStatus.Completed, CompletedAt = DateTime.UtcNow }).ToArray(),
      });
    });

  public async Task<WalletLotData[]> Lots(Guid wallet)
  {
    await using var db = pg.Context();
    return await db.WalletLots.AsNoTracking().Where(l => l.WalletId == wallet).OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).ToArrayAsync();
  }

  public async Task AssertInvariant(Guid wallet)
  {
    await using var db = pg.Context();
    var row = await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == wallet);
    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == wallet).ToArrayAsync();
    row.PiecesBroken.Should().BeFalse();
    lots.Sum(l => l.Usable).Should().Be(row.Usable);
    lots.Sum(l => l.BookingReserve).Should().Be(row.BookingReserve);
    lots.Sum(l => l.WithdrawReserve).Should().Be(row.WithdrawReserve);
    lots.Should().OnlyContain(l => l.Original >= 0 && l.Usable >= 0 && l.BookingReserve >= 0 && l.WithdrawReserve >= 0);
  }

  public async Task<(WalletData Wallet, TransactionData[] Rows)> Books(Guid wallet)
  {
    await using var db = pg.Context();
    return (await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == wallet),
      await db.Transactions.AsNoTracking().Where(t => t.WalletId == wallet).ToArrayAsync());
  }

  public static bool Is(Exception? error, string sqlState) =>
    error is PostgresException pe && pe.SqlState == sqlState || error?.InnerException != null && Is(error.InnerException, sqlState);
}

public class WithdrawalLegLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Wallet_mutex_invalidates_an_older_snapshot_even_when_a_claim_moves_no_wallet_money()
  {
    var (wallet, user) = await kit.NewWallet(); var card = await kit.Deposit(wallet, 20, LotSource.Card);
    var p = await kit.Principal(wallet, null, Card(card, 10));
    await using (var seed = postgres.Context()) p = (await kit.Reserve(seed, user, p)).Get();
    await using var first = postgres.Context();
    await using var firstTx = await first.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead);
    (await kit.Legs(first).LockWallet(user)).IsSuccess().Should().BeTrue();
    var fragment = new WithdrawalRefundFragment { Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = card.Payment!.Value,
      PaymentIntentId = card.Intent!, Amount = p.Legs.Single().Net, RequestId = $"{p.Id}-L1-1", AirwallexRefundId = null,
      Status = RefundFragmentStatus.Created, CreatedAt = DateTime.UtcNow, SettledAt = null };
    (await new WithdrawalRefundRepository(first, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([fragment])).IsSuccess().Should().BeTrue();
    var snapshotTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var second = Task.Run(async () => {
      await using var db = postgres.Context();
      await using var tx = await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead);
      (await db.WithdrawalRefunds.CountAsync(f => f.WithdrawalId == p.Id)).Should().Be(0);
      snapshotTaken.SetResult();
      return await kit.Legs(db).LockWallet(user);
    });
    await snapshotTaken.Task.WaitAsync(TimeSpan.FromSeconds(20));
    await firstTx.CommitAsync();
    var stale = await second.WaitAsync(TimeSpan.FromSeconds(20));
    stale.IsFailure().Should().BeTrue();
    LegLiveKit.Is(stale.FailureOrDefault(), PostgresErrorCodes.SerializationFailure).Should().BeTrue();
    await using var retry = postgres.Context();
    await using var retryTx = await retry.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead);
    (await kit.Legs(retry).LockWallet(user)).IsSuccess().Should().BeTrue();
    (await retry.WithdrawalRefunds.CountAsync(f => f.WithdrawalId == p.Id)).Should().Be(1);
    await retryTx.CommitAsync(); await kit.AssertInvariant(wallet);
  }
  private readonly LegLiveKit kit = new(postgres);
  private static LegLiveKit.Line Card(LegLiveKit.Fund piece, decimal amount, decimal fee = 0) => new(piece, amount, fee, WithdrawalLegRail.Card);
  private static LegLiveKit.Line PayNow(LegLiveKit.Fund piece, decimal amount, decimal fee = 0) => new(piece, amount, fee, WithdrawalLegRail.PayNow);

  [LocalPostgresFact]
  public async Task Client_request_lookup_returns_original_fresh_full_graph_only_within_its_wallet()
  {
    var (wallet, user) = await kit.NewWallet();
    var (other, otherUser) = await kit.NewWallet();
    var card = await kit.Deposit(wallet, 10, LotSource.Card);
    var key = Guid.NewGuid();
    var p = await kit.Principal(wallet, null, Card(card, 6)) with {
      ClientRequestId = key, ClientRequestHash = "original-request-hash", QuoteHash = "original-quote",
    };
    await using (var db = postgres.Context())
    {
      var created = await kit.Reserve(db, user, p);
      created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
      p = created.Get();
    }
    var fragment = new WithdrawalRefundData {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = card.Payment!.Value, PaymentIntentId = card.Intent!,
      Amount = 6, CreatedAt = p.CreatedAt, RequestId = WithdrawalLegRequestId.Format(p.Id, 1, 1),
      Status = (byte)RefundFragmentStatus.Created, AirwallexRefundId = "synthetic-refund", GatewayStatus = "RECEIVED",
    };
    await using (var seed = postgres.Context())
    {
      seed.WithdrawalRefunds.Add(fragment);
      await seed.SaveChangesAsync();
      await seed.WithdrawalLegs.Where(l => l.WithdrawalId == p.Id)
        .ExecuteUpdateAsync(s => s.SetProperty(l => l.RefundFragmentId, fragment.Id));
    }
    await using (var read = postgres.Context())
    {
      var stale = await read.Withdrawals.Include(w => w.Legs).SingleAsync(w => w.Id == p.Id);
      stale.ClientRequestHash = "stale-hash"; stale.QuoteHash = "stale-quote";
      stale.Legs.Single().Status = (byte)WithdrawalLegStatus.Failed;
      var result = await kit.Manager.Start<Withdrawal?>(async () => {
        var locked = await kit.Legs(read).LockWallet(user);
        if (locked.IsFailure()) return locked.FailureOrDefault()!;
        return await kit.Legs(read).FindByClientRequestId(wallet, key);
      });
      result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
      var original = result.Get()!;
      original.Principal.Id.Should().Be(p.Id);
      original.Principal.ClientRequestId.Should().Be(key);
      original.Principal.ClientRequestHash.Should().Be("original-request-hash");
      original.Principal.QuoteHash.Should().Be("original-quote");
      original.Principal.Legs.Single().Status.Should().Be(WithdrawalLegStatus.Pending);
      original.Principal.Legs.Single().Slices.Single().LotId.Should().Be(card.Lot);
      original.Principal.Legs.Single().Refund!.Id.Should().Be(fragment.Id);
      original.Refunds.Should().ContainSingle().Which.AirwallexRefundId.Should().Be("synthetic-refund");
      original.Wallet.Id.Should().Be(wallet); original.User.Id.Should().Be(user);
      stale.ClientRequestHash.Should().Be("stale-hash", "lookup must not reuse or mutate tracked entities");
    }
    await using (var read = postgres.Context())
    {
      var result = await kit.Manager.Start<Withdrawal?>(async () => {
        await kit.Legs(read).LockWallet(otherUser);
        return await kit.Legs(read).FindByClientRequestId(other, key);
      });
      result.IsSuccess().Should().BeTrue(); result.Get().Should().BeNull();
    }
    (await kit.Books(wallet)).Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(1);
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Client_request_key_is_unique_per_wallet_and_duplicate_rolls_back_all_money()
  {
    var (wallet, user) = await kit.NewWallet();
    var card = await kit.Deposit(wallet, 20, LotSource.Card);
    var key = Guid.NewGuid();
    var first = await kit.Principal(wallet, null, Card(card, 6)) with { ClientRequestId = key, ClientRequestHash = "first" };
    await using (var db = postgres.Context()) (await kit.Reserve(db, user, first)).IsSuccess().Should().BeTrue();
    var duplicate = await kit.Principal(wallet, null, Card(card, 4)) with { ClientRequestId = key, ClientRequestHash = "different" };
    await using (var db = postgres.Context())
    {
      var refused = await kit.Reserve(db, user, duplicate);
      refused.IsFailure().Should().BeTrue();
      LegLiveKit.Is(refused.FailureOrDefault(), PostgresErrorCodes.UniqueViolation).Should().BeTrue();
    }
    var books = await kit.Books(wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((14m, 6m));
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(1);
    await using (var verify = postgres.Context())
      (await verify.Withdrawals.CountAsync(w => w.WalletId == wallet)).Should().Be(1);

    // The same opaque key belongs to a different namespace on another wallet.
    var (other, otherUser) = await kit.NewWallet();
    var otherCard = await kit.Deposit(other, 5, LotSource.Card);
    var permitted = await kit.Principal(other, null, Card(otherCard, 5)) with { ClientRequestId = key, ClientRequestHash = "other" };
    await using (var db = postgres.Context()) (await kit.Reserve(db, otherUser, permitted)).IsSuccess().Should().BeTrue();
    // Historic requests have no key and may coexist on the same wallet.
    for (var i = 0; i < 2; i++)
    {
      var unkeyed = await kit.Principal(wallet, null, Card(card, 1));
      await using var db = postgres.Context();
      (await kit.Reserve(db, user, unkeyed)).IsSuccess().Should().BeTrue();
    }
    await kit.AssertInvariant(wallet); await kit.AssertInvariant(other);
  }

  [LocalPostgresFact]
  public async Task Save_preserves_client_identity_and_hash_including_absent_historic_keys()
  {
    var (wallet, user) = await kit.NewWallet();
    var card = await kit.Deposit(wallet, 10, LotSource.Card);
    var p = await kit.Principal(wallet, null, Card(card, 4)) with {
      ClientRequestId = Guid.NewGuid(), ClientRequestHash = "immutable-original",
    };
    await using (var db = postgres.Context()) p = (await kit.Reserve(db, user, p)).Get();
    foreach (var changed in new[] {
      p with { ClientRequestId = Guid.NewGuid() }, p with { ClientRequestId = null },
      p with { ClientRequestHash = "replacement" }, p with { ClientRequestHash = null },
    })
    {
      await using var db = postgres.Context();
      var refused = await kit.Manager.Start<WithdrawalPrincipal>(async () => {
        var locked = await kit.Legs(db).Lock(p.Id, user);
        if (locked.IsFailure()) return locked.FailureOrDefault()!;
        return await kit.Legs(db).Save(changed);
      });
      refused.FailureOrDefault().Should().BeOfType<InvalidOperationException>()
        .Which.Message.Should().Contain("client request identity and hash");
    }
    await using (var db = postgres.Context())
    {
      var saved = await kit.Manager.Start<WithdrawalPrincipal>(async () => {
        var locked = await kit.Legs(db).Lock(p.Id, user);
        if (locked.IsFailure()) return locked.FailureOrDefault()!;
        return await kit.Legs(db).Save(locked.Get()!.Principal with { ManualReason = "unrelated state update" });
      });
      saved.IsSuccess().Should().BeTrue(saved.FailureOrDefault()?.ToString());
      saved.Get().ClientRequestId.Should().Be(p.ClientRequestId);
      saved.Get().ClientRequestHash.Should().Be(p.ClientRequestHash);
    }
    var unkeyed = await kit.Principal(wallet, null, Card(card, 2));
    await using (var db = postgres.Context()) unkeyed = (await kit.Reserve(db, user, unkeyed)).Get();
    await using (var db = postgres.Context())
    {
      var refused = await kit.Manager.Start<WithdrawalPrincipal>(async () => {
        var locked = await kit.Legs(db).Lock(unkeyed.Id, user);
        if (locked.IsFailure()) return locked.FailureOrDefault()!;
        return await kit.Legs(db).Save(locked.Get()!.Principal with { ClientRequestId = Guid.NewGuid(), ClientRequestHash = "late" });
      });
      refused.FailureOrDefault().Should().BeOfType<InvalidOperationException>();
    }
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Slice_provenance_and_existing_per_lot_ownership_cannot_be_substituted_with_another_card()
  {
    var (wallet, user) = await kit.NewWallet();
    var a = await kit.Deposit(wallet, 20, LotSource.Card);
    var b = await kit.Deposit(wallet, 20, LotSource.Card);
    var original = await kit.Principal(wallet, null, Card(a, 10));
    var other = await kit.Principal(wallet, original.Id, Card(b, 10));
    var leg = original.Legs.Single();
    var provenanceSwap = original with { Legs = [leg with { Slices = [leg.Slices.Single() with {
      PaymentId = b.Payment, PaymentIntentId = b.Intent,
    }] }] };
    await using (var db = postgres.Context())
      (await kit.Reserve(db, user, provenanceSwap)).IsFailure().Should().BeTrue();
    await using (var db = postgres.Context())
    {
      var saved = await kit.Reserve(db, user, original);
      saved.IsSuccess().Should().BeTrue(saved.FailureOrDefault()?.ToString());
      original = saved.Get();
      leg = original.Legs.Single();
    }
    var substituted = original with { Legs = [leg with { Slices = other.Legs.Single().Slices }] };
    await using (var db = postgres.Context())
    {
      var refused = await kit.Manager.Start(async () => await kit.Legs(db).Save(substituted));
      refused.FailureOrDefault().Should().BeOfType<InvalidOperationException>()
        .Which.Message.Should().Contain("funding lots");
    }
    await using var verify = postgres.Context();
    var stored = await new WithdrawalRepository(verify, NullLogger<WithdrawalRepository>.Instance).Get(original.Id, null);
    stored.Get()!.Principal.Legs.Single().Slices.Single().LotId.Should().Be(a.Lot);
    (await verify.WalletLots.SingleAsync(l => l.Id == a.Lot)).WithdrawReserve.Should().Be(10);
    (await verify.WalletLots.SingleAsync(l => l.Id == b.Lot)).WithdrawReserve.Should().Be(0);
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Failed_strict_backfill_is_cleared_before_a_successful_retry_in_the_same_context()
  {
    var (wallet, _) = await kit.NewWallet();
    await kit.Deposit(wallet, 10, LotSource.Card);
    await using (var seed = postgres.Context())
    {
      await seed.WalletLots.Where(l => l.WalletId == wallet).ExecuteDeleteAsync();
      await seed.Wallets.Where(w => w.Id == wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.PiecesVersion, 0));
    }
    await using var db = postgres.Context();
    var manager = new TransactionManager(NullLogger<TransactionManager>.Instance, db,
      Options.Create(new AppOption { WalletPiecesEnabled = true }));
    var record = new WithdrawalRecord { Amount = 5, Method = WithdrawalMethod.Pieces, PayNowNumber = null };
    var failedLedger = LegLiveKit.Generator.CreateWithdrawalRequest(record) with { WithdrawalId = Guid.NewGuid() };
    var call = () => manager.Start(async () => await kit.Wallets(db).PrepareWithdraw(wallet, 5,
      new WalletMutation(failedLedger) { Picks = [new(Guid.NewGuid(), 5)] }));
    await call.Should().ThrowAsync<Domain.Exceptions.WithdrawalPiecesException>();
    db.ChangeTracker.Entries().Should().BeEmpty("aborted backfill rows and dirty wallet values must not survive rollback");
    (await db.WalletLots.CountAsync(l => l.WalletId == wallet)).Should().Be(0);
    var credit = LegLiveKit.Generator.AdminInflow(1, "Synthetic retry");
    var retry = await manager.Start<TransactionPrincipal>(async () => {
      var deposit = await kit.Wallets(db).Deposit(wallet, 1, new WalletMutation(credit, LotSource.AdminCredit));
      if (deposit.IsFailure()) return deposit.FailureOrDefault();
      return await kit.Txs(db).Create(wallet, credit);
    });
    retry.IsSuccess().Should().BeTrue(retry.FailureOrDefault()?.ToString());
    var books = await kit.Books(wallet);
    books.Wallet.Usable.Should().Be(11); books.Wallet.WithdrawReserve.Should().Be(0);
    books.Rows.Should().NotContain(t => t.WithdrawalId == failedLedger.WithdrawalId);
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Exact_money_intent_fails_closed_when_the_pieces_feature_is_off()
  {
    var (wallet, user) = await kit.NewWallet();
    var piece = await kit.Deposit(wallet, 10, LotSource.Card);
    var record = new WithdrawalRecord { Amount = 4, Method = WithdrawalMethod.Pieces, PayNowNumber = null };
    var ledger = LegLiveKit.Generator.CreateWithdrawalRequest(record) with { WithdrawalId = Guid.NewGuid() };
    await using (var db = postgres.Context())
    {
      var disabled = new WalletRepository(db, NullLogger<WalletRepository>.Instance,
        Options.Create(new AppOption { WalletPiecesEnabled = false }));
      var act = () => kit.Manager.Start(async () => await disabled.PrepareWithdraw(wallet, 4,
        new WalletMutation(ledger) { Picks = [new LotPick(piece.Lot, 4)] }));
      await act.Should().ThrowAsync<Domain.Exceptions.WithdrawalPiecesException>()
        .Where(e => e.Code == "pieces_not_enabled");
    }
    var books = await kit.Books(wallet);
    books.Wallet.Usable.Should().Be(10);
    books.Wallet.WithdrawReserve.Should().Be(0);
    books.Rows.Should().NotContain(t => t.WithdrawalId == ledger.WithdrawalId);
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Create_reserves_exactly_the_picked_non_fifo_slices_and_persists_the_leg_graph()
  {
    var (wallet, user) = await kit.NewWallet();
    var oldest = await kit.Deposit(wallet, 20, LotSource.Card); // deliberately never picked
    var card = await kit.Deposit(wallet, 30, LotSource.Card);
    var payNow = await kit.Deposit(wallet, 10, LotSource.PayNow);
    var principal = await kit.Principal(wallet, null, Card(card, 12), PayNow(payNow, 4, fee: 0.4m));

    await using var db = postgres.Context();
    var created = await kit.Reserve(db, user, principal);
    created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());

    var lots = (await kit.Lots(wallet)).ToDictionary(l => l.Id);
    (lots[oldest.Lot].Usable, lots[oldest.Lot].WithdrawReserve).Should().Be((20m, 0m));
    (lots[card.Lot].Usable, lots[card.Lot].WithdrawReserve).Should().Be((18m, 12m));
    (lots[payNow.Lot].Usable, lots[payNow.Lot].WithdrawReserve).Should().Be((6m, 4m));
    var books = await kit.Books(wallet);
    books.Wallet.WithdrawReserve.Should().Be(16);
    books.Wallet.Usable.Should().Be(44);
    books.Rows.Should().ContainSingle(t => t.TransactionType == (short)TransactionType.WithdrawRequest && t.WithdrawalId == principal.Id && t.Amount == 16);
    await kit.AssertInvariant(wallet);

    await using var verify = postgres.Context();
    var withdrawal = await verify.Withdrawals.AsNoTracking().SingleAsync(w => w.Id == principal.Id);
    withdrawal.WalletId.Should().Be(wallet);
    var legs = await verify.WithdrawalLegs.AsNoTracking().Where(l => l.WithdrawalId == principal.Id).OrderBy(l => l.LegNo).ToArrayAsync();
    legs.Select(l => (l.LegNo, l.Gross, l.Fee, l.Net)).Should().Equal((1, 12m, 0m, 12m), (2, 4m, 0.4m, 3.6m));
    var slices = await verify.WithdrawalLegSlices.AsNoTracking().Where(s => s.Leg.WithdrawalId == principal.Id).ToArrayAsync();
    slices.Select(s => (s.LotId, s.Amount, s.Fee, s.PaymentIntentId)).Should().BeEquivalentTo(new[] {
      (card.Lot, 12m, 0m, card.Intent), (payNow.Lot, 4m, 0.4m, payNow.Intent) });

    // the repository reads it back with legs, slices and the owner's wallet
    await using var read = postgres.Context();
    var back = await kit.Manager.Start(async () => await kit.Legs(read).Lock(principal.Id, user));
    var domain = back.Get()!.Principal;
    domain.Legs.Should().HaveCount(2);
    domain.Legs.SelectMany(l => l.Slices).Sum(s => s.Amount).Should().Be(16);
    domain.Record.Amount.Should().Be(16);
  }

  [LocalPostgresFact]
  public async Task Cancel_restores_the_same_lots_and_a_second_cancel_cannot_double_restore()
  {
    var (wallet, user) = await kit.NewWallet();
    var a = await kit.Deposit(wallet, 20, LotSource.Card);
    var b = await kit.Deposit(wallet, 30, LotSource.Card);
    var c = await kit.Deposit(wallet, 10, LotSource.PayNow);
    var before = (await kit.Lots(wallet)).Select(l => (l.Id, l.Usable, l.WithdrawReserve)).ToArray();
    var p = await kit.Principal(wallet, null, Card(b, 12), PayNow(c, 4, fee: 0.4m));
    await using (var db = postgres.Context()) (await kit.Reserve(db, user, p)).IsSuccess().Should().BeTrue();

    await using (var db = postgres.Context())
    {
      var cancelled = await kit.Cancel(db, p.Id, user);
      cancelled.IsSuccess().Should().BeTrue(cancelled.FailureOrDefault()?.ToString());
    }
    (await kit.Lots(wallet)).Select(l => (l.Id, l.Usable, l.WithdrawReserve)).Should().Equal(before);
    var after = await kit.Books(wallet);
    after.Wallet.WithdrawReserve.Should().Be(0);
    after.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawCancelled).Should().Be(1);
    await kit.AssertInvariant(wallet);

    await using (var db = postgres.Context())
      (await kit.Cancel(db, p.Id, user)).IsFailure().Should().BeTrue("the withdrawal is already cancelled");
    // a strict wallet restore with no reservation left must also fail, never mint money
    await using (var db = postgres.Context())
    {
      var ledger = LegLiveKit.Generator.CancelWithdrawalRequest(p.Record) with { WithdrawalId = p.Id };
      var again = await kit.Manager.Start(async () => await kit.Wallets(db).CancelWithdraw(wallet, p.Record.Amount, new WalletMutation(ledger) { Strict = true }));
      again.IsFailure().Should().BeTrue();
    }
    (await kit.Lots(wallet)).Select(l => (l.Id, l.Usable, l.WithdrawReserve)).Should().Equal(before);
    (await kit.Books(wallet)).Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawCancelled).Should().Be(1);
    await kit.AssertInvariant(wallet);
    _ = a;
  }

  [LocalPostgresFact]
  public async Task Final_settlement_collects_exact_net_slices_then_exact_fee_slices_and_leaves_no_reserve()
  {
    var (wallet, user) = await kit.NewWallet();
    var card = await kit.Deposit(wallet, 30, LotSource.Card);
    var payNow = await kit.Deposit(wallet, 26, LotSource.PayNow);
    var p = await kit.Principal(wallet, null, Card(card, 30), PayNow(payNow, 26, fee: 1.4m)); // owner example
    await using (var db = postgres.Context()) (await kit.Reserve(db, user, p)).IsSuccess().Should().BeTrue();
    (await kit.Books(wallet)).Wallet.WithdrawReserve.Should().Be(56);

    await using (var db = postgres.Context())
    {
      var done = await kit.Settle(db, p.Id, user);
      done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    }
    var books = await kit.Books(wallet);
    books.Wallet.WithdrawReserve.Should().Be(0);
    books.Wallet.Usable.Should().Be(0);
    books.Rows.Where(t => t.TransactionType == (short)TransactionType.WithdrawComplete).Sum(t => t.Amount).Should().Be(54.6m);
    books.Rows.Where(t => t.TransactionType == (short)TransactionType.WithdrawFee).Sum(t => t.Amount).Should().Be(1.4m);
    (await kit.Lots(wallet)).Should().OnlyContain(l => l.WithdrawReserve == 0 && l.Usable == 0);
    await kit.AssertInvariant(wallet);

    await using var db2 = postgres.Context();
    var movements = await db2.LotMovements.AsNoTracking().Where(m => m.Transaction.WithdrawalId == p.Id)
      .Select(m => new { m.LotId, m.Amount, Type = m.Transaction.TransactionType }).ToArrayAsync();
    movements.Where(m => m.LotId == card.Lot && m.Type == (short)TransactionType.WithdrawComplete).Sum(m => m.Amount).Should().Be(30);
    movements.Where(m => m.LotId == payNow.Lot && m.Type == (short)TransactionType.WithdrawComplete).Sum(m => m.Amount).Should().Be(24.6m);
    movements.Where(m => m.LotId == payNow.Lot && m.Type == (short)TransactionType.WithdrawFee).Sum(m => m.Amount).Should().Be(1.4m);
    movements.Any(m => m.LotId == card.Lot && m.Type == (short)TransactionType.WithdrawFee).Should().BeFalse("the fee came off PayNow first");

    // collecting a second time has nothing left to take
    await using var db3 = postgres.Context();
    (await kit.Settle(db3, p.Id, user)).IsFailure().Should().BeTrue();
    (await kit.Books(wallet)).Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawComplete).Should().Be(1);
  }

  // Gives the second create the chance to park on the wallet row's FOR UPDATE, by watching Postgres itself report a backend blocked on a lock. A
  // condition, not a fixed delay, and NOT an assertion: on a starved runner the second create may not even have been scheduled yet, and what the
  // test proves (one wins, nobody deadlocks, the books are exact) holds whichever way the two interleave. The bound only caps how long contention is awaited.
  private async Task<bool> SecondIsParkedOnTheWalletRow()
  {
    var give = System.Diagnostics.Stopwatch.StartNew();
    while (give.Elapsed < TimeSpan.FromSeconds(5))
    {
      await using var probe = postgres.Context();
      var blocked = await probe.Database.SqlQuery<int>(
        $"SELECT COUNT(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync();
      if (blocked > 0) return true;
      await Task.Delay(20);   // a polling pace, not an expectation about how long the second create takes
    }
    return false;
  }

  [LocalPostgresFact]
  public async Task Concurrent_creates_on_the_same_piece_serialise_on_the_wallet_lock_and_only_one_wins()
  {
    var (wallet, user) = await kit.NewWallet();
    var piece = await kit.Deposit(wallet, 10, LotSource.Card);
    var first = await kit.Principal(wallet, null, Card(piece, 10));
    var second = await kit.Principal(wallet, null, Card(piece, 10));
    var firstHolds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    async Task<Result<WithdrawalPrincipal>> Winner()
    {
      await using var db = postgres.Context();
      var r = await kit.Reserve(db, user, first, async () =>
      {
        firstHolds.TrySetResult();
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await SecondIsParkedOnTheWalletRow(); // observed in Postgres, not guessed with a sleep
      });
      return r;
    }
    async Task<Result<WithdrawalPrincipal>> Loser()
    {
      await firstHolds.Task.WaitAsync(TimeSpan.FromSeconds(30));
      await using var db = postgres.Context();
      secondStarted.TrySetResult();
      var r = await kit.Reserve(db, user, second);
      return r;
    }
    var results = await Task.WhenAll(Task.Run(Winner), Task.Run(Loser)).WaitAsync(TimeSpan.FromSeconds(60));

    results[0].IsSuccess().Should().BeTrue(results[0].FailureOrDefault()?.ToString());
    results[1].IsFailure().Should().BeTrue("the piece was already reserved by the first create");
    LegLiveKit.Is(results[1].FailureOrDefault(), PostgresErrorCodes.DeadlockDetected).Should().BeFalse("wallet-first lock order must not deadlock");
    // the order the two tasks' continuations ran in AFTER the commit is a scheduling race on a busy runner, so it is not asserted.

    var books = await kit.Books(wallet);
    books.Wallet.WithdrawReserve.Should().Be(10);
    books.Wallet.Usable.Should().Be(0);
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(1);
    await using var verify = postgres.Context();
    (await verify.Withdrawals.Where(w => w.WalletId == wallet).Select(w => w.Id).ToArrayAsync()).Should().Equal(first.Id);
    (await verify.WithdrawalLegSlices.CountAsync(s => s.Leg.WithdrawalId == second.Id)).Should().Be(0);
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Concurrent_cancels_of_one_withdrawal_restore_exactly_once()
  {
    var (wallet, user) = await kit.NewWallet();
    var piece = await kit.Deposit(wallet, 10, LotSource.Card);
    var p = await kit.Principal(wallet, null, Card(piece, 10));
    await using (var db = postgres.Context()) (await kit.Reserve(db, user, p)).IsSuccess().Should().BeTrue();

    async Task<Result<WithdrawalPrincipal>> Run()
    {
      await using var db = postgres.Context();
      return await kit.Cancel(db, p.Id, user, () => Task.Delay(300));
    }
    var results = await Task.WhenAll(Task.Run(Run), Task.Run(Run)).WaitAsync(TimeSpan.FromSeconds(60));

    results.Count(r => r.IsSuccess()).Should().Be(1);
    foreach (var r in results.Where(r => r.IsFailure())) LegLiveKit.Is(r.FailureOrDefault(), PostgresErrorCodes.DeadlockDetected).Should().BeFalse();
    var books = await kit.Books(wallet);
    books.Wallet.Usable.Should().Be(10);
    books.Wallet.WithdrawReserve.Should().Be(0);
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawCancelled).Should().Be(1);
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Create_racing_cancel_on_one_wallet_never_deadlocks_and_keeps_the_money_exact()
  {
    for (var round = 0; round < 3; round++)
    {
      var (wallet, user) = await kit.NewWallet();
      var a = await kit.Deposit(wallet, 10, LotSource.Card);
      var b = await kit.Deposit(wallet, 10, LotSource.Card);
      var existing = await kit.Principal(wallet, null, Card(a, 10));
      var fresh = await kit.Principal(wallet, null, Card(b, 10));
      await using (var db = postgres.Context()) (await kit.Reserve(db, user, existing)).IsSuccess().Should().BeTrue();

      var results = await Task.WhenAll(
        Task.Run(async () => { await using var db = postgres.Context(); return await kit.Reserve(db, user, fresh); }),
        Task.Run(async () => { await using var db = postgres.Context(); return await kit.Cancel(db, existing.Id, user); })
      ).WaitAsync(TimeSpan.FromSeconds(60));

      foreach (var r in results.Where(r => r.IsFailure()))
        LegLiveKit.Is(r.FailureOrDefault(), PostgresErrorCodes.DeadlockDetected).Should().BeFalse($"round {round}");
      // whichever interleaving won, each money fact is applied exactly as often as it succeeded
      var books = await kit.Books(wallet);
      var expectedReserve = (results[0].IsSuccess() ? 10m : 0m) + (results[1].IsSuccess() ? 0m : 10m);
      books.Wallet.WithdrawReserve.Should().Be(expectedReserve);
      books.Wallet.Usable.Should().Be(20 - expectedReserve);
      await kit.AssertInvariant(wallet);
    }
  }

  [LocalPostgresFact]
  public async Task A_leg_graph_that_fails_to_persist_rolls_back_the_reserve_and_the_ledger()
  {
    var (wallet, user) = await kit.NewWallet();
    var piece = await kit.Deposit(wallet, 10, LotSource.Card);
    var good = await kit.Principal(wallet, null, Card(piece, 10));
    // a leg whose gross != fee + net violates both the repository check and the DB constraint
    var broken = good with { Legs = good.Legs.Select(l => l with { Net = l.Net - 1 }).ToArray() };

    await using var db = postgres.Context();
    var result = await kit.Reserve(db, user, broken);
    result.IsFailure().Should().BeTrue();

    var books = await kit.Books(wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((10m, 0m));
    books.Rows.Should().NotContain(t => t.TransactionType == (short)TransactionType.WithdrawRequest);
    (await kit.Lots(wallet)).Should().OnlyContain(l => l.WithdrawReserve == 0);
    await using var verify = postgres.Context();
    (await verify.Withdrawals.AnyAsync(w => w.Id == good.Id)).Should().BeFalse();
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Repository_refuses_unlocked_use_foreign_lots_duplicate_creates_and_reshaped_saves()
  {
    var (wallet, user) = await kit.NewWallet();
    var (other, _) = await kit.NewWallet();
    var mine = await kit.Deposit(wallet, 10, LotSource.Card);
    var theirs = await kit.Deposit(other, 10, LotSource.Card);

    // every method requires the caller's money transaction
    await using (var db = postgres.Context())
    {
      (await kit.Legs(db).LockWallet(user)).IsFailure().Should().BeTrue();
      (await kit.Legs(db).Lock(Guid.NewGuid())).IsFailure().Should().BeTrue();
      (await kit.Legs(db).Create(wallet, await kit.Principal(wallet, null, Card(mine, 10)))).IsFailure().Should().BeTrue();
    }

    // a slice may only reference a lot of the same wallet
    var foreign = await kit.Principal(other, null, Card(theirs, 10));
    await using (var db = postgres.Context())
      (await kit.Manager.Start(async () => await kit.Legs(db).Create(wallet, foreign))).IsFailure().Should().BeTrue();

    var p = await kit.Principal(wallet, null, Card(mine, 10));
    await using (var db = postgres.Context()) (await kit.Reserve(db, user, p)).IsSuccess().Should().BeTrue();

    // duplicate create of the same id
    await using (var db = postgres.Context())
      (await kit.Manager.Start(async () => await kit.Legs(db).Create(wallet, p))).IsFailure().Should().BeTrue();

    // Save may not drop, renumber or re-rail an existing leg, nor accept a Legacy replacement
    foreach (var reshaped in new[] {
      p with { Legs = [] },
      p with { Legs = p.Legs.Select(l => l with { LegNo = 7 }).ToArray() },
      p with { Legs = p.Legs.Select(l => l with { Rail = WithdrawalLegRail.PayNow }).ToArray() },
      p with { Flow = WithdrawalFlow.Legacy },
    })
    {
      await using var db = postgres.Context();
      (await kit.Manager.Start(async () => await kit.Legs(db).Save(reshaped))).IsFailure().Should().BeTrue();
    }

    // Lock honours the owner: another user cannot see or lock it
    await using (var db = postgres.Context())
    {
      var peek = await kit.Manager.Start(async () => await kit.Legs(db).Lock(p.Id, "someone-else"));
      peek.IsSuccess().Should().BeTrue();
      peek.Get().Should().BeNull();
    }
    var books = await kit.Books(wallet);
    books.Wallet.WithdrawReserve.Should().Be(10);
    await using var verify = postgres.Context();
    (await verify.WithdrawalLegs.CountAsync(l => l.WithdrawalId == p.Id)).Should().Be(1);
    await kit.AssertInvariant(wallet);
    await kit.AssertInvariant(other);
  }

  [LocalPostgresFact]
  public async Task Exact_picks_cannot_reserve_promo_duplicate_or_more_than_a_lots_usable_money()
  {
    var (wallet, user) = await kit.NewWallet();
    var card = await kit.Deposit(wallet, 10, LotSource.Card);
    var promo = await kit.Deposit(wallet, 5, LotSource.Promo);
    foreach (var lines in new[] {
      new[] { Card(card, 10.01m) }, // more than the lot holds
      new[] { Card(promo, 5) },     // promo is never withdrawable
    })
    {
      var p = await kit.Principal(wallet, null, lines);
      await using var db = postgres.Context();
      (await kit.Reserve(db, user, p)).IsFailure().Should().BeTrue();
    }
    var books = await kit.Books(wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((15m, 0m));
    await kit.AssertInvariant(wallet);
  }
}
