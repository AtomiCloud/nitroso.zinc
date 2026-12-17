using System.ComponentModel.DataAnnotations;
using App.Modules.Users.Data;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data;

public class WalletData
{
  // Zero denotes pieces created by Z3 before live identity validation.
  public int PiecesVersion { get; set; }

  public bool PiecesBroken { get; set; }

  public Guid Id { get; set; }

  [Precision(16, 8)]
  public decimal Usable { get; set; }

  [Precision(16, 8)]
  public decimal WithdrawReserve { get; set; }

  [Precision(16, 8)]
  public decimal BookingReserve { get; set; }

  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  public UserData User { get; set; } = null!;
}
