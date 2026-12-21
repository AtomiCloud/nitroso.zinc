using App.Modules.Payments.Data;
using App.Modules.Wallets.Data;
using Domain.Transaction;

namespace App.Modules.Transactions.Data;

public static class TransactionMapper
{
  // Data -> Domain
  public static TransactionRecord ToRecord(this TransactionData principal) =>
    new()
    {
      Id = principal.Id,
      WithdrawalId = principal.WithdrawalId,
      Name = principal.Name,
      Description = principal.Description,
      Type = (TransactionType)principal.TransactionType,
      Amount = principal.Amount,
      From = principal.From,
      To = principal.To,
      BookingId = principal.BookingId,
      ReversesTransactionId = principal.ReversesTransactionId,
    };

  public static TransactionPrincipal ToPrincipal(this TransactionData data,
    string? paymentMethod = null, string? cardBrand = null, string? cardLast4 = null,
    Guid? bookingId = null) =>
    new()
    {
      Id = data.Id,
      CreatedAt = data.CreatedAt,
      Record = data.ToRecord(),
      Source = data.WithdrawalId is { } withdrawal
        ? new("Withdrawal", withdrawal)
        : (data.BookingId ?? bookingId) is { } booking
          ? new("Booking", booking)
          : data.PaymentId is { } payment
            ? new("Payment", payment, paymentMethod ?? data.Payment?.Method,
              cardBrand ?? data.Payment?.CardBrand, cardLast4 ?? data.Payment?.CardLast4)
            : null,
    };

  public static Transaction ToDomain(this TransactionData data) =>
    new()
    {
      Principal = data.ToPrincipal(),
      Wallet = data.Wallet.ToPrincipal(),
      Payment = data.Payment?.ToPrincipal(),
    };

  // Domain -> Data
  public static TransactionData Update(this TransactionData data, TransactionRecord record)
  {
    data.WithdrawalId = record.WithdrawalId;
    data.Name = record.Name;
    data.Description = record.Description;

    data.Amount = record.Amount;
    data.TransactionType = (short)record.Type;

    data.To = record.To;
    data.From = record.From;
    data.BookingId = record.BookingId;
    data.ReversesTransactionId = record.ReversesTransactionId;
    return data;
  }
}
