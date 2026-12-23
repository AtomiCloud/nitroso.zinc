using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Withdrawal;
using Domain.Wallet;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Review 2026-12-18 finding #3 (b): a refund zinc did not make, or a dispute / chargeback, on a deposit is
// recorded idempotently and freezes the wallet's withdrawals until an admin resolves it. Before the fix the
// webhook acknowledged and IGNORED foreign refunds and had no dispute handler at all, so the stale balance
// stayed spendable as PayNow cash.
public class FundingLossTests
{
  private static readonly AirwallexHmacCalculator Hmac = new(Options.Create(new PaymentOption {
    Airwallex = new AirwallexOption { WebhookKey = "synthetic-funding-loss-key", ApiKey = "", ClientId = "", BaseAddress = "" },
  }));

  private static async Task<Result<Unit>> Deliver(AirwallexWebhookService handler, AirwallexEvent evt)
  {
    var payload = JsonSerializer.Serialize(evt);
    const string timestamp = "1700000000000";
    return await handler.ProcessEvent(AirwallexEventAdapter.ParseWebhookEvent(payload)!, timestamp, payload, Hmac.Compute(timestamp, payload).Get());
  }

  // null legacy/payment handlers: an accidental fall-through to the deposit or legacy path throws
  private static AirwallexWebhookService Handler(LegWorld w, IRefundGateway? refunds = null) =>
    new(null!, null!, new AirwallexEventAdapter(), Hmac, NullLogger<AirwallexWebhookService>.Instance,
      legService: w.Svc, refundGateway: refunds, fundingLoss: w.Losses);

  // the gateway's canonical refund record, for sparse notifications
  private sealed class RefundLookup(RefundStatus? status) : IRefundGateway
  {
    public int Calls;
    public Task<Result<RefundStatus>> GetRefundStatus(string refundId)
    {
      Calls++;
      return Task.FromResult<Result<RefundStatus>>(status is null ? new HttpRequestException("gateway down") : status);
    }
    public Task<Result<RefundConfirmation>> CreateRefund(RefundRequest request) => throw new NotSupportedException();
    public Task<Result<List<GatewayRefund>>> ListRefunds(DateTime fromUtc, DateTime toUtc) => throw new NotSupportedException();
    public Task<Result<List<GatewayRefund>>> ListRefundsByPaymentIntent(string paymentIntentId) => throw new NotSupportedException();
  }

  private static RefundStatus Known(string id, string? intent, decimal? amount) => new() {
    Outcome = PayoutOutcome.InFlight, ConfirmationNumber = id, AcquirerReferenceNumber = null, GatewayStatus = "RECEIVED",
    RequestId = "dashboard-9", PaymentIntentId = intent, Amount = amount, Currency = "SGD",
  };

  private static AirwallexEvent Event(string name, string id, string intent, string? requestId, string status, decimal amount = 100m) => new() {
    Id = $"evt_{Guid.NewGuid():N}", Name = name,
    Data = new AirwallexEventData { Object = new AirwallexEventDataObject {
      Id = id, PaymentIntentId = intent, RequestId = requestId ?? string.Empty, Status = status, Amount = amount, Currency = "SGD",
    } },
  };

