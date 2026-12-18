using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using Domain.Withdrawal;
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
  public async Task Open_payouts_are_processing_paynow_with_a_payout_oldest_first_and_capped()
  {
    var t0 = DateTime.UtcNow.AddDays(-10);
    var newest = await Withdrawal(WithdrawStatus.Processing, t0.AddHours(3));
    var oldest = await Withdrawal(WithdrawStatus.Processing, t0.AddHours(1));
    var middle = await Withdrawal(WithdrawStatus.Processing, t0.AddHours(2));
    // excluded: other status, card refund, never approved (no payout)
    await Withdrawal(WithdrawStatus.Pending, t0);
    await Withdrawal(WithdrawStatus.Completed, t0);
    await Withdrawal(WithdrawStatus.RequireManualIntervention, t0);
    await Withdrawal(WithdrawStatus.Processing, t0, method: WithdrawalMethod.CardRefund);
    await Withdrawal(WithdrawStatus.Processing, t0, fee: null);

    await using var db = postgres.Context();
    var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);

    var all = (await repo.OpenPayNowPayoutIds(50)).SuccessOrDefault()!;
    all.Should().Equal(oldest, middle, newest);

    var capped = (await repo.OpenPayNowPayoutIds(2)).SuccessOrDefault()!;
    capped.Should().Equal(oldest, middle);
  }

  [LocalPostgresFact]
  public async Task Transfer_id_lookup_matches_only_that_payouts_withdrawal()
  {
    var mine = await Withdrawal(WithdrawStatus.Processing, DateTime.UtcNow, transferId: "tr-poke-1");
    await Withdrawal(WithdrawStatus.Processing, DateTime.UtcNow, transferId: "tr-poke-2");

    await using var db = postgres.Context();
    var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);

    (await repo.FindIdByTransferId("tr-poke-1")).SuccessOrDefault().Should().Be(mine);
    (await repo.FindIdByTransferId("nope")).SuccessOrDefault().Should().BeNull();
  }
}
