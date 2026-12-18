using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Z6c approve under contract v1.11: the executable leg set, the beneficiary snapshot, and the refund room
// re-read under the wallet lock (IntentRoom). Fakes only: no gateway, database or secret is touched.
public class WithdrawalLegExecutableTests
{
  private static WithdrawalLegService Concrete(LegWorld w) => (WithdrawalLegService)w.Svc;

  private static string Code(Result<WithdrawalPrincipal> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private static ExpectedWithdrawalLeg Expect(WithdrawalLeg l) => new(l.Id, l.Status, l.Gross, l.Net,
    l.Rail == WithdrawalLegRail.PayNow ? new ExpectedPayNow(l.PayNowFullName ?? LegWorld.Name, l.PayNowPhone ?? LegWorld.StoredPhone) : null);

  // A PayNow leg that was submitted `age` ago and never got a confirmation.
  private static void Submitted(LegWorld w, WithdrawalPrincipal p, int legNo, TimeSpan age, bool card = false)
  {
    var stored = w.Store[p.Id];
    w.Store[p.Id] = stored with { Legs = stored.Legs.Select(l => l.LegNo != legNo ? l : l with {
      Status = WithdrawalLegStatus.Processing, Attempt = 1,
      PayNowFullName = card ? null : LegWorld.Name, PayNowPhone = card ? null : LegWorld.StoredPhone,
      Payout = new WithdrawalPayout { ConfirmationNumber = null, Fee = l.Fee, Attempt = 1, RequestedAt = Now - age, Reference = "ref", Remarks = "rem" },
    }).ToArray() };
  }

  private static void GatewayFacts(LegWorld w, decimal captured, params GatewayRefundFact[] refunds) =>
    w.Sync.Answer = intents => new PiecesSyncResult {
      SyncedAt = Now.AddSeconds(-20), Verified = true,
      Facts = intents.ToDictionary(i => i, i => new GatewayIntentFact {
        IntentId = i, Status = "SUCCEEDED", Verified = true, CapturedAmount = captured, Refunds = refunds,
      }),
    };

  private static void NothingSent(LegWorld w, WithdrawalPrincipal p)
  {
    w.Gateway.RefundCalls.Should().BeEmpty(); w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Fragments.Should().BeEmpty();
    w.Now_(p.Id).Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Pending && l.Attempt == 0);
    w.AssertPieces();
  }

  // ---------------------------------------------------------------- executable snapshot

