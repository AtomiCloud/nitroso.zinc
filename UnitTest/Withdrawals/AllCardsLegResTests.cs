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
  public void A_slice_shows_the_whole_top_up_it_was_cut_from_and_null_when_unknown()
  {
    var leg = Leg(null);
    leg = leg with { Slices = [leg.Slices[0] with { TopUpAmount = 20m }] };
    var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
    System.Text.Json.JsonSerializer.Serialize(leg.ToRes().Slices, web).Should().Contain("\"amount\":5").And.Contain("\"topUpAmount\":20");
    System.Text.Json.JsonSerializer.Serialize(Leg(null).ToRes().Slices, web).Should().Contain("\"topUpAmount\":null");
  }

  [Fact]
  public void A_PayNow_leg_has_no_card_label()
  {
    var res = (Leg("googlepay") with { Rail = WithdrawalLegRail.PayNow, Card = null }).ToRes();
    (res.Via, res.TopUpAt, res.PaymentRef).Should().Be(((string?)null, (DateTime?)null, (string?)null));
  }
}

public class WalletCardLabelTests
{
  [Fact]
  public void A_leg_from_before_via_was_recorded_still_gets_its_wallet_from_the_source_for_emails_and_ledger()
  {
    var leg = new WithdrawalLeg
    {
      Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), Rail = WithdrawalLegRail.Card, Gross = 5m, Fee = 0m, Net = 5m,
      Card = new PieceCard("visa", "2267"),
    };
    var wallet = new WithdrawalSource("wallet:googlepay:visa", WithdrawalSourceKind.Card, new PieceCard("visa", null));
    Domain.Withdrawal.WithdrawalCompletedEmailModel.CardLabel(leg.Card!.Brand, leg.Card.Last4, leg.ViaFor(wallet))
      .Should().Be("Visa via Google Pay");
    leg.ViaFor(new WithdrawalSource("card:fp", WithdrawalSourceKind.Card)).Should().BeNull();
    (leg with { Rail = WithdrawalLegRail.PayNow }).ViaFor(wallet).Should().BeNull();
    (leg with { CardVia = "applepay" }).ViaFor(wallet).Should().Be("applepay");
  }

  [Theory]
  [InlineData("visa", "2267", "googlepay", "Visa via Google Pay")]
  [InlineData("mastercard", "1111", "applepay", "Mastercard via Apple Pay")]
  [InlineData(null, "2267", "googlepay", "Google Pay")]
  [InlineData("visa", "0008", null, "Visa •••• 0008")]
  public void Emails_and_ledger_name_a_wallet_payment_by_its_wallet_never_its_device_last4(string? brand, string? last4, string? via, string expected) =>
    Domain.Withdrawal.WithdrawalCompletedEmailModel.CardLabel(brand, last4, via).Should().Be(expected);
}
