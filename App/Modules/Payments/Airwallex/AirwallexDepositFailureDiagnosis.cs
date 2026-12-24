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

  public static int FreeSlots => Slots.CurrentCount;

  public Task<PaymentFailureRes> Read(Guid paymentId, string intentId, string callerId, CancellationToken ct = default) =>
    cache.Get(paymentId, () => this.ReadProvider(intentId, callerId), ct);

  private async Task<DepositFailureLookup> ReadProvider(string intentId, string callerId)
  {
    if (string.IsNullOrWhiteSpace(callerId)) return DepositFailureCache.Unverified;
    if (!await Slots.WaitAsync(TimeSpan.Zero)) return DepositFailureCache.Unverified;
    var cts = new CancellationTokenSource(Timeout);
    // Always runs (no token here): the slot is given back inside it. A stalled token fetch holds its slot until it
    // really ends, even after the request deadline; otherwise the slot is free BEFORE the caller has the answer, so
    // the next lookup is not refused because of a finished one.
    var work = Task.Run(async () =>
    {
      try
      {
        cts.Token.ThrowIfCancellationRequested();
        return await this.ReadIntent(intentId, callerId, cts.Token);
      }
      finally
      {
        cts.Dispose();
        Slots.Release();
      }
    });
    // observed even when nobody waits for it any more
    _ = work.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    try { return await work.WaitAsync(Timeout); }
    catch { return DepositFailureCache.Unverified; }
  }

  private async Task<DepositFailureLookup> ReadIntent(string intentId, string callerId, CancellationToken ct)
  {
    // A distinct budget is mandatory here; never use IGatewayCallBudget from DI.
    using var meter = GatewayCallMeter.Begin(new GatewayCallMeter(budget.ForUser(callerId), CallsPerMinute, TimeSpan.FromMinutes(1)));
    var read = await client.GetPaymentIntent(intentId, ct);
    if (read.IsFailure() || read.Get() is not { } intent || intent.Id != intentId)
      return DepositFailureCache.Unverified;
    var attempts = await client.ListPaymentAttemptsByPaymentIntent(intentId, ct);
    if (attempts.IsFailure()) return DepositFailureCache.Unverified;
    return new DepositFailureLookup(new PaymentFailureRes(AirwallexDepositFailure.Reason(intent).ToString(),
      AirwallexDepositFailure.NothingCharged(intent, attempts.Get())));
  }
}
