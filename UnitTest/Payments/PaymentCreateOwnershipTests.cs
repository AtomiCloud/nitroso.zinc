using System.Security.Claims;
using App.Error.V1;
using App.Modules.Payments.API.V1;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain;
using Domain.Payment;
using Domain.User;
using Domain.Wallet;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace UnitTest.Payments;

// Abuse review #12: POST Payment/{walletId}?userId= took the wallet and user from the caller,
// so customer A could open a payment intent against customer B's wallet. The intent is now
// bound to the JWT subject: the userId must BE the caller, and the wallet must be theirs.
public class PaymentCreateOwnershipTests
{
  private static readonly Guid WalletA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid WalletB = Guid.Parse("00000000-0000-0000-0000-00000000000b");

  private static readonly Microsoft.Extensions.Options.IOptionsSnapshot<App.StartUp.Options.PaymentOption> Open =
    new WindDownKillSwitchTests.Snap<App.StartUp.Options.PaymentOption>(new App.StartUp.Options.PaymentOption());

  private sealed class Rig
  {
    public List<Guid> Created { get; } = [];
    public PaymentController Controller { get; }

    public Rig(string sub, string role = "customer")
    {
      var wallets = new Dictionary<Guid, string> { [WalletA] = "user-A", [WalletB] = "user-B" };
      Controller = new PaymentController(
        new FakePaymentService(Created), new FakeWalletService(wallets),
        new SearchPaymentQueryValidator(), new CreatePaymentReqValidator(), null!, new Auth(role))
      {
        ControllerContext = new ControllerContext
        {
          HttpContext = new DefaultHttpContext
          {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")),
          },
        },
      };
    }

    public int Status(ActionResult<CreatePaymentRes> r) =>
      r.Result switch { StatusCodeResult s => s.StatusCode, ObjectResult o => o.StatusCode ?? 200, _ => 0 };
  }

  [Fact]
  public async Task A_customer_cannot_create_an_intent_on_another_customers_wallet()
  {
    var rig = new Rig("user-A");
    var r = await rig.Controller.CreatePayment(WalletB, "user-B", new CreatePaymentReq(10m, "SGD"), Open, new UnitTest.ServiceSwitches.FakeSwitchStore());
    rig.Status(r).Should().Be(403);
    rig.Created.Should().BeEmpty("no gateway intent may be created for someone else's wallet");
  }

  [Fact]
  public async Task Naming_oneself_but_using_the_other_wallet_creates_nothing()
  {
    var rig = new Rig("user-A");
    var r = await rig.Controller.CreatePayment(WalletB, "user-A", new CreatePaymentReq(10m, "SGD"), Open, new UnitTest.ServiceSwitches.FakeSwitchStore());
    rig.Status(r).Should().NotBe(200);
    rig.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task Omitting_the_user_id_does_not_skip_the_owner_check()
  {
    var rig = new Rig("user-A");
    var r = await rig.Controller.CreatePayment(WalletB, null!, new CreatePaymentReq(10m, "SGD"), Open, new UnitTest.ServiceSwitches.FakeSwitchStore());
    rig.Status(r).Should().Be(403);
    rig.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task An_admin_has_no_implicit_delegation_to_open_an_intent_for_a_customer()
  {
    var rig = new Rig("admin-1", "admin");
    var r = await rig.Controller.CreatePayment(WalletB, "user-B", new CreatePaymentReq(10m, "SGD"), Open, new UnitTest.ServiceSwitches.FakeSwitchStore());
    rig.Status(r).Should().Be(403);
    rig.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task A_customer_can_create_an_intent_on_their_own_wallet()
  {
    var rig = new Rig("user-A");
    var r = await rig.Controller.CreatePayment(WalletA, "user-A", new CreatePaymentReq(10m, "SGD"), Open, new UnitTest.ServiceSwitches.FakeSwitchStore());
    rig.Status(r).Should().Be(200);
    rig.Created.Should().Equal(WalletA);
  }

  private sealed class FakeWalletService(Dictionary<Guid, string> wallets) : IWalletService
  {
    public Task<Result<Wallet?>> Get(Guid id, string? userId)
    {
      // like WalletRepository.Get: a null userId means "no owner filter"
      if (!wallets.TryGetValue(id, out var owner) || (userId != null && userId != owner))
        return Task.FromResult<Result<Wallet?>>((Wallet?)null);
      return Task.FromResult<Result<Wallet?>>(new Wallet
      {
        Principal = new WalletPrincipal
        {
          Id = id, UserId = owner, Record = new WalletRecord { Usable = 0m, WithdrawReserve = 0m, BookingReserve = 0m },
        },
        User = new UserPrincipal { Id = owner, Record = new UserRecord { Username = owner } },
      });
    }

    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search) => throw new NotSupportedException();
    public Task<Result<Wallet?>> GetByUserId(string userId) => throw new NotSupportedException();
  }

  private sealed class FakePaymentService(List<Guid> created) : IPaymentService
  {
    public Task<Result<(PaymentPrincipal, PaymentSecret)>> Create(Guid walletId, decimal amount, string currency, Guid id)
    {
      created.Add(walletId);
      var p = new PaymentPrincipal
      {
        Reference = new PaymentReference { Id = id, ExternalReference = "int_1", Gateway = "Airwallex" },
        Record = new PaymentRecord
        {
          Amount = amount, CapturedAmount = 0m, Currency = currency, LastUpdated = DateTime.UtcNow,
          Status = "REQUIRES_PAYMENT_METHOD", AdditionalData = JsonDocument.Parse("{}"),
        },
        CreatedAt = DateTime.UtcNow,
        Statuses = [],
      };
      return Task.FromResult<Result<(PaymentPrincipal, PaymentSecret)>>((p, new PaymentSecret { Secret = "s" }));
    }

    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch search) => throw new NotSupportedException();
    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery query) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetById(Guid id) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetByRef(string id) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateByRef(string reference, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment>> CompleteById(Guid id, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment>> CompleteByRef(string reference, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteById(Guid id) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteByRef(string reference) => throw new NotSupportedException();
  }

  private sealed class Auth(string role) : IAuthHelper
  {
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => [role];
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.All(x => x == role);
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.Any(x => x == role);
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }
}
