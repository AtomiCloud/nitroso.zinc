using App.Modules.Transactions.Data;
using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Contract v2.0 on real Postgres: single-source create, the card-refund-failed
// return to the wallet and its accounting, through the real service and every
// real repository (wallet FOR UPDATE -> pieces -> ledger -> legs). Opt-in with
// ZINC_TEST_POSTGRES_BIN; synthetic rows only, no gateway.
public class SingleSourceLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private const string Visa = "card:visa-4242"; // live deposits carry no fingerprint

  private async Task<(decimal Usable, decimal Reserve)> Wallet(Guid wallet)
  {
    var books = await kit.Books(wallet);
    return (books.Wallet.Usable, books.Wallet.WithdrawReserve);
  }

  private async Task<decimal> Sum(Guid wallet, TransactionType type) =>
    (await kit.Books(wallet)).Rows.Where(t => t.TransactionType == (short)type).Sum(t => t.Amount);

  [LocalPostgresFact]
  public async Task The_single_read_carries_each_slices_whole_top_up_and_the_approve_audit_names_card_and_top_up()
  {
    var rig = await NewRig();
    await rig.Card(20);
    await rig.Card(30);
    var p = await rig.CreateSource(Visa, 40m);

    var legs = (await rig.Read(p.Id)).Legs;
    legs.Select(l => (l.Slices.Single().Amount, l.Slices.Single().TopUpAmount)).Should().Equal((20m, 20m), (20m, 30m));

    await rig.ApproveOk(p.Id);
    await using var db = pg.Context();
    var row = (await UnitTest.Admin.AdminAuditKit.Rows(db, q => q.Where(x => x.WithdrawalId == p.Id))).Single();
    var stored = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(row.Details)!;
    stored["legDetail"].Should().Be(Domain.Audit.AdminAuditPass.LegDetail(legs))
      .And.MatchRegex(@"^1\|Card\|visa\|[0-9a-f-]{36}\|\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ\|20\.00\|");
    stored["legDetail"]!.Split(';').SelectMany(e => e.Split('|')).Should().NotContain("4242", "last4 is never stored in the trail");
  }

  [LocalPostgresFact]
  public async Task Card_source_create_persists_the_source_and_reserves_oldest_first()
  {
    var rig = await NewRig();
    var oldest = await rig.Card(20);
    var newest = await rig.Card(30);
    var payNow = await rig.PayNow(26);
    (await rig.Sources()).Sources.Select(s => (s.Key, s.Available)).Should().Equal((Visa, 50m), ("paynow", 26m));

    var p = await rig.CreateSource(Visa, 40m);
    await kit.AssertInvariant(rig.Wallet);
    var read = await rig.Read(p.Id);
    read.Source.Should().Be(new WithdrawalSource(Visa, WithdrawalSourceKind.Card, new Domain.Withdrawal.Pieces.PieceCard("visa", "4242")));
    read.Legs.Select(l => (l.Rail, l.Slices.Single().LotId, l.Gross, l.Fee)).Should().Equal(
      (WithdrawalLegRail.Card, oldest.Lot, 20m, 0m), (WithdrawalLegRail.Card, newest.Lot, 20m, 1.00m));
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[oldest.Lot].WithdrawReserve, lots[newest.Lot].WithdrawReserve, lots[payNow.Lot].Usable).Should().Be((20m, 20m, 26m));
    (await Wallet(rig.Wallet)).Should().Be((36m, 40m));

    // replay: same key, same source and amount -> the original, no second reserve
    var key = read.ClientRequestId!.Value;
    var replay = await rig.Run(s => s.Create(rig.User, CreatePiecesWithdrawal.FromSource(Visa, 40.00m, null, null, null, key)));
    replay.Get().Id.Should().Be(p.Id);
    (await Wallet(rig.Wallet)).Should().Be((36m, 40m));
    var conflict = await rig.Run(s => s.Create(rig.User, CreatePiecesWithdrawal.FromSource(Visa, 10m, null, null, null, key)));
    Code(conflict).Should().Be("idempotency_conflict");
    (await Wallet(rig.Wallet)).Should().Be((36m, 40m));
  }

  [LocalPostgresFact]
  public async Task A_failed_card_leg_returns_its_gross_to_the_same_piece_and_the_money_is_withdrawable_by_PayNow()
  {
    var rig = await NewRig();
    var first = await rig.Card(20);
    var second = await rig.Card(30);
    var deposit = await rig.PayNow(5);
    (await Wallet(rig.Wallet)).Should().Be((55m, 0m));

    var p = await rig.CreateSource(Visa, 50m);
    await rig.ApproveOk(p.Id);
    await rig.Settle(p.Id, 1);
    await rig.FailCard(p.Id, 2);

    var read = await rig.Read(p.Id);
    read.Status.Status.Should().Be(WithdrawStatus.Completed);
    var leg = read.Legs.Single(l => l.LegNo == 2);
    leg.Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    leg.ReturnedAt.Should().NotBeNull();
    leg.Refund!.Status.Should().Be(RefundFragmentStatus.Failed, "the failed fragment stays as evidence");

    // exact books (fair-share fee): 20 refunded, fee 2.5% of the 20 paid = 0.50 held back, 29.50 back on piece 2
    (await Sum(rig.Wallet, TransactionType.WithdrawComplete)).Should().Be(20m);
    (await Sum(rig.Wallet, TransactionType.WithdrawFee)).Should().Be(0.50m);
    (await Sum(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(29.50m);
    (await kit.Books(rig.Wallet)).Rows.Single(t => t.TransactionType == (short)TransactionType.WithdrawReturned)
      .WithdrawalId.Should().Be(p.Id);
    (await Wallet(rig.Wallet)).Should().Be((34.50m, 0m));
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[first.Lot].Usable, lots[second.Lot].Usable, lots[deposit.Lot].Usable).Should().Be((0m, 29.50m, 5m));
    lots.Values.Should().OnlyContain(l => l.WithdrawReserve == 0m);
    await kit.AssertInvariant(rig.Wallet);

    var sources = (await rig.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available)).Should().Equal(("paynow", 34.50m));
    sources.Single().Reasons.Should().Contain("card_refund_failed");

    // the next money operation re-hydrates the pieces from movements incl. the return
    var again = await rig.CreateSource("paynow", 34.50m);
    again.Legs.Single().Slices.Select(s => s.LotId).Should().BeEquivalentTo(new[] { second.Lot, deposit.Lot });
    await kit.AssertInvariant(rig.Wallet);
    (await Wallet(rig.Wallet)).Should().Be((0m, 34.50m));
    var cancelled = await rig.Do(s => s.Cancel(again.Id, rig.User, "changed my mind"));
    cancelled.Status.Status.Should().Be(WithdrawStatus.Cancel);
    (await Wallet(rig.Wallet)).Should().Be((34.50m, 0m));
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Every_leg_failing_rejects_the_withdrawal_with_all_money_back_and_never_returns_twice()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1, proven: false);
    (await rig.Read(p.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Failed);
    (await Wallet(rig.Wallet)).Should().Be((0m, 30m), "no proof, no return");

    var leg = (await rig.Read(p.Id)).Legs.Single();
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(leg.GetRequestId()));
    await rig.Do(s => s.Sync(p.Id));
    await rig.Do(s => s.Sync(p.Id));
    // a replayed failure event is a stale no-op: it never returns the money twice
    (await rig.Run(s => s.ObserveRefund(p.Id, 1, leg.Attempt, LegGateway.RefundId(leg.GetRequestId()), Domain.Withdrawal.PayoutOutcome.Failed, "FAILED")))
      .FailureOrDefault().Should().BeOfType<StalePayoutEventException>();

    var read = await rig.Read(p.Id);
    read.Status.Status.Should().Be(WithdrawStatus.Rejected);
    read.ReserveCollectedAt.Should().NotBeNull();
    (await kit.Books(rig.Wallet)).Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawReturned).Should().Be(1);
    (await Wallet(rig.Wallet)).Should().Be((30m, 0m));
    await kit.AssertInvariant(rig.Wallet);
    Code(await rig.Run(s => s.Reject(p.Id, rig.User, "again"))).Should().Be("withdrawal_in_flight");
    (await Wallet(rig.Wallet)).Should().Be((30m, 0m));
  }

  [LocalPostgresFact]
  public async Task Rejecting_after_a_partial_return_releases_exactly_the_rest_and_the_pieces_stay_whole()
  {
    var rig = await NewRig();
    var first = await rig.Card(20);
    var second = await rig.Card(30);
    var p = await rig.CreateSource(Visa, 50m);
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1);               // proven: back to the wallet
    await rig.FailCard(p.Id, 2, proven: false); // not proven yet: stays reserved
    (await Wallet(rig.Wallet)).Should().Be((20m, 30m));
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
    await kit.AssertInvariant(rig.Wallet);

    // the gateway can now prove leg 2 failed too: the admin rejects (the reject's own proof)
    var leg2 = (await rig.Read(p.Id)).Legs.Single(l => l.LegNo == 2);
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(leg2.GetRequestId()));
    var rejected = await rig.Do(s => s.Reject(p.Id, rig.User, "card refunds failed"));
    rejected.Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await Wallet(rig.Wallet)).Should().Be((50m, 0m));
    (await Sum(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(20m);
    (await Sum(rig.Wallet, TransactionType.WithdrawRejected)).Should().Be(30m);
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[first.Lot].Usable, lots[second.Lot].Usable).Should().Be((20m, 30m));
    await kit.AssertInvariant(rig.Wallet);
    // a later money operation hydrates the pieces from every movement without breaking them
    var again = await rig.CreateSource("paynow", 50m);
    again.Legs.Single().Gross.Should().Be(50m);
    await kit.AssertInvariant(rig.Wallet);
  }

  // The periodic sweep path: tin lists Status=Processing withdrawals (GET /withdrawals?Status=Processing,
  // i.e. WithdrawalRepository.Search) every 6 hours and POSTs /withdrawals/{id}/reconcile, which routes
  // pieces withdrawals to WithdrawalLegService.Reconcile -> ReturnFailedCardLegs.
  [LocalPostgresFact]
  public async Task A_return_waiting_for_gateway_proof_stays_in_the_Processing_sweep_and_the_sweep_returns_it()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1, proven: false);
    var waiting = await rig.Read(p.Id);
    (waiting.Status.Status, waiting.ManualReason).Should().Be((WithdrawStatus.Processing, "card_refund_returning"));

    await using (var db = pg.Context())
    {
      var listed = await new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance)
        .Search(new WithdrawalSearch { Status = WithdrawStatus.Processing, UserId = rig.User, Limit = 100 });
      listed.Get().Select(x => x.Id).Should().Contain(p.Id, "tin's reconcile sweep lists exactly these");
    }

    // the gateway cannot be read yet: no proof, nothing moves, still in the sweep
    rig.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<Domain.Withdrawal.RefundStatus>>(new TimeoutException("synthetic gateway timeout"));
    await rig.Do(s => s.Reconcile(p.Id));
    (await Wallet(rig.Wallet)).Should().Be((0m, 30m));
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
    rig.Gateway.RefundStatusAnswer = null;
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(waiting.Legs.Single().GetRequestId()));
    await rig.Do(s => s.Reconcile(p.Id)); // the next sweep tick
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await Wallet(rig.Wallet)).Should().Be((30m, 0m));
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_return_that_does_not_match_the_reserve_aborts_the_money_transaction()
  {
    var rig = await NewRig();
    var card = await rig.Card(30);
    var p = await rig.CreateSource(Visa, 20m);
    await using var db = pg.Context();
    var before = await Wallet(rig.Wallet);

    async Task<Result<WalletPrincipal?>> Return(decimal amount, IReadOnlyList<LotSlice>? slices)
    {
      var ledger = LegLiveKit.Generator.ReturnWithdrawalPart(new WithdrawalRecord { Amount = 20m, Method = WithdrawalMethod.Pieces, PayNowNumber = null },
        amount, "Visa •••• 4242") with { WithdrawalId = p.Id };
      try
      {
        return await kit.Manager.Start<WalletPrincipal?>(async () =>
        {
          var moved = await kit.Wallets(db).CancelWithdraw(rig.Wallet, amount, new WalletMutation(ledger) { Slices = slices });
          if (moved.IsFailure()) return moved;
          var tx = await kit.Txs(db).Create(rig.Wallet, ledger);
          return tx.IsFailure() ? tx.FailureOrDefault()! : moved;
        });
      }
      catch (Exception e) { return e; }
      finally { db.ChangeTracker.Clear(); }
    }

    (await Return(25m, [new LotSlice(card.Lot, 25m)])).IsFailure().Should().BeTrue("more than this withdrawal reserved");
    (await Return(10m, [new LotSlice(card.Lot, 5m)])).IsFailure().Should().BeTrue("slices must equal the amount");
    (await Return(10m, null)).IsFailure().Should().BeTrue("a return is always exact: never a whole cancel");
    (await Wallet(rig.Wallet)).Should().Be(before);
    (await kit.Books(rig.Wallet)).Rows.Should().NotContain(t => t.TransactionType == (short)TransactionType.WithdrawReturned);
    await kit.AssertInvariant(rig.Wallet);

    // the database itself refuses a returned PayNow leg
    await using var raw = pg.Context();
    var legId = p.Legs.First().Id;
    var violation = async () => await raw.Database.ExecuteSqlInterpolatedAsync(
      $"UPDATE \"WithdrawalLegs\" SET \"Status\" = 7, \"Rail\" = 1 WHERE \"Id\" = {legId}");
    (await violation.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("CK_WithdrawalLegs_Returned");
  }

  [LocalPostgresFact]
  public async Task Switch_to_PayNow_is_refused_and_the_flag_off_refuses_creates()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1, proven: false);
    var leg = (await rig.Read(p.Id)).Legs.Single();
    Code(await rig.Run(s => s.SwitchToPayNow(p.Id, leg.Id, true, "owner switches the card money"))).Should().Be("not_supported_for_single_source");
    (await rig.Read(p.Id)).Legs.Should().ContainSingle();

    rig.Config.Enabled = false;
    Code(await rig.Run(s => s.Create(rig.User, CreatePiecesWithdrawal.FromSource("paynow", 1m, null, "TAN AH KOW", "91234567", Guid.NewGuid()))))
      .Should().Be("pieces_not_enabled");
  }
}
