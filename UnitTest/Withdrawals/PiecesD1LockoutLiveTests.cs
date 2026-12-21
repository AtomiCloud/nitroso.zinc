using App.Modules.Wallets.Data.Lots;
using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// D1 review #1 and #2, pieces ON, real PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN). No customer may end up
// with no withdrawal form that works:
//   #1 an ACTIVATED wallet whose lot sums match but which EnsureLots refuses (ledger rows without lot
//      movements): the exact pieces reserve used to answer 409 without the legacy flag and roll back the
//      PiecesBroken mark, while the classic form answered withdrawal_flow_upgraded;
//   #2 a wallet that converts but was never activated was refused by both forms.
// Plus the fallback for a PiecesBroken / lots-mismatch wallet, and a pieces + classic race on one wallet.
// Synthetic rows only.
public class PiecesD1LockoutLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private const string PayNowSource = WithdrawalSource.PayNowKey;

  // an old writer moved money out and back with no piece movements: the sums still match the wallet,
  // but WalletPiecesWriter.EnsureLots refuses it ("Ledger contains money movements without pieces")
  private async Task MoveMoneyWithoutPieces(Guid wallet)
  {
    await using var db = pg.Context();
    foreach (var (from, to) in new[] { ("Usable", "BunnyBooker"), ("BunnyBooker", "Usable") })
      db.Transactions.Add(new()
      {
        Id = Guid.NewGuid(), WalletId = wallet, CreatedAt = DateTime.UtcNow, Amount = 1,
        TransactionType = (short)TransactionType.Transfer, From = from, To = to, Description = "synthetic",
      });
    await db.SaveChangesAsync();
  }

  private async Task<App.Modules.Wallets.Data.WalletData> WalletRow(Guid wallet)
  {
    await using var db = pg.Context();
    return await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == wallet);
  }

  private async Task<Result<WithdrawalQuote>> Quote(Rig rig, decimal amount)
  {
    var (_, pieces, db) = rig.Build();
    await using var _ = db;
    return await pieces.QuoteSource(rig.User, PayNowSource, amount, true);
  }

  private static async Task<Result<WithdrawalPrincipal>> CreatePieces(Rig rig, string quoteHash, decimal amount)
  {
    var (svc, _, db) = rig.Build();
    await using var _ = db;
    return await svc.Create(rig.User, CreatePiecesWithdrawal.FromSource(PayNowSource, amount, quoteHash,
      "TAN AH KOW", "+65 9123 4567", Guid.NewGuid()));
  }

  private async Task<Result<WithdrawalPrincipal>> CreateClassic(Rig rig, decimal amount)
  {
    await using var db = pg.Context();
    try { return await PiecesD1FallbackLiveTests.Service(db, new LegGateway()).Create(rig.User, PiecesD1FallbackLiveTests.PayNow(amount)); }
    catch (Exception e) { return e; }
  }

  private async Task<Result<WithdrawalSourcesView>> Sources(Rig rig)
  {
    var (_, pieces, db) = rig.Build();
    await using var _ = db;
    return await pieces.Sources(rig.User, true);
  }

  private static WithdrawalPiecesException Problem<T>(Result<T> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject;

  [LocalPostgresFact]
  public async Task An_activated_wallet_whose_sums_match_but_EnsureLots_refuses_is_sent_to_the_classic_form_and_withdraws()
  {
    var rig = await NewRig();
    await rig.PayNow(20);
    (await WalletRow(rig.Wallet)).PiecesVersion.Should().Be(1, "the first deposit activated its pieces");
    // the customer quotes while the wallet is healthy; then money moves without pieces
    var quote = await Quote(rig, 5);
    quote.IsSuccess().Should().BeTrue(quote.FailureOrDefault()?.ToString());
    await MoveMoneyWithoutPieces(rig.Wallet);

    // before the fix (no settler): the exact reserve is refused with no legacy flag, and its rollback
    // undoes the PiecesBroken mark EnsureLots set
    var locked = await CreatePieces(rig, quote.Get().QuoteHash, 5);
    Problem(locked).Code.Should().Be(PiecesProblem.PiecesUnavailable);
    Problem(locked).LegacyWithdrawal.Should().BeNull();
    (await WalletRow(rig.Wallet)).PiecesBroken.Should().BeFalse("the refused exact reserve rolled the mark back");

    // with the settler wired (as DI does): the wallet is marked broken for good and the 409 says so
    rig.UseSettler = true;
    var refused = await CreatePieces(rig, quote.Get().QuoteHash, 5);
    Problem(refused).Code.Should().Be(PiecesProblem.PiecesUnavailable);
    Problem(refused).LegacyWithdrawal.Should().BeTrue("argon shows the classic form for this wallet");
    var wallet = await WalletRow(rig.Wallet);
    wallet.PiecesBroken.Should().BeTrue("committed in the settler's own transaction");
    (wallet.Usable, wallet.WithdrawReserve).Should().Be((20m, 0m), "the refused withdrawal reserved nothing");

    // the sources endpoint agrees, and the classic form goes through
    Problem(await Sources(rig)).LegacyWithdrawal.Should().BeTrue();
    var classic = await CreateClassic(rig, 5);
    classic.IsSuccess().Should().BeTrue(classic.FailureOrDefault()?.ToString());
    classic.Get().Flow.Should().Be(WithdrawalFlow.Legacy);
    wallet = await WalletRow(rig.Wallet);
    (wallet.Usable, wallet.WithdrawReserve).Should().Be((15m, 5m));
  }

  [LocalPostgresFact]
  public async Task The_sources_endpoint_flags_such_a_wallet_before_any_withdrawal_is_tried()
  {
    // with the settler: flagged, and the broken mark is committed at once
    var settled = await NewRig();
    settled.UseSettler = true;
    await settled.PayNow(20);
    await MoveMoneyWithoutPieces(settled.Wallet);
    Problem(await Sources(settled)).LegacyWithdrawal.Should().BeTrue();
    (await WalletRow(settled.Wallet)).PiecesBroken.Should().BeTrue();

    // without a settler (older wiring) it is still flagged: Load mirrors EnsureLots's refusals
    var plain = await NewRig();
    await plain.PayNow(20);
    await MoveMoneyWithoutPieces(plain.Wallet);
    Problem(await Sources(plain)).LegacyWithdrawal.Should().BeTrue();
    (await WalletRow(plain.Wallet)).PiecesBroken.Should().BeFalse("only a settler writes");
    (await CreateClassic(plain, 5)).IsSuccess().Should().BeTrue("the classic form accepts it");
  }

  [LocalPostgresFact]
  public async Task A_broken_wallet_and_a_wallet_whose_lots_differ_from_it_both_fall_back_with_the_flag()
  {
    var broken = await NewRig();
    await broken.PayNow(20);
    await using (var db = pg.Context())
      await db.Wallets.Where(w => w.Id == broken.Wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.PiecesBroken, true));

    var mismatch = await NewRig();
    await mismatch.PayNow(20);
    // a cent the lots do not hold (e.g. an old pod moved it with pieces off)
    await using (var db = pg.Context())
      await db.Wallets.Where(w => w.Id == mismatch.Wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.Usable, 20.01m));

    foreach (var rig in new[] { broken, mismatch })
    {
      await using (var db = pg.Context())
        (await new WalletPiecesFallback(db).LegacyWithdrawalAllowed(rig.Wallet)).Get().Should().BeTrue();
      Problem(await Sources(rig)).LegacyWithdrawal.Should().BeTrue();
      rig.UseSettler = true;
      Problem(await Sources(rig)).LegacyWithdrawal.Should().BeTrue();
      var classic = await CreateClassic(rig, 5);
      classic.IsSuccess().Should().BeTrue(classic.FailureOrDefault()?.ToString());
      var wallet = await WalletRow(rig.Wallet);
      wallet.PiecesBroken.Should().BeTrue();
      wallet.WithdrawReserve.Should().Be(5);
    }
    (await WalletRow(mismatch.Wallet)).Usable.Should().Be(15.01m, "the classic reserve moved exactly the amount asked");
  }

  [LocalPostgresFact]
  public async Task A_wallet_that_converts_but_was_never_activated_is_activated_on_its_first_visit()
  {
    LedgerReplayTests.Ledger l;
    await using (var seed = pg.Context())
      (l, _, _, _) = await D1Seed.TwoSeatsOneCancelled(seed, 405);
    var user = $"d1-{l.WalletId:N}";
    (await WalletRow(l.WalletId)).PiecesVersion.Should().Be(0);

    // without a settler: refused by both forms (the review's #2)
    await using (var db = pg.Context())
    {
      var notYet = await new WithdrawalPiecesRepository(db, NullLogger<WithdrawalPiecesRepository>.Instance).Load(user);
      Problem(notYet).LegacyWithdrawal.Should().BeNull();
    }

    // with the settler: the first visit activates it exactly, and the pieces form works
    var rig = new Rig(this, l.WalletId, user) { UseSettler = true };
    var settler = rig.NewSettler();
    await using (var db = pg.Context())
    {
      var loaded = await new WithdrawalPiecesRepository(db, NullLogger<WithdrawalPiecesRepository>.Instance, settler).Load(user);
      loaded.IsSuccess().Should().BeTrue(loaded.FailureOrDefault()?.ToString());
      loaded.Get()!.Lots.Sum(x => x.Usable + x.BookingReserve + x.WithdrawReserve).Should().Be(l.Balance.Usable + l.Balance.BookingReserve);
    }
    var wallet = await WalletRow(l.WalletId);
    (wallet.PiecesVersion, wallet.PiecesBroken).Should().Be((1, false));
    await using (var db = pg.Context())
      (await db.WalletLots.CountAsync(x => x.WalletId == l.WalletId)).Should().BeGreaterThan(0);
    // a second visit writes nothing
    (await settler.Settle(user)).Get().Should().Be(PiecesSettled.Ready);
    (await WalletRow(l.WalletId)).PiecesVersion.Should().Be(1);
    // and the classic form still answers withdrawal_flow_upgraded: this wallet uses pieces
    Problem(await CreateClassic(rig, 5)).Code.Should().Be("withdrawal_flow_upgraded");
  }

  [LocalPostgresFact]
  public async Task A_never_activated_wallet_the_replay_refuses_is_flagged_but_not_marked_broken_by_a_read()
  {
    // its bookings are missing, so the two same-train seats stay ambiguous: the replay refuses it. That
    // refusal can rest on booking state that is not final yet, so a read must not mark it for good
    LedgerReplayTests.Ledger l;
    await using (var seed = pg.Context())
      (l, _, _, _) = await D1Seed.TwoSeatsOneCancelled(seed, 406, withBookings: false);
    var user = $"d1-{l.WalletId:N}";
    var rig = new Rig(this, l.WalletId, user) { UseSettler = true };
    await using (var db = pg.Context())
    {
      var loaded = await new WithdrawalPiecesRepository(db, NullLogger<WithdrawalPiecesRepository>.Instance, rig.NewSettler()).Load(user);
      Problem(loaded).LegacyWithdrawal.Should().BeTrue("the classic form is offered");
    }
    var wallet = await WalletRow(l.WalletId);
    (wallet.PiecesBroken, wallet.PiecesVersion).Should().Be((false, 0), "still eligible for activation later");
    var classic = await CreateClassic(rig, 5);
    classic.IsSuccess().Should().BeTrue(classic.FailureOrDefault()?.ToString());
  }

  [LocalPostgresFact]
  public async Task A_pieces_and_a_classic_withdrawal_racing_on_one_wallet_never_both_take_money()
  {
    for (var round = 0; round < 3; round++)
    {
      // an unusable wallet: only the classic form may take money
      var stuck = await NewRig();
      stuck.UseSettler = true;
      await stuck.PayNow(20);
      var quote = (await Quote(stuck, 5)).Get();
      await MoveMoneyWithoutPieces(stuck.Wallet);
      var race = await Task.WhenAll(CreatePieces(stuck, quote.QuoteHash, 5), CreateClassic(stuck, 5));
      race[0].IsSuccess().Should().BeFalse("an unusable wallet never withdraws by pieces");
      var wallet = await WalletRow(stuck.Wallet);
      (wallet.Usable + wallet.WithdrawReserve).Should().Be(20m);
      wallet.WithdrawReserve.Should().Be(race[1].IsSuccess() ? 5m : 0m);
      wallet.PiecesBroken.Should().BeTrue();
      // the customer is never locked out: the classic form works on a retry if the race lost it
      if (race[1].IsFailure())
        (await CreateClassic(stuck, 5)).IsSuccess().Should().BeTrue();

      // a healthy wallet: only the pieces form may take money
      var healthy = await NewRig();
      await healthy.PayNow(20);
      var ok = (await Quote(healthy, 5)).Get();
      var race2 = await Task.WhenAll(CreatePieces(healthy, ok.QuoteHash, 5), CreateClassic(healthy, 5));
      race2[1].IsSuccess().Should().BeFalse("a wallet whose pieces work never withdraws the classic way");
      var h = await WalletRow(healthy.Wallet);
      (h.Usable + h.WithdrawReserve).Should().Be(20m);
      h.WithdrawReserve.Should().Be(race2[0].IsSuccess() ? 5m : 0m);
      h.PiecesBroken.Should().BeFalse();
      await using var db = pg.Context();
      (await db.WalletLots.Where(x => x.WalletId == healthy.Wallet).SumAsync(x => x.Usable + x.WithdrawReserve)).Should().Be(20m,
        "the pieces still add up to the wallet");
    }
  }
}
