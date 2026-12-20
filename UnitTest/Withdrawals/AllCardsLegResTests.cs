using App.Modules.Withdrawals.API.V1;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;

namespace UnitTest.Withdrawals;

// The status page labels each card refund on its own: "Visa via Google Pay (19 Dec)" vs
// "Visa ending 0008 (18 Dec)". A wallet payment's last4 is a device token's, never shown to customers.
public class AllCardsLegResTests
{
  private static readonly DateTime TopUp = new(2026, 12, 19, 3, 0, 0, DateTimeKind.Utc);
  private static readonly Guid Payment = Guid.Parse("abcdef01-2345-6789-abcd-ef0123456789");

  private static WithdrawalLeg Leg(string? via, string last4 = "2267") => new()
  {
    Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), Rail = WithdrawalLegRail.Card, Gross = 5m, Fee = 0m, Net = 5m,
    Card = new PieceCard("visa", last4), CardVia = via,
    Slices = [new WithdrawalLegSlice(Guid.NewGuid(), 5m, 0m, LotSource.Card, TopUp, Payment, "int_x")],
  };

  [Fact]
  public void A_Google_Pay_leg_shows_the_wallet_and_hides_the_device_last4_from_customers()
  {
    var res = Leg("googlepay").ToRes();
    (res.Via, res.Card!.Brand, res.Card.Last4, res.TopUpAt, res.PaymentRef).Should().Be(("googlepay", "visa", (string?)null, TopUp, "ABCDEF01"));
    Leg("googlepay").ToRes(includePayoutDiagnostics: true).Card!.Last4.Should().Be("2267", "staff still see what the gateway recorded");
  }

  [Fact]
  public void A_plain_card_leg_keeps_its_last4()
  {
    var res = Leg(null, "0008").ToRes();
    (res.Via, res.Card!.Last4, res.TopUpAt).Should().Be(((string?)null, "0008", TopUp));
  }

  [Fact]
  public void A_leg_created_before_via_was_recorded_takes_it_from_its_wallet_source()
  {
    var source = new WithdrawalSource("wallet:googlepay:visa", WithdrawalSourceKind.Card, new PieceCard("visa", null));
    Leg(null).ToRes(source: source).Via.Should().Be("googlepay");
    Leg(null).ToRes(source: new WithdrawalSource("card", WithdrawalSourceKind.Card)).Via.Should().BeNull();
  }

  [Fact]
  public void A_PayNow_leg_has_no_card_label()
  {
    var res = (Leg("googlepay") with { Rail = WithdrawalLegRail.PayNow, Card = null }).ToRes();
    (res.Via, res.TopUpAt, res.PaymentRef).Should().Be(((string?)null, (DateTime?)null, (string?)null));
  }
}
