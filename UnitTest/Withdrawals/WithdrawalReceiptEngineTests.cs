using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain;
using Domain.Transaction;
using Domain.Withdrawal;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// The receipt's money lines against the LEDGER of withdrawals that really went through the pieces engine
// (the FairShareFeeTests scenarios): fee == what the wallet was charged, paid == what left, returned ==
// what came back, whatever mix of refused and settled legs, rejects and fee-absorbed legs got it there.
public class WithdrawalReceiptEngineTests
{
  private const string Fp = "card:fp_A";
  private static readonly FeeSpec Four = new() { Percentage = 4m, FlatAmount = 0m };

  private static LegWorld TwoPieces() =>
    new(x => { x.Fees = Four; x.Card(1, 60m, ageDays: 10, fingerprint: "fp_A").Card(2, 40m, ageDays: 2, fingerprint: "fp_A"); });

  private static LegWorld ThreePieces() =>
    new(x => { x.Fees = Four; x.Card(1, 50m, ageDays: 12, fingerprint: "fp_A").Card(2, 30m, ageDays: 6, fingerprint: "fp_A").Card(3, 20m, ageDays: 2, fingerprint: "fp_A"); });

  private static LegWorld WithAbsorbed() =>
    new(x => { x.Fees = new FeeSpec { Percentage = 0m, FlatAmount = 1.00m };
      x.Card(1, 10m, ageDays: 9, fingerprint: "fp_A").Card(2, 10m, ageDays: 5, fingerprint: "fp_A").Card(3, 0.50m, ageDays: 2, fingerprint: "fp_A"); });

  private static async Task<WithdrawalPrincipal> Started(LegWorld w, decimal amount = 100m)
  {
    var p = await w.CreateSource(Fp, amount);
    await w.Ok(w.Approve(p.Id));
    return p;
  }

  private static async Task Fail(LegWorld w, WithdrawalPrincipal p, int legNo)
  {
    var leg = w.Now_(p.Id).Legs.Single(l => l.LegNo == legNo);
    var refundId = LegGateway.RefundId(leg.GetRequestId());
    w.Gateway.ConfirmFailedRefund(refundId);
    await w.Ok(w.Svc.ObserveRefund(p.Id, legNo, leg.Attempt, refundId, PayoutOutcome.Failed, "FAILED"));
  }

