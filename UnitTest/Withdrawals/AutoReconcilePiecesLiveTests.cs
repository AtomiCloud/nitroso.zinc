using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using Domain.Payment;
using Domain.Transaction;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;

namespace UnitTest.Withdrawals;

// The automatic reconcile worker over a PIECES (single-source card) withdrawal on real Postgres: the Due
// query's leg clause and MinAge anchor, a leg settling counts as movement (backoff reset), and a refused
// card leg goes back to the wallet exactly once (#113) — all through the real WithdrawalService routing.
public class AutoReconcilePiecesLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private const string Visa = "card:visa-4242";

  // one request scope: the real WithdrawalService routing pieces withdrawals to the rig's leg service
  private static (IWithdrawalService Svc, IAsyncDisposable Db) Scope(Rig rig)
  {
    var (legs, _, db) = rig.Build();
    var manager = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db,
      Microsoft.Extensions.Options.Options.Create(new AppOption { WalletPiecesEnabled = rig.Config.Enabled }));
    var svc = new WithdrawalService(new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance),
      new App.Modules.Wallets.Data.WalletRepository(db, NullLogger<App.Modules.Wallets.Data.WalletRepository>.Instance,
        Microsoft.Extensions.Options.Options.Create(new AppOption { WalletPiecesEnabled = rig.Config.Enabled })),
      new App.Modules.Transactions.Data.TransactionRepository(db, NullLogger<App.Modules.Transactions.Data.TransactionRepository>.Instance),
      LegLiveKit.Generator, rig.Gateway, manager, new App.Modules.Withdrawals.FeeCalculator(new FakeFees(PieceFixtures.TwoAndHalf)),
      rig.Gateway, new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance), rig.Gateway,
      new LegSettings(rig.Settings),
      new PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance), legService: legs);
    return (svc, db);
  }

  private static void Refund(Rig rig, WithdrawalLeg leg, PayoutOutcome outcome)
  {
    var id = LegGateway.RefundId(leg.GetRequestId());
    rig.Gateway.RefundStatuses[id] = new RefundStatus
    {
      Outcome = outcome, ConfirmationNumber = id, AcquirerReferenceNumber = outcome == PayoutOutcome.Settled ? "ARN-1" : null,
      GatewayStatus = outcome switch { PayoutOutcome.Settled => "SETTLED", PayoutOutcome.Failed => "FAILED", _ => "ACCEPTED" },
    };
  }

  private async Task<decimal> Sum(Guid wallet, TransactionType type) =>
    (await kit.Books(wallet)).Rows.Where(t => t.TransactionType == (short)type).Sum(t => t.Amount);

  [LocalPostgresFact]
  public async Task The_worker_settles_one_card_leg_then_returns_the_refused_one_exactly_once()
  {
    var rig = await NewRig();
    await rig.Card(20);
    await rig.Card(30);
    var p = await rig.CreateSource(Visa, 50m);
    await rig.ApproveOk(p.Id);
    var legs = (await rig.Read(p.Id)).Legs.OrderBy(l => l.LegNo).ToArray();
    legs.Should().HaveCount(2).And.OnlyContain(l => l.Status == WithdrawalLegStatus.Processing);
    var refunds = 0;
    rig.Gateway.RefundStatusAnswer = id =>
    {
      Interlocked.Increment(ref refunds);
      return Task.FromResult<CSharp_Result.Result<RefundStatus>>(rig.Gateway.RefundStatuses.TryGetValue(id, out var s) ? s
        : new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = id, AcquirerReferenceNumber = null, GatewayStatus = "ACCEPTED" });
    };
    var auto = AutoReconcileKit.Worker(pg.Context, () => Scope(rig), [p.Id], AutoReconcileKit.Fast(minAgeSeconds: 30));

    // legs sent seconds ago: the webhook gets the first go
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    refunds.Should().Be(0);

    // old enough; leg 1 settled at the gateway, leg 2 still in flight: leg 1 completes, the rest waits
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WithdrawalLegs\" SET \"PayoutRequestedAt\" = {DateTime.UtcNow.AddMinutes(-5)} WHERE \"WithdrawalId\" = {p.Id}");
    Refund(rig, legs[0], PayoutOutcome.Settled);
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    var mid = await rig.Read(p.Id);
    mid.Legs.Single(l => l.LegNo == 1).Status.Should().Be(WithdrawalLegStatus.Completed);
    mid.Legs.Single(l => l.LegNo == 2).Status.Should().Be(WithdrawalLegStatus.Processing);
    mid.Status.Status.Should().Be(WithdrawStatus.Processing);
    await using (var db = pg.Context())
      (await AutoReconcileKit.Backoff(db, p.Id)).Should().BeNull("a leg settling is movement: back to the normal cadence");

    // leg 2 refused by the card (provably): it goes back to the wallet once and the withdrawal completes
    Refund(rig, legs[1], PayoutOutcome.Failed);
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    var done = await rig.Read(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    done.Legs.Single(l => l.LegNo == 2).Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    (await Sum(rig.Wallet, TransactionType.WithdrawComplete)).Should().Be(20m);
    (await Sum(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(29.50m);
    await kit.AssertInvariant(rig.Wallet);

    // nothing left in flight: the next cycle asks the gateway nothing and moves nothing
    var asked = refunds;
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    refunds.Should().Be(asked);
    (await Sum(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(29.50m);
    (await Sum(rig.Wallet, TransactionType.WithdrawComplete)).Should().Be(20m);
  }
}
