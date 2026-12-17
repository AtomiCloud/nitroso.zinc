using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data.Lots;

public class WalletLotData
{
  public Guid Id { get; set; }
  public Guid WalletId { get; set; }
  public WalletData Wallet { get; set; } = null!;
  public short Source { get; set; }
  public Guid? PaymentId { get; set; }
  public PaymentData? Payment { get; set; }
  public DateTime CreatedAt { get; set; }
  [Precision(16, 8)] public decimal Original { get; set; }
  [Precision(16, 8)] public decimal Usable { get; set; }
  [Precision(16, 8)] public decimal BookingReserve { get; set; }
  [Precision(16, 8)] public decimal WithdrawReserve { get; set; }
}

public class LotMovementData
{
  public Guid Id { get; set; }
  public Guid LotId { get; set; }
  public WalletLotData Lot { get; set; } = null!;
  public Guid TransactionId { get; set; }
  public TransactionData Transaction { get; set; } = null!;
  public short? FromContainer { get; set; }
  public short? ToContainer { get; set; }
  [Precision(16, 8)] public decimal Amount { get; set; }
}
