using System.ComponentModel.DataAnnotations;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// A legacy card refund the card side refused, proven by a fresh gateway GET
// (see Domain.Withdrawal.CardRefundRefusal). Additive: nothing else reads or
// writes it. Unique per (payment intent, gateway refund id).
public class CardRefundRefusalData
{
  public Guid Id { get; set; }

  [MaxLength(256)]
  public string PaymentIntentId { get; set; } = string.Empty;

  public Guid PaymentId { get; set; }

  public Guid WalletId { get; set; }

  public Guid WithdrawalId { get; set; }

  // the WithdrawalRefunds row whose refund was refused
  public Guid FragmentId { get; set; }

  // refused at the gateway (the fragment amount)
  [Precision(16, 8)]
  public decimal Amount { get; set; }

  // went back to the wallet on its account (refused + its share of the unused
  // fee); what leaves the pool and becomes PayNow-able
  [Precision(16, 8)]
  public decimal ReturnedAmount { get; set; }

  [MaxLength(64)]
  public string GatewayRefundId { get; set; } = string.Empty;

  public DateTime ProvenAt { get; set; }

  // "auto" (zinc returned the withdrawal) or "admin" (owner endpoint)
  [MaxLength(16)]
  public string Source { get; set; } = string.Empty;
}

public static class CardRefundRefusalMapper
{
  public static CardRefundRefusal ToDomain(this CardRefundRefusalData d) => new()
  {
    Id = d.Id,
    PaymentIntentId = d.PaymentIntentId,
    PaymentId = d.PaymentId,
    WalletId = d.WalletId,
    WithdrawalId = d.WithdrawalId,
    FragmentId = d.FragmentId,
    Amount = d.Amount,
    ReturnedAmount = d.ReturnedAmount,
    GatewayRefundId = d.GatewayRefundId,
    ProvenAt = d.ProvenAt,
    Source = d.Source,
  };

  public static CardRefundRefusalData ToData(this CardRefundRefusal r) => new()
  {
    Id = r.Id,
    PaymentIntentId = r.PaymentIntentId,
    PaymentId = r.PaymentId,
    WalletId = r.WalletId,
    WithdrawalId = r.WithdrawalId,
    FragmentId = r.FragmentId,
    Amount = r.Amount,
    ReturnedAmount = r.ReturnedAmount,
    GatewayRefundId = r.GatewayRefundId,
    ProvenAt = r.ProvenAt,
    Source = r.Source,
  };
}
