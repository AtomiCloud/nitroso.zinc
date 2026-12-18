using System.Text.Json;
using App.Modules.Payments.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Payment;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

// Abuse review #12: a wallet may hold only so many UNPAID payment intents, so an account cannot
// pile up gateway intents. The cap is checked before the gateway is called.
public class PaymentIntentLimitTests
{
  private static readonly Guid Wallet = Guid.NewGuid();

  private sealed class Limits(int max, TimeSpan? window = null) : IPaymentIntentLimits
  {
    public int MaxOutstanding => max;
    public TimeSpan Window => window ?? TimeSpan.FromHours(24);
  }

  private sealed class Gateway : IPaymentGateway
  {
    public int Calls;

    public Task<Result<(PaymentReference, PaymentRecord, PaymentSecret)>> Create(Guid id, decimal amount, string currency)
    {
      Calls++;
      var reference = new PaymentReference { Id = id, ExternalReference = $"int_{id:N}", Gateway = "Airwallex" };
      var record = new PaymentRecord
      {
        Amount = amount, CapturedAmount = 0m, Currency = currency, LastUpdated = DateTime.UtcNow,
        Status = "REQUIRES_PAYMENT_METHOD", AdditionalData = JsonDocument.Parse("{}"),
      };
      return Task.FromResult<Result<(PaymentReference, PaymentRecord, PaymentSecret)>>((reference, record, new PaymentSecret { Secret = "s" }));
    }
  }

  // counts like the real repository would; Create stores nothing but remembers the intent
  private sealed class Repo(int outstanding) : IPaymentRepository
  {
    public DateTime? Since;
    public int Created;

    public Task<Result<int>> CountOutstanding(Guid walletId, DateTime since)
    {
      Since = since;
      return Task.FromResult<Result<int>>(outstanding + Created);
    }

    public Task<Result<PaymentPrincipal>> Create(Guid walletId, PaymentReference r, PaymentRecord record)
    {
      Created++;
      return Task.FromResult<Result<PaymentPrincipal>>(new PaymentPrincipal
      { Reference = r, Record = record, CreatedAt = DateTime.UtcNow, Statuses = [] });
    }

    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch search) => throw new NotSupportedException();
    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery query) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetById(Guid id) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetByRef(string id) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateByRef(string reference, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteById(Guid id) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteByRef(string reference) => throw new NotSupportedException();
    public Task<Result<bool>> TryMarkCredited(Guid paymentId, Guid walletId, decimal amount) => throw new NotSupportedException();
  }

  private static PaymentService Service(IPaymentRepository repo, IPaymentGateway gateway, IPaymentIntentLimits? limits) =>
    new(repo, gateway, null!, null!, null!, null!, null!, limits: limits);

  [Fact]
  public async Task Creates_up_to_the_cap_then_refuses_before_calling_the_gateway()
  {
    var repo = new Repo(outstanding: 3);
    var gateway = new Gateway();
    var service = Service(repo, gateway, new Limits(max: 5));

    (await service.Create(Wallet, 10m, "SGD", Guid.NewGuid())).IsSuccess().Should().BeTrue();
    (await service.Create(Wallet, 10m, "SGD", Guid.NewGuid())).IsSuccess().Should().BeTrue();
    var refused = await service.Create(Wallet, 10m, "SGD", Guid.NewGuid());

    refused.FailureOrDefault().Should().BeOfType<TooManyOutstandingPaymentsException>()
      .Which.Should().Match<TooManyOutstandingPaymentsException>(e => e.Limit == 5 && e.Outstanding == 5);
    gateway.Calls.Should().Be(2, "the refused request never reaches the payment gateway");
  }

  [Fact]
  public async Task The_window_bounds_which_intents_count()
  {
    var repo = new Repo(0);
    var service = Service(repo, new Gateway(), new Limits(5, TimeSpan.FromHours(6)));
    await service.Create(Wallet, 10m, "SGD", Guid.NewGuid());
    repo.Since.Should().BeCloseTo(DateTime.UtcNow.AddHours(-6), TimeSpan.FromMinutes(1));
  }

  // the real count against a real database: SUCCEEDED / CANCELLED and old intents never count
  [PaymentRacePostgresFact]
  public async Task Only_recent_unpaid_intents_of_that_wallet_count_on_a_real_database()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var user = $"lim-{Guid.NewGuid():N}";
      var wallet = Guid.NewGuid();
      var other = Guid.NewGuid();
      var otherUser = $"lim-{Guid.NewGuid():N}";
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        c.Users.Add(new UserData { Id = user, Username = user });
        c.Users.Add(new UserData { Id = otherUser, Username = otherUser });
        c.Wallets.Add(new WalletData { Id = wallet, UserId = user });
        c.Wallets.Add(new WalletData { Id = other, UserId = otherUser });
        void Add(Guid w, string status, TimeSpan age)
        {
          var id = Guid.NewGuid();
          c.Payments.Add(new PaymentData
          {
            Id = id, WalletId = w, CreatedAt = DateTime.UtcNow - age, ExternalReference = $"int_{id:N}", Gateway = "Airwallex",
            Currency = "SGD", Amount = 10m, CapturedAmount = status == "SUCCEEDED" ? 10m : 0m, Status = status,
            LastUpdated = DateTime.UtcNow, AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
          });
        }
        Add(wallet, "REQUIRES_PAYMENT_METHOD", TimeSpan.FromHours(1)); // counts
        Add(wallet, "REQUIRES_CUSTOMER_ACTION", TimeSpan.FromHours(2)); // counts
        Add(wallet, "requires_payment_method", TimeSpan.FromHours(3)); // counts (case-insensitive)
        Add(wallet, "SUCCEEDED", TimeSpan.FromHours(1)); // paid
        Add(wallet, "CANCELLED", TimeSpan.FromHours(1)); // cancelled
        Add(wallet, "REQUIRES_PAYMENT_METHOD", TimeSpan.FromHours(30)); // outside the 24h window
        Add(other, "REQUIRES_PAYMENT_METHOD", TimeSpan.FromHours(1)); // someone else's wallet
        await c.SaveChangesAsync();
      }

      await using var ctx = PaymentRepositoryRaceTests.Ctx(o);
      var repo = new PaymentRepository(ctx, NullLogger<PaymentRepository>.Instance);
      (await repo.CountOutstanding(wallet, DateTime.UtcNow.AddHours(-24))).Get().Should().Be(3);
      (await repo.CountOutstanding(other, DateTime.UtcNow.AddHours(-24))).Get().Should().Be(1);
    });
  }
}
