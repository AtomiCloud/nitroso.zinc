namespace App.StartUp.Registry;

public class AuthPolicies
{
  // effective admin: JWT admin, a zinc admin grant, or any effective owner (owner ⇒ admin)
  public const string OnlyAdmin = "OnlyAdmin";

  public const string AdminOrTin = "AdminOrTin";

  // effective owner (owner decision !A174): JWT owner (any casing) or an active zinc owner grant.
  // Registered in code (AuthService), not in the landscape config, so no landscape can miss it.
  public const string OnlyOwner = "OnlyOwner";
}

public class AuthRoles
{
  public const string Field = "roles";
  public const string Admin = "admin";
  public const string Tin = "tin";

  // owner-only surfaces (audit trail, P&L, invoices, exports, role management) and the full
  // analysis history; admins without it are clamped to RangeClamp.NonOwnerFloor onward
  // (matched case-insensitively)
  public const string Owner = "owner";
}
