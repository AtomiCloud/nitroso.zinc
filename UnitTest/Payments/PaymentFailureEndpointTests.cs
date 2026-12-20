using System.Security.Claims;
using System.Text.Json;
using App.Modules.Common;
using App.Modules.Payments.API.V1;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain;
using Domain.Payment;
using Domain.Wallet;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Withdrawals;

namespace UnitTest.Payments;

public class PaymentFailureEndpointTests
{
  private static readonly Guid Id = Guid.NewGuid();
  private static Payment Stored(string status = "REQUIRES_PAYMENT_METHOD", decimal captured = 0m) => new()
  {
    Principal = new()
    {
      Reference = new() { Id = Id, ExternalReference = "int_own", Gateway = "Airwallex" },
      Record = new() { Amount = 1m, CapturedAmount = captured, Currency = "SGD", Status = status,
        LastUpdated = DateTime.UtcNow, AdditionalData = JsonDocument.Parse("{}") },
      CreatedAt = DateTime.UtcNow, Statuses = [],
    },
    Wallet = new() { Id = Guid.NewGuid(), UserId = "user-A", Record = new WalletRecord { Usable = 0, WithdrawReserve = 0, BookingReserve = 0 } },
    Transaction = null,
  };

  private sealed class Reader : IPaymentIntentReader
  {
    public int Calls;
    public bool Fail;
    public bool Missing;
    public async Task<Result<GatewayIntentState?>> Read(string intentId, CancellationToken ct = default)
    {
      intentId.Should().Be("int_own");
      Calls++;
      (await GatewayCallMeter.Current!.TryCall(ct)).Should().BeTrue("the endpoint uses the shared budget");
      if (Fail) return new HttpRequestException("PRIVATE RAW PROVIDER ERROR");
      if (Missing) return (GatewayIntentState?)null;
      return new GatewayIntentState { IntentId = intentId, Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0,
        FailureReason = DepositFailureReason.RiskBlocked, NothingCharged = true };
    }
  }

  private static PaymentFailureController Controller(Payment? payment, Reader reader, string sub = "user-A", string role = "customer") =>
    new(new Payments(payment), reader, new AutoReconcileKit.Budget(), new AutoReconcileKit.Monitor<AppOption>(new()), new Auth(role))
    {
      ControllerContext = new() { HttpContext = new DefaultHttpContext
      {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")),
      } },
    };

  [Theory]
  [InlineData("user-B")]
  [InlineData("")]
  public async Task Another_customer_or_missing_subject_cannot_read_the_reason(string sub)
  {
    var reader = new Reader();
    var result = await Controller(Stored(), reader, sub).Failure(Id, default);
    result.Result.Should().BeOfType<NotFoundResult>();
    reader.Calls.Should().Be(0);
  }

  [Fact]
  public async Task Missing_payment_matches_the_non_owner_response()
  {
    var reader = new Reader();
    (await Controller(null, reader).Failure(Id, default)).Result.Should().BeOfType<NotFoundResult>();
    reader.Calls.Should().Be(0);
  }

  [Theory]
  [InlineData("user-A", "customer")]
  [InlineData("admin-1", "admin")]
  [InlineData("admin-1", "Admin")]
  public async Task Wallet_owner_or_admin_gets_only_the_safe_contract(string sub, string role)
  {
    var reader = new Reader();
    var result = await Controller(Stored(), reader, sub, role).Failure(Id, default);
    var body = ((OkObjectResult)result.Result!).Value;
    body.Should().Be(new PaymentFailureRes("RiskBlocked", true));
    JsonSerializer.Serialize(body).Should().NotContain("int_own").And.NotContain("card");
    reader.Calls.Should().Be(1);
  }

  [Theory]
  [InlineData("SUCCEEDED", 0)]
  [InlineData("REQUIRES_PAYMENT_METHOD", 1)]
  public async Task Stored_success_or_capture_never_promises_no_charge_or_queries_gateway(string status, decimal captured)
  {
    var reader = new Reader();
    var result = await Controller(Stored(status, captured), reader).Failure(Id, default);
    ((OkObjectResult)result.Result!).Value.Should().Be(new PaymentFailureRes("Unknown", false));
    reader.Calls.Should().Be(0);
  }

  [Fact]
  public async Task A_historical_success_also_prevents_the_no_charge_claim()
  {
    var payment = Stored();
    payment.Principal.Statuses["SUCCEEDED"] = DateTime.UtcNow;
    var reader = new Reader();
    var result = await Controller(payment, reader).Failure(Id, default);
    ((OkObjectResult)result.Result!).Value.Should().Be(new PaymentFailureRes("Unknown", false));
    reader.Calls.Should().Be(0);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Gateway_failure_or_missing_intent_is_generic_and_makes_no_charge_promise(bool fail)
  {
    var reader = new Reader { Fail = fail, Missing = !fail };
    var result = await Controller(Stored(), reader).Failure(Id, default);
    ((OkObjectResult)result.Result!).Value.Should().Be(new PaymentFailureRes("Unknown", false));
  }

  private sealed class Payments(Payment? payment) : IPaymentService
  {
    public Task<Result<(PaymentPrincipal, PaymentSecret)>> Create(Guid walletId, decimal amount, string currency, Guid id) => throw new NotSupportedException();
    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch search) => throw new NotSupportedException();
    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery query) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetById(Guid id) => Task.FromResult<Result<Payment?>>(payment);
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
