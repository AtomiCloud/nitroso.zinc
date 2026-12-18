using System.ComponentModel.DataAnnotations;
using Domain.Payment;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Payments.Data;

// One refund / dispute on a deposit's card payment that zinc did not make
// (review #3). Unique per (Kind, GatewayObjectId): webhook redeliveries update
// the same row. Additive table; nothing else references it.
public class FundingLossData
{
  public Guid Id { get; set; }
  public short Kind { get; set; }
  [MaxLength(256)] public string GatewayObjectId { get; set; } = string.Empty;
  [MaxLength(256)] public string PaymentIntentId { get; set; } = string.Empty;
  public Guid? PaymentId { get; set; }
  public Guid? WalletId { get; set; }
  [Precision(16, 8)] public decimal Amount { get; set; }
  [MaxLength(16)] public string Currency { get; set; } = string.Empty;
  [MaxLength(64)] public string Status { get; set; } = string.Empty;
  [MaxLength(128)] public string LastEventName { get; set; } = string.Empty;
  [MaxLength(256)] public string? LastEventId { get; set; }
  public DateTime FirstSeenAt { get; set; }
  public DateTime LastSeenAt { get; set; }
  public bool Freezes { get; set; }
  public DateTime? ResolvedAt { get; set; }
  [MaxLength(256)] public string? ResolvedBy { get; set; }
  [MaxLength(4096)] public string? ResolutionNote { get; set; }
}

public static class FundingLossMapper
{
  public static FundingLoss ToDomain(this FundingLossData d) => new()
  {
    Id = d.Id, Kind = (FundingLossKind)d.Kind, GatewayObjectId = d.GatewayObjectId, PaymentIntentId = d.PaymentIntentId,
    PaymentId = d.PaymentId, WalletId = d.WalletId, Amount = d.Amount, Currency = d.Currency, Status = d.Status,
    LastEventName = d.LastEventName, LastEventId = d.LastEventId, FirstSeenAt = d.FirstSeenAt, LastSeenAt = d.LastSeenAt,
    Freezes = d.Freezes, ResolvedAt = d.ResolvedAt, ResolvedBy = d.ResolvedBy, ResolutionNote = d.ResolutionNote,
  };

  public static void Update(this FundingLossData d, FundingLoss f)
  {
    d.Status = f.Status;
    d.Freezes = f.Freezes;
    d.Amount = f.Amount;
    d.Currency = f.Currency;
    d.LastEventName = f.LastEventName;
    d.LastEventId = f.LastEventId;
    d.LastSeenAt = f.LastSeenAt;
    d.ResolvedAt = f.ResolvedAt;
    d.ResolvedBy = f.ResolvedBy;
    d.ResolutionNote = f.ResolutionNote;
  }
}