  private static string Code<T>(Result<T> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  [Fact]
  public async Task F3_a_refund_made_by_hand_on_the_dashboard_is_recorded_and_freezes_the_wallet()
  {
    var w = new LegWorld(x => x.Card(1, 100m));
    var result = await Deliver(Handler(w), Event("refund.settled", "rfd_manual_1", "int_1", "dashboard-123", "SETTLED"));

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    w.Losses.Recorded.Should().ContainSingle().Which.Should().Match<FundingLossObservation>(o =>
      o.Kind == FundingLossKind.Refund && o.GatewayObjectId == "rfd_manual_1" && o.PaymentIntentId == "int_1"
      && o.Amount == 100m && o.Status == "SETTLED" && o.EventName == "refund.settled");
    var piece = (await w.Pieces.Pieces(LegWorld.UserId, true)).Get().Pieces.Single();
    (piece.CardAmount, piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason).Should().Be((0m, 0m, 100m, PieceReason.FundingFrozen));
    Code(await w.Pieces.Quote(LegWorld.UserId, LegWorld.Picks((1, 10m)), true)).Should().Be(PiecesProblem.PieceNotWithdrawable);
  }

  [Theory]
  [InlineData("payment_dispute.requires_response", "REQUIRES_RESPONSE")]
  [InlineData("payment_dispute.lost", "LOST")]
  [InlineData("payment_dispute.accepted", "")]
  [InlineData("dispute.lost", "LOST")] // the legacy dispute event names
  public async Task F3_a_dispute_event_is_recorded_and_freezes_the_wallet(string name, string status)
  {
    var w = new LegWorld(x => x.PayNow(2, 50m).Card(1, 100m));
    var result = await Deliver(Handler(w), Event(name, "dsp_1", "int_1", null, status));

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    var o = w.Losses.Recorded.Should().ContainSingle().Subject;
    (o.Kind, o.GatewayObjectId, o.PaymentIntentId).Should().Be((FundingLossKind.Dispute, "dsp_1", "int_1"));
    o.Status.Should().NotBeNullOrEmpty("a status-less event takes its stage from the event name");
    // the whole wallet is frozen: also the PayNow deposit (the loss may exceed the disputed piece)
    (await w.Pieces.Pieces(LegWorld.UserId, true)).Get().Pieces.Should().OnlyContain(p =>
      p.BlockedReason == PieceReason.FundingFrozen && p.PayNowAmount == 0m && p.CardAmount == 0m);
  }

  [Fact]
  public async Task F3_a_frozen_wallet_cannot_approve_an_already_pending_withdrawal()
  {
    var w = new LegWorld(x => x.PayNow(1, 40m));
    var p = await w.Create(LegWorld.Picks((1, 40m)));
    await Deliver(Handler(w), Event("payment_dispute.requires_response", "dsp_9", "int_other", null, "REQUIRES_RESPONSE"));

    Code(await w.Approve(p.Id)).Should().Be(PieceReason.FundingFrozen);
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Gateway.RefundCalls.Should().BeEmpty();

    w.Frozen = false; // an admin resolved it
    (await w.Approve(p.Id)).IsSuccess().Should().BeTrue();
    w.Gateway.PayoutCalls.Should().ContainSingle();
  }

  [Fact]
  public async Task F3_a_frozen_wallet_is_refused_before_any_gateway_fact_read_at_approve()
  {
    var w = new LegWorld(x => x.Card(1, 40m));
    var p = await w.Create(LegWorld.Picks((1, 40m)));
    w.Frozen = true;
    var readsBefore = w.Sync.Calls.Count;

    Code(await w.Approve(p.Id)).Should().Be(PieceReason.FundingFrozen);
    w.Sync.Calls.Count.Should().Be(readsBefore, "a frozen wallet is refused before the fresh gateway read");
    w.Gateway.RefundCalls.Should().BeEmpty();
    w.Gateway.PayoutCalls.Should().BeEmpty();
  }

  [Fact]
  public async Task F3_a_frozen_wallet_cannot_claim_a_failed_card_leg_for_payment_by_hand()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A"));
    var p = await w.CreateSource("card:fp_A", 30m);
    (await w.Approve(p.Id)).IsSuccess().Should().BeTrue();
    var leg = w.Now_(p.Id).Legs.Single();
    var refundId = LegGateway.RefundId(leg.GetRequestId());
    (await w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, refundId, PayoutOutcome.Failed, "FAILED")).IsSuccess().Should().BeTrue();
    w.Gateway.ConfirmFailedRefund(refundId);
    w.Frozen = true;

