using System.Globalization;
using System.Text.RegularExpressions;
namespace Domain.Withdrawal;

public static class PayNowTransferFields
{
  // Accepted transfer purpose: https://www.airwallex.com/docs/payouts/transfers/create-a-transfer
  public const string Reason = "business_expenses";
  // Reference is beneficiary-visible; remarks is internal longer description:
  // https://www.airwallex.com/docs/api/payouts/transfers/create
  // 140-character API limit verified against sandbox by the integration owner.
  public const int ReferenceLimit = 140;
  public static (string Reference, string Remarks) Build(Guid id, decimal gross, decimal fee, int referenceLimit = ReferenceLimit)
  {
    var pct = gross == 0 ? 0 : fee / gross * 100m;
    var remarks = FormattableString.Invariant($"BUNNYBOOKER WITHDRAWAL ${gross:0.00} MINUS {pct:0.############################}% FEES {id}");
    var reference = remarks.Length <= referenceLimit ? remarks
      : FormattableString.Invariant($"BB WITHDRAWAL ${gross - fee:0.00} {id.ToString()[..8]}");
    return (reference, remarks);
  }
  public static bool ValidPayeeName(string name) => ValidPayeeName(name, AdminPayeeName);
  // Customer-entered names (withdrawal request) use the owner's narrower
  // set: letters in any script (with combining marks), spaces and . , ' -
  public static bool ValidCustomerPayeeName(string name) => ValidPayeeName(name, CustomerPayeeName);
  // Trim, collapse internal whitespace runs to one space and NFC-normalize.
  // Null when nothing is left.
  public static string? NormalizePayeeName(string? name)
  {
    if (name is null)
      return null;
    var collapsed = Whitespace.Replace(name.Trim(), " ").Normalize();
    return collapsed.Length == 0 ? null : collapsed;
  }
  private static readonly Regex AdminPayeeName = new(@"\A[\p{L}\p{M} .,'/@&()\-]+\z", RegexOptions.Compiled);
  private static readonly Regex CustomerPayeeName = new(@"\A[\p{L}\p{M} .,'\-]+\z", RegexOptions.Compiled);
  private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
  private static bool ValidPayeeName(string name, Regex allowed) => name.Length is >= 2 and <= 140
    && allowed.IsMatch(name)
    && name.Any(char.IsLetter);
  public static string Mask(string? number) => number is { Length: >= 4 } ? "****" + number[^4..] : "****";
}
