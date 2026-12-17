using System.Globalization;
using System.Text;
using Domain.Payment;

namespace App.Modules.Admin.API.V1;

public static class ResyncMapper
{
  public static ResyncRepairRes ToRes(
    this PaymentRepair r,
    bool dryRun,
    IReadOnlyDictionary<Guid, string> skipped
  ) =>
    new(
      r.KindName,
      r.PaymentId,
      r.IntentId,
      r.OldStatus,
      r.OldCaptured,
      r.NewStatus,
      r.NewCaptured,
      r.Evidence,
      r.Verified,
      !r.IsApplicable ? "report-only"
        : dryRun ? "planned"
        : skipped.TryGetValue(r.PaymentId, out var why) ? $"skipped: {why}"
        : "applied"
    );

  public static ResyncPaymentsRes ToRes(this ResyncReport r)
  {
    var skipped = r.Skipped.ToDictionary(s => s.PaymentId, s => s.Reason);
    return new(
      r.Scope,
      r.DryRun,
      r.SyncedAt,
      r.Verified,
      r.WalletsScanned,
      r.Applied,
      r.ConfirmToken,
      r.NextCursor,
      r.PageSize,
      r.Repairs.Select(x => x.ToRes(r.DryRun, skipped)).ToArray(),
      r.Skipped.Select(x => new ResyncSkippedRes(x.PaymentId, x.IntentId, x.Reason)).ToArray()
    );
  }

  public static readonly string[] CsvColumns =
  [
    "kind",
    "paymentId",
    "intentId",
    "oldStatus",
    "oldCaptured",
    "newStatus",
    "newCaptured",
    "verified",
    "evidence",
    "disposition",
  ];

  public static string CsvHeader => string.Join(",", CsvColumns.Select(CsvCell));

  // RFC 4180 quoting of EVERY cell, plus a leading apostrophe on cells a
  // spreadsheet would read as a formula (= + - @ tab CR LF; evidence carries
  // gateway text)
  public static string CsvCell(string v)
  {
    var s = v;
    if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')
      s = "'" + s;
    return "\"" + s.Replace("\"", "\"\"") + "\"";
  }

  public static string ToCsv(this ResyncPaymentsRes r)
  {
    var inv = CultureInfo.InvariantCulture;
    var sb = new StringBuilder();
    sb.Append(CsvHeader).Append("\r\n");
    foreach (var x in r.Repairs)
      sb.Append(
          string.Join(
            ",",
            CsvCell(x.Kind),
            CsvCell(x.PaymentId.ToString()),
            CsvCell(x.IntentId),
            CsvCell(x.OldStatus),
            CsvCell(x.OldCaptured.ToString("0.00######", inv)),
            CsvCell(x.NewStatus),
            CsvCell(x.NewCaptured.ToString("0.00######", inv)),
            CsvCell(x.Verified ? "true" : "false"),
            CsvCell(x.Evidence),
            CsvCell(x.Disposition)
          )
        )
        .Append("\r\n");
    return sb.ToString();
  }
}