    Code(await w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "bank transfer", true)).Should().Be(PieceReason.FundingFrozen);
    w.Now_(p.Id).Legs.Single().ManualClaimed.Should().BeFalse();

    w.Frozen = false; // an admin resolved the loss
    (await w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "bank transfer", true)).IsSuccess().Should().BeTrue();
    w.Now_(p.Id).Legs.Single().ManualClaimed.Should().BeTrue();
  }

  [Fact]
  public async Task Our_own_refund_events_never_record_a_loss()
  {
    var w = new LegWorld(x => x.Card(1, 10m));
    var created = await w.Create(LegWorld.Picks((1, 10m)));
    (await w.Approve(created.Id)).IsSuccess().Should().BeTrue();
    var leg = w.Now_(created.Id).Legs.Single();
    var result = await Deliver(Handler(w), Event("refund.settled", leg.Refund!.AirwallexRefundId!, "int_1", leg.GetRequestId(), "SETTLED", 10m));
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    w.Losses.Recorded.Should().BeEmpty();
    w.Frozen.Should().BeFalse();
  }

  [Fact]
  public async Task A_sparse_foreign_refund_event_is_completed_from_the_gateway_before_it_is_recorded()
  {
    // no intent and no amount in the notification: the gateway's record names both
    var w = new LegWorld(x => x.Card(1, 10m));
    var gw = new RefundLookup(Known("rfd_x", "int_1", 7m));
    (await Deliver(Handler(w, gw), Event("refund.received", "rfd_x", "", "dashboard-9", "RECEIVED", amount: 0m))).IsSuccess().Should().BeTrue();
    gw.Calls.Should().Be(1);
    w.Losses.Recorded.Should().ContainSingle(o => o.PaymentIntentId == "int_1" && o.Amount == 7m && o.Currency == "SGD");
    w.Frozen.Should().BeTrue();
  }

  [Fact]
  public async Task A_sparse_foreign_refund_event_is_retried_when_the_gateway_cannot_complete_it()
  {
    var w = new LegWorld(x => x.Card(1, 10m));
    (await Deliver(Handler(w, new RefundLookup(null)), Event("refund.received", "rfd_x", "", "dashboard-9", "RECEIVED"))).IsFailure().Should().BeTrue("lookup failed");
    (await Deliver(Handler(w), Event("refund.received", "rfd_x", "int_1", "dashboard-9", "RECEIVED", amount: 0m))).IsFailure().Should().BeTrue("no lookup wired");
    // the gateway knows the refund but its answer is partial: still retried, never recorded blind or at zero
    (await Deliver(Handler(w, new RefundLookup(Known("rfd_x", "int_1", null))), Event("refund.received", "rfd_x", "", "dashboard-9", "RECEIVED", amount: 0m)))
      .IsFailure().Should().BeTrue("the gateway answer has no amount");
    (await Deliver(Handler(w, new RefundLookup(Known("rfd_x", null, 7m))), Event("refund.received", "rfd_x", "", "dashboard-9", "RECEIVED", amount: 0m)))
      .IsFailure().Should().BeTrue("the gateway answer has no intent");
    w.Losses.Recorded.Should().BeEmpty();
  }

  [Fact]
  public async Task A_sparse_refund_event_the_gateway_does_not_know_is_acknowledged_without_a_loss()
  {
    var w = new LegWorld(x => x.Card(1, 10m));
    var gone = new RefundStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null, AcquirerReferenceNumber = null };
    (await Deliver(Handler(w, new RefundLookup(gone)), Event("refund.received", "rfd_x", "", "dashboard-9", "RECEIVED"))).IsSuccess().Should().BeTrue();
    w.Losses.Recorded.Should().BeEmpty();
  }

  [Fact]
  public async Task A_complete_foreign_refund_event_needs_no_gateway_lookup()
  {
    var w = new LegWorld(x => x.Card(1, 10m));
    var gw = new RefundLookup(null);
    (await Deliver(Handler(w, gw), Event("refund.settled", "rfd_z", "int_1", "dashboard-3", "SETTLED", 4m))).IsSuccess().Should().BeTrue();
    gw.Calls.Should().Be(0);
    w.Losses.Recorded.Should().ContainSingle(o => o.Amount == 4m);
  }

  [Fact]
  public async Task Without_the_ledger_wired_a_foreign_refund_is_retried_not_ignored()
  {
    var w = new LegWorld(x => x.Card(1, 10m));
    var handler = new AirwallexWebhookService(null!, null!, new AirwallexEventAdapter(), Hmac, NullLogger<AirwallexWebhookService>.Instance, legService: w.Svc);
    (await Deliver(handler, Event("refund.settled", "rfd_y", "int_1", "dashboard-1", "SETTLED"))).IsFailure().Should().BeTrue();
  }

  // ------------------------------------------------------------------ the pure merge rules

  private static FundingLoss Row(FundingLossKind kind, string status, DateTime? resolved = null) => new() {
    Id = Guid.NewGuid(), Kind = kind, GatewayObjectId = "obj", PaymentIntentId = "int_1", Amount = 10m, Currency = "SGD",
    Status = status, LastEventName = "x", FirstSeenAt = Now, LastSeenAt = Now,
    Freezes = FundingLossRules.Freezes(kind, status), ResolvedAt = resolved, ResolvedBy = resolved == null ? null : "admin",
  };

  private static FundingLossObservation Obs(FundingLossKind kind, string status, int minutes = 1) => new() {
    Kind = kind, GatewayObjectId = "obj", PaymentIntentId = "int_1", Amount = 10m, Currency = "SGD", Status = status,
    EventName = "e", EventId = "evt", ObservedAt = Now.AddMinutes(minutes),
  };

  [Fact]
  public void A_refunds_terminal_status_is_final_and_only_a_failed_refund_does_not_freeze()
  {
    var settled = FundingLossRules.Apply(Row(FundingLossKind.Refund, "RECEIVED"), Obs(FundingLossKind.Refund, "SETTLED"));
    (settled.Status, settled.Freezes).Should().Be(("SETTLED", true));
    // a late RECEIVED / FAILED redelivery never undoes SETTLED
    FundingLossRules.Apply(settled, Obs(FundingLossKind.Refund, "RECEIVED", 2)).Status.Should().Be("SETTLED");
    FundingLossRules.Apply(settled, Obs(FundingLossKind.Refund, "FAILED", 2)).Freezes.Should().BeTrue();
    // a refund that failed moved no money: no freeze
    var failed = FundingLossRules.Apply(Row(FundingLossKind.Refund, "ACCEPTED"), Obs(FundingLossKind.Refund, "failed"));
    (failed.Status, failed.Freezes, failed.Active).Should().Be(("FAILED", false, false));
  }

  [Fact]
  public void A_dispute_always_freezes_and_a_new_stage_reopens_a_resolved_one()
  {
    var resolved = Row(FundingLossKind.Dispute, "WON", Now);
    resolved.Active.Should().BeFalse();
    FundingLossRules.Apply(resolved, Obs(FundingLossKind.Dispute, "WON")).Active.Should().BeFalse("a redelivery of the same stage keeps the resolution");
    var reopened = FundingLossRules.Apply(resolved, Obs(FundingLossKind.Dispute, "LOST"));
    (reopened.Status, reopened.Active, reopened.ResolvedBy).Should().Be(("LOST", true, null));
  }

  // ------------------------------------------------------------------ legacy flow (pieces off, i.e. production)

  [Fact]
  public async Task F3_a_frozen_wallet_cannot_create_a_legacy_withdrawal()
  {
    var losses = new FakeFundingLosses { Frozen = true };
    var created = await LegacyFreeze.Create(losses);
    Code(created).Should().Be(PieceReason.FundingFrozen);
    losses.FrozenReads.Should().Be(1);
  }

  [Fact]
  public async Task F3_a_frozen_wallet_cannot_approve_a_legacy_paynow_withdrawal()
  {
    var losses = new FakeFundingLosses { Frozen = true };
    var w = WithdrawalServiceGuardTests.WithdrawalWith(WithdrawStatus.Pending);
    var gateway = new WithdrawalServiceGuardTests.FakePayoutGateway(WithdrawalServiceGuardTests.GatewayMode.Succeeds);
    var approved = await LegacyFreeze.Service(losses, w, gateway).Approve(w.Principal.Id);
    Code(approved).Should().Be(PieceReason.FundingFrozen);
    gateway.Requests.Should().BeEmpty();

    losses.Frozen = false;
    (await LegacyFreeze.Service(losses, w, gateway).Approve(w.Principal.Id)).IsSuccess().Should().BeTrue();
    gateway.Requests.Should().ContainSingle();
  }
}

