using App.Modules.Transactions.Data;
using Domain.Transaction;
using Domain.Wallet.Lots;

namespace App.Modules.Wallets.Data.Lots;

public static class LotMapper
{
  public static WalletLot ToDomain(this WalletLotData data) => new(data.Id, data.WalletId,
    (LotSource)data.Source, data.PaymentId, data.CreatedAt, data.Original, data.Usable, data.BookingReserve, data.WithdrawReserve);
  public static WalletLotData ToData(this WalletLot lot) => new()
  {
    Id = lot.Id, WalletId = lot.WalletId, Source = (short)lot.Source, PaymentId = lot.PaymentId,
    CreatedAt = lot.CreatedAt, Original = lot.Original, Usable = lot.Usable,
    BookingReserve = lot.BookingReserve, WithdrawReserve = lot.WithdrawReserve,
  };
  public static LotMovement ToDomain(this LotMovementData data) => new(data.LotId, data.TransactionId,
    (LotContainer?)data.FromContainer, (LotContainer?)data.ToContainer, data.Amount);
  public static LotMovementData ToData(this LotMovement movement) => new()
  {
    Id = Guid.NewGuid(), LotId = movement.LotId, TransactionId = movement.TransactionId,
    FromContainer = (short?)movement.From, ToContainer = (short?)movement.To, Amount = movement.Amount,
  };
  public static LedgerRow ToLedgerRow(this TransactionData data) => new(data.Id,
    (TransactionType)data.TransactionType, data.Amount, data.From, data.To, data.Description,
    data.PaymentId, data.CreatedAt, data.BookingId, data.ReversesTransactionId, data.WithdrawalId);
}
