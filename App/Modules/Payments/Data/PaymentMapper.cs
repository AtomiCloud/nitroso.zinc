using App.Modules.Transactions.Data;
using App.Modules.Wallets.Data;
using Domain.Payment;

namespace App.Modules.Payments.Data;

public static class PaymentMapper
{
  // to Domain
  public static PaymentRecord ToRecord(this PaymentData data) =>
    new()
    {
      Amount = data.Amount,
      CapturedAmount = data.CapturedAmount,
      Currency = data.Currency,
      LastUpdated = data.LastUpdated,
      Status = data.Status,
      AdditionalData = data.AdditionalData,
      Method = data.Method,
      CardFingerprint = data.CardFingerprint,
      CardBrand = data.CardBrand,
      CardLast4 = data.CardLast4,
    };

  public static PaymentReference ToReference(this PaymentData data) =>
    new()
    {
      Id = data.Id,
      ExternalReference = data.ExternalReference,
      Gateway = data.Gateway,
    };

  public static PaymentPrincipal ToPrincipal(this PaymentData data) =>
    new()
    {
      Reference = data.ToReference(),
      Record = data.ToRecord(),
      CreatedAt = data.CreatedAt,
      // history is an append-only list, so a status can repeat (e.g. a 3DS
      // retry loop) — keep the latest occurrence per status or ToDictionary
      // throws on the duplicate key and 500s every read of the payment
      Statuses = data
        .Statuses.Statuses.GroupBy(x => x.Status)
        .ToDictionary(g => g.Key, g => g.Max(x => x.Updated)),
    };

  public static Payment ToDomain(this PaymentData data) =>
    new()
    {
      Principal = data.ToPrincipal(),
      Wallet = data.Wallet.ToPrincipal(),
      Transaction = data.Transaction?.ToPrincipal(),
    };

  // To Data
  public static PaymentData ToData(this PaymentReference reference)
  {
    return new PaymentData
    {
      Id = reference.Id,
      ExternalReference = reference.ExternalReference,
      Gateway = reference.Gateway,
    };
  }

  public static PaymentData UpdateData(this PaymentData data, PaymentRecord record)
  {
    data.Amount = record.Amount;
    data.CapturedAmount = record.CapturedAmount;
    data.Currency = record.Currency;
    data.LastUpdated = record.LastUpdated;
    data.Status = record.Status;
    data.AdditionalData = record.AdditionalData;
    // Events that omit attempt details must preserve previously synced metadata.
    // A recorded method is never overwritten with a different one: it decided
    // the Deposit lot source, which must not silently change. In that case the
    // card details of the new method are dropped too (they belong to it).
    if (data.Method is null || !MethodConflicts(data, record))
    {
      data.Method ??= record.Method;
      data.CardFingerprint ??= record.CardFingerprint;
      data.CardBrand ??= record.CardBrand;
      data.CardLast4 ??= record.CardLast4;
    }

    return data;
  }

  // what ordinary logs may say about a record: never the card identifiers
  public static string ForLog(this PaymentRecord record) =>
    global::System.Text.Json.JsonSerializer.Serialize(
      new
      {
        record.Status,
        record.Amount,
        record.CapturedAmount,
        record.Currency,
        record.Method,
      }
    );

  // true when the row already has a Method and the record states a different one
  public static bool MethodConflicts(PaymentData data, PaymentRecord record) =>
    data.Method is not null
    && record.Method is not null
    && !string.Equals(data.Method, record.Method, StringComparison.OrdinalIgnoreCase);
}
