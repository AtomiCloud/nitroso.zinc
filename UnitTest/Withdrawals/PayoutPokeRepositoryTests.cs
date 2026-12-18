using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Real-PostgreSQL checks for the two lookups a payout webhook "poke" relies
// on (opt-in: ZINC_TEST_POSTGRES_BIN). All data is synthetic.
public class PayoutPokeRepositoryTests(WalletPiecesLivePostgres postgres)
  : IClassFixture<WalletPiecesLivePostgres>
{
  private async Task<Guid> Withdrawal(
    WithdrawStatus status,
    DateTime createdAt,
    WithdrawalMethod method = WithdrawalMethod.PayNow,
    decimal? fee = 4m,
    string? transferId = null
  )
  {
    await using var db = postgres.Context();
    var walletId = Guid.NewGuid();
    var user = $"poke-{walletId:N}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData { Id = walletId, UserId = user });
    var id = Guid.NewGuid();
    db.Withdrawals.Add(new WithdrawalData
    {
      Id = id,
      WalletId = walletId,
      CreatedAt = createdAt,
      Status = (byte)status,
      Method = (byte)method,
      Amount = 10m,
      Fee = fee,
      PayoutAttempt = fee == null ? 0 : 1,
      ConfirmationNumber = transferId,
    });
    await db.SaveChangesAsync();
    return id;
  }

  [LocalPostgresFact]
  public async Task Open_payouts_are_processing_payouts_paynow_first_then_legacy_card_refunds_oldest_first_and_capped()
  {
    // own rows only: the fixture database is shared inside this class
    await using (var clean = postgres.Context())
      await clean.Withdrawals.ExecuteDeleteAsync();
    var t0 = DateTime.UtcNow.AddDays(-10);
    var newest = await Withdrawal(WithdrawStatus.Processing, t0.AddHours(3));
    var oldest = await Withdrawal(WithdrawStatus.Processing, t0.AddHours(1));
    var middle = await Withdrawal(WithdrawStatus.Processing, t0.AddHours(2));
    // legacy card refunds in flight are reconciled too (they were never swept)
    var cardNew = await Withdrawal(WithdrawStatus.Processing, t0.AddHours(5), method: WithdrawalMethod.CardRefund);
    var cardOld = await Withdrawal(WithdrawStatus.Processing, t0.AddHours(4), method: WithdrawalMethod.CardRefund);
    // excluded: other status, never approved (no payout), on either rail
    await Withdrawal(WithdrawStatus.Pending, t0);
    await Withdrawal(WithdrawStatus.Completed, t0);
    await Withdrawal(WithdrawStatus.RequireManualIntervention, t0);
    await Withdrawal(WithdrawStatus.Processing, t0, fee: null);
    await Withdrawal(WithdrawStatus.RequireManualIntervention, t0, method: WithdrawalMethod.CardRefund);
    await Withdrawal(WithdrawStatus.Pending, t0, method: WithdrawalMethod.CardRefund);
    await Withdrawal(WithdrawStatus.Processing, t0, method: WithdrawalMethod.CardRefund, fee: null);

    await using var db = postgres.Context();
    var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);

    var allRes = await repo.OpenPayoutIds(50);
    allRes.IsSuccess().Should().BeTrue();
    var all = allRes.SuccessOrDefault()!;
    all.Should().Equal(oldest, cardOld, middle, cardNew, newest);

    // bounded: card refunds take at most half of the cap, oldest first, interleaved
    var cappedRes = await repo.OpenPayoutIds(2);
    cappedRes.IsSuccess().Should().BeTrue();
    var capped = cappedRes.SuccessOrDefault()!;
    capped.Should().Equal(oldest, cardOld);
    (await repo.OpenPayoutIds(1)).SuccessOrDefault()!.Should().Equal(oldest);

    // a recently re-checked payout moves behind never-checked / staler ones
    await using (var stamp = postgres.Context())
      await stamp.Withdrawals.Where(x => x.Id == oldest).ExecuteUpdateAsync(s => s.SetProperty(x => x.GatewayCheckedAt, DateTime.UtcNow));
    var rotated = await repo.OpenPayoutIds(50);
    rotated.IsSuccess().Should().BeTrue();
    rotated.SuccessOrDefault()!.Should().Equal(middle, cardOld, newest, cardNew, oldest);

    // card refunds rotate by their own last look too
    await using (var stamp = postgres.Context())
      await stamp.Withdrawals.Where(x => x.Id == cardOld).ExecuteUpdateAsync(s => s.SetProperty(x => x.GatewayCheckedAt, DateTime.UtcNow));
    (await repo.OpenPayoutIds(50)).SuccessOrDefault()!.Should().Equal(middle, cardNew, newest, cardOld, oldest);
  }

  [LocalPostgresFact]
  public async Task Transfer_id_lookup_matches_only_that_payouts_withdrawal()
  {
    // Completed rows: never part of the open-payout test's result set
    var mine = await Withdrawal(WithdrawStatus.Completed, DateTime.UtcNow, transferId: "tr-poke-1");
    await Withdrawal(WithdrawStatus.Completed, DateTime.UtcNow, transferId: "tr-poke-2");
    // same transfer id on a card refund / un-approved row is not a payout match
    await Withdrawal(WithdrawStatus.Completed, DateTime.UtcNow, method: WithdrawalMethod.CardRefund, transferId: "tr-poke-card");
    await Withdrawal(WithdrawStatus.Completed, DateTime.UtcNow, fee: null, transferId: "tr-poke-nofee");

    await using var db = postgres.Context();
    var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);

    var hit = await repo.FindIdByTransferId("tr-poke-1");
    hit.IsSuccess().Should().BeTrue();
    hit.SuccessOrDefault().Should().Be(mine);
    foreach (var none in new[] { "nope", "tr-poke-card", "tr-poke-nofee" })
    {
      var miss = await repo.FindIdByTransferId(none);
      miss.IsSuccess().Should().BeTrue();
      miss.SuccessOrDefault().Should().BeNull();
    }
  }
}
