using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

// Per-customer abuse limits on the money endpoints (abuse review #12). Every request is
// counted against the caller's JWT subject, so one account cannot hammer the shared payment
// gateway or pile up work. The rate limits are IN-MEMORY per pod: with N replicas an account
// can send up to N x the figure, which still bounds it; the ingress / WAF is the outer wall.
//   CreateRequestsPerMinute  creates: payment intent, withdrawal (legacy + pieces)
//   ReadRequestsPerMinute    quote / pieces / sources / refundable-pool reads (each may sync
//                            the payment gateway)
// Answer: 429 with a Retry-After header.
public class CustomerLimitsOption
{
  public const string Key = "CustomerLimits";

  [Range(1, 10000)]
  public int CreateRequestsPerMinute { get; set; } = 10;

  [Range(1, 10000)]
  public int ReadRequestsPerMinute { get; set; } = 60;

  // A wallet may hold at most this many UNPAID payment intents created within the window
  // (a paid or cancelled intent does not count). Abandoned intents age out of the window.
  [Range(1, 100)]
  public int MaxOutstandingPaymentIntents { get; set; } = 5;

  [Range(1, 720)]
  public int OutstandingPaymentIntentWindowHours { get; set; } = 24;
}
