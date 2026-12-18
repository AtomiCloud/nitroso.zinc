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
  [InlineData(true, "amount_invalid")]
  public async Task Null_create_pick_is_a_problem_response_and_feature_gate_runs_before_projection(bool enabled, string code)
  {
    var c = Controller("customer");
    var req = new CreateWithdrawalReq(Picks: new QuotePickReq[] { null! }, ClientRequestId: Guid.NewGuid());
    var result = await c.CreatePieces(req, null!, new FakePiecesConfig { Enabled = enabled });
    (result.Result as StatusCodeResult)!.StatusCode.Should().Be(400);
    Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be(code);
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

  [Fact]
  public async Task Quote_json_has_exactly_the_contract_shape()
  {
    var (c, svc) = World();
    var req = new WithdrawalQuoteReq { Picks = [new(Id(1), 20m), new(Id(2), 26m)] };
    var json = Json(OkValue(await c.Quote(req, svc)));

    Keys(json).Should().Equal("quoteHash", "expiresAt", "syncedAt", "verified", "feeSpec", "cardLegs", "payNowLeg",
      "totalGross", "totalFee", "totalNet", "needsPayNowDetails");
    json.GetProperty("quoteHash").GetString().Should().MatchRegex("^[A-Za-z0-9_-]+$");
    json.GetProperty("expiresAt").GetString().Should().Be("2026-12-18T03:22:44Z");
    json.GetProperty("verified").GetBoolean().Should().BeTrue();

    var leg = json.GetProperty("cardLegs").EnumerateArray().Single();
    Keys(leg).Should().Equal("lotId", "card", "pieceCreatedAt", "gross", "fee", "net", "absorbedByFee", "verified");
    (leg.GetProperty("gross").GetDecimal(), leg.GetProperty("fee").GetDecimal(), leg.GetProperty("net").GetDecimal())
      .Should().Be((20m, 0m, 20m));
    leg.GetProperty("card").GetProperty("brand").GetString().Should().Be("visa");

    var payNow = json.GetProperty("payNowLeg");
    Keys(payNow).Should().Equal("gross", "fee", "net", "absorbedByFee", "parts");
    (payNow.GetProperty("gross").GetDecimal(), payNow.GetProperty("fee").GetDecimal(), payNow.GetProperty("net").GetDecimal())
      .Should().Be((26m, 1.15m, 24.85m));
    var part = payNow.GetProperty("parts").EnumerateArray().Single();
    Keys(part).Should().Equal("lotId", "amount", "reason");
    part.GetProperty("reason").GetString().Should().Be("paynow_deposit");
    (json.GetProperty("totalGross").GetDecimal(), json.GetProperty("totalFee").GetDecimal(), json.GetProperty("totalNet").GetDecimal())
      .Should().Be((46m, 1.15m, 44.85m));
    json.GetProperty("needsPayNowDetails").GetBoolean().Should().BeTrue();
  }

  [Fact]
  public async Task Quote_without_a_paynow_leg_serialises_it_as_null_and_needs_no_details()
  {
    var (c, svc) = World();
    var json = Json(OkValue(await c.Quote(new WithdrawalQuoteReq { Picks = [new(Id(1), 30m)] }, svc)));
    json.GetProperty("payNowLeg").ValueKind.Should().Be(JsonValueKind.Null);
    json.GetProperty("needsPayNowDetails").GetBoolean().Should().BeFalse();
    json.GetProperty("cardLegs")[0].GetProperty("fee").GetDecimal().Should().Be(0.75m);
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
    foreach (var (req, code, status) in new (WithdrawalQuoteReq, string, int)[]
    {
      (new() { Picks = [new(Id(1), 31m)] }, "amount_exceeds_available", 400),
      (new() { Picks = [new(Id(3), 1m)] }, "piece_not_withdrawable", 400),
      (new() { Picks = [new(Id(9), 1m)] }, "piece_not_found", 404),
      (new() { Picks = [new(Id(1), 1m), new(Id(1), 1m)] }, "amount_invalid", 400),
      (new() { Picks = [new(Id(1), 1.001m)] }, "amount_invalid", 400),
      (new() { Picks = null }, "amount_invalid", 400),
    })
    {
      var r = await c.Quote(req, svc);
      (r.Result as StatusCodeResult)?.StatusCode.Should().Be(status, code);
      Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be(code);
      c.HttpContext.Items.Clear();
    }
  }

  [Fact]
  public async Task Both_endpoints_answer_400_pieces_not_enabled_while_the_flag_is_off()
  {
    var (c, svc) = World(enabled: false);
    var disabled = Service(Snapshot([]), new FakePiecesSync(Synced(true)), new FakePiecesConfig { Enabled = false });

    var r = await c.Pieces(null, disabled);
    (r.Result as StatusCodeResult)?.StatusCode.Should().Be(400);
    Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be("pieces_not_enabled");
    c.HttpContext.Items.Clear();

    var q = await c.Quote(new WithdrawalQuoteReq { Picks = [new(Id(1), 1m)] }, disabled);
    (q.Result as StatusCodeResult)?.StatusCode.Should().Be(400);
    Problem(c).Should().BeOfType<WithdrawalPiecesProblem>().Which.Code.Should().Be("pieces_not_enabled");
    svc.Should().NotBeNull();
  }

  [Fact]
  public async Task Customers_see_only_themselves_admins_may_name_a_user()
  {
    var (c, svc) = World("customer");
    var other = await c.Pieces("someone-else", svc);
    (other.Result as StatusCodeResult)?.StatusCode.Should().Be(403);
    var otherQuote = await c.Quote(new WithdrawalQuoteReq { UserId = "someone-else", Picks = [new(Id(1), 1m)] }, svc);
    (otherQuote.Result as StatusCodeResult)?.StatusCode.Should().Be(403);
    var own = await c.Pieces(Me, svc);
    own.Result.Should().BeOfType<OkObjectResult>();

    var (admin, svc2) = World(App.StartUp.Registry.AuthRoles.Admin);
    (await admin.Pieces("someone-else", svc2)).Result.Should().BeOfType<OkObjectResult>();
    (await admin.Quote(new WithdrawalQuoteReq { UserId = "someone-else", Picks = [new(Id(1), 1m)] }, svc2)).Result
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
