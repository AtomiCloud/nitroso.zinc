using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Withdrawals;

public class WithdrawalLegPokeTests
{
  [Theory]
  [InlineData(PayoutOutcome.InFlight, "PAID", WithdrawStatus.Processing)]
  [InlineData(PayoutOutcome.NotFound, "FAILED", WithdrawStatus.Processing)]
  [InlineData(PayoutOutcome.Failed, "PAID", WithdrawStatus.RequireManualIntervention)]
  [InlineData(PayoutOutcome.Settled, "FAILED", WithdrawStatus.Completed)]
  public async Task Payout_body_is_only_a_hint_and_the_gateway_get_decides_money(PayoutOutcome actual, string claimed, WithdrawStatus expected)
  {
    var w = new LegWorld(x => x.PayNow(1, 20)); var p = await w.Create(LegWorld.Picks((1, 20)));
    await w.Ok(w.Approve(p.Id)); var leg = w.Now_(p.Id).Legs.Single(); var reads = 0;
    w.Gateway.PayoutStatusAnswer = (_, _) => {
      reads++; return Task.FromResult<Result<PayoutStatus>>(new PayoutStatus { Outcome = actual,
        ConfirmationNumber = actual == PayoutOutcome.NotFound ? null : leg.Payout!.ConfirmationNumber,
        GatewayStatus = actual == PayoutOutcome.Settled ? "PAID" : actual == PayoutOutcome.Failed ? "FAILED" : "SENT" });
    };
    var service = WithdrawalLegPokeProxy.Create(w);
    var handler = Handler(w, service, out var calculator);
    var body = JsonSerializer.Serialize(new { name = "payout.transfer.paid", data = new { request_id = leg.GetRequestId(), id = leg.Payout!.ConfirmationNumber, status = claimed } });
    var result = await handler.ProcessEvent(AirwallexEventAdapter.ParseWebhookEvent(body)!, "1700000000000", body, calculator.Compute("1700000000000", body).Get());
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString()); reads.Should().Be(1);
    w.Now_(p.Id).Status.Status.Should().Be(expected);
    w.Now_(p.Id).Legs.Single().Payout!.ReconcileAttempts.Should().Be(0);
    ((WithdrawalLegPokeProxy)(object)service).Rechecks.Should().Equal(false);
    w.State.Balance.WithdrawReserve.Should().Be(expected == WithdrawStatus.Completed ? 0 : 20); w.AssertPieces();
  }

  [Fact]
  public async Task Transfer_id_only_pokes_skip_card_lookups_and_never_add_inconclusive_strikes()
  {
    var w = new LegWorld(x => x.Card(1, 10).PayNow(2, 10)); var p = await w.Create(LegWorld.Picks((1, 10), (2, 10)));
    await w.Ok(w.Approve(p.Id)); var leg = w.Now_(p.Id).Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    w.Gateway.RefundStatusAnswer = _ => throw new InvalidOperationException("a payout poke must not fetch a sibling card");
    w.Gateway.PayoutStatusAnswer = (_, _) => Task.FromResult<Result<PayoutStatus>>(new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null });
    var service = WithdrawalLegPokeProxy.Create(w); var handler = Handler(w, service, out var calculator);
    var body = JsonSerializer.Serialize(new { name = "payout.transfer.paid", data = new { transfer_id = leg.Payout!.ConfirmationNumber, status = "PAID" } });
    for (var i = 0; i < 10; i++)
      (await handler.ProcessEvent(AirwallexEventAdapter.ParseWebhookEvent(body)!, "1700000000000", body, calculator.Compute("1700000000000", body).Get())).IsSuccess().Should().BeTrue();
    w.Now_(p.Id).Legs.Should().OnlyContain(l => l.Payout!.ReconcileAttempts == 0);
    w.Now_(p.Id).ManualReason.Should().BeNull(); w.State.Balance.WithdrawReserve.Should().Be(20); w.AssertPieces();
  }

  private static AirwallexWebhookService Handler(LegWorld w, IWithdrawalService service, out AirwallexHmacCalculator calculator)
  {
    calculator = new AirwallexHmacCalculator(Options.Create(new PaymentOption { Airwallex = new AirwallexOption {
      WebhookKey = "synthetic-poke-key", ApiKey = "", ClientId = "", BaseAddress = "",
    } }));
    return new(null!, service, new AirwallexEventAdapter(), calculator, NullLogger<AirwallexWebhookService>.Instance, legService: w.Svc);
  }
}
