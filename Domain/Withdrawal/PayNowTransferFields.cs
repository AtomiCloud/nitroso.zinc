using System.Globalization;
using System.Text;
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
  // Letters that render as nothing: Hangul fillers (category Lo, so \p{L}
  // would admit them) and default-ignorable marks (CGJ, variation selectors,
  // Mongolian FVS, Khmer inherent vowels). A name made of these looks blank.
  private static readonly Regex Invisible = new(@"[\u115F\u1160\u3164\uFFA0\u034F\u17B4\u17B5\u180B-\u180F\uFE00-\uFE0F]", RegexOptions.Compiled);
  public const int MaxMarksPerLetter = 3;
  // Shared by the customer and admin rules; only the punctuation set differs.
  private static bool ValidPayeeName(string name, Regex allowed) => name.Length is >= 2 and <= 140
    && allowed.IsMatch(name)
    && !Invisible.IsMatch(name)
    && char.IsLetter(name[0])
    && MarksStayOnLetters(name);
  // Every combining mark must sit on a letter (not a space or punctuation),
  // at most MaxMarksPerLetter stacked on any one letter.
  private static bool MarksStayOnLetters(string name)
  {
    var onLetter = false;
    var marks = 0;
    foreach (var c in name)
    {
      var category = char.GetUnicodeCategory(c);
      if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
      {
        if (!onLetter || ++marks > MaxMarksPerLetter)
          return false;
      }
      else
      {
        onLetter = char.IsLetter(c);
        marks = 0;
      }
    }
    return true;
  }
  public static string Mask(string? number) => number is { Length: >= 4 } ? "****" + number[^4..] : "****";

  // Fee as a percentage of the amount withdrawn, at most 2 decimals: "4", "3.5".
  public static string FeePercent(decimal gross, decimal fee) =>
    gross == 0 ? "0" : Math.Round(fee / gross * 100m, 2, MidpointRounding.ToEven).ToString("0.##", CultureInfo.InvariantCulture);

  // Customer-facing PayNow mobile: only the last 4 digits survive,
  // "+65-91234567" -> "•••• 4567".
  public static string MaskMobile(string? number)
  {
    var digits = new string((number ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
    return digits.Length >= 4 ? "•••• " + digits[^4..] : "••••";
  }

  // Customer-facing payee name: first word kept, every later word reduced to
  // its initial, "Jane Ann Tan" -> "Jane A. T.". A single-word name (a
  // mononym, or an unspaced name such as "陈伟明") would otherwise be shown in
  // full, so it keeps only its first character: "陈•••". Words split on spaces
  // and commas. Initials are whole grapheme clusters so combining marks
  // (Devanagari, Tamil) are never split.
  public static string MaskPayeeName(string? name)
  {
    var words = (NormalizePayeeName(name) ?? string.Empty)
      .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
      // punctuation-only tokens ("Tan ." or "陈伟明 .") are not name words
      .Where(w => w.EnumerateRunes().Any(Rune.IsLetter))
      .ToArray();
    if (words.Length == 0) return string.Empty;
    // a single word is the whole legal name: never shown, even when one character long
    if (words.Length == 1) return Initial(words[0]) is "•" ? "•••" : StringInfo.GetNextTextElement(words[0]) + "•••";
    return string.Join(' ', words.Select((w, i) => i == 0 ? w : Initial(w)));
  }

  // A later word's initial, unless the initial would be the whole word ("陈 伟",
  // "Jane A Tan"): then it is hidden too, so the full name never appears.
  private static string Initial(string word)
  {
    var first = StringInfo.GetNextTextElement(word);
    return word[first.Length..].EnumerateRunes().Any(Rune.IsLetter) ? first + "." : "•";
  }
}
