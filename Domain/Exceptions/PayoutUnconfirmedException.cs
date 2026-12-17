namespace Domain.Exceptions;
public class PayoutUnconfirmedException(Exception inner) : Exception(
  "Airwallex has not confirmed whether this payout was sent. Reconcile before retrying; this attempt keeps the same request ID.", inner);
