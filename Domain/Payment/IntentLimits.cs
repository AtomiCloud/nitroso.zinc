namespace Domain.Payment;

// Abuse bound on payment-intent creation (abuse review #12): a wallet may hold only so many
// UNPAID intents created inside the window. Paid (SUCCEEDED) and CANCELLED intents never count.
public interface IPaymentIntentLimits
{
  // CustomerLimits:MaxOutstandingPaymentIntents
  int MaxOutstanding { get; }

  // CustomerLimits:OutstandingPaymentIntentWindowHours
  TimeSpan Window { get; }
}
