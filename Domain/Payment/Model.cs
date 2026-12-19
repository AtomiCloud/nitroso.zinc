using System.Text.Json;
using Domain.Transaction;
using Domain.Wallet;

namespace Domain.Payment;

public record PaymentSearch
{
  public Guid? Id;
  public Guid? WalletId;
  public Guid? TransactionId;

  public string? Reference;
  public string? Gateway;
  public decimal? MinAmount;
  public decimal? MaxAmount;

  public DateTime? CreatedBefore;
  public DateTime? CreatedAfter;
  public DateTime? LastUpdatedBefore;
  public DateTime? LastUpdatedAfter;

  public string? Status;

  public int Limit { get; init; }
  public int Skip { get; init; }
}

public record PaymentSecret
{
  public required string Secret { get; init; }
}

// evidence query for the analysis page: which payment intents captured
// money in the (inclusive SGT date) range
public record CapturedPaymentsQuery
{
  public DateOnly? After { get; init; }

  public DateOnly? Before { get; init; }

  public int Limit { get; init; }
}

// one captured intent, newest first — intent-level evidence rows backing the
// deposit summary figures
public record CapturedPayment
{
  // the gateway's intent id (ExternalReference, e.g. the Airwallex intent)
  public required string PaymentIntentId { get; init; }

  public required decimal CapturedAmount { get; init; }

  public required string Currency { get; init; }

  public required DateTime CreatedAt { get; init; }

  public required string Status { get; init; }
}

public record Payment
{
  public required TransactionPrincipal? Transaction { get; init; }

  public required PaymentPrincipal Principal { get; init; }

  public required WalletPrincipal Wallet { get; init; }
}

public record PaymentReference
{
  public required Guid Id { get; init; }

  public required string ExternalReference { get; init; }

  public required string Gateway { get; init; }
}

public record PaymentPrincipal
{
  public required PaymentReference Reference { get; init; }
  public required PaymentRecord Record { get; init; }
  public required DateTime CreatedAt { get; init; }

  public required Dictionary<string, DateTime> Statuses { get; init; }
}

public record PaymentRecord
{
  public string? Method { get; init; }
  public string? CardFingerprint { get; init; }
  public string? CardBrand { get; init; }
  public string? CardLast4 { get; init; }

  public required decimal Amount { get; init; }
  public required decimal CapturedAmount { get; init; }

  public required string Currency { get; init; }

  public required DateTime LastUpdated { get; init; }

  public required string Status { get; init; }

  public required JsonDocument AdditionalData { get; init; }

  // The gateway's time of the capture (a SUCCEEDED intent), when known. Not
  // stored on the payment row: it dates the credit (PaymentService.CreditOnce),
  // so a deposit credited hours or days late is still dated when it was paid.
  // Null = unknown (the credit is dated now).
  public DateTime? PaidAt { get; init; }

  public PaymentRecord WithMethod(CapturedMethod m) =>
    this with
    {
      Method = m.Method,
      CardBrand = m.CardBrand,
      CardLast4 = m.CardLast4,
      CardFingerprint = m.CardFingerprint,
    };
}
