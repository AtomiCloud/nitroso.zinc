using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Real-PostgreSQL round trip of the customer-entered PayNow payee name
// through the existing PayeeName column (opt-in: ZINC_TEST_POSTGRES_BIN).
// All data is synthetic.
public class WithdrawalPayeeNameStorageTests(WalletPiecesLivePostgres postgres)
  : IClassFixture<WalletPiecesLivePostgres>
{
  private async Task<(Guid WalletId, string UserId)> Wallet()
  {
    await using var db = postgres.Context();
    var walletId = Guid.NewGuid();
    var user = $"payee-{walletId:N}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData { Id = walletId, UserId = user });
    await db.SaveChangesAsync();
    return (walletId, user);
  }

  [LocalPostgresFact]
  public async Task Paynow_payee_names_round_trip_through_the_column()
  {
    foreach (var name in new[] { "Jane Ann Tan", "Nguyễn Văn An", "陈伟", "தமிழ் செல்வி", "O'Neil-Smith, J." })
      await RoundTrip(name);
  }

  private async Task RoundTrip(string name)
  {
    var (walletId, user) = await Wallet();
    Guid id;
    await using (var db = postgres.Context())
    {
      var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);
      var created = await repo.Create(walletId, new WithdrawalRecord
      {
        Amount = 25m,
        Method = WithdrawalMethod.PayNow,
        PayNowNumber = "91234567",
        PayeeName = name,
      });
      created.IsSuccess().Should().BeTrue();
      created.SuccessOrDefault()!.Record.PayeeName.Should().Be(name);
      id = created.SuccessOrDefault()!.Id;
    }

    await using (var fresh = postgres.Context())
    {
      (await fresh.Withdrawals.AsNoTracking().SingleAsync(x => x.Id == id)).PayeeName.Should().Be(name);
      var repo = new WithdrawalRepository(fresh, NullLogger<WithdrawalRepository>.Instance);
      var read = (await repo.Get(id, user)).SuccessOrDefault();
      read!.Principal.Record.PayeeName.Should().Be(name);
    }
  }

  [LocalPostgresFact]
  public async Task Card_refund_rows_store_no_payee_name()
  {
    var (walletId, _) = await Wallet();
    await using var db = postgres.Context();
    var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);
    var created = await repo.Create(walletId, new WithdrawalRecord
    {
      Amount = 25m,
      Method = WithdrawalMethod.CardRefund,
      PayNowNumber = null,
    });
    created.IsSuccess().Should().BeTrue();
    var id = created.SuccessOrDefault()!.Id;
    await using var fresh = postgres.Context();
    (await fresh.Withdrawals.AsNoTracking().SingleAsync(x => x.Id == id))
      .PayeeName.Should().BeNull();
  }
}
