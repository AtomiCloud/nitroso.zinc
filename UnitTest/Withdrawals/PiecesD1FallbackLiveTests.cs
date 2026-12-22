using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Admin;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;

namespace UnitTest.Withdrawals;

// D1 legacy-withdrawal fallback, pieces ON, real PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN): a wallet
// whose pieces cannot be built exactly still withdraws the classic way (flagged for admins); a wallet
// whose pieces build is told to use the pieces flow. Synthetic rows only.
public class PiecesD1FallbackLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  private static IOptions<AppOption> On => Options.Create(new AppOption { WalletPiecesEnabled = true });

  internal static WithdrawalService Service(MainDbContext db, LegGateway gateway, bool fallback = true) => new(
    new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance),
    new WalletRepository(db, NullLogger<WalletRepository>.Instance, On),
    new App.Modules.Transactions.Data.TransactionRepository(db, NullLogger<App.Modules.Transactions.Data.TransactionRepository>.Instance),
    new TransactionGenerator(), gateway,
    new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db, On),
    new App.Modules.Withdrawals.FeeCalculator(new FakeFees(PieceFixtures.TwoAndHalf)), gateway,
    new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance), gateway,
    new LegSettings(new WithdrawalSettingsRecord { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false }),
    new App.Modules.Withdrawals.Data.PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance),
    piecesConfig: new FakePiecesConfig { Enabled = true },
    audit: AdminAuditKit.Log(db, new TestAuditActor { Id = "customer", Kind = AdminAuditActorKinds.User }),
    piecesFallback: fallback ? new WalletPiecesFallback(db) : null);

  internal static WithdrawalRecord PayNow(decimal amount) =>
    new() { Amount = amount, Method = WithdrawalMethod.PayNow, PayNowNumber = "+65-91234567", PayeeName = "Jane Tan" };

  [LocalPostgresFact]
  public async Task A_wallet_the_replay_refuses_withdraws_the_classic_way_and_is_flagged_while_a_good_one_is_upgraded()
  {
    await using var seed = postgres.Context();
    // stuck: its bookings are gone from the Bookings table, so the two same-train seats stay ambiguous
    var (L, Kept, Cancelled, Cancel) = await D1Seed.TwoSeatsOneCancelled(seed, 401, withBookings: false);
    // convertible: the same history with its bookings
    var good = await D1Seed.TwoSeatsOneCancelled(seed, 402);

    static string User(Guid w) => $"d1-{w:N}";
    var gateway = new LegGateway();

    // the sources endpoint tells argon which form to show
    await using (var db = postgres.Context())
    {
      var pieces = new WithdrawalPiecesRepository(db, NullLogger<WithdrawalPiecesRepository>.Instance);
      var refused = await pieces.Load(User(L.WalletId));
      refused.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.LegacyWithdrawal.Should().BeTrue();
      var notYet = await pieces.Load(User(good.L.WalletId));
      notYet.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.LegacyWithdrawal.Should().BeNull(
        "its pieces build on its first money operation: not a fallback");
    }

    // a wallet whose pieces build: the classic form is refused (unchanged behaviour)
    await using (var db = postgres.Context())
    {
      var upgraded = await Service(db, gateway).Create(User(good.L.WalletId), PayNow(5));
      upgraded.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("withdrawal_flow_upgraded");
    }
    // without the fallback wired (older wiring) even the stuck wallet is refused, as before D1
    await using (var db = postgres.Context())
    {
      var before = await Service(db, gateway, fallback: false).Create(User(L.WalletId), PayNow(5));
      before.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("withdrawal_flow_upgraded");
    }

    // the stuck wallet: the classic withdrawal goes through
    await using (var db = postgres.Context())
    {
      var created = await Service(db, gateway).Create(User(L.WalletId), PayNow(5));
      created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
      created.Get().Flow.Should().Be(WithdrawalFlow.Legacy);
    }
    await using var check = postgres.Context();
    var wallet = await check.Wallets.AsNoTracking().SingleAsync(w => w.Id == L.WalletId);
    (wallet.Usable, wallet.WithdrawReserve).Should().Be((L.Balance.Usable - 5, 5m));
    wallet.PiecesBroken.Should().BeTrue("admins see it on the pieces pages");
    (await check.WalletLots.CountAsync(l => l.WalletId == L.WalletId)).Should().Be(0, "no pieces are invented");
    var audit = await AdminAuditKit.Rows(check, q => q.Where(a => a.WalletId == L.WalletId));
    audit.Should().ContainSingle(a => a.Type == AdminAuditTypes.WithdrawalPiecesFallback && a.Amount == 5,
      "every fallback withdrawal is on the admin audit trail, the customer's own included");
    // the good wallet was not touched by the refused call
    (await check.Wallets.AsNoTracking().SingleAsync(w => w.Id == good.L.WalletId)).WithdrawReserve.Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task A_wallet_whose_pieces_add_up_but_cannot_be_hydrated_also_falls_back()
  {
    await using var seed = postgres.Context();
    var (L, Kept, Cancelled, Cancel) = await D1Seed.TwoSeatsOneCancelled(seed, 403);
    var user = $"d1-{L.WalletId:N}";
    var applied = await new WalletPiecesBackfill(seed).Run(new() { DryRun = false, WalletIds = [L.WalletId] });
    applied.Get().Wallets.Single().Status.Should().Be("applied");
    // an old writer moved money out and back with no piece movements: the sums still match the wallet,
    // but EnsureLots refuses it ("money movements without pieces"), and a pieces withdrawal is exact
    // (its refusal rolls back): without the fallback this customer would be stuck
    foreach (var (from, to) in new[] { ("Usable", "BunnyBooker"), ("BunnyBooker", "Usable") })
      seed.Transactions.Add(new()
      {
        Id = Guid.NewGuid(), WalletId = L.WalletId, CreatedAt = DateTime.UtcNow, Amount = 1,
        TransactionType = (short)TransactionType.Transfer, From = from, To = to, Description = "synthetic",
      });
    await seed.SaveChangesAsync();

    await using (var db = postgres.Context())
      (await new WalletPiecesFallback(db).LegacyWithdrawalAllowed(L.WalletId)).Get().Should().BeTrue();
    await using (var db = postgres.Context())
    {
      var created = await Service(db, new LegGateway()).Create(user, PayNow(5));
      created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
    }
    await using var check = postgres.Context();
    (await check.Wallets.AsNoTracking().SingleAsync(x => x.Id == L.WalletId)).PiecesBroken.Should().BeTrue();
  }
}