  [Fact]
  public async Task The_snapshot_covers_only_executable_legs_and_an_expired_unconfirmed_leg_does_not_block_a_pending_one()
  {
    var w = new LegWorld().Card(1, 20).PayNow(2, 10);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 10)));
    Submitted(w, p, 2, TimeSpan.FromDays(7));   // past the 6 day window: reconciled, never re-sent
    var card = p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    var expired = w.Now_(p.Id).Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);

    // the expired leg is not part of what was reviewed: including it is a different set
    Code(await Concrete(w).Approve(p.Id, null, [Expect(card), Expect(expired)])).Should().Be("legs_changed");
    w.Gateway.RefundCalls.Should().BeEmpty();

    await w.Ok(Concrete(w).Approve(p.Id, null, [Expect(card)]));
    w.Gateway.RefundCalls.Should().ContainSingle();
    w.Gateway.PayoutCalls.Should().BeEmpty("the expired transfer is never re-sent");
    var after = w.Now_(p.Id);
    after.Legs.Single(l => l.Rail == WithdrawalLegRail.Card).Status.Should().Be(WithdrawalLegStatus.Processing);
    after.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow).Should().BeEquivalentTo(expired);
  }

  [Fact]
  public async Task Only_expired_legs_left_is_refused_with_a_reason_and_sends_nothing()
  {
    var w = new LegWorld().PayNow(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    Submitted(w, p, 1, TimeSpan.FromDays(6));   // exactly at the window: no longer executable
    (await w.Approve(p.Id)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.State.Balance.WithdrawReserve.Should().Be(10);
    w.AssertPieces();
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Redrive_resends_the_same_attempt_request_id_and_payload_inside_six_days_and_never_after(bool card)
  {
    var w = card ? new LegWorld().Card(1, 10) : new LegWorld().PayNow(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    if (card) w.Gateway.RefundBehavior = _ => new TimeoutException("Synthetic lost refund response");
    else w.Gateway.PayoutBehavior = _ => new TimeoutException("Synthetic lost transfer response");
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();
    w.Gateway.RefundBehavior = null; w.Gateway.PayoutBehavior = null;

    await w.Ok(w.Approve(p.Id));
    var requests = card ? w.Gateway.RefundCalls.Select(r => (r.RequestId, r.Amount)).ToArray()
      : w.Gateway.PayoutCalls.Select(r => (r.RequestId, r.Amount)).ToArray();
    requests.Should().HaveCount(2);
    requests[1].Should().Be(requests[0]);
    w.Now_(p.Id).Legs.Single().Attempt.Should().Be(1);

    // a lost response on the re-drive too, then the window closes
    w.Gateway.RefundCalls.Clear(); w.Gateway.PayoutCalls.Clear();
    var again = new LegWorld(x => { if (card) x.Card(1, 10); else x.PayNow(1, 10); });
    var q = await again.Create(LegWorld.Picks((1, 10)));
    if (card) again.Gateway.RefundBehavior = _ => new TimeoutException("lost"); else again.Gateway.PayoutBehavior = _ => new TimeoutException("lost");
    (await again.Approve(q.Id)).IsFailure().Should().BeTrue();
    var stored = again.Store[q.Id];
    again.Store[q.Id] = stored with { Legs = stored.Legs.Select(l => l with { Payout = l.Payout! with { RequestedAt = Now.AddDays(-6) } }).ToArray() };
    again.Gateway.RefundBehavior = null; again.Gateway.PayoutBehavior = null;
    var calls = again.Gateway.RefundCalls.Count + again.Gateway.PayoutCalls.Count;
    (await again.Approve(q.Id)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    (again.Gateway.RefundCalls.Count + again.Gateway.PayoutCalls.Count).Should().Be(calls, "nothing is re-sent after the window");
    again.Now_(q.Id).Legs.Single().Attempt.Should().Be(1);
    again.AssertPieces();
  }

  // ---------------------------------------------------------------- beneficiary snapshot

  [Fact]
  public async Task A_beneficiary_changed_by_a_concurrent_request_during_the_sync_refuses_before_any_mutation()
  {
    var w = new LegWorld().Card(1, 20).PayNow(2, 10);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 10)));
    var sync = w.Sync.Answer;
    w.Sync.Answer = intents => {
      w.Sync.Answer = sync;   // a staff member edits the number after the approver reviewed it
      w.Store[p.Id] = w.Store[p.Id] with { Record = w.Store[p.Id].Record with { PayNowNumber = "+65-81112222" } };
      return sync!(intents);
    };
    var refused = await Concrete(w).Approve(p.Id, null, p.Legs.Select(Expect).ToArray());
    Code(refused).Should().Be("beneficiary_changed");
    NothingSent(w, p);
    w.Now_(p.Id).Verified.Should().Be(p.Verified, "no marker was written by a refused approval");
  }

  [Theory]
  [InlineData("OTHER NAME", "+65 9123 4567")]
  [InlineData(LegWorld.Name, "+65 8111 2222")]
  [InlineData(LegWorld.Name, "not a phone")]
  public async Task A_different_reviewed_beneficiary_is_refused_and_nothing_is_claimed(string name, string phone)
  {
    var w = new LegWorld().PayNow(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    Code(await Concrete(w).Approve(p.Id, null, [Expect(p.Legs.Single()) with { PayNow = new ExpectedPayNow(name, phone) }])).Should().Be("beneficiary_changed");
    NothingSent(w, p);
  }

  [Fact]
  public async Task The_reviewed_beneficiary_matches_in_any_accepted_phone_format_and_is_then_paid()
  {
    var w = new LegWorld().PayNow(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    var leg = p.Legs.Single();
    await w.Ok(Concrete(w).Approve(p.Id, null, [Expect(leg) with { PayNow = new ExpectedPayNow(" " + LegWorld.Name + " ", "91234567") }]));
    w.Gateway.PayoutCalls.Should().ContainSingle().Which.PayNowNumber.Should().Be(LegWorld.StoredPhone);
    // a withdrawal with no PayNow leg has nothing to check
    var cardOnly = new LegWorld().Card(1, 10);
    var c = await cardOnly.Create(LegWorld.Picks((1, 10)));
    await cardOnly.Ok(Concrete(cardOnly).Approve(c.Id, null, [Expect(c.Legs.Single())]));
  }

  // ---------------------------------------------------------------- refund room under the wallet lock

  [Fact]
  public async Task Each_redriven_paynow_leg_compares_its_own_frozen_beneficiary()
  {
    var w = new LegWorld().PayNow(1, 20);
    var p = await w.Create(LegWorld.Picks((1, 20)));
    var original = p.Legs.Single();
    WithdrawalLeg Part(int n, decimal fee, string name, string phone) => original with {
      Id = Guid.NewGuid(), LegNo = n, Gross = 10, Fee = fee, Net = 10 - fee,
      Status = WithdrawalLegStatus.Processing, Attempt = 1, PayNowFullName = name, PayNowPhone = phone,
      Slices = [original.Slices.Single() with { Amount = 10, Fee = fee }],
      Payout = new WithdrawalPayout { Attempt = 1, Fee = fee, ConfirmationNumber = null, RequestedAt = Now,
        Reference = $"synthetic-{n}", Remarks = "same payload" },
    };
    var first = Part(1, original.Fee, "FIRST PERSON", "+65-91234567");
    var second = Part(2, 0, "SECOND PERSON", "+65-81112222");
    w.Store[p.Id] = p with { Legs = [first, second], Status = new WithdrawalStatus { Status = WithdrawStatus.Processing } };
    var reviewed = new[] { Expect(first), Expect(second) };
    Code(await w.Svc.Approve(p.Id, null, [reviewed[0] with { PayNow = reviewed[1].PayNow }, reviewed[1]]))
      .Should().Be("beneficiary_changed");
    w.Gateway.PayoutCalls.Should().BeEmpty();
    await w.Ok(w.Svc.Approve(p.Id, null, reviewed));
    w.Gateway.PayoutCalls.Select(r => (r.PayeeName, r.PayNowNumber, r.Amount)).Should().BeEquivalentTo(new[] {
      ("FIRST PERSON", "+65-91234567", first.Net), ("SECOND PERSON", "+65-81112222", second.Net),
    });
  }

  [Fact]
  public async Task A_sibling_payment_row_on_the_intent_with_an_active_fragment_takes_the_room_even_with_no_lot()
  {
    var w = new LegWorld().Card(1, 20);
    var p = await w.Create(LegWorld.Picks((1, 20)));
    // after the quote: another payment row of the wallet on the SAME intent (no lot) holds a live claim
    w.Payments[Id(2001)] = new PiecePayment {
      PaymentId = Id(2001), IntentId = "int_1", Gateway = "Airwallex", Status = "SUCCEEDED", CapturedAmount = 20, Fragments = [],
    };
    var claim = new WithdrawalRefundFragment {   // the harness loads fragments from w.Fragments by payment id
      Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), PaymentId = Id(2001), PaymentIntentId = "int_1", AirwallexRefundId = null,
      RequestId = $"{Guid.NewGuid():D}-L1-1", Amount = 15, Status = RefundFragmentStatus.Created, CreatedAt = Now, SettledAt = null,
    };
    w.Fragments[claim.Id] = claim;
    GatewayFacts(w, 20);
    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    w.Gateway.RefundCalls.Should().BeEmpty();
    var leg = w.Now_(p.Id).Legs.Single();
    leg.RailChanged.Should().BeTrue();
    leg.RailChangedReason.Should().Be(PieceReason.NoRefundRoom);
    leg.Status.Should().Be(WithdrawalLegStatus.Pending);
    leg.Attempt.Should().Be(0);
    w.Fragments.Should().ContainSingle().Which.Key.Should().Be(claim.Id);
    w.AssertPieces();
  }

  [Fact]
  public async Task An_uncaptured_duplicate_row_on_the_intent_says_nothing_and_the_approval_proceeds()
  {
    var w = new LegWorld().Card(1, 20);
    var p = await w.Create(LegWorld.Picks((1, 20)));
    w.Payments[Id(2001)] = new PiecePayment {
      PaymentId = Id(2001), IntentId = "int_1", Gateway = "Airwallex", Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0, Fragments = [],
    };
    GatewayFacts(w, 20);
    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundCalls.Should().ContainSingle().Which.Amount.Should().Be(p.Legs.Single().Net);
  }

  [Fact]
  public async Task A_smaller_stored_capture_on_a_sibling_row_bounds_the_room()
  {
    var w = new LegWorld().Card(1, 20);
    var p = await w.Create(LegWorld.Picks((1, 20)));
    w.Payments[Id(2001)] = new PiecePayment {
      PaymentId = Id(2001), IntentId = "int_1", Gateway = "Airwallex", Status = "SUCCEEDED", CapturedAmount = 12, Fragments = [],
    };
    GatewayFacts(w, 20);
    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    w.Now_(p.Id).Legs.Single().RailChangedReason.Should().Be(PieceReason.NoRefundRoom);
    w.Gateway.RefundCalls.Should().BeEmpty();
  }

  [Fact]
  public async Task Card_legs_on_one_intent_share_one_budget_so_the_second_leg_is_the_one_that_changes_rail()
  {
    var w = new LegWorld().Card(1, 15);
    w.Payments[Id(1001)] = w.Payments[Id(1001)] with { CapturedAmount = 25 };
    w.State = Domain.Wallet.Lots.LotEngine.Deposit(w.State, Id(2), Now.AddDays(-1), 10, Domain.Wallet.Lots.LotSource.Card, Id(1001)).Get().State;
    var p = await w.Create(LegWorld.Picks((1, 15), (2, 10)));
    var cards = p.Legs.Where(l => l.Rail == WithdrawalLegRail.Card).OrderBy(l => l.LegNo).ToArray();
    cards.Should().HaveCount(2);
    var total = cards.Sum(l => l.Net);
    // each leg alone fits the remaining room; both together are one cent short. The room is taken by
    // another zinc refund on the intent (a refund made OUTSIDE zinc would quarantine it all: review #3)
    var other = UnitTest.Withdrawals.Pieces.PieceWorld.Fragment(1, 25 - total + 0.01m, "wd-other-L1-1");
    w.Fragments[other.Id] = other;
    GatewayFacts(w, 25);
    cards.Should().OnlyContain(l => l.Net <= total - 0.01m);

    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    var after = w.Now_(p.Id).Legs.Where(l => l.Rail == WithdrawalLegRail.Card).OrderBy(l => l.LegNo).ToArray();
    after[0].RailChanged.Should().BeFalse();
    after[1].RailChanged.Should().BeTrue();
    after[1].RailChangedReason.Should().Be(PieceReason.NoRefundRoom);
    w.Gateway.RefundCalls.Should().BeEmpty(); w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Fragments.Keys.Should().Equal(other.Id);
  }

  [Fact]
  public async Task Card_legs_on_one_intent_both_go_when_the_shared_room_covers_them_together()
  {
    var w = new LegWorld().Card(1, 15);
    w.Payments[Id(1001)] = w.Payments[Id(1001)] with { CapturedAmount = 25 };
    w.State = Domain.Wallet.Lots.LotEngine.Deposit(w.State, Id(2), Now.AddDays(-1), 10, Domain.Wallet.Lots.LotSource.Card, Id(1001)).Get().State;
    var p = await w.Create(LegWorld.Picks((1, 15), (2, 10)));
    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundCalls.Should().HaveCount(2);
    w.Gateway.RefundCalls.Sum(r => r.Amount).Should().Be(p.Legs.Where(l => l.Rail == WithdrawalLegRail.Card).Sum(l => l.Net));
    w.Fragments.Values.Select(f => f.PaymentIntentId).Should().OnlyContain(i => i == "int_1");
  }

  public static TheoryData<string> FailedOwn => new() { "stored", "gateway-only" };

  [Theory, MemberData(nameof(FailedOwn))]
  public async Task A_card_refund_that_failed_on_the_intent_since_the_quote_changes_the_rail_with_its_own_reason(string how)
  {
    var w = new LegWorld().Card(1, 20);
    var p = await w.Create(LegWorld.Picks((1, 20)));
    var earlier = new WithdrawalRefundFragment {
      Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), PaymentId = Id(1001), PaymentIntentId = "int_1", AirwallexRefundId = "rfd_earlier",
      RequestId = $"{Guid.NewGuid():D}-L1-1", Amount = 1, Status = how == "stored" ? RefundFragmentStatus.Failed : RefundFragmentStatus.Created,
      CreatedAt = Now.AddHours(-1), SettledAt = null,
    };
    w.Fragments[earlier.Id] = earlier;
    if (how == "gateway-only")   // zinc has not recorded the failure yet; the fresh gateway list shows it
      GatewayFacts(w, 20, new GatewayRefundFact { Amount = 1, Status = "FAILED", Id = "rfd_earlier", RequestId = earlier.RequestId });
    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    var leg = w.Now_(p.Id).Legs.Single();
    leg.RailChangedReason.Should().Be(PieceReason.CardRefundFailed);
    leg.Status.Should().Be(WithdrawalLegStatus.Pending);
    w.Gateway.RefundCalls.Should().BeEmpty();
    w.Fragments.Should().ContainSingle().Which.Value.Id.Should().Be(earlier.Id, "no fragment is planned for a refused approval");
    w.AssertPieces();
  }
}
