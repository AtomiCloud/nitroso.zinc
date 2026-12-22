using System.Security.Claims;
using System.Text.Json;
using App.Error;
using App.Error.V1;
using App.Modules.Withdrawals.API.V1;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;
using static UnitTest.Withdrawals.Pieces.PieceWorld;

namespace UnitTest.Withdrawals.Pieces;

// GET Withdrawal/pieces and POST Withdrawal/quote through the real controller
// and real service: the JSON the client receives is the contract's
// (docs/withdrawal-pieces-api.md): camelCase, exactly these keys, 2dp money.
public class WithdrawalPiecesApiTests
{
  private const string Me = "user-1";
  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

  private static WithdrawalController Controller(string role, bool enabled = true)
  {
    var controller = new WithdrawalController(
      null!, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!,
      new Snapshot<WithdrawalOption>(new()), new Auth(role))
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext
        {
          User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, Me)], "test")),
        },
      },
    };
    return controller;
  }

  private static (WithdrawalController Controller, Domain.Withdrawal.Pieces.IWithdrawalPiecesService Service) World(string role = "customer", bool enabled = true)
  {
    var card = new WalletLot(Id(1), WalletId0, LotSource.Card, Id(1001), Now.AddDays(-30), 50m, 30m, 0, 0);
    var payNow = new WalletLot(Id(2), WalletId0, LotSource.PayNow, null, Now.AddDays(-60), 26m, 26m, 0, 0);
    var promo = new WalletLot(Id(3), WalletId0, LotSource.Promo, null, Now.AddDays(-10), 5m, 5m, 0, 0);
    var snap = Snapshot([card, payNow, promo], Payment(1, 50m));
    var svc = Service(snap, new FakePiecesSync(Synced(true, Fact("int_1", 50m))), new FakePiecesConfig { Enabled = enabled });
    return (Controller(role), svc);
  }

  private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, Web);

  private static string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).ToArray();

  private static object? OkValue<T>(ActionResult<T> r) => (r.Result as OkObjectResult)?.Value;

  private static IDomainProblem? Problem(WithdrawalController c) =>
    c.HttpContext.Items["DomainProblemContext"] as IDomainProblem;

  [Theory]
  [InlineData(false, "pieces_not_enabled")]
  [InlineData(true, "use_sources")]
  public async Task A_picks_create_body_is_refused_and_the_feature_gate_runs_first(bool enabled, string code)
  {
    var c = Controller("customer");
    var req = new CreateWithdrawalReq(Picks: new QuotePickReq[] { null! }, ClientRequestId: Guid.NewGuid());
    var result = await c.CreatePieces(req, null!, new FakePiecesConfig { Enabled = enabled });
    (result.Result as StatusCodeResult)!.StatusCode.Should().Be(400);
    Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be(code);
  }

  [Fact]
  public async Task A_picks_create_body_with_a_source_is_still_refused()
  {
    var c = Controller("customer");
    var req = new CreateWithdrawalReq(Amount: 1m, Picks: [new QuotePickReq(Id(1), 1m)], Source: "paynow", ClientRequestId: Guid.NewGuid());
    var result = await c.CreatePieces(req, null!, new FakePiecesConfig { Enabled = true });
    (result.Result as StatusCodeResult)!.StatusCode.Should().Be(400);
    Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be("use_sources");
  }

  [Fact]
  public async Task Pieces_json_has_exactly_the_contract_shape()
  {
    var (c, svc) = World();
    var r = await c.Pieces(null, svc);
    var json = Json(OkValue(r));

    Keys(json).Should().Equal("syncedAt", "verified", "feeSpec", "totals", "pieces");
    json.GetProperty("syncedAt").GetString().Should().Be("2026-12-18T03:12:24Z");
    json.GetProperty("verified").GetBoolean().Should().BeTrue();
    Keys(json.GetProperty("feeSpec")).Should().Equal("percentage", "flatAmount", "cap");
    json.GetProperty("feeSpec").GetProperty("percentage").GetDecimal().Should().Be(2.5m);
    json.GetProperty("feeSpec").GetProperty("cap").ValueKind.Should().Be(JsonValueKind.Null);
    Keys(json.GetProperty("totals")).Should().Equal("available", "card", "payNow", "blocked");
    var totals = json.GetProperty("totals");
    (totals.GetProperty("available").GetDecimal(), totals.GetProperty("card").GetDecimal(),
      totals.GetProperty("payNow").GetDecimal(), totals.GetProperty("blocked").GetDecimal()).Should().Be((61m, 30m, 26m, 5m));

    var pieces = json.GetProperty("pieces").EnumerateArray().ToArray();
    pieces.Select(p => p.GetProperty("source").GetString()).Should().Equal("PayNow", "Card", "Promo"); // createdAt ascending
    foreach (var p in pieces)
      Keys(p).Should().Equal("id", "source", "createdAt", "original", "available", "cardAmount", "payNowAmount",
        "blockedAmount", "payNowReason", "blockedReason", "card", "cardRailUntil", "verified");

    var cardPiece = pieces[1];
    cardPiece.GetProperty("id").GetString().Should().Be(Id(1).ToString());
    cardPiece.GetProperty("createdAt").GetString().Should().Be("2026-11-18T03:12:44Z");
    cardPiece.GetProperty("original").GetDecimal().Should().Be(50m);
    cardPiece.GetProperty("cardAmount").GetDecimal().Should().Be(30m);
    cardPiece.GetProperty("payNowReason").ValueKind.Should().Be(JsonValueKind.Null);
    cardPiece.GetProperty("blockedReason").ValueKind.Should().Be(JsonValueKind.Null);
    Keys(cardPiece.GetProperty("card")).Should().Equal("brand", "last4");
    cardPiece.GetProperty("card").GetProperty("last4").GetString().Should().Be("4242");
    cardPiece.GetProperty("cardRailUntil").GetString().Should().Be("2027-05-14T03:12:44Z"); // created + 177 days

    pieces[0].GetProperty("card").ValueKind.Should().Be(JsonValueKind.Null);
    pieces[0].GetProperty("cardRailUntil").ValueKind.Should().Be(JsonValueKind.Null);
    pieces[0].GetProperty("payNowReason").GetString().Should().Be("paynow_deposit");
    pieces[2].GetProperty("blockedAmount").GetDecimal().Should().Be(5m);
    pieces[2].GetProperty("blockedReason").GetString().Should().Be("promo");
  }

  private static FakePiecesConfig On => new() { Enabled = true };

  [Fact]
  public async Task Sources_json_has_exactly_the_contract_shape()
  {
    var (c, svc) = World();
    var json = Json(OkValue(await c.Sources(null, svc, On)));

    Keys(json).Should().Equal("syncedAt", "verified", "feeSpec", "sources", "minWithdrawalAmount", "allCards"); // allCards is additive
    json.GetProperty("minWithdrawalAmount").GetDecimal().Should().Be(1m, "the configured minimum is exposed so clients do not hard-code it");
    json.GetProperty("verified").GetBoolean().Should().BeTrue();
    var sources = json.GetProperty("sources").EnumerateArray().ToArray();
    sources.Select(x => x.GetProperty("key").GetString()).Should().Equal("card:visa-4242", "paynow");
    foreach (var x in sources)
      Keys(x).Should().Equal("key", "kind", "card", "available", "verified", "availableUntil", "reasons", "firstTopUpAt", "lastTopUpAt",
        "via", "topUpCount", "afterAvailableUntil"); // the last three are additive (wallet grouping)
    var card = sources[0];
    card.GetProperty("kind").GetString().Should().Be("card");
    Keys(card.GetProperty("card")).Should().Equal("brand", "last4");
    card.GetProperty("card").GetProperty("last4").GetString().Should().Be("4242");
    card.GetProperty("available").GetDecimal().Should().Be(30m);
    card.GetProperty("availableUntil").GetString().Should().Be("2027-05-14T03:12:44Z"); // created + 177 days
    card.GetProperty("firstTopUpAt").GetString().Should().Be("2026-11-18T03:12:44Z"); // created
    card.GetProperty("lastTopUpAt").GetString().Should().Be("2026-11-18T03:12:44Z");
    card.GetProperty("reasons").ValueKind.Should().Be(JsonValueKind.Null);
    card.GetProperty("via").ValueKind.Should().Be(JsonValueKind.Null, "a plain card");
    card.GetProperty("topUpCount").GetInt32().Should().Be(1);
    card.GetProperty("afterAvailableUntil").GetString().Should().Be("paynow");
    var payNow = sources[1];
    payNow.GetProperty("kind").GetString().Should().Be("paynow");
    payNow.GetProperty("card").ValueKind.Should().Be(JsonValueKind.Null);
    payNow.GetProperty("available").GetDecimal().Should().Be(26m); // promo is never listed
    payNow.GetProperty("availableUntil").ValueKind.Should().Be(JsonValueKind.Null);
    payNow.GetProperty("firstTopUpAt").ValueKind.Should().Be(JsonValueKind.Null);
    payNow.GetProperty("lastTopUpAt").ValueKind.Should().Be(JsonValueKind.Null);
    payNow.GetProperty("via").ValueKind.Should().Be(JsonValueKind.Null);
    payNow.GetProperty("topUpCount").ValueKind.Should().Be(JsonValueKind.Null);
    payNow.GetProperty("afterAvailableUntil").ValueKind.Should().Be(JsonValueKind.Null);
    payNow.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Equal("paynow_deposit");
    // "Back to card": every card source together, kept out of "sources" (old clients list those as boxes)
    var all = json.GetProperty("allCards");
    Keys(all).Should().Equal("key", "kind", "card", "available", "verified", "availableUntil", "reasons", "firstTopUpAt", "lastTopUpAt",
      "via", "topUpCount", "afterAvailableUntil");
    (all.GetProperty("key").GetString(), all.GetProperty("kind").GetString()).Should().Be(("card", "card"));
    all.GetProperty("card").GetProperty("last4").ValueKind.Should().Be(JsonValueKind.Null);
    all.GetProperty("available").GetDecimal().Should().Be(30m);
    all.GetProperty("availableUntil").GetString().Should().Be("2027-05-14T03:12:44Z");
    all.GetProperty("topUpCount").GetInt32().Should().Be(1);
    all.GetProperty("via").ValueKind.Should().Be(JsonValueKind.Null);
  }

  [Fact]
  public async Task A_back_to_card_quote_labels_each_leg_with_its_payment_and_deadline()
  {
    var (c, svc) = World();
    var json = Json(OkValue(await c.Quote(new WithdrawalQuoteReq { Source = "card", Amount = 30m }, svc, On)));
    json.GetProperty("source").GetProperty("key").GetString().Should().Be("card");
    json.GetProperty("payNowLeg").ValueKind.Should().Be(JsonValueKind.Null);
    var leg = json.GetProperty("cardLegs").EnumerateArray().Single();
    leg.GetProperty("card").GetProperty("last4").GetString().Should().Be("4242");
    leg.GetProperty("via").ValueKind.Should().Be(JsonValueKind.Null, "a plain card");
    leg.GetProperty("refundUntil").GetString().Should().Be("2027-05-14T03:12:44Z");
    leg.GetProperty("paymentRef").GetString().Should().MatchRegex("^[0-9A-F]{8}$");
    (leg.GetProperty("gross").GetDecimal(), leg.GetProperty("net").GetDecimal()).Should().Be((30m, 29.25m));
  }

  [Fact]
  public async Task Quote_json_has_exactly_the_contract_shape_and_echoes_the_source()
  {
    var (c, svc) = World();
    var req = new WithdrawalQuoteReq { Source = "paynow", Amount = 26m };
    var json = Json(OkValue(await c.Quote(req, svc, On)));

    Keys(json).Should().Equal("quoteHash", "expiresAt", "syncedAt", "verified", "feeSpec", "cardLegs", "payNowLeg",
      "totalGross", "totalFee", "totalNet", "needsPayNowDetails", "source");
    json.GetProperty("quoteHash").GetString().Should().MatchRegex("^[A-Za-z0-9_-]+$");
    json.GetProperty("expiresAt").GetString().Should().Be("2026-12-18T03:22:44Z");
    json.GetProperty("cardLegs").GetArrayLength().Should().Be(0);
    var payNow = json.GetProperty("payNowLeg");
    Keys(payNow).Should().Equal("gross", "fee", "net", "absorbedByFee", "parts");
    (payNow.GetProperty("gross").GetDecimal(), payNow.GetProperty("fee").GetDecimal(), payNow.GetProperty("net").GetDecimal())
      .Should().Be((26m, 0.65m, 25.35m));
    payNow.GetProperty("parts").EnumerateArray().Single().GetProperty("reason").GetString().Should().Be("paynow_deposit");
    json.GetProperty("needsPayNowDetails").GetBoolean().Should().BeTrue();
    var source = json.GetProperty("source");
    Keys(source).Should().Equal("key", "kind", "card", "via"); // via is additive (wallet sources)
    source.GetProperty("via").ValueKind.Should().Be(JsonValueKind.Null);
    source.GetProperty("key").GetString().Should().Be("paynow");
    source.GetProperty("kind").GetString().Should().Be("paynow");
    source.GetProperty("card").ValueKind.Should().Be(JsonValueKind.Null);
  }

  [Fact]
  public async Task A_card_source_quote_has_only_card_legs_and_needs_no_paynow_details()
  {
    var (c, svc) = World();
    var json = Json(OkValue(await c.Quote(new WithdrawalQuoteReq { Source = "card:visa-4242", Amount = 30m }, svc, On)));
    json.GetProperty("payNowLeg").ValueKind.Should().Be(JsonValueKind.Null);
    json.GetProperty("needsPayNowDetails").GetBoolean().Should().BeFalse();
    var leg = json.GetProperty("cardLegs").EnumerateArray().Single();
    Keys(leg).Should().Equal("lotId", "card", "pieceCreatedAt", "gross", "fee", "net", "absorbedByFee", "verified",
      "via", "refundUntil", "paymentRef"); // the last three are additive (Back to card breakdown)
    (leg.GetProperty("gross").GetDecimal(), leg.GetProperty("fee").GetDecimal(), leg.GetProperty("net").GetDecimal())
      .Should().Be((30m, 0.75m, 29.25m));
    json.GetProperty("source").GetProperty("card").GetProperty("brand").GetString().Should().Be("visa");
  }

  // answers only GetCurrentSettings (the one service call settings/current makes)
  public class SettingsOnlyService : System.Reflection.DispatchProxy
  {
    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
      method?.Name == "GetCurrentSettings"
        ? Task.FromResult<Result<WithdrawalSettingsRecord>>(
          new WithdrawalSettingsRecord { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false })
        : throw new NotSupportedException(method?.Name);
  }

  [Theory]
  [InlineData(1.00, "1.00")]
  [InlineData(2.5, "2.50")]
  [InlineData(0.5, "0.50")]
  public async Task Settings_current_exposes_the_configured_minimum_withdrawal(double min, string wire)
  {
    var controller = new WithdrawalController(
      System.Reflection.DispatchProxy.Create<Domain.Withdrawal.IWithdrawalService, SettingsOnlyService>(), new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!,
      new Snapshot<WithdrawalOption>(new()), new Auth("customer"));

    var res = await controller.GetSettings(new FakePiecesConfig { Enabled = true, MinWithdrawalAmount = (decimal)min });

    var json = Json(OkValue(res));
    Keys(json).Should().Equal("cardRefundEnabled", "payNowMode", "sweepEnabled", "minWithdrawalAmount", "payByHandEnabled");
    json.GetProperty("payByHandEnabled").GetBoolean().Should().BeTrue("the fake config has the switch on; the real default is false");
    json.GetProperty("minWithdrawalAmount").GetDecimal().Should().Be(decimal.Parse(wire, System.Globalization.CultureInfo.InvariantCulture));
    // the old fields are unchanged for clients that do not read the new one
    (json.GetProperty("cardRefundEnabled").GetBoolean(), json.GetProperty("payNowMode").GetString(), json.GetProperty("sweepEnabled").GetBoolean())
      .Should().Be((true, "Enabled", false));
  }

  [Fact]
  public async Task Sources_expose_the_configured_minimum_withdrawal()
  {
    var (c, svc) = World();
    var json = Json(OkValue(await c.Sources(null, svc, new FakePiecesConfig { Enabled = true, MinWithdrawalAmount = 5m })));
    json.GetProperty("minWithdrawalAmount").GetDecimal().Should().Be(5m);
    Keys(json).Take(4).Should().Equal("syncedAt", "verified", "feeSpec", "sources");
  }

  [Fact]
  public void Money_is_rounded_half_even_to_two_places()
  {
    WithdrawalPiecesMapper.Money(1.005m).Should().Be(1.00m);
    WithdrawalPiecesMapper.Money(1.015m).Should().Be(1.02m);
    WithdrawalPiecesMapper.Money(2.00000001m).Should().Be(2.00m);
  }

  [Fact]
  public async Task Problems_carry_the_contract_code_and_status()
  {
    var (c, svc) = World();
    foreach (var (req, code, status, available) in new (WithdrawalQuoteReq, string, int, decimal?)[]
    {
      (new() { Source = "card:visa-4242", Amount = 31m }, "amount_exceeds_available", 400, 30m),
      (new() { Source = "paynow", Amount = 26.01m }, "amount_exceeds_available", 400, 26m),
      (new() { Source = "card:mastercard-1111", Amount = 1m }, "source_not_found", 400, null),
      (new() { Source = null, Amount = 1m }, "source_not_found", 400, null),
      (new() { Source = "paynow", Amount = 1.001m }, "amount_invalid", 400, null),
      (new() { Source = "paynow", Amount = 0m }, "amount_invalid", 400, null),
      (new() { Picks = [new(Id(1), 1m)] }, "use_sources", 400, null),
    })
    {
      var r = await c.Quote(req, svc, On);
      (r.Result as StatusCodeResult)?.StatusCode.Should().Be(status, code);
      var problem = Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Subject;
      problem.Code.Should().Be(code);
      problem.Available.Should().Be(available, code);
      c.HttpContext.Items.Clear();
    }
  }

  [Fact]
  public async Task Every_endpoint_answers_400_pieces_not_enabled_while_the_flag_is_off()
  {
    var (c, _) = World(enabled: false);
    var disabled = Service(Snapshot([]), new FakePiecesSync(Synced(true)), new FakePiecesConfig { Enabled = false });

    var r = await c.Pieces(null, disabled);
    (r.Result as StatusCodeResult)?.StatusCode.Should().Be(400);
    Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be("pieces_not_enabled");
    c.HttpContext.Items.Clear();

    var s = await c.Sources(null, disabled, On);
    (s.Result as StatusCodeResult)?.StatusCode.Should().Be(400);
    Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be("pieces_not_enabled");
    c.HttpContext.Items.Clear();

    // the flag is checked first: even a picks body answers pieces_not_enabled
    foreach (var body in new[] { new WithdrawalQuoteReq { Source = "paynow", Amount = 1m }, new WithdrawalQuoteReq { Picks = [new(Id(1), 1m)] } })
    {
      var q = await c.Quote(body, disabled, new FakePiecesConfig { Enabled = false });
      (q.Result as StatusCodeResult)?.StatusCode.Should().Be(400);
      Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be("pieces_not_enabled");
      c.HttpContext.Items.Clear();
    }

    var create = await c.CreatePieces(new CreateWithdrawalReq(Amount: 1m, Source: "paynow", ClientRequestId: Guid.NewGuid()),
      null!, new FakePiecesConfig { Enabled = false });
    (create.Result as StatusCodeResult)?.StatusCode.Should().Be(400);
    Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be("pieces_not_enabled");
  }

  [Fact]
  public async Task Customers_see_only_themselves_admins_may_name_a_user()
  {
    var (c, svc) = World("customer");
    var other = await c.Pieces("someone-else", svc);
    (other.Result as StatusCodeResult)?.StatusCode.Should().Be(403);
    (await c.Sources("someone-else", svc, On)).Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);
    var otherQuote = await c.Quote(new WithdrawalQuoteReq { UserId = "someone-else", Source = "paynow", Amount = 1m }, svc, On);
    (otherQuote.Result as StatusCodeResult)?.StatusCode.Should().Be(403);
    var own = await c.Sources(Me, svc, On);
    own.Result.Should().BeOfType<OkObjectResult>();

    var (admin, svc2) = World(App.StartUp.Registry.AuthRoles.Admin);
    (await admin.Sources("someone-else", svc2, On)).Result.Should().BeOfType<OkObjectResult>();
    (await admin.Quote(new WithdrawalQuoteReq { UserId = "someone-else", Source = "paynow", Amount = 1m }, svc2, On)).Result
      .Should().BeOfType<OkObjectResult>();
  }

  private sealed class Auth(string role) : IAuthHelper
  {
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => [role];
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.All(x => x == role);
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.Any(x => x == role);
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private sealed class Snapshot<T>(T value) : IOptionsSnapshot<T> where T : class
  {
    public T Value => value;
    public T Get(string? name) => value;
  }

  private sealed class NoFilesStorage : IWithdrawalStorage
  {
    public Task<Result<string>> Save(Stream stream) => throw new InvalidOperationException();
    public Task<Result<string>> Get(string key) => throw new InvalidOperationException();
    public Task<Result<string>> Get(string key, TimeSpan expiry) => throw new InvalidOperationException();
  }
}
