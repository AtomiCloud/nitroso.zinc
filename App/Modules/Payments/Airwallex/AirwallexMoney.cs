using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace App.Modules.Payments.Airwallex;

// Every amount zinc sends to Airwallex goes on the wire with exactly two decimal places.
// Postgres numeric hands decimals back at the column scale (S$1 reads as 1.00000000) and
// System.Text.Json writes a decimal at its own scale, so without this a S$1 payout was sent as
// "transfer_amount": 1.00000000 and transfers/create refused it with validation_failed 011
// (invalid format) on transfer_amount (BB staging, 2026-12-19), although /transfers/validate
// accepted the same body. An amount with real sub-cent digits is never rounded: rounding would
// pay an amount the ledger never recorded, so it is refused before anything is sent.
public static class AirwallexMoney
{
  public static bool IsWireSafe(decimal amount) => amount > 0 && decimal.Round(amount, 2) == amount;

  // the value with the scale capped at 2 (the wire text itself comes from Format, which always prints 2)
  public static decimal ToWire(decimal amount)
  {
    if (decimal.Round(amount, 2) != amount)
      throw new InvalidOperationException("Airwallex amounts must not carry sub-cent digits.");
    return decimal.Round(amount, 2) + 0.00m;
  }

  public static string Format(decimal amount) => ToWire(amount).ToString("0.00", CultureInfo.InvariantCulture);
}

public sealed class AirwallexMoneyJsonConverter : JsonConverter<decimal>
{
  public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
    reader.TokenType == JsonTokenType.String
      ? decimal.Parse(reader.GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture)
      : reader.GetDecimal();

  public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
    writer.WriteRawValue(AirwallexMoney.Format(value), skipInputValidation: false);
}
