using System.ComponentModel.DataAnnotations;

namespace App.Modules.ServiceSwitches.Data;

// One operator switch (deposits, new_bookings). A missing row = open. Written only by a flip, which also
// writes an AdminAuditEvents row in the same transaction.
public class ServiceSwitchData
{
  [Key, MaxLength(32)] public string Key { get; set; } = string.Empty;
  public bool Enabled { get; set; } = true;
  [MaxLength(500)] public string Reason { get; set; } = string.Empty;
  [MaxLength(128)] public string ChangedBy { get; set; } = string.Empty;
  public DateTime ChangedAt { get; set; }
}
