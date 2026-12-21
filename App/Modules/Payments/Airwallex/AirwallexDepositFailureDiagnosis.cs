using App.Modules.Common;
using App.Modules.Payments.API.V1;

namespace App.Modules.Payments.Airwallex;

public class AirwallexDepositFailureDiagnosis(
  AirWallexClient client, IDepositDiagnosisBudget budget, DepositFailureCache cache
) : IDepositFailureDiagnosis
{
  public const int CallsPerMinute = 5;
  public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
  private static readonly SemaphoreSlim Slots = new(2);

  public Task<PaymentFailureRes> Read(Guid paymentId, string intentId, string callerId, CancellationToken ct = default) =>
    cache.Get(paymentId, () => this.ReadProvider(intentId, callerId), ct);

  private async Task<DepositFailureLookup> ReadProvider(string intentId, string callerId)
  {
    if (string.IsNullOrWhiteSpace(callerId)) return DepositFailureCache.Unverified;
    if (!await Slots.WaitAsync(TimeSpan.Zero)) return DepositFailureCache.Unverified;
    var cts = new CancellationTokenSource(Timeout);
    var work = Task.Run(async () =>
    {
      // A distinct budget is mandatory here; never use IGatewayCallBudget from DI.
      using var meter = GatewayCallMeter.Begin(new GatewayCallMeter(budget.ForUser(callerId), CallsPerMinute, TimeSpan.FromMinutes(1)));
      var read = await client.GetPaymentIntent(intentId, cts.Token);
      if (read.IsFailure() || read.Get() is not { } intent || intent.Id != intentId)
        return DepositFailureCache.Unverified;
      var attempts = await client.ListPaymentAttemptsByPaymentIntent(intentId, cts.Token);
      if (attempts.IsFailure()) return DepositFailureCache.Unverified;
      return new DepositFailureLookup(new PaymentFailureRes(AirwallexDepositFailure.Reason(intent).ToString(),
        AirwallexDepositFailure.NothingCharged(intent, attempts.Get())));
    }, cts.Token);
    // A stalled token fetch holds its slot until it really ends, even after the request deadline.
    _ = work.ContinueWith(t => { _ = t.Exception; cts.Dispose(); Slots.Release(); }, TaskScheduler.Default);
    try { return await work.WaitAsync(Timeout); }
    catch { return DepositFailureCache.Unverified; }
  }
}
