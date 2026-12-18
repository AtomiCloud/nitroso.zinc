using CSharp_Result;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

public class WithdrawalLegIdempotencyLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Concurrent_same_key_creates_replay_the_one_persisted_reserve()
  {
    var rig = await NewRig();
    var card = await rig.Card(20);
    var picks = new[] { new QuotePick(card.Lot, 20) };
    string hash;
    { var (_, pieces, db) = rig.Build(); await using (db) hash = (await pieces.Quote(rig.User, picks, true)).Get().QuoteHash; }
    var key = Guid.NewGuid();
    var request = new CreatePiecesWithdrawal(picks, hash, null, null, key);
    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    rig.BeforeSettings = async () => {
      if (Interlocked.Increment(ref calls) != 1) return;
      held.SetResult(); await started.Task.WaitAsync(TimeSpan.FromSeconds(20)); await Task.Delay(150);
    };
    async Task<Result<CreatedPiecesWithdrawal>> Create(bool second)
    {
      if (second) { await held.Task.WaitAsync(TimeSpan.FromSeconds(20)); started.SetResult(); }
      var (svc, _, db) = rig.Build(); await using var _db = db;
      return await svc.CreateWithOutcome(rig.User, request);
    }
    var results = await Task.WhenAll(Task.Run(() => Create(false)), Task.Run(() => Create(true))).WaitAsync(TimeSpan.FromSeconds(45));
    foreach (var r in results) r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    results.Select(r => r.Get().Principal.Id).Distinct().Should().ContainSingle();
    results.Count(r => r.Get().Replayed).Should().Be(1);
    var books = await kit.Books(rig.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((0m, 20m));
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(1);
    await using var verify = postgres.Context();
    (await verify.Withdrawals.CountAsync(w => w.WalletId == rig.Wallet)).Should().Be(1);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Concurrent_cancel_and_reject_retry_a_changed_wallet_and_return_one_domain_conflict()
  {
    var rig = await NewRig(); var card = await rig.Card(20);
    var p = await rig.Create((card, 20));
    await using var hold = postgres.Context();
    await using var tx = await hold.Database.BeginTransactionAsync();
    await hold.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Wallets\" SET \"Usable\" = \"Usable\" WHERE \"Id\" = {rig.Wallet}");
    var cancel = Task.Run(() => rig.Run(s => s.Cancel(p.Id, rig.User, "cancel")));
    var reject = Task.Run(() => rig.Run(s => s.Reject(p.Id, rig.User, "reject")));
    await using var monitor = new NpgsqlConnection(hold.Database.GetConnectionString());
    await monitor.OpenAsync();
    var blocked = 0;
    for (var i = 0; i < 200; i++)
    {
      await using var cmd = new NpgsqlCommand("SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock'", monitor);
      blocked = (int)(await cmd.ExecuteScalarAsync())!;
      if (blocked >= 2) break;
      await Task.Delay(50);
    }
    await tx.CommitAsync();
    blocked.Should().BeGreaterThanOrEqualTo(2, "both operations read their snapshot before the held wallet row changes");
    var results = await Task.WhenAll(cancel, reject).WaitAsync(TimeSpan.FromSeconds(30));
    results.Count(r => r.IsSuccess()).Should().Be(1);
    results.Single(r => r.IsFailure()).FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>()
      .Which.Code.Should().Be("withdrawal_in_flight");
    var books = await kit.Books(rig.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((20m, 0m));
    books.Rows.Count(t => t.TransactionType is (short)TransactionType.WithdrawCancelled or (short)TransactionType.WithdrawRejected).Should().Be(1);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Retry_after_cancellation_returns_original_without_quote_or_second_reserve()
  {
    var rig = await NewRig(); var card = await rig.Card(20);
    var picks = new[] { new QuotePick(card.Lot, 20) };
    var (svc, pieces, db) = rig.Build(); await using var _db = db;
    var q = (await pieces.Quote(rig.User, picks, true)).Get();
    var request = new CreatePiecesWithdrawal(picks, q.QuoteHash, null, null, Guid.NewGuid());
    var p = (await svc.Create(rig.User, request)).Get();
    await rig.Do(s => s.Cancel(p.Id, rig.User, "cancelled"));
    var replay = (await svc.CreateWithOutcome(rig.User, request with { QuoteHash = "stale" })).Get();
    replay.Replayed.Should().BeTrue(); replay.Principal.Id.Should().Be(p.Id);
    replay.Principal.Status.Status.Should().Be(WithdrawStatus.Cancel);
    var conflict = await svc.Create(rig.User, request with { Picks = [new QuotePick(card.Lot, 19)] });
    var error = conflict.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject;
    error.Code.Should().Be("idempotency_conflict"); error.WithdrawalId.Should().Be(p.Id);
    var books = await kit.Books(rig.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((20m, 0m));
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(1);
    await kit.AssertInvariant(rig.Wallet);
  }
}
