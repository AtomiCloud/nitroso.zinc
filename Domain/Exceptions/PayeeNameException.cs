namespace Domain.Exceptions;
public class PayeeNameException(bool required, string? message = null) : Exception(message ?? (required
  ? "A legal payee name is required to approve this PayNow withdrawal."
  : "Payee name must be 2-140 characters containing letters, spaces or .,'-/@&()."))
{
  public string Code => required ? "payee_name_required" : "payee_name_invalid";

  // Customer-facing variants for a new PayNow withdrawal request: the
  // customer's allowed set is narrower than the admin override's.
  public static PayeeNameException RequiredOnRequest() => new(true,
    "Enter the PayNow account holder's full legal name.");
  public static PayeeNameException InvalidOnRequest() => new(false,
    "Payee name must be 2-140 characters of letters, spaces or . , ' - and contain at least one letter.");
}
