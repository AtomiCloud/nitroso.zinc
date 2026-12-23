using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

public class WithdrawalLegWebhookTests
{
  [Theory]
  [InlineData(true, "refund.settled", "SETTLED")]
  [InlineData(false, "transfer.paid", "PAID")]
  [InlineData(false, "payout.transfer.paid", "PAID")]
  public async Task Signed_leg_keys_reach_the_leg_handler_and_settle_the_exact_reserve(bool card, string name, string status)
  {
    var world = new LegWorld(w => { if (card) w.Card(1, 10); else w.PayNow(1, 10); });
    var created = await world.Create(LegWorld.Picks((1, 10)));
    var approved = await world.Approve(created.Id);
    approved.IsSuccess().Should().BeTrue(approved.FailureOrDefault()?.ToString());
    var leg = world.Now_(created.Id).Legs.Single();
    var gatewayId = card ? leg.Refund!.AirwallexRefundId! : leg.Payout!.ConfirmationNumber!;
    if (!card) world.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = gatewayId, GatewayStatus = "PAID",
    };
    var evt = new AirwallexEvent {
      Name = name, Data = new AirwallexEventData { Object = new AirwallexEventDataObject {
        Id = gatewayId, RequestId = leg.GetRequestId(), Status = status,
      } },
    };
    var calculator = new AirwallexHmacCalculator(Options.Create(new PaymentOption {
      Airwallex = new AirwallexOption { WebhookKey = "synthetic-routing-key", ApiKey = "", ClientId = "", BaseAddress = "" },
    }));
    var payload = JsonSerializer.Serialize(evt);
    const string timestamp = "1700000000000";
    // Null legacy/payment handlers make an accidental legacy dispatch fail.
    var handler = new AirwallexWebhookService(null!, card ? null! : WithdrawalLegPokeProxy.Create(world), new AirwallexEventAdapter(),
      calculator, NullLogger<AirwallexWebhookService>.Instance, legService: world.Svc);
    var result = await handler.ProcessEvent(AirwallexEventAdapter.ParseWebhookEvent(payload)!, timestamp, payload, calculator.Compute(timestamp, payload).Get());
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    world.Now_(created.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    world.State.Balance.WithdrawReserve.Should().Be(0);
    world.AssertPieces();
  }

  [Fact]
  public void Both_canonical_leg_and_existing_legacy_request_formats_remain_routable()
  {
    var id = Guid.NewGuid();
    var adapter = new AirwallexEventAdapter();
    static AirwallexEvent Event(string request, string status) => new() {
      Data = new() { Object = new() { RequestId = request, Id = "synthetic-gateway-id", Status = status } },
    };
    adapter.ProcessRefundEvent(Event($"{id}-2-0", "SETTLED")).WithdrawalId.Should().Be(id);
    adapter.ProcessTransferEvent(Event($"{id}-2", "PAID")).WithdrawalId.Should().Be(id);
    adapter.ProcessRefundEvent(Event($"{id}-L1-2", "SETTLED")).Attempt.Should().Be(2);
    adapter.ProcessTransferEvent(Event($"{id}-L2-3", "PAID")).Attempt.Should().Be(3);
  }
}
