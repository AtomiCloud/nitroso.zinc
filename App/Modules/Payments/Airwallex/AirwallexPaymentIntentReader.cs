using CSharp_Result;
using Domain.Payment;

namespace App.Modules.Payments.Airwallex;

// One GET of a payment intent for the deposit reconcile (worker + admin sync), with a hard deadline.
// 404 = null (the gateway does not know it); any other failure is returned and changes nothing.
public class AirwallexPaymentIntentReader(AirWallexClient client) : IPaymentIntentReader
{
  public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  public async Task<Result<GatewayIntentState?>> Read(string intentId, CancellationToken ct = default)
  {
    if (string.IsNullOrWhiteSpace(intentId))
      return new ArgumentException("The payment has no gateway intent id");
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    cts.CancelAfter(Timeout);
    try
    {
      var work = client.GetPaymentIntent(intentId, cts.Token);
      // the token fetch inside is not cancellable: never wait past the deadline for it
      var read = await work.WaitAsync(Timeout, ct);
      if (read.IsFailure()) return read.FailureOrDefault()!;
      var intent = read.Get();
      if (intent == null) return (GatewayIntentState?)null;
      return new GatewayIntentState
      {
        IntentId = intent.Id,
        Status = (intent.Status ?? "").ToUpperInvariant(),
        CapturedAmount = intent.CapturedAmount,
        Amount = intent.Amount,
        Currency = intent.Currency,
        Method = AirwallexMethodExtractor.FromAttempt(intent.LatestPaymentAttempt),
        PaidAt = AirwallexPaidAt.FromIntent(intent),
        FailureReason = AirwallexDepositFailure.Reason(intent),
        NothingCharged = AirwallexDepositFailure.NothingCharged(intent),
      };
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      return e;
    }
  }
}
