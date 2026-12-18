using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Abuse review #10: no withdrawal below the minimum (S$1.00 by default) on the pieces
// paths, so a withdrawal cannot be split into dust whose percentage fee rounds to 0.
// The REAL WithdrawalLegService / WithdrawalPiecesService on the fake-edge LegWorld.
public class WithdrawalMinimumAmountTests
{
  private const string Fp = "card:fp_A";

  private static string Code<T>(Result<T> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private static LegWorld World() =>
    new(x => x.Card(1, 50m, ageDays: 10, fingerprint: "fp_A").Card(2, 50m, ageDays: 2, fingerprint: "fp_A").PayNow(3, 20m));

  [Theory]
  [InlineData(Fp)]
  [InlineData("paynow")]
  public async Task A_source_quote_below_the_minimum_is_refused_and_exactly_the_minimum_is_accepted(string source)
  {
    var w = World();
    Code(await w.TryQuoteSource(source, 0.99m)).Should().Be("amount_below_minimum");
    Code(await w.TryQuoteSource(source, 0.01m)).Should().Be("amount_below_minimum");
    (await w.TryQuoteSource(source, 1.00m)).IsSuccess().Should().BeTrue();
  }

  [Theory]
  [InlineData(Fp, "0.99")]
  [InlineData("paynow", "0.99")]
  [InlineData(Fp, "0.12")]
  public async Task A_source_create_below_the_minimum_reserves_nothing(string source, string amount)
  {
    var w = World();
    var usable = w.State.Balance.Usable;
    var request = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);

    // even with a made-up quoteHash: the minimum is checked before the quote is
    var created = await w.Svc.Create(LegWorld.UserId, CreatePiecesWithdrawal.FromSource(source, request, "forged",
      LegWorld.Name, LegWorld.Phone, Guid.NewGuid()));

    Code(created).Should().Be("amount_below_minimum");
    w.Store.Should().BeEmpty();
    (w.State.Balance.Usable, w.State.Balance.WithdrawReserve).Should().Be((usable, 0m));
    w.AssertPieces();
  }

  [Fact]
  public async Task Splitting_a_withdrawal_into_dust_requests_is_impossible()
  {
    var w = World();
    // the review's example: 100 x SGD 0.12 at a 4% fee would round the fee to 0 every time
    for (var i = 0; i < 100; i++)
      Code(await w.TryCreateSource(Fp, 0.12m)).Should().Be("amount_below_minimum");
    w.Store.Should().BeEmpty();
    w.State.Balance.WithdrawReserve.Should().Be(0m);
  }

  [Fact]
  public async Task A_source_create_at_exactly_the_minimum_is_accepted()
  {
    var w = World();
    var p = await w.CreateSource(Fp, 1.00m);
    p.Record.Amount.Should().Be(1.00m);
    w.State.Balance.WithdrawReserve.Should().Be(1.00m);
  }

  [Fact]
  public async Task The_minimum_applies_to_the_total_of_the_picks_not_to_each_pick()
  {
    var w = World();
    // 0.50 + 0.49 = 0.99: below
    var below = LegWorld.Picks((1, 0.50m), (2, 0.49m));
    Code(await w.Pieces.Quote(LegWorld.UserId, below, true)).Should().Be("amount_below_minimum");
    Code(await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal(below, "forged", LegWorld.Name, LegWorld.Phone, Guid.NewGuid())))
      .Should().Be("amount_below_minimum");
    w.Store.Should().BeEmpty();

    // 0.50 + 0.50 = 1.00: fine, although every pick is under the minimum
    var ok = await w.Create(LegWorld.Picks((1, 0.50m), (2, 0.50m)));
    ok.Record.Amount.Should().Be(1.00m);
  }

  [Fact]
  public async Task The_minimum_is_configurable()
  {
    var w = World();
    w.Config.MinWithdrawalAmount = 5m;
    Code(await w.TryQuoteSource(Fp, 4.99m)).Should().Be("amount_below_minimum");
    (await w.TryQuoteSource(Fp, 5.00m)).IsSuccess().Should().BeTrue();
    w.Config.MinWithdrawalAmount = 0.01m;
    (await w.TryQuoteSource(Fp, 0.01m)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Sub_cent_and_oversized_source_amounts_stay_refused_with_their_own_codes()
  {
    var w = World();
    Code(await w.TryQuoteSource(Fp, 1.005m)).Should().Be("amount_invalid");
    Code(await w.TryQuoteSource(Fp, 0m)).Should().Be("amount_invalid");
    Code(await w.TryQuoteSource(Fp, 100_000_000m)).Should().Be("amount_exceeds_available");
  }
}
