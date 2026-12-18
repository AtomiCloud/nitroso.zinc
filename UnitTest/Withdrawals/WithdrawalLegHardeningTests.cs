using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Z6c execution hardening (contract v1.15): explicit review, executable-only syncs, a fresh check right before
// every outbound send, fenced bindings, lost-id recovery, current rail markers. Fakes only; no gateway,
// database or secret is touched.
public class WithdrawalLegHardeningTests
{
  private static string Code(Result<WithdrawalPrincipal> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private static void Edit(LegWorld w, Guid id, int legNo, Func<WithdrawalLeg, WithdrawalLeg> change) =>
    w.Store[id] = w.Store[id] with { Legs = w.Store[id].Legs.Select(l => l.LegNo == legNo ? change(l) : l).ToArray() };

  private static WithdrawalLeg Leg(LegWorld w, Guid id, int legNo) => w.Now_(id).Legs.Single(l => l.LegNo == legNo);

  // the gateway really created the refund (idempotent by request id)
  private static RefundConfirmation Registered(LegWorld w, RefundRequest r)
  {
    w.Gateway.Refunds[LegGateway.RefundId(r.RequestId)] = r;
    return new RefundConfirmation { Id = LegGateway.RefundId(r.RequestId) };
  }

  private static void NothingClaimed(LegWorld w, Guid id)
  {
    w.Gateway.RefundCalls.Should().BeEmpty(); w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Fragments.Should().BeEmpty();
    w.Now_(id).Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Pending && l.Attempt == 0);
    w.AssertPieces();
  }

  // ---------------------------------------------------------------- 1. explicit review is mandatory

  [Fact]
  public async Task A_missing_or_wrong_review_never_approves_and_an_empty_review_matches_only_no_executable_leg()
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    Code(await w.Svc.Approve(p.Id)).Should().Be("legs_changed");
    Code(await w.Svc.Approve(p.Id, null, null)).Should().Be("legs_changed");
    Code(await w.Svc.Approve(p.Id, null, [])).Should().Be("legs_changed");
    NothingClaimed(w, p.Id);

