using System.Net;
using System.Collections.Concurrent;
using App.Modules.Payments;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

internal sealed class DepositDiagnosisTestRig
{
  public sealed class Budget : IDepositDiagnosisBudget
  {
    public int Left = 5;
    public int Takes;
    public bool Paused;
    public int UserLookups;
    private readonly ConcurrentDictionary<string, UserBudget> users = new();
    public IGatewayCallBudget ForUser(string callerId)
    {
      UserLookups++;
      return new DepositDiagnosisCallBudget(this, users.GetOrAdd(callerId, _ => new UserBudget()));
    }
    public void Reset() { Left = 5; users.Clear(); }

    private sealed class UserBudget : IGatewayCallBudget
    {
      private int left = 2;
      public Task<bool> TryTake(int perMinute, CancellationToken ct = default)
      {
        perMinute.Should().Be(2);
        return Task.FromResult(Interlocked.Decrement(ref left) >= 0);
      }
      public Task Pause(TimeSpan duration, CancellationToken ct = default) { left = 0; return Task.CompletedTask; }
      public Task<DateTime?> PausedUntil(CancellationToken ct = default) => Task.FromResult<DateTime?>(null);
    }
    public Task<bool> TryTake(int perMinute, CancellationToken ct = default)
    {
      perMinute.Should().Be(5);
      lock (this)
      {
        if (Paused || Left <= 0) return Task.FromResult(false);
        Left--; Takes++;
        return Task.FromResult(true);
      }
    }
    public Task Pause(TimeSpan duration, CancellationToken ct = default) { Paused = true; return Task.CompletedTask; }
    public Task<DateTime?> PausedUntil(CancellationToken ct = default) => Task.FromResult<DateTime?>(Paused ? DateTime.UtcNow.AddMinutes(1) : null);
  }

  public sealed class Clock : TimeProvider
  {
    public DateTimeOffset Now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
  }

  public sealed class Handler : HttpMessageHandler
  {
    public List<string> Requests { get; } = [];
    public HttpStatusCode Status = HttpStatusCode.OK;
    public Func<string, string>? Body;
    public Func<string, Task>? Before;
    public static string Intent => """
      {"id":"int_own","status":"REQUIRES_PAYMENT_METHOD","captured_amount":0,
       "latest_payment_attempt":{"id":"att_1","status":"FAILED","failure_code":"fraud_rejected","failure_details":{"code":"risk_declined","message":"RAW PRIVATE TEXT"}}}
      """;
    public static string Attempts => """
      {"has_more":false,"items":[{"id":"att_1","status":"FAILED","failure_code":"fraud_rejected"}]}
      """;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      var path = request.RequestUri!.PathAndQuery;
      request.Method.Should().Be(path.Contains("authentication/login") ? HttpMethod.Post : HttpMethod.Get);
      lock (Requests) Requests.Add(path);
      if (Before is not null) await Before(path).WaitAsync(ct);
      return new HttpResponseMessage(Status)
      {
        Content = new StringContent(Body?.Invoke(path) ?? (path.Contains("payment_attempts") ? Attempts : Intent)),
      };
    }
  }

  private sealed class Factory(Handler handler) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(new AirwallexCallMeterHandler { InnerHandler = handler }, false)
      { BaseAddress = new Uri("https://gateway.test/") };
  }
  private sealed class Auth(Factory factory, bool cold) : IGatewayAuthenticator
  {
    private bool ready = !cold;
    public async Task<Result<string>> GetToken()
    {
      if (!ready)
      {
        // The real authenticator shares the named client/meter. Cold authentication consumes a call.
        using var response = await factory.CreateClient("airwallex").SendAsync(
          new HttpRequestMessage(HttpMethod.Post, "api/v1/authentication/login"));
        response.EnsureSuccessStatusCode();
        ready = true;
      }
      return "fake-token".ToResult();
    }
  }

  public Handler Gateway { get; } = new();
  public Budget OwnBudget { get; }
  public Clock Time { get; }
  public AirwallexDepositFailureDiagnosis Diagnosis { get; }
  public Guid Id { get; } = Guid.NewGuid();
  public string Caller { get; } = Guid.NewGuid().ToString();
  public DepositDiagnosisTestRig(Budget? budget = null, DepositFailureCache? cache = null, Clock? clock = null, bool coldToken = false)
  {
    OwnBudget = budget ?? new();
    Time = clock ?? new();
    cache ??= new DepositFailureCache(new MemoryCache(new MemoryCacheOptions()), Time);
    var factory = new Factory(Gateway);
    Diagnosis = new(new AirWallexClient(factory, new Auth(factory, coldToken), NullLogger<AirWallexClient>.Instance), OwnBudget, cache);
  }
}
