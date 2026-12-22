using System.ComponentModel.DataAnnotations;

namespace App.Modules.CashFloat.Data;

// One user whose wallet the owner leaves out of the cash float (the owner's own wallets, internal and
// test wallets). The owner edits the list on the cash float page; every change is also an admin audit row.
// UserId is the key: a user is on the list at most once. No foreign key on purpose (a wiped user stays listed).
public class CashFloatExclusionData
{
  [MaxLength(128)] public string UserId { get; set; } = string.Empty;
  [MaxLength(512)] public string Note { get; set; } = string.Empty;
  [MaxLength(128)] public string AddedBy { get; set; } = string.Empty;
  public DateTime AddedAt { get; set; }
}