// The legacy WithdrawalService (App:WalletPiecesEnabled off, i.e. production) with the guard-test fakes
internal static class LegacyFreeze
{
  private sealed class OneWallet : IWalletRepository
  {
    private static readonly Domain.Wallet.Wallet W = new() {
      Principal = new WalletPrincipal { Id = Guid.NewGuid(), UserId = "user-1", Record = new WalletRecord { Usable = 100m, BookingReserve = 0m, WithdrawReserve = 0m } },
      User = new Domain.User.UserPrincipal { Id = "user-1", Record = new Domain.User.UserRecord { Username = "tester" } },
    };
    public Task<Result<Domain.Wallet.Wallet?>> GetByUserId(string userId) => Task.FromResult<Result<Domain.Wallet.Wallet?>>(W);
    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal amount, WalletMutation? m = null) =>
      throw new InvalidOperationException("a frozen wallet must never reserve");
    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search) => throw new NotSupportedException();
    public Task<Result<Domain.Wallet.Wallet?>> Get(Guid id, string? userId) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal amount, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal amount, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal amount, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal revert, decimal collect, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal amount, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal amount, WalletMutation? m = null) => throw new NotSupportedException();
  }

  public static WithdrawalService Service(IFundingLossRepository losses, Withdrawal? withdrawal,
    WithdrawalServiceGuardTests.FakePayoutGateway gateway, IWalletRepository? wallet = null) =>
    new(new WithdrawalServiceGuardTests.FakeWithdrawalRepository(withdrawal), wallet ?? new OneWallet(),
      new WithdrawalServiceGuardTests.FakeTransactionRepository(), new Domain.Transaction.TransactionGenerator(),
      new WithdrawalServiceGuardTests.FakeWithdrawalStorage(), new WithdrawalServiceGuardTests.PassThroughTransactionManager(),
      new WithdrawalServiceGuardTests.FourPercentFeeCalculator(), gateway, new WithdrawalServiceGuardTests.UnusedRefundRepository(),
      new WithdrawalServiceGuardTests.UnusedRefundGateway(),
      new FakeWithdrawalSettingsRepository(new WithdrawalSettingsRecord { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false }),
      new UnitTest.Withdrawals.SequentialRoomReader(null!, null!),
      fundingLoss: losses);

  public static Task<Result<WithdrawalPrincipal>> Create(IFundingLossRepository losses) =>
    Service(losses, null, new WithdrawalServiceGuardTests.FakePayoutGateway(WithdrawalServiceGuardTests.GatewayMode.Succeeds))
      .Create("user-1", new WithdrawalRecord { Amount = 10m, Method = WithdrawalMethod.PayNow, PayeeName = "Jane Tan", PayNowNumber = "91234567" });
}
