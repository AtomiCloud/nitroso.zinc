using App.Modules.Common;

namespace App.Modules.Payments.Airwallex;

// On the Airwallex HttpClient: inside a GatewayCallMeter (the reconcile worker, the admin payment sync) every
// call takes a token from the shared budget first and a 429 pauses the worker; outside one it does nothing.
public class AirwallexCallMeterHandler : DelegatingHandler
{
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
  {
    var meter = GatewayCallMeter.Current;
    if (meter == null) return await base.SendAsync(request, ct);
    if (!await meter.TryCall(ct))
      throw new GatewayBudgetExhaustedException("Automatic reconcile: Airwallex call budget spent or paused; the next cycle retries");
    var response = await base.SendAsync(request, ct);
    if ((int)response.StatusCode == 429)
      await meter.RateLimitedFor(RetryAfter(response), ct);
    return response;
  }

  public static TimeSpan? RetryAfter(HttpResponseMessage response)
  {
    var header = response.Headers.RetryAfter;
    if (header?.Delta is { } delta) return delta;
    if (header?.Date is { } date) return date - DateTimeOffset.UtcNow;
    return null;
  }
}
