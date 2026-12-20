using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Wallet (Google Pay / Apple Pay) sources on real Postgres, through the real repositories and
// services. A phone wallet hands the gateway a fresh device token per payment (own last4 and
// fingerprint), so payments of one wallet + brand are ONE source; every card leg still refunds
// its own payment intent. Plain cards never merge across fingerprints. Opt-in with
// ZINC_TEST_POSTGRES_BIN; synthetic rows only, no gateway.
public class WalletSourceLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private const string GPayVisa = "wallet:googlepay:visa";

  [LocalPostgresFact]
  public async Task Three_Google_Pay_visa_payments_are_one_S15_source_and_S12_splits_into_legs_per_payment()
  {
    var rig = await NewRig();
    var a = await rig.Card(5m, method: "googlepay", last4: "2267", fingerprint: "tok_2267");
    var b = await rig.Card(5m, method: "googlepay", last4: "1041", fingerprint: "tok_1041");
    var c = await rig.Card(5m, method: "googlepay", last4: "2246", fingerprint: "tok_2246");

    var view = await rig.Sources();
    view.Sources.Select(s => (s.Key, s.Available)).Should().Equal((GPayVisa, 15m), ("paynow", 0m));
    var box = view.Sources[0];
    box.Card.Should().Be(new PieceCard("visa", null));
    (box.Via, box.TopUpCount, box.AfterAvailableUntil).Should().Be(("googlepay", 3, "paynow"));
    box.AvailableUntil.Should().NotBeNull();

    var p = await rig.CreateSource(GPayVisa, 12m);
    p.Source.Should().Be(new WithdrawalSource(GPayVisa, WithdrawalSourceKind.Card, new PieceCard("visa", null)));
    var read = await rig.Read(p.Id);
    read.Source.Should().Be(p.Source, "the persisted source echo round-trips");
    read.Legs.Select(l => (l.Rail, l.Slices.Single().LotId, l.Slices.Single().PaymentIntentId, l.Gross)).Should().Equal(
      (WithdrawalLegRail.Card, a.Lot, a.Intent, 5m), (WithdrawalLegRail.Card, b.Lot, b.Intent, 5m), (WithdrawalLegRail.Card, c.Lot, c.Intent, 2m));
    (read.Legs.Sum(l => l.Gross), read.Legs.Sum(l => l.Fee), read.Legs.Sum(l => l.Net)).Should().Be((12m, 0.30m, 11.70m));
    await kit.AssertInvariant(rig.Wallet);

    await rig.ApproveOk(p.Id);
    rig.Gateway.RefundCalls.Select(r => r.PaymentIntentId).Should().Equal(a.Intent, b.Intent, c.Intent);
    rig.Gateway.RefundCalls.Sum(r => r.Amount).Should().Be(11.70m);
    (await rig.Sources()).Sources.Select(s => (s.Key, s.Available, s.TopUpCount)).Should().Equal((GPayVisa, 3m, 1), ("paynow", 0m, 0));
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Plain_cards_with_two_fingerprints_are_two_sources()
  {
    var rig = await NewRig();
    await rig.Card(5m, fingerprint: "fp_one");
    await rig.Card(7m, last4: "0008", fingerprint: "fp_two");
    var sources = (await rig.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available, s.Via)).Should().Equal(("card:fp_one", 5m, null), ("card:fp_two", 7m, null), ("paynow", 0m, null));
    sources[1].Card.Should().Be(new PieceCard("visa", "0008"));
  }

  [LocalPostgresFact]
  public async Task Google_Pay_mastercard_and_visa_are_two_sources_with_the_earliest_deadline()
  {
    var rig = await NewRig();
    await rig.Card(4m, method: "googlepay", brand: "mastercard", last4: "1111", fingerprint: "tok_m");
    await rig.Card(6m, method: "googlepay", last4: "2267", fingerprint: "tok_v1");
    await rig.Card(8m, method: "googlepay", last4: "1041", fingerprint: "tok_v2");
    var view = await rig.Sources();
    view.Sources.Select(s => (s.Key, s.Available, s.TopUpCount)).Should().Equal(
      ("wallet:googlepay:mastercard", 4m, 1), (GPayVisa, 14m, 2), ("paynow", 0m, 0));
    var visa = view.Sources[1];
    visa.AvailableUntil.Should().Be(visa.FirstTopUpAt!.Value.AddDays(177), "the earliest top-up's refund window closes first");
    visa.LastTopUpAt.Should().BeAfter(visa.FirstTopUpAt.Value);
  }

  [LocalPostgresFact]
  public async Task A_pending_withdrawal_stored_under_an_old_per_token_key_still_approves_to_its_own_intent()
  {
    var rig = await NewRig();
    var a = await rig.Card(5m, method: "googlepay", last4: "2267", fingerprint: "tok_2267");
    var p = await rig.CreateSource(GPayVisa, 5m);
    // as if created before this change: the old per-token key and the token's last4
    await using (var raw = pg.Context())
      await raw.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE \"Withdrawals\" SET \"SourceKey\" = {"card:tok_2267"}, \"SourceCardLast4\" = {"2267"} WHERE \"Id\" = {p.Id}");
    (await rig.Read(p.Id)).Source!.Key.Should().Be("card:tok_2267");

    await rig.ApproveOk(p.Id);
    rig.Gateway.RefundCalls.Select(r => r.PaymentIntentId).Should().Equal(a.Intent);
    (await rig.Read(p.Id)).Source!.Key.Should().Be("card:tok_2267", "approve never re-keys a stored withdrawal");
    await kit.AssertInvariant(rig.Wallet);
  }
}
