using System.Collections.Immutable;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using UnitTest.Withdrawals.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;
using DomainWithdrawal = Domain.Withdrawal.Withdrawal;
using DomainTx = Domain.Transaction.Transaction;

namespace UnitTest.Withdrawals;
// Z6b: create / details / cancel / reject / feature-flag guards of the REAL
// WithdrawalLegService on the in-memory harness (see WithdrawalLegHarness.cs).
// Execution (approve, settlement, switch, mark-paid) lives in WithdrawalLegExecutionTests.
public class WithdrawalLegTests
{
  [Fact]
  public async Task An_unattempted_paynow_leg_absorbed_by_fee_does_not_freeze_details()
  {
    var w = new LegWorld(x => { x.Card(1, 20).PayNow(2, 1); x.Fees = new Domain.FeeSpec { Percentage = 0, FlatAmount = 1 }; });
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 1)), null, null);
    p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow).Status.Should().Be(WithdrawalLegStatus.Skipped);
    var updated = await w.Ok(w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, LegWorld.Name, LegWorld.Phone));
    updated.Record.PayNowNumber.Should().Be(LegWorld.StoredPhone);
  }
  [Theory]
  [InlineData(WithdrawalLegStatus.Pending)]
  [InlineData(WithdrawalLegStatus.Processing)]
  [InlineData(WithdrawalLegStatus.Completed)]
  [InlineData(WithdrawalLegStatus.Failed)]
  public async Task Paynow_details_freeze_after_an_attempt_even_without_gateway_confirmation(WithdrawalLegStatus status)
  {
    var w = new LegWorld(x => x.PayNow(1, 20));
    var p = await w.Create(LegWorld.Picks((1, 10)));
    w.Store[p.Id] = p with { Legs = p.Legs.Select(l => l with { Attempt = 1, Status = status }).ToArray() };
    var result = await w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, "OTHER PERSON", "81234567");
    result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("paynow_details_locked");
    w.Now_(p.Id).Record.PayeeName.Should().Be(LegWorld.Name);
  }
  [Fact]
  public async Task A_fee_that_consumes_the_whole_withdrawal_is_rejected_without_reserving_money()
  {
    var w = new LegWorld(x => { x.PayNow(1, 1); x.Fees = new FeeSpec { Percentage = 0, FlatAmount = 1 }; });
    var result = await w.Svc.Create(LegWorld.UserId,
      new CreatePiecesWithdrawal(LegWorld.Picks((1, 1)), "no-payable-quote", null, null, Guid.NewGuid()));
    result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("amount_below_fee");
    w.State.Balance.Usable.Should().Be(1); w.State.Balance.WithdrawReserve.Should().Be(0);
    w.Store.Should().BeEmpty(); w.Gateway.RefundCalls.Should().BeEmpty(); w.Gateway.PayoutCalls.Should().BeEmpty();
    w.AssertPieces();
  }
  private static LegWorld Owner() => new LegWorld().Card(1, 30).PayNow(2, 26);
  private static readonly IReadOnlyList<QuotePick> OwnerPicks = LegWorld.Picks((1, 30), (2, 26));

  private static string Code(Result<WithdrawalPrincipal> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private static void NoMoneyMoved(LegWorld w, int ledgerRows = 0)
  {
    w.Ledger.Should().HaveCount(ledgerRows);
    w.State.Balance.WithdrawReserve.Should().Be(w.State.Lots.Sum(l => l.WithdrawReserve));
    w.AssertPieces();
  }

  // ---- create

  [Fact]
  public async Task Create_reserves_exactly_the_picked_non_fifo_slices_and_nothing_else()
  {
    // lot 1 is the oldest and is deliberately NOT picked: pieces are not FIFO
    var w = new LegWorld().Card(1, 20, ageDays: 30).Card(2, 30, ageDays: 5).PayNow(3, 10, ageDays: 2);
    var p = await w.Create(LegWorld.Picks((2, 12), (3, 4)));

    w.Lot(1).Should().Match<WalletLot>(l => l.Usable == 20 && l.WithdrawReserve == 0);
    w.Lot(2).Should().Match<WalletLot>(l => l.Usable == 18 && l.WithdrawReserve == 12);
    w.Lot(3).Should().Match<WalletLot>(l => l.Usable == 6 && l.WithdrawReserve == 4);
    w.State.Balance.WithdrawReserve.Should().Be(16);
    w.Ledger.Should().ContainSingle(t => t.Type == TransactionType.WithdrawRequest && t.Amount == 16 && t.WithdrawalId == p.Id);
    p.Flow.Should().Be(WithdrawalFlow.Pieces);
    p.Record.Amount.Should().Be(16);
    p.Status.Status.Should().Be(WithdrawStatus.Pending);
    p.Legs.SelectMany(l => l.Slices).Select(s => (s.LotId, s.Amount)).Should()
      .BeEquivalentTo(new[] { (Id(2), 12m), (Id(3), 4m) });
    p.Legs.Select(l => l.LegNo).Should().Equal(1, 2);
    w.Store.Should().ContainKey(p.Id);
  }

  [Fact]
  public async Task Create_stores_trimmed_name_and_normalised_phone_only_when_paynow_is_present()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks, "  TAN AH KOW  ", "+65-9123 4567");
    p.Record.PayeeName.Should().Be("TAN AH KOW");
    p.Record.PayNowNumber.Should().Be(LegWorld.StoredPhone);

    var cardOnly = new LegWorld().Card(1, 30);
    var c = await cardOnly.Create(LegWorld.Picks((1, 30)), null, null);
    c.Record.PayNowNumber.Should().BeNull();
    c.Record.PayeeName.Should().BeNull();
  }

  [Fact]
  public async Task Missing_or_invalid_paynow_details_reserve_nothing()
  {
    var w = Owner();
    (await w.TryCreate(OwnerPicks, null, null)).FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>()
      .Which.Code.Should().Be("paynow_details_required");
    Code(await w.TryCreate(OwnerPicks, LegWorld.Name, "61234567")).Should().Be("paynow_phone_invalid");
    Code(await w.TryCreate(OwnerPicks, "X", LegWorld.Phone)).Should().Be("payee_name_invalid");
    NoMoneyMoved(w);
    w.State.Balance.WithdrawReserve.Should().Be(0);
    w.Store.Should().BeEmpty();
  }

  [Fact]
  public async Task Stale_or_foreign_quote_returns_quote_changed_with_a_fresh_quote_and_reserves_nothing()
  {
    var w = Owner();
    var stale = await w.Quote(OwnerPicks);

    // card refunds were switched off since the quote: the card piece now goes PayNow
    w.Settings = WithdrawalSettingsRecord.Default with { CardRefundEnabled = false };
    var changed = await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal(OwnerPicks, stale.QuoteHash, LegWorld.Name, LegWorld.Phone, Guid.NewGuid()));
    var problem = changed.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject;
    (problem.Code, problem.Status).Should().Be(("quote_changed", 409));
    problem.Quote.Should().NotBeNull();
    problem.Quote!.QuoteHash.Should().NotBe(stale.QuoteHash);
    problem.Quote.CardLegs.Should().BeEmpty("the card rail is closed now");
    problem.Quote.PayNowLeg!.Gross.Should().Be(56);
    w.Settings = null;

    // someone refunded 10 on the card intent at Airwallex: those 10 are quarantined (review #3), so the
    // same picks cannot be quoted at all any more
    w.ExternalRefundIntent = "int_1";
    w.ExternalRefunded = 10;
    Code(await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal(OwnerPicks, stale.QuoteHash, LegWorld.Name, LegWorld.Phone, Guid.NewGuid())))
      .Should().Be("piece_not_withdrawable");

    // a hash bound to different picks, or none at all, is equally refused
    w.ExternalRefunded = 0;
    var other = await w.Quote(LegWorld.Picks((1, 10)));
    Code(await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal(OwnerPicks, other.QuoteHash, LegWorld.Name, LegWorld.Phone, Guid.NewGuid())))
      .Should().Be("quote_changed");
    Code(await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal(OwnerPicks, null, LegWorld.Name, LegWorld.Phone, Guid.NewGuid())))
      .Should().Be("quote_changed");
    NoMoneyMoved(w);
    w.Store.Should().BeEmpty();
    w.Lots().Should().OnlyContain(l => l.Reserve == 0);
  }

  [Fact]
  public async Task Pick_errors_never_reserve_money()
  {
    var w = Owner();
    foreach (var (picks, code) in new[] {
      (LegWorld.Picks((1, 31)), "amount_exceeds_available"),
      (LegWorld.Picks((9, 1)), "piece_not_found"),
      (LegWorld.Picks((1, 0)), "amount_invalid"),
    })
    {
      var r = await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal(picks, "any", LegWorld.Name, LegWorld.Phone, Guid.NewGuid()));
      Code(r).Should().Be(code);
    }
    NoMoneyMoved(w);
    w.State.Balance.WithdrawReserve.Should().Be(0);
  }

  // ---- fee allocation

  [Fact]
  public async Task Owner_example_fee_comes_off_paynow_first_and_card_stays_whole()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    var card = p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    var pn = p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    (card.Gross, card.Fee, card.Net).Should().Be((30m, 0m, 30m));
    (pn.Gross, pn.Fee, pn.Net).Should().Be((26m, 1.4m, 24.6m));
    p.Legs.Sum(l => l.Fee).Should().Be(1.4m);
    p.Legs.Sum(l => l.Net).Should().Be(54.6m);
    (card.LegNo, pn.LegNo).Should().Be((1, 2));
    card.Slices.Single().PaymentIntentId.Should().Be("int_1");
  }

  [Fact]
  public async Task Remaining_fee_comes_off_the_newest_card_leg_and_an_absorbed_paynow_leg_is_skipped_at_create()
  {
    // total 56 => fee 1.40. PayNow only has 1.00, so 0.40 spills to the NEWEST card piece
    var w = new LegWorld().Card(1, 20, ageDays: 10).Card(2, 35, ageDays: 1).PayNow(3, 1);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 35), (3, 1)), null, null);

    var pn = p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    (pn.AbsorbedByFee, pn.Status, pn.Net, pn.Fee).Should().Be((true, WithdrawalLegStatus.Skipped, 0m, 1m));
    var newest = p.Legs.Single(l => l.Slices.Single().LotId == Id(2));
    var oldest = p.Legs.Single(l => l.Slices.Single().LotId == Id(1));
    (newest.Fee, newest.Net).Should().Be((0.4m, 34.6m));
    (oldest.Fee, oldest.Net).Should().Be((0m, 20m));
    p.Record.PayNowNumber.Should().BeNull("an absorbed PayNow leg needs no beneficiary");
    p.Legs.Sum(l => l.Fee).Should().Be(1.4m);
    w.State.Balance.WithdrawReserve.Should().Be(56);
  }

  // ---- cancel / reject / never-release

  [Fact]
  public async Task Cancel_returns_the_original_pieces_once_and_only_for_the_owner()
  {
    var w = new LegWorld().Card(1, 20, ageDays: 30).Card(2, 30, ageDays: 5).PayNow(3, 10, ageDays: 2);
    var untouched = w.Lots();
    var p = await w.Create(LegWorld.Picks((2, 12), (3, 4)));

    (await w.Svc.Cancel(p.Id, "someone-else", "x")).FailureOrDefault().Should().BeOfType<NotFoundException>();
    w.State.Balance.WithdrawReserve.Should().Be(16);

    var cancelled = await w.Ok(w.Svc.Cancel(p.Id, LegWorld.UserId, "changed my mind"));
    cancelled.Status.Status.Should().Be(WithdrawStatus.Cancel);
    cancelled.Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Cancelled);
    w.Lots().Should().Equal(untouched, "the very same pieces get the very same money back");
    w.Sum(TransactionType.WithdrawCancelled).Should().Be(16);
    w.State.Balance.WithdrawReserve.Should().Be(0);

    var rows = w.Ledger.Count;
    (await w.Svc.Cancel(p.Id, LegWorld.UserId, "again")).IsFailure().Should().BeTrue();
    (await w.Svc.Reject(p.Id, "admin", "again")).IsFailure().Should().BeTrue();
    w.Ledger.Should().HaveCount(rows);
    w.Lots().Should().Equal(untouched);
  }

  [Fact]
  public async Task Reject_returns_the_original_pieces_for_a_pending_withdrawal()
  {
    var w = Owner();
    var untouched = w.Lots();
    var p = await w.Create(OwnerPicks);
    var rejected = await w.Ok(w.Svc.Reject(p.Id, "admin", "no"));
    rejected.Status.Status.Should().Be(WithdrawStatus.Rejected);
    w.Lots().Should().Equal(untouched);
    w.Sum(TransactionType.WithdrawRejected).Should().Be(56);
    (await w.Svc.Reject(p.Id, "admin", "again")).IsFailure().Should().BeTrue();
    w.Count(TransactionType.WithdrawRejected).Should().Be(1);
  }

  [Fact]
  public async Task Details_can_be_added_while_pending_and_are_normalised_but_invalid_ones_change_nothing()
  {
    var w = new LegWorld().Card(1, 30);
    var p = await w.Create(LegWorld.Picks((1, 30)), null, null);
    Code(await w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, "TAN AH KOW", "61234567")).Should().Be("paynow_phone_invalid");
    w.Store[p.Id].Record.PayNowNumber.Should().BeNull();
    var set = await w.Ok(w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, " TAN AH KOW ", "+65-9123 4567"));
    (set.Record.PayeeName, set.Record.PayNowNumber).Should().Be(("TAN AH KOW", LegWorld.StoredPhone));
    (await w.Svc.SetPayNowDetails(p.Id, "someone-else", "TAN AH KOW", "91234567")).IsFailure().Should().BeTrue();
    w.Store[p.Id].Record.PayNowNumber.Should().Be(LegWorld.StoredPhone);
    w.State.Balance.WithdrawReserve.Should().Be(30);
  }

  // ---- feature flag false / legacy

  [Fact]
  public async Task With_the_feature_off_pieces_create_is_refused_and_no_money_moves()
  {
    var w = Owner();
    var quote = await w.Quote(OwnerPicks);
    w.Config.Enabled = false;
    var r = await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal(OwnerPicks, quote.QuoteHash, LegWorld.Name, LegWorld.Phone, Guid.NewGuid()));
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("pieces_not_enabled");
    NoMoneyMoved(w);
    w.State.Balance.WithdrawReserve.Should().Be(0);
    w.Store.Should().BeEmpty();
    w.Gateway.RefundCalls.Should().BeEmpty();
    w.Gateway.PayoutCalls.Should().BeEmpty();
  }

  [Fact]
  public async Task Cancel_reject_and_details_leave_a_legacy_withdrawal_and_its_reserve_untouched()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    // same row shape the legacy flow writes: Flow = Legacy, no legs
    w.Store[p.Id] = p with { Flow = WithdrawalFlow.Legacy, Legs = [], Record = p.Record with { Method = WithdrawalMethod.PayNow } };
    var rows = w.Ledger.Count;

    foreach (var result in new[] {
      await w.Svc.Cancel(p.Id, LegWorld.UserId, "x"), await w.Svc.Reject(p.Id, "admin", "x"),
      await w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, LegWorld.Name, LegWorld.Phone),
    })
      result.IsFailure().Should().BeTrue();
    w.Ledger.Should().HaveCount(rows);
    w.State.Balance.WithdrawReserve.Should().Be(56);
    w.Store[p.Id].Flow.Should().Be(WithdrawalFlow.Legacy);
  }
}
