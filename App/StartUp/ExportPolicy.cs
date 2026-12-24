using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Domain.Exceptions;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace App.StartUp;

// Text the program made itself, from parts it checked: it may be exported as it is.
public sealed record Known(string Text)
{
  public override string ToString() => this.Text;
}

// What may leave the process with a log record or a span. A list of what is allowed, so a new line, a new library or a
// new attribute sends nothing until it is added here:
//   a log record  its template, the listed values below, and the shape of its error; no scopes and no rendered text
//   a span        the listed attributes, and error events in the shape of ErrorTelemetry; no paths and no addresses
public static partial class ExportPolicy
{
  public const string NoText = "(text is in the console)";

  private static HashSet<string> Words(string words) =>
    new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

  // The names of the values in a template. A listed name is not enough: see Value.
  private static readonly HashSet<string> Names = Words("""
    Id UserId WalletId BookingId PaymentId TransactionId WithdrawalId TransferId ConfirmationNumber
    RefundId HandRefundId Bound RequestId IntentId EventId SourceId SubjectId ObjectId FragmentId LegId CheckId
    CompleterId WipedById GrantedBy ClaimedBy HeldBy ReleasedBy Sub
    Status State Kind Type Outcome Result Failure ErrorType Error Event Name Reason Why What Hint Action View
    GatewayStatus SourceType NotificationType Job Mailbox Database DatabaseName BlockStorageName Method Route Field Role
    Limit Skip Count Total Ms Seconds Attempt Attempts ReconcileAttempts Tries Try Misses LegNo Batch Batches Calls Days
    Scanned Pending Matched Attached Ambiguous Requested Unowned Unbackfillable Inserted Updated Excluded Synced Missing
    Skipped Wrote Checked Listed Looked Left Due Done Stale Sent Failed Max RoleCount StreamSize
    AcceptedFileSize ReceivedFileSize
    HasMore HasRecord HasComplete HasStatus HasTarget HasEmail EmailVerified RateLimited Frozen Enabled Active Test TargetPass FieldPass
    BucketExist M1 M2
    Timeout MinGap Delay At Since Until Next First FirstMiss ClaimedAt EffectiveAt Before After From To Watermark Horizon Month
    """);

  private static readonly HashSet<string> SpanNames = Words("""
    http.request.method http.response.status_code http.route network.protocol.version url.scheme error.type server.port
    db.system db.name rpc.system rpc.service rpc.method rpc.grpc.status_code
    """);

  // the texts and the enum names in the app's own code
  private static readonly Lazy<HashSet<string>> Own = new(() =>
  {
    var all = new HashSet<string>(StringComparer.Ordinal);
    foreach (var assembly in new[] { typeof(ExportPolicy).Assembly, typeof(RefundCreateFailedException).Assembly })
    {
      foreach (var type in assembly.GetTypes().Where(x => x.IsEnum)) all.UnionWith(Enum.GetNames(type));
      all.UnionWith(Texts(assembly.Location));
    }

    return all;
  });

  // A file that cannot be read gives no texts: less is exported, and no log call fails for it.
  public static IReadOnlyCollection<string> Texts(string path)
  {
    var texts = new List<string>();
    try
    {
      using var file = new PEReader(File.OpenRead(path));
      var reader = file.GetMetadataReader();
      for (var x = reader.GetNextHandle(MetadataTokens.UserStringHandle(0)); !x.IsNil; x = reader.GetNextHandle(x))
        texts.Add(reader.GetUserString(x));
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException or InvalidOperationException)
    {
      return [];
    }

    return texts;
  }

  public static bool IsOwnText(string text) => Own.Value.Contains(text);

  // The value to export under a name, or null. Text has to be the app's own, an id in a form that a system generates, or
  // the name of an error type. An amount is not exported.
  public static object? Value(string name, object? value) => !Names.Contains(name.TrimStart('@')) ? null : value switch
  {
    bool or byte or short or int or long or uint or ulong or double or float => value,
    Known x => x.Text,
    Guid or TimeSpan or Enum => value.ToString(),
    DateTime or DateTimeOffset or DateOnly => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
    string x when IsOwnText(x) || GeneratedId().IsMatch(x) || ErrorType().IsMatch(x) => x,
    _ => null,
  };

  public static bool IsSpanAttribute(string name) => SpanNames.Contains(name);

  // a guid and the request ids made from one; a user id; a gateway id
  [GeneratedRegex(@"\A([0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}(-L[0-9]{1,4})?(-[0-9]{1,4})?|(?=.*[0-9])[A-Z][0-9A-Za-z]{27}|[a-z]{2,6}_(?=.*[0-9])[0-9A-Za-z]{12,64})\z")]
  private static partial Regex GeneratedId();

  [GeneratedRegex(@"\A[A-Z][A-Za-z]{0,80}Exception\z")]
  private static partial Regex ErrorType();
}

// Runs before the exporters: they send what it leaves on the record.
public class LogExportProcessor : BaseProcessor<LogRecord>
{
  public override void OnEnd(LogRecord data)
  {
    var given = data.Attributes ?? [];
    var template = given.LastOrDefault(x => x.Key == "{OriginalFormat}").Value as string;
    // a text that is formatted before it is logged is not in the code, and a library names its lines by event
    data.Body = template != null && ExportPolicy.IsOwnText(template) ? template : data.EventId.Name ?? ExportPolicy.NoText;
    data.FormattedMessage = null;

    var kept = given.Select(x => new KeyValuePair<string, object?>(x.Key, ExportPolicy.Value(x.Key, x.Value))).Where(x => x.Value != null);
    data.Attributes = data.Exception is { } error ? [.. kept, .. ErrorTelemetry.Attributes(error)] : [.. kept];
    data.Exception = null;
  }
}

// Runs before the exporters: they send what it leaves on the span.
public class SpanExportProcessor : BaseProcessor<Activity>
{
  public override void OnEnd(Activity data)
  {
    foreach (var name in data.TagObjects.Select(x => x.Key).Where(x => !ExportPolicy.IsSpanAttribute(x)).ToArray())
      data.SetTag(name, null);
    // the text beside an error status is the message of the error
    if (data.StatusDescription != null) data.SetStatus(data.Status);
    // comes from the caller
    data.TraceStateString = null;

    // events and links cannot be taken off a span: one with anything else on it is not exported
    if (data.Events.Any(x => !ErrorTelemetry.IsShape(x)) || data.Links.Any(x => x.Tags?.Any() == true))
      data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
  }
}
