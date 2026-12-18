using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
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
using UnitTest.Wallets;
using MoneyManager = App.Modules.System.TransactionManager;

namespace UnitTest.Withdrawals;

// Uses private Unix-socket-only Postgres from the existing opt-in fixture.
// Every user and funding row is synthetic; no gateway or app config is used.
public class WithdrawalLegPersistenceLiveTests(WalletPiecesLivePostgres postgres)
  : IClassFixture<WalletPiecesLivePostgres>
{
  private static readonly TransactionGenerator Generator = new();
  private static MoneyManager Manager() => new(NullLogger<MoneyManager>.Instance);
  private static WalletRepository Wallets(MainDbContext db) => new(db, NullLogger<WalletRepository>.Instance,
    Options.Create(new AppOption { WalletPiecesEnabled = true }));
  private static TransactionRepository Ledger(MainDbContext db) => new(db, NullLogger<TransactionRepository>.Instance);
  private static WithdrawalLegRepository Legs(MainDbContext db) => new(db, NullLogger<WithdrawalLegRepository>.Instance);

  [LocalPostgresFact]
  public async Task Exact_non_fifo_reserve_and_cancel_persist_the_same_piece_identity()
  {
    var (wallet, user) = await NewWallet();
    var older = await Fund(wallet, 10);
    var newer = await Fund(wallet, 10);
    var principal = Principal(newer, 4);
    (await Reserve(wallet, user, principal)).IsSuccess().Should().BeTrue();
    await Check(wallet, 16, 4, (older, 10, 0), (newer, 6, 4));

    await using (var db = postgres.Context())
    {
      var result = await Manager().Start<WithdrawalPrincipal>(async () => {
        var locked = await Legs(db).Lock(principal.Id, user);
        locked.IsSuccess().Should().BeTrue();
        var w = locked.Get()!;
        var ledger = Generator.CancelWithdrawalRequest(w.Principal.Record) with { WithdrawalId = principal.Id };
        var restored = await Wallets(db).CancelWithdraw(wallet, 4, new WalletMutation(ledger) { Strict = true });
        if (restored.IsFailure()) return restored.FailureOrDefault();
        var recorded = await Ledger(db).Create(wallet, ledger);
        if (recorded.IsFailure()) return recorded.FailureOrDefault();
        return await Legs(db).Save(w.Principal with { Status = new() { Status = WithdrawStatus.Cancel },
          Legs = w.Principal.Legs.Select(l => l with { Status = WithdrawalLegStatus.Cancelled }).ToArray() });
      });
      result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    }
    await Check(wallet, 20, 0, (older, 10, 0), (newer, 10, 0));
    await using var verify = postgres.Context();
    var persisted = await new WithdrawalRepository(verify, NullLogger<WithdrawalRepository>.Instance).Get(principal.Id, user);
    persisted.Get()!.Principal.Legs.Single().Slices.Single().LotId.Should().Be(newer);
    persisted.Get()!.Principal.Flow.Should().Be(WithdrawalFlow.Pieces);
  }

  [LocalPostgresFact]
  public async Task Exact_net_then_fee_collection_preserves_the_ledger_and_every_piece_sum()
  {
    var (wallet, user) = await NewWallet();
    var older = await Fund(wallet, 10);
    var newer = await Fund(wallet, 10);
    var p = Principal(newer, 4);
    (await Reserve(wallet, user, p)).IsSuccess().Should().BeTrue();
    await using (var db = postgres.Context())
    {
      var settled = await Manager().Start<WithdrawalPrincipal>(async () => {
        var locked = await Legs(db).Lock(p.Id);
        if (locked.IsFailure()) return locked.FailureOrDefault();
        foreach (var (record, amount) in new[] {
          (Generator.CompleteWithdrawalRequest(p.Record, 1), 3m),
          (Generator.WithdrawalFeeCharge(p.Record, 1), 1m) })
        {
          var ledger = record with { WithdrawalId = p.Id };
          var withdrawn = await Wallets(db).Withdraw(wallet, amount,
            new WalletMutation(ledger) { Slices = [new LotSlice(newer, amount)] });
          if (withdrawn.IsFailure()) return withdrawn.FailureOrDefault();
          var recorded = await Ledger(db).Create(wallet, ledger);
          if (recorded.IsFailure()) return recorded.FailureOrDefault();
        }
        return await Legs(db).Save(locked.Get()!.Principal with {
          Status = new() { Status = WithdrawStatus.Completed }, ReserveCollectedAt = DateTime.UtcNow,
          Legs = p.Legs.Select(l => l with { Status = WithdrawalLegStatus.Completed }).ToArray(),
        });
      });
      settled.IsSuccess().Should().BeTrue(settled.FailureOrDefault()?.ToString());
    }
    await Check(wallet, 16, 0, (older, 10, 0), (newer, 6, 0));
    await using var verify = postgres.Context();
    var rows = await verify.Transactions.Where(t => t.WithdrawalId == p.Id).ToArrayAsync();
    rows.Single(t => t.TransactionType == (short)TransactionType.WithdrawComplete).Amount.Should().Be(3);
    rows.Single(t => t.TransactionType == (short)TransactionType.WithdrawFee).Amount.Should().Be(1);
    (await verify.LotMovements.Where(m => rows.Select(t => t.Id).Contains(m.TransactionId)).Select(m => m.LotId).Distinct().ToArrayAsync())
      .Should().Equal(newer);
  }

  [LocalPostgresFact]
  public async Task Broken_piece_state_aborts_a_strict_money_transaction_before_any_reserve_or_leg_persists()
  {
    var (wallet, user) = await NewWallet();
    var lot = await Fund(wallet, 10);
    await using (var db = postgres.Context())
      await db.Wallets.Where(w => w.Id == wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.PiecesBroken, true));
    var p = Principal(lot, 4);
    var act = () => Reserve(wallet, user, p);
    await act.Should().ThrowAsync<Domain.Exceptions.WithdrawalPiecesException>();
    await using var verify = postgres.Context();
    var row = await verify.Wallets.SingleAsync(w => w.Id == wallet);
    row.Usable.Should().Be(10); row.WithdrawReserve.Should().Be(0);
    (await verify.Withdrawals.AnyAsync(w => w.Id == p.Id)).Should().BeFalse();
    (await verify.Transactions.AnyAsync(t => t.WithdrawalId == p.Id)).Should().BeFalse();
    (await verify.WalletLots.SingleAsync(l => l.Id == lot)).Usable.Should().Be(10);
  }

  private async Task<(Guid Wallet, string User)> NewWallet()
  {
    await using var db = postgres.Context();
    var id = Guid.NewGuid(); var user = $"synthetic-leg-{id:N}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData { Id = id, UserId = user });
    await db.SaveChangesAsync();
    return (id, user);
  }

  private async Task<Guid> Fund(Guid wallet, decimal amount)
  {
    await using var db = postgres.Context();
    var row = Generator.AdminInflow(amount, "Synthetic test funding");
    var result = await Manager().Start<TransactionPrincipal>(async () => {
      var deposited = await Wallets(db).Deposit(wallet, amount, new WalletMutation(row, LotSource.AdminCredit));
      if (deposited.IsFailure()) return deposited.FailureOrDefault();
      return await Ledger(db).Create(wallet, row);
    });
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    return row.Id;
  }

  private Task<Result<WithdrawalPrincipal>> Reserve(Guid wallet, string user, WithdrawalPrincipal p) =>
    ReserveWithContext(wallet, user, p);

  private async Task<Result<WithdrawalPrincipal>> ReserveWithContext(Guid wallet, string user, WithdrawalPrincipal p)
  {
    await using var db = postgres.Context();
    return await Manager().Start<WithdrawalPrincipal>(async () => {
      var locked = await Legs(db).LockWallet(user);
      if (locked.IsFailure()) return locked.FailureOrDefault();
      var row = Generator.CreateWithdrawalRequest(p.Record) with { WithdrawalId = p.Id };
      var reserve = await Wallets(db).PrepareWithdraw(wallet, p.Record.Amount,
        new WalletMutation(row) { Picks = p.Legs.SelectMany(l => l.Slices).Select(s => new LotPick(s.LotId, s.Amount)).ToArray() });
      if (reserve.IsFailure()) return reserve.FailureOrDefault();
      var recorded = await Ledger(db).Create(wallet, row);
      if (recorded.IsFailure()) return recorded.FailureOrDefault();
      return await Legs(db).Create(wallet, p);
    });
  }

  private static WithdrawalPrincipal Principal(Guid lot, decimal gross)
  {
    var id = Guid.NewGuid(); var now = DateTime.UtcNow;
    return new() {
      Id = id, CreatedAt = now, Flow = WithdrawalFlow.Pieces,
      Record = new() { Amount = gross, Method = WithdrawalMethod.Pieces, PayNowNumber = "+65-91234567", PayeeName = "Test Person" },
      Status = new() { Status = WithdrawStatus.Pending }, Payout = null, Complete = null,
      Legs = [new WithdrawalLeg { Id = Guid.NewGuid(), WithdrawalId = id, LegNo = 1, Rail = WithdrawalLegRail.PayNow,
        Gross = gross, Fee = 1, Net = gross - 1, Verified = true,
        Slices = [new(lot, gross, 1, LotSource.AdminCredit, now)] }],
    };
  }

  private async Task Check(Guid wallet, decimal usable, decimal reserve, params (Guid Id, decimal Usable, decimal Reserve)[] expected)
  {
    await using var db = postgres.Context();
    var row = await db.Wallets.SingleAsync(w => w.Id == wallet);
    var lots = await db.WalletLots.Where(l => l.WalletId == wallet).ToArrayAsync();
    row.Usable.Should().Be(usable); row.WithdrawReserve.Should().Be(reserve); row.PiecesBroken.Should().BeFalse();
    lots.Sum(l => l.Usable).Should().Be(row.Usable);
    lots.Sum(l => l.BookingReserve).Should().Be(row.BookingReserve);
    lots.Sum(l => l.WithdrawReserve).Should().Be(row.WithdrawReserve);
    foreach (var item in expected)
    {
      var lot = lots.Single(l => l.Id == item.Id);
      lot.Usable.Should().Be(item.Usable); lot.WithdrawReserve.Should().Be(item.Reserve);
    }
  }
}
