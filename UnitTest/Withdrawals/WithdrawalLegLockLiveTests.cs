using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

public class WithdrawalLegLockLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Binding_callback_waits_for_the_same_real_advisory_lock_as_the_outbound_send()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20); var p = await rig.Create((fund, 20));
    var enteredPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finishPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    rig.Gateway.AsyncPayoutBehavior = async request => {
      enteredPost.SetResult(); await finishPost.Task.WaitAsync(TimeSpan.FromSeconds(30));
      return new PayoutConfirmation { Id = LegGateway.TransferId(request.RequestId), GatewayStatus = "PROCESSING" };
    };
    var approval = Task.Run(() => rig.Approve(p.Id));
    await enteredPost.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var callback = Task.Run(() => rig.Run(s => s.ObservePayout(p.Id, 1, 1,
      LegGateway.TransferId($"{p.Id}-L1-1"), PayoutOutcome.InFlight, "SENT")));
    await using var db = postgres.Context();
    await using var monitor = new NpgsqlConnection(db.Database.GetConnectionString()); await monitor.OpenAsync();
    var blocked = 0;
    try
    {
      for (var i = 0; i < 200; i++)
      {
        await using var cmd = new NpgsqlCommand("SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock' AND query LIKE '%pg_advisory_lock%'", monitor);
        blocked = (int)(await cmd.ExecuteScalarAsync())!;
        if (blocked > 0) break; await Task.Delay(50);
      }
    }
    finally { finishPost.TrySetResult(); }
    var results = await Task.WhenAll(approval, callback).WaitAsync(TimeSpan.FromSeconds(30));
    blocked.Should().BeGreaterThan(0, "the binding callback must share the send lock");
    foreach (var r in results) r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    rig.Gateway.PayoutCalls.Should().ContainSingle();
    var current = await rig.Read(p.Id);
    current.Legs.Single().Payout!.ConfirmationNumber.Should().Be(LegGateway.TransferId($"{p.Id}-L1-1"));
    await rig.Settle(p.Id, 1);
    (await Ledger(rig.Wallet)).Should().Be((19.5m, 0.5m, 1, 1));
    await kit.AssertInvariant(rig.Wallet);
  }
}
