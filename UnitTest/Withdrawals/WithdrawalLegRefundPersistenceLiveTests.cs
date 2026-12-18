using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

public class WithdrawalLegRefundPersistenceLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task A_late_create_error_cannot_overwrite_tracked_stale_callback_evidence()
  {
    foreach (var status in new[] { RefundFragmentStatus.Settled, RefundFragmentStatus.Failed })
    {
    var kit = new LegLiveKit(postgres); var (wallet, user) = await kit.NewWallet();
    var card = await kit.Deposit(wallet, 20, LotSource.Card);
    var p = await kit.Principal(wallet, null, new LegLiveKit.Line(card, 10, 1, WithdrawalLegRail.Card));
    await using (var db = postgres.Context()) p = (await kit.Reserve(db, user, p)).Get();
    var f = new WithdrawalRefundFragment { Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = card.Payment!.Value,
      PaymentIntentId = card.Intent!, RequestId = $"{p.Id}-L1-1", Amount = 9, AirwallexRefundId = null,
      Status = RefundFragmentStatus.Created, CreatedAt = DateTime.UtcNow, SettledAt = null };
    await using (var db = postgres.Context())
      (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([f])).IsSuccess().Should().BeTrue();
    await using var stale = postgres.Context();
    var repository = new WithdrawalRefundRepository(stale, NullLogger<WithdrawalRefundRepository>.Instance);
    (await repository.GetByRequestId(f.RequestId)).Get()!.Status.Should().Be(RefundFragmentStatus.Created);
    stale.ChangeTracker.Entries().Should().BeEmpty("gateway reads must not retain a stale fragment identity map");
    await stale.WithdrawalRefunds.SingleAsync(x => x.Id == f.Id); // simulate an earlier tracked claim
    DateTime? settled = status == RefundFragmentStatus.Settled ? new DateTime(2026, 12, 18, 1, 0, 0, DateTimeKind.Utc) : null;
    await using (var callback = postgres.Context())
      (await new WithdrawalRefundRepository(callback, NullLogger<WithdrawalRefundRepository>.Instance)
        .Update(f.Id, status, "rfd_exact_callback", settled, "ARN-exact")).IsSuccess().Should().BeTrue();
    var after = (await repository.RecordCreateError(f.Id, "late transport error")).Get()!;
    (after.Status, after.AirwallexRefundId, after.SettledAt, after.AcquirerReferenceNumber, after.LastError)
      .Should().Be((status, "rfd_exact_callback", settled, "ARN-exact", null));
    await using var verify = postgres.Context();
    var persisted = await verify.WithdrawalRefunds.SingleAsync(x => x.Id == f.Id);
    persisted.AirwallexRefundId.Should().Be("rfd_exact_callback");
    persisted.Status.Should().Be((byte)status); persisted.LastError.Should().BeNull();
    await kit.AssertInvariant(wallet);
    }
  }
}
