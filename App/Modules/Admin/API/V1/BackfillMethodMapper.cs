using System.Text;
using Domain.Payment;

namespace App.Modules.Admin.API.V1;

public static class BackfillMethodMapper
{
  public static BackfillMethodItemRes ToRes(
    this MethodBackfillItem i,
    bool dryRun,
    IReadOnlyDictionary<Guid, string> skipped
  ) =>
    new(
      i.KindName,
      i.PaymentId,
      i.IntentId,
      i.Method,
      i.CardBrand,
      i.CardLast4,
      i.CardFingerprint,
      i.Evidence,
      !i.IsApplicable ? "report-only"
        : dryRun ? "planned"
        : skipped.TryGetValue(i.PaymentId, out var why) ? $"skipped: {why}"
        : "applied"
    );

  public static BackfillPaymentMethodsRes ToRes(this MethodBackfillReport r)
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
      r.Items.Select(x => x.ToRes(r.DryRun, skipped)).ToArray(),
      r.Skipped.Select(x => new BackfillMethodSkippedRes(x.PaymentId, x.IntentId, x.Reason)).ToArray()
    );
  }

  public static readonly string[] CsvColumns =
  [
    "kind",
    "paymentId",
    "intentId",
    "method",
    "cardBrand",
    "cardLast4",
    "cardFingerprint",
    "evidence",
    "disposition",
  ];

  // same quoting as the resync CSV (every cell quoted, formula guard)
  public static string ToCsv(this BackfillPaymentMethodsRes r)
  {
    var sb = new StringBuilder();
    sb.Append(string.Join(",", CsvColumns.Select(ResyncMapper.CsvCell))).Append("\r\n");
    foreach (var x in r.Items)
      sb.Append(
          string.Join(
            ",",
            ResyncMapper.CsvCell(x.Kind),
            ResyncMapper.CsvCell(x.PaymentId.ToString()),
            ResyncMapper.CsvCell(x.IntentId),
            ResyncMapper.CsvCell(x.Method ?? string.Empty),
            ResyncMapper.CsvCell(x.CardBrand ?? string.Empty),
            ResyncMapper.CsvCell(x.CardLast4 ?? string.Empty),
            ResyncMapper.CsvCell(x.CardFingerprint ?? string.Empty),
            ResyncMapper.CsvCell(x.Evidence),
            ResyncMapper.CsvCell(x.Disposition)
          )
        )
        .Append("\r\n");
    return sb.ToString();
  }
}