  private static WithdrawalReceiptContent Receipt(LegWorld w, Guid id)
  {
    var withdrawal = new Domain.Withdrawal.Withdrawal
    {
      Principal = w.Now_(id),
      Wallet = new() { Id = Guid.NewGuid(), UserId = LegWorld.UserId, Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
      User = new() { Id = LegWorld.UserId, Record = new() { Username = "Jane", Email = "jane@example.com" } },
      Completer = null,
      Refunds = w.Fragments.Values.Where(f => f.WithdrawalId == id).ToArray(),
    };
    return new WithdrawalReceiptPdf().Content(withdrawal, new Dictionary<Guid, ReceiptCardInfo>());
  }

  private static string M(decimal v) => PayNowPayoutReceipt.Money(v);

  // the receipt says what the ledger says, and its parts add up to the request
  private static void MatchesLedger(LegWorld w, WithdrawalReceiptContent c, decimal requested)
  {
    var paid = w.Sum(TransactionType.WithdrawComplete);
    var fee = w.Sum(TransactionType.WithdrawFee);
    var returned = w.Sum(TransactionType.WithdrawReturned) + w.Sum(TransactionType.WithdrawRejected) + w.Sum(TransactionType.WithdrawCancelled);
    c.AmountRequested.Should().Be(M(requested));
    c.PaidOut.Should().Be(M(paid));
    c.Fee.Should().Be(fee == 0 ? "0.00" : "-" + M(fee));
    c.Returned.Should().Be(returned == 0 ? null : "-" + M(returned));
    (paid + fee + returned).Should().Be(requested, "the ledger itself adds up");
    // the listed lines explain every cent that came back
    c.Lines.Where(l => l.Kind == "returned").Sum(l => decimal.Parse(l.Amount)).Should().Be(returned);
    c.Lines.Where(l => l.Kind is "card" or "paynow" or "manual").Sum(l => decimal.Parse(l.Amount)).Should().Be(paid);
  }

  [Fact]
  public async Task All_legs_settled()
  {
    var w = TwoPieces();
    var p = await Started(w);
    await w.Settle(p, 1);
    await w.Settle(p, 2);
    var c = Receipt(w, p.Id);
    MatchesLedger(w, c, 100m);
    c.Outcome.Should().Be("COMPLETED");
  }

  [Fact]
  public async Task The_fee_carrying_leg_refused_after_the_other_settled()
  {
    var w = TwoPieces();
    var p = await Started(w);
    await w.Settle(p, 1);
    await Fail(w, p, 2);
    var c = Receipt(w, p.Id);
    MatchesLedger(w, c, 100m);
    (c.Fee, c.Returned, c.PaidOut).Should().Be(("-2.40", "-37.60", "60.00"));
  }

  [Fact]
  public async Task Z1_the_older_leg_refused_the_fee_leg_settles_shows_the_fee_that_was_not_due()
  {
    var w = TwoPieces();
    var p = await Started(w);
    await Fail(w, p, 1); // the 60 leg is refused; the 40 leg carried the whole quoted fee
    await w.Settle(p, 2);
    var c = Receipt(w, p.Id);
    MatchesLedger(w, c, 100m);
    (c.Fee, c.Returned, c.PaidOut).Should().Be(("-1.60", "-62.40", "36.00"));
    c.Lines.Where(l => l.Kind == "returned").Select(l => (l.Title, l.Amount)).Should()
      .Equal(("Visa •••• 4242", "60.00"), (WithdrawalReceiptBuilder.FeeReturnedTitle, "2.40"));
  }

  [Fact]
  public async Task Both_orders_of_one_refusal_and_one_settlement_print_the_same_receipt_numbers()
  {
    var a = TwoPieces();
    var pa = await Started(a);
    await Fail(a, pa, 1);
    await a.Settle(pa, 2);
    var b = TwoPieces();
    var pb = await Started(b);
    await b.Settle(pb, 2);
    await Fail(b, pb, 1);
    var (ca, cb) = (Receipt(a, pa.Id), Receipt(b, pb.Id));
    (ca.Fee, ca.Returned, ca.PaidOut).Should().Be((cb.Fee, cb.Returned, cb.PaidOut));
    MatchesLedger(a, ca, 100m);
    MatchesLedger(b, cb, 100m);
  }

  [Fact]
  public async Task Every_leg_refused_is_a_returned_to_wallet_receipt_in_either_order()
  {
    foreach (var order in new[] { new[] { 1, 2 }, new[] { 2, 1 } })
    {
      var w = TwoPieces();
      var p = await Started(w);
      await Fail(w, p, order[0]);
      await Fail(w, p, order[1]);
      var c = Receipt(w, p.Id);
      MatchesLedger(w, c, 100m);
      (c.Outcome, c.Fee, c.PaidOut, c.Returned).Should().Be(("RETURNED TO WALLET", "0.00", "0.00", "-100.00"));
    }
  }

  [Fact]
  public async Task Z4_one_leg_returned_then_an_admin_rejects_the_rest_shows_the_whole_request_back()
  {
    var w = TwoPieces();
    var p = await Started(w);
    await Fail(w, p, 2); // proven: returned, 2.40 held back
    var older = w.Now_(p.Id).Legs.Single(l => l.LegNo == 1);
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, older.Attempt, LegGateway.RefundId(older.GetRequestId()), PayoutOutcome.Failed, "FAILED")); // unproven: stays Failed
    w.Gateway.RefundStatusAnswer = id => id.Contains("-L1-")
      ? Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = id, AcquirerReferenceNumber = null })
      : Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = id, AcquirerReferenceNumber = null });
    (await w.Ok(w.Svc.Reject(p.Id, "admin", "card refund failed"))).Status.Status.Should().Be(WithdrawStatus.Rejected);
    var c = Receipt(w, p.Id);
    MatchesLedger(w, c, 100m);
    (c.Outcome, c.Fee, c.PaidOut, c.Returned).Should().Be(("RETURNED TO WALLET", "0.00", "0.00", "-100.00"));
    c.Lines.Select(l => l.Status).Should().Contain("Not sent", "the leg that was cancelled is listed, not dropped");
    c.HeroAmount.Should().Be("100.00");
  }

  [Fact]
  public async Task A_fee_absorbed_leg_that_stays_is_charged_as_fee_and_the_refused_leg_is_returned()
  {
    var w = WithAbsorbed();
    var p = await Started(w, 20.50m);
    await Fail(w, p, 2);
    await w.Settle(p, 1);
    var c = Receipt(w, p.Id);
    MatchesLedger(w, c, 20.50m);
    (c.Fee, c.PaidOut, c.Returned).Should().Be(("-1.00", "10.00", "-9.50"));
  }

  [Fact]
  public async Task Z5_every_card_refused_with_a_fee_absorbed_leg_charges_no_fee()
  {
    var w = WithAbsorbed();
    var p = await Started(w, 20.50m);
    await Fail(w, p, 2);
    await Fail(w, p, 1);
    var c = Receipt(w, p.Id);
    MatchesLedger(w, c, 20.50m);
    (c.Outcome, c.Fee, c.PaidOut, c.Returned).Should().Be(("RETURNED TO WALLET", "0.00", "0.00", "-20.50"));
    c.Lines.Should().HaveCount(3, "the absorbed leg is listed as returned too");
    c.Lines.Should().OnlyContain(l => l.Kind == "returned" && l.Title != WithdrawalReceiptBuilder.RestReturnedTitle,
      "every cent is explained by a leg, none by the catch-all line");
  }

  [Fact]
  public async Task A_later_refusal_releases_part_of_an_earlier_hold()
  {
    var w = ThreePieces();
    var p = await Started(w);
    await Fail(w, p, 3);
    await Fail(w, p, 1);
    await w.Settle(p, 2);
    var c = Receipt(w, p.Id);
    MatchesLedger(w, c, 100m);
    (c.Fee, c.PaidOut, c.Returned).Should().Be(("-1.20", "30.00", "-68.80"));
  }

  [Fact]
  public async Task A_row_from_before_the_fair_share_fee_keeps_its_leg_fees()
  {
    var w = TwoPieces();
    var p = await Started(w);
    w.Store[p.Id] = w.Store[p.Id] with { FeeSpec = null };
    await w.Settle(p, 1);
    await Fail(w, p, 2);
    w.Store[p.Id] = w.Store[p.Id] with { FinalFee = null }; // an old row has no stored final fee either
    var c = Receipt(w, p.Id);
    MatchesLedger(w, c, 100m);
    (c.Fee, c.PaidOut, c.Returned).Should().Be(("0.00", "60.00", "-40.00"));
  }
}
