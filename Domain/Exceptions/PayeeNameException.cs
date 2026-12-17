namespace Domain.Exceptions;
public class PayeeNameException(bool required) : Exception(required
  ? "A legal payee name is required to approve this PayNow withdrawal."
  : "Payee name must be 2-140 characters containing letters, spaces or .,'-/@&().")
{
  public string Code => required ? "payee_name_required" : "payee_name_invalid";
}