    await w.Ok(w.Approve(p.Id));
    // nothing executable is left (the refund holds its confirmation): the review is the empty set, a click is a no-op
    await w.Ok(w.Svc.Approve(p.Id, null, []));
    Code(await w.Svc.Approve(p.Id, null, null)).Should().Be("legs_changed");
    w.Gateway.RefundCalls.Should().ContainSingle();
  }

  // ---------------------------------------------------------------- 3. fresh check right before every POST

  [Fact]
  public async Task Slow_earlier_work_that_pushes_a_queued_send_past_the_dedup_cutoff_skips_that_send()
  {
    var w = new LegWorld().Card(1, 20).PayNow(2, 10);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 10)));
    w.Gateway.RefundBehavior = r => {
      // by the time the card POST returns, the queued PayNow attempt is older than six days
      Edit(w, p.Id, 2, l => l with { Payout = l.Payout! with { RequestedAt = Now.AddDays(-7) } });
      return Registered(w, r);
    };
    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundCalls.Should().ContainSingle();
    w.Gateway.PayoutCalls.Should().BeEmpty("a send past the idempotency window is never made");
    var paynow = Leg(w, p.Id, 2);
    paynow.Status.Should().Be(WithdrawalLegStatus.Processing);
    paynow.Attempt.Should().Be(1);
    paynow.Payout!.ConfirmationNumber.Should().BeNull();
  }

  [Theory]
  [InlineData(PayoutOutcome.InFlight)]
  [InlineData(PayoutOutcome.Failed)]
  public async Task A_callback_that_lands_while_a_send_is_queued_skips_that_send(PayoutOutcome callback)
  {
    var w = new LegWorld().Card(1, 20).PayNow(2, 10);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 10)));
    w.Gateway.RefundBehavior = r => {
      var observed = w.Svc.ObservePayout(p.Id, 2, 1, "trf_early", callback, callback == PayoutOutcome.Failed ? "FAILED" : "PROCESSING", "synthetic")
        .GetAwaiter().GetResult();
      observed.IsSuccess().Should().BeTrue(observed.FailureOrDefault()?.ToString());
      return Registered(w, r);
    };
    await w.Ok(w.Approve(p.Id));
    w.Gateway.PayoutCalls.Should().BeEmpty("the transfer is already known to the gateway; POSTing again would be a second request");
    var paynow = Leg(w, p.Id, 2);
    paynow.Payout!.ConfirmationNumber.Should().Be("trf_early");
    paynow.Status.Should().Be(callback == PayoutOutcome.Failed ? WithdrawalLegStatus.Failed : WithdrawalLegStatus.Processing);
  }

  [Theory]
  [InlineData("sibling-post-settlement-failure")]
  [InlineData("reserve-collected")]
  public async Task Queued_sends_stop_when_the_reserve_is_collected_or_any_leg_failed_after_settlement(string kind)
  {
    var w = new LegWorld().Card(1, 20).Card(2, 20).PayNow(3, 10);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 20), (3, 10)));
    w.Gateway.RefundBehavior = r => {
      WithdrawalLegRequestId.TryParse(r.RequestId, out _, out var legNo, out _).Should().BeTrue();
      if (kind == "reserve-collected")
        w.Store[p.Id] = w.Store[p.Id] with { ReserveCollectedAt = Now };
      else   // a DIFFERENT, already-sent card leg settled and then failed (finance must reconcile before more money leaves)
        Edit(w, p.Id, legNo == 1 ? 2 : 1, l => l with { PostSettlementFailure = true });
      return Registered(w, r);
    };
    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundCalls.Should().ContainSingle("the first send was already under way; nothing queued behind it may go");
    w.Gateway.PayoutCalls.Should().BeEmpty();
  }

  // ---------------------------------------------------------------- 4. fenced binding and diagnostics

  [Theory]
  [InlineData(PayoutOutcome.Settled)]
  [InlineData(PayoutOutcome.InFlight)]
  public async Task A_create_error_never_overwrites_what_a_callback_recorded_while_the_response_was_lost(PayoutOutcome callback)
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    w.Gateway.RefundBehavior = r => {
      var id = Registered(w, r).Id;
      (await_(w.Svc.ObserveRefund(p.Id, 1, 1, id, callback, callback == PayoutOutcome.Settled ? "SETTLED" : "ACCEPTED", "ARN-7"))).IsSuccess().Should().BeTrue();
      return new TimeoutException("Synthetic lost refund response");
    };
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();

    var fragment = w.Fragments.Values.Single();
    fragment.LastError.Should().BeNull("the callback already decided or bound the refund");
    fragment.AirwallexRefundId.Should().Be(LegGateway.RefundId(fragment.RequestId));
    fragment.Status.Should().Be(callback == PayoutOutcome.Settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Created);
    Leg(w, p.Id, 1).Status.Should().Be(callback == PayoutOutcome.Settled ? WithdrawalLegStatus.Completed : WithdrawalLegStatus.Processing);
    w.AssertPieces();
  }

  private static T await_<T>(Task<T> t) => t.GetAwaiter().GetResult();

  [Fact]
  public async Task A_plain_create_failure_still_records_its_diagnostic_and_leaves_the_leg_processing()
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    w.Gateway.RefundBehavior = _ => new RefundCreateFailedException("500", "HTTP 500 gateway down");
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();
    w.Fragments.Values.Single().LastError.Should().Be("HTTP 500 gateway down");
    var leg = Leg(w, p.Id, 1);
    leg.Status.Should().Be(WithdrawalLegStatus.Processing);
    leg.DefinitivelyFailed.Should().BeFalse("an arbitrary card error is never definitive");
  }

  // ---------------------------------------------------------------- 5. synchronous answers and lost-id recovery

  [Theory]
  [InlineData("SETTLED", PayoutOutcome.Settled)]
  [InlineData("FAILED", PayoutOutcome.Failed)]
  [InlineData("RECEIVED", PayoutOutcome.InFlight)]
  public async Task A_synchronous_terminal_create_response_is_handled_immediately(string word, PayoutOutcome outcome)
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    w.Gateway.RefundBehavior = r => new RefundConfirmation {
      Id = Registered(w, r).Id, GatewayStatus = word, Outcome = outcome, AcquirerReferenceNumber = outcome == PayoutOutcome.Settled ? "ARN-1" : null,
    };
    await w.Ok(w.Approve(p.Id));
    var leg = Leg(w, p.Id, 1);
    var fragment = w.Fragments.Values.Single();
    switch (outcome)
    {
      case PayoutOutcome.Settled:
        leg.Status.Should().Be(WithdrawalLegStatus.Completed);
        fragment.Status.Should().Be(RefundFragmentStatus.Settled);
        fragment.AcquirerReferenceNumber.Should().Be("ARN-1");
        w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
        break;
      case PayoutOutcome.Failed:
        leg.Status.Should().Be(WithdrawalLegStatus.Failed);
        leg.DefinitivelyFailed.Should().BeTrue();
        fragment.Status.Should().Be(RefundFragmentStatus.Failed);
        break;
      default:
        leg.Status.Should().Be(WithdrawalLegStatus.Processing);
        leg.Payout!.GatewayStatus.Should().Be("RECEIVED");
        fragment.AirwallexRefundId.Should().NotBeNull();
        break;
    }
    w.Gateway.RefundCalls.Should().ContainSingle();
    w.AssertPieces();
  }

  [Theory]
  [InlineData(PayoutOutcome.Settled)]
  [InlineData(PayoutOutcome.Failed)]
  public async Task A_refund_whose_id_was_lost_is_recovered_by_its_callback(PayoutOutcome outcome)
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    w.Gateway.RefundBehavior = _ => new TimeoutException("Synthetic lost refund response");
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();
    w.Fragments.Values.Single().AirwallexRefundId.Should().BeNull();

    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, 1, "rfd_lost", outcome, outcome == PayoutOutcome.Settled ? "SETTLED" : "FAILED", "ARN-2"));
    var leg = Leg(w, p.Id, 1);
    w.Fragments.Values.Single().AirwallexRefundId.Should().Be("rfd_lost");
    if (outcome == PayoutOutcome.Settled) leg.Status.Should().Be(WithdrawalLegStatus.Completed);
    else { leg.Status.Should().Be(WithdrawalLegStatus.Failed); leg.DefinitivelyFailed.Should().BeTrue(); }
    w.AssertPieces();
  }

  private static async Task<(LegWorld W, WithdrawalPrincipal P, RefundRequest Sent)> LostRefund()
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    RefundRequest? sent = null;
    w.Gateway.RefundBehavior = r => { sent = r; return new TimeoutException("Synthetic lost refund response"); };
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();
    w.Gateway.RefundBehavior = null;
    return (w, p, sent!);
  }

  [Fact]
  public async Task Reconcile_recovers_a_lost_refund_id_from_the_complete_fresh_listing_with_a_unique_exact_match()
  {
    var (w, p, sent) = await LostRefund();
    w.Gateway.Refunds[LegGateway.RefundId(sent.RequestId)] = sent;   // the gateway did create it
    await w.Ok(w.Svc.Reconcile(p.Id));
    var leg = Leg(w, p.Id, 1);
    leg.Status.Should().Be(WithdrawalLegStatus.Processing);
    leg.Refund!.AirwallexRefundId.Should().Be(LegGateway.RefundId(sent.RequestId));
    leg.Payout!.ConfirmationNumber.Should().Be(LegGateway.RefundId(sent.RequestId));
    w.Fragments.Values.Single().AirwallexRefundId.Should().Be(LegGateway.RefundId(sent.RequestId));
    w.Gateway.RefundCalls.Should().ContainSingle("recovery never re-sends");
  }

  [Fact]
  public async Task No_listed_match_is_never_a_failure_and_only_counts_strikes_until_the_leg_is_parked()
  {
    var (w, p, _) = await LostRefund();
    for (var i = 1; i <= 8; i++)
    {
      await w.Ok(w.Svc.Reconcile(p.Id));
      var leg = Leg(w, p.Id, 1);
      leg.Status.Should().Be(WithdrawalLegStatus.Processing, "an absent refund proves nothing");
      leg.DefinitivelyFailed.Should().BeFalse();
      leg.Payout!.ReconcileAttempts.Should().Be(i);
      w.Fragments.Values.Single().Status.Should().Be(RefundFragmentStatus.Created);
    }
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    w.Now_(p.Id).ManualReason.Should().Be("payout_unknown");
  }

  [Theory]
  [InlineData("two-matches")]
  [InlineData("other-amount")]
  [InlineData("other-intent")]
  public async Task Ambiguous_or_mismatching_listings_park_the_leg_instead_of_binding_or_failing_it(string kind)
  {
    var (w, p, sent) = await LostRefund();
    w.Gateway.Refunds["rfd_a"] = kind switch {
      "other-amount" => sent with { Amount = sent.Amount + 0.01m },
      "other-intent" => sent with { PaymentIntentId = "int_other" },
      _ => sent,
    };
    if (kind == "two-matches") w.Gateway.Refunds["rfd_b"] = sent;
    // the listing is by the fragment's intent, so an other-intent refund is simply not listed: that is "no match"
    await w.Ok(w.Svc.Reconcile(p.Id));
    var leg = Leg(w, p.Id, 1);
    leg.Status.Should().Be(WithdrawalLegStatus.Processing);
    leg.DefinitivelyFailed.Should().BeFalse();
    w.Fragments.Values.Single().AirwallexRefundId.Should().BeNull("an ambiguous listing binds nothing");
    leg.Payout!.ReconcileAttempts.Should().Be(kind == "other-intent" ? 1 : WithdrawalLegService.MaxLegReconcileAttempts);
    if (kind != "other-intent") w.Now_(p.Id).ManualReason.Should().Be("payout_unknown");
  }

  // ---------------------------------------------------------------- foreign ids are never applied

  [Theory]
  [InlineData(PayoutOutcome.Settled)]
  [InlineData(PayoutOutcome.Failed)]
  public async Task A_status_answer_naming_a_different_refund_is_never_applied_or_bound(PayoutOutcome outcome)
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    await w.Ok(w.Approve(p.Id));
    var refundId = w.Fragments.Values.Single().AirwallexRefundId!;
    w.Gateway.RefundStatuses[refundId] = new RefundStatus {
      Outcome = outcome, ConfirmationNumber = "rfd_foreign", AcquirerReferenceNumber = "ARN-X", GatewayStatus = outcome.ToString().ToUpperInvariant(),
    };
    await w.Ok(w.Svc.Reconcile(p.Id));
    var leg = Leg(w, p.Id, 1);
    leg.Status.Should().Be(WithdrawalLegStatus.Processing, "the answer is about another refund");
    w.Fragments.Values.Single().Status.Should().Be(RefundFragmentStatus.Created);
    w.Fragments.Values.Single().AirwallexRefundId.Should().Be(refundId);
    leg.Payout!.ReconcileAttempts.Should().Be(1, "unresolved counts a strike");
  }

  [Fact]
  public async Task A_failed_card_leg_is_not_revived_by_a_live_answer_for_a_different_refund()
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    await w.Ok(w.Approve(p.Id));
    var refundId = w.Fragments.Values.Single().AirwallexRefundId!;
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, 1, refundId, PayoutOutcome.Failed, "FAILED"));
    Leg(w, p.Id, 1).DefinitivelyFailed.Should().BeTrue();
    w.Gateway.RefundStatuses[refundId] = new RefundStatus {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = "rfd_foreign", AcquirerReferenceNumber = null, GatewayStatus = "SETTLED",
    };
    await w.Ok(w.Svc.Reconcile(p.Id));
    Leg(w, p.Id, 1).Status.Should().Be(WithdrawalLegStatus.Failed);
    Leg(w, p.Id, 1).DefinitivelyFailed.Should().BeTrue();
  }

  [Fact]
  public async Task A_transfer_answer_naming_a_different_transfer_is_never_applied()
  {
    var w = new LegWorld().PayNow(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    await w.Ok(w.Approve(p.Id));
    var leg = Leg(w, p.Id, 1);
    w.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus {
      Outcome = PayoutOutcome.Settled, GatewayStatus = "PAID", ConfirmationNumber = "trf_foreign",
    };
    await w.Ok(w.Svc.Reconcile(p.Id));
    var after = Leg(w, p.Id, 1);
    after.Status.Should().Be(WithdrawalLegStatus.Processing);
    after.Payout!.ConfirmationNumber.Should().Be(leg.Payout!.ConfirmationNumber);
    after.Payout.ReconcileAttempts.Should().Be(1);
  }

  private static GatewayRefund Listed(RefundRequest sent, string id, PayoutOutcome outcome, string? arn = null) => new() {
    Id = id, PaymentIntentId = sent.PaymentIntentId, Amount = sent.Amount, Outcome = outcome, AcquirerReferenceNumber = arn,
    CreatedAt = Now, UpdatedAt = Now, RequestId = sent.RequestId,
  };

  private static void Listing(LegWorld w, params GatewayRefund[] listed) =>
    w.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(listed.ToList());

  [Theory]
  [InlineData(PayoutOutcome.Settled)]
  [InlineData(PayoutOutcome.Failed)]
  public async Task A_unique_exact_listed_terminal_refund_is_bound_and_processed_like_its_callback(PayoutOutcome outcome)
  {
    var (w, p, sent) = await LostRefund();
    var unrelated = Listed(sent with { RequestId = $"{Guid.NewGuid():D}-L1-1" }, "rfd_unrelated", PayoutOutcome.Failed);
    Listing(w, unrelated, Listed(sent, "rfd_listed", outcome, outcome == PayoutOutcome.Settled ? "ARN-L" : null));
    await w.Ok(w.Svc.Reconcile(p.Id));

    var fragment = w.Fragments.Values.Single();
    var leg = Leg(w, p.Id, 1);
    fragment.AirwallexRefundId.Should().Be("rfd_listed", "the id of the unique exact match, never the unrelated one");
    if (outcome == PayoutOutcome.Settled)
    {
      fragment.Status.Should().Be(RefundFragmentStatus.Settled);
      fragment.AcquirerReferenceNumber.Should().Be("ARN-L");
      leg.Status.Should().Be(WithdrawalLegStatus.Completed);
      w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    }
    else
    {
      fragment.Status.Should().Be(RefundFragmentStatus.Failed);
      leg.Status.Should().Be(WithdrawalLegStatus.Failed);
      leg.DefinitivelyFailed.Should().BeTrue();
    }
    w.Gateway.RefundCalls.Should().ContainSingle("recovery never re-sends");
    w.AssertPieces();
  }

  [Theory]
  [InlineData("other-intent")]
  [InlineData("other-amount")]
  [InlineData("blank-id")]
  [InlineData("two-listed")]
  public async Task A_listed_refund_with_the_exact_key_but_a_wrong_echo_parks_the_leg_and_binds_nothing(string kind)
  {
    var (w, p, sent) = await LostRefund();
    var one = Listed(sent, "rfd_a", PayoutOutcome.Settled, "ARN-A");
    Listing(w, kind switch {
      "other-intent" => [one with { PaymentIntentId = "int_other" }],
      "other-amount" => [one with { Amount = sent.Amount + 0.01m }],
      "blank-id" => [one with { Id = " " }],
      _ => [one, one with { Id = "rfd_b" }],
    });
    await w.Ok(w.Svc.Reconcile(p.Id));
    var leg = Leg(w, p.Id, 1);
    leg.Status.Should().Be(WithdrawalLegStatus.Processing, "an ambiguous listing is never applied, whatever outcome it states");
    w.Fragments.Values.Single().AirwallexRefundId.Should().BeNull();
    w.Fragments.Values.Single().Status.Should().Be(RefundFragmentStatus.Created);
    leg.Payout!.ReconcileAttempts.Should().Be(WithdrawalLegService.MaxLegReconcileAttempts);
    w.Now_(p.Id).ManualReason.Should().Be("payout_unknown");
  }

  [Fact]
  public async Task A_failed_listing_is_inconclusive_never_a_failure()
  {
    var (w, p, _) = await LostRefund();
    w.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(new TimeoutException("Synthetic listing timeout"));
    await w.Ok(w.Svc.Reconcile(p.Id));
    var leg = Leg(w, p.Id, 1);
    leg.Status.Should().Be(WithdrawalLegStatus.Processing);
    leg.Payout!.ReconcileAttempts.Should().Be(1);
    w.Fragments.Values.Single().Status.Should().Be(RefundFragmentStatus.Created);
  }

  // ---------------------------------------------------------------- 2/7. only what is executable is read or blocks

  [Fact]
  public async Task An_unread_expired_card_leg_never_blocks_an_unrelated_verified_pending_card_leg()
  {
    var w = new LegWorld().Card(1, 20).Card(2, 20);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 20)));
    var expired = w.Now_(p.Id).Legs.Single(l => l.Slices.Single().PaymentIntentId == "int_2");
    var live = w.Now_(p.Id).Legs.Single(l => l.Slices.Single().PaymentIntentId == "int_1");
    Edit(w, p.Id, expired.LegNo, l => l with {
      Status = WithdrawalLegStatus.Processing, Attempt = 1, Verified = false,
      Payout = new WithdrawalPayout { ConfirmationNumber = null, Fee = l.Fee, Attempt = 1, RequestedAt = Now.AddDays(-7) },
    });
    w.Sync.Calls.Clear();

    await w.Ok(w.Approve(p.Id));
    w.Sync.Calls.Should().ContainSingle().Which.Should().Equal("int_1");
    w.Gateway.RefundCalls.Should().ContainSingle().Which.PaymentIntentId.Should().Be("int_1");
    Leg(w, p.Id, live.LegNo).Status.Should().Be(WithdrawalLegStatus.Processing);
    var untouched = Leg(w, p.Id, expired.LegNo);
    untouched.Attempt.Should().Be(1);
    untouched.Verified.Should().BeFalse("its intent was never read, so its flag was never re-judged");
    untouched.Payout!.ConfirmationNumber.Should().BeNull();
  }

  [Fact]
  public async Task Only_a_failed_read_of_an_executable_cards_own_intent_blocks_it()
  {
    var w = new LegWorld().Card(1, 20).Card(2, 20);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 20)));
    var sync = w.Sync.Answer!;
    // int_2 cannot be read fresh; int_1 can. The batch flag is false, but only int_2's leg is unverified.
    w.Sync.Answer = intents => { var r = sync(intents); return r with {
      Verified = false,
      Facts = r.Facts.ToDictionary(f => f.Key, f => f.Key == "int_2" ? f.Value with { Verified = false } : f.Value) }; };
    Code(await w.Approve(p.Id)).Should().Be("sync_unverified");
    NothingClaimed(w, p.Id);
    var legs = w.Now_(p.Id).Legs;
    legs.Single(l => l.Slices.Single().PaymentIntentId == "int_1").Verified.Should().BeTrue();
    legs.Single(l => l.Slices.Single().PaymentIntentId == "int_2").Verified.Should().BeFalse();
  }

  // ---------------------------------------------------------------- 8. shared intent, concurrent withdrawal

  [Fact]
  public async Task A_withdrawal_that_claimed_the_shared_intent_during_anothers_sync_takes_the_room_under_the_lock()
  {
    var w = new LegWorld().Card(1, 10);
    w.Payments[Id(1001)] = w.Payments[Id(1001)] with { CapturedAmount = 12 };
    w.State = LotEngine.Deposit(w.State, Id(2), Now.AddDays(-1), 10, LotSource.Card, Id(1001)).Get().State;
    var first = await w.Create(LegWorld.Picks((1, 10)));
    var second = await w.Create(LegWorld.Picks((2, 10)));   // quoted before the first claimed anything
    var sync = w.Sync.Answer!;
    w.Sync.Answer = intents => {
      w.Sync.Answer = sync;
      (await_(w.Approve(first.Id))).IsSuccess().Should().BeTrue();   // the other withdrawal claims while this one syncs
      return sync(intents);
    };

    Code(await w.Approve(second.Id)).Should().Be("leg_rail_changed");
    w.Gateway.RefundCalls.Should().ContainSingle("only the first withdrawal sends");
    var leg = Leg(w, second.Id, 1);
    leg.RailChanged.Should().BeTrue();
    leg.RailChangedReason.Should().Be(PieceReason.NoRefundRoom);
    leg.Status.Should().Be(WithdrawalLegStatus.Pending);
    w.Fragments.Values.Should().ContainSingle().Which.WithdrawalId.Should().Be(first.Id);
    w.AssertPieces();
  }

  // ---------------------------------------------------------------- PayNow policy

  [Fact]
  public async Task Disabled_paynow_refuses_the_whole_approval_before_any_leg_is_claimed()
  {
    var w = new LegWorld(x => {
      x.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = true, PayNowMode = PayNowMode.Disabled, SweepEnabled = false };
      x.Card(1, 10).Card(2, 10);
    });
    var p = await w.Create(LegWorld.Picks((1, 10), (2, 10)));
    // a PayNow leg that predates the switch-off (the quote itself could not offer one now)
    Edit(w, p.Id, 2, l => l with { Rail = WithdrawalLegRail.PayNow, PayNowFullName = LegWorld.Name, PayNowPhone = LegWorld.StoredPhone });
    var before = w.Store[p.Id].Legs;

    var refused = await w.Approve(p.Id);
    refused.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Should().Match<WithdrawalPiecesException>(
      e => e.Code == PiecesProblem.PieceNotWithdrawable && e.Status == 400);
    NothingClaimed(w, p.Id);
    w.Store[p.Id].Legs.Should().Equal(before, "no marker or claim was written");
  }

  [Fact]
  public async Task Disabled_paynow_also_refuses_a_redrive_of_an_unconfirmed_transfer()
  {
    var w = new LegWorld(x => { x.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = true, PayNowMode = PayNowMode.Disabled, SweepEnabled = false }; x.Card(1, 10); });
    var p = await w.Create(LegWorld.Picks((1, 10)));
    Edit(w, p.Id, 1, l => l with {
      Rail = WithdrawalLegRail.PayNow, PayNowFullName = LegWorld.Name, PayNowPhone = LegWorld.StoredPhone,
      Status = WithdrawalLegStatus.Processing, Attempt = 1,
      Payout = new WithdrawalPayout { ConfirmationNumber = null, Fee = l.Fee, Attempt = 1, RequestedAt = Now.AddHours(-1), Reference = "r", Remarks = "m" },
    });
    Code(await w.Approve(p.Id)).Should().Be(PiecesProblem.PieceNotWithdrawable);
    w.Gateway.PayoutCalls.Should().BeEmpty();
  }

  // ---------------------------------------------------------------- current rail markers

  [Fact]
  public async Task Rail_markers_follow_current_eligibility_clear_on_a_fresh_read_and_survive_an_unverified_one()
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    // flagged while the card rail was disabled; it has been re-enabled since
    Edit(w, p.Id, 1, l => l with { RailChanged = true, RailChangedReason = PieceReason.CardRefundDisabled });

    w.SyncVerified = false;
    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed", "the known marker still stands while the read is unverified");
    var kept = Leg(w, p.Id, 1);
    kept.RailChanged.Should().BeTrue("an unverified read must not falsely clear the marker");
    kept.RailChangedReason.Should().Be(PieceReason.CardRefundDisabled);
    kept.Verified.Should().BeFalse();

    w.SyncVerified = true;
    await w.Ok(w.Approve(p.Id));
    var cleared = Leg(w, p.Id, 1);
    cleared.RailChanged.Should().BeFalse();
    cleared.RailChangedReason.Should().BeNull();
    cleared.Status.Should().Be(WithdrawalLegStatus.Processing);
    w.Gateway.RefundCalls.Should().ContainSingle();
  }

  // ---------------------------------------------------------------- first-refusal proof

  [Theory]
  [InlineData("rejected-first", true)]
  [InlineData("lost-first", false)]
  [InlineData("rejected-redrive", false)]
  public async Task Only_a_definitive_first_paynow_rejection_sets_the_durable_create_refused_flag(string kind, bool refused)
  {
    var w = new LegWorld().PayNow(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    w.Gateway.PayoutBehavior = _ => kind == "rejected-first" ? new PayoutRejectedException("422 beneficiary refused") : new TimeoutException("Synthetic lost transfer response");
    var first = await w.Approve(p.Id);
    if (kind == "rejected-redrive")
    {
      w.Gateway.PayoutBehavior = _ => new PayoutRejectedException("409 duplicate request id");
      await w.Approve(p.Id);
    }
    var leg = Leg(w, p.Id, 1);
    leg.CreateRefused.Should().Be(refused);
    leg.Attempt.Should().Be(1);
    if (refused)
    {
      first.FailureOrDefault().Should().BeOfType<PayoutRejectedException>();
      leg.Status.Should().Be(WithdrawalLegStatus.Failed);
      leg.Payout!.GatewayStatus.Should().Be("REJECTED");
      leg.Payout.ConfirmationNumber.Should().BeNull();
    }
    else leg.Status.Should().Be(WithdrawalLegStatus.Processing, "an ambiguous failure is never definitive");
    w.AssertPieces();
  }
}
