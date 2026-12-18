using App.StartUp.Options;
using Domain.Payment;
using Microsoft.Extensions.Options;

namespace App.Modules.Payments.Data;

// CustomerLimits:* as the domain's payment-intent bound
public class PaymentIntentLimits(IOptionsSnapshot<CustomerLimitsOption> limits) : IPaymentIntentLimits
{
  public int MaxOutstanding => limits.Value.MaxOutstandingPaymentIntents;
  public TimeSpan Window => TimeSpan.FromHours(limits.Value.OutstandingPaymentIntentWindowHours);
}
