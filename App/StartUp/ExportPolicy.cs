using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using App.Modules.Bookings;
using App.Modules.Payments;
using App.Modules.Payments.Airwallex;
using App.Modules.Withdrawals;
using App.StartUp.Database;
using App.StartUp.Registry;
using Domain;
using Domain.Booking;
using Domain.Discount;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.Withdrawal;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace App.StartUp;

// What may leave the process with a log record, a span or a metric. A list of what is allowed, so a new line, a new
// library or a new attribute sends nothing until it is added here. No text passes because of how it looks: it is a
// constant of the app's own code, or a member of a closed set. Ids go out as guids only.
//   a log record  its template, the listed values, and its error as ErrorTelemetry describes it
//   a span        a name and a source from the code, the listed attributes, the same errors
//   a metric      the listed attributes
// The trace id of a caller is kept: it joins the services.
public static class ExportPolicy
{
  public const string NoText = "(text is in the console)";
  public const string Other = "Other";

  // The lines of the libraries that say whether the app runs. They are here in full, so they count as text of the app.
  public static readonly string[] LibraryLines =
  [
    "Application started. Press Ctrl+C to shut down.",
    "Application is shutting down...",
    "Hosting failed to start",
    "BackgroundService failed",
    "An unhandled exception has occurred while executing the request.",
    "The response has already started, the error handler will not be executed.",
    "Connection id \"{ConnectionId}\", Request id \"{TraceIdentifier}\": An unhandled exception was thrown by the application.",
    "As of \"{now}\", the heartbeat has been running for \"{heartbeatDuration}\" which is longer than \"{interval}\". This could be caused by thread pool starvation.",
    "An error occurred using the connection to database '{database}' on server '{server}'.",
    "An exception occurred while iterating over the results of a query for context type '{contextType}'.{newline}{error}",
  ];

  // ---- the names of the values in a template, and what each may hold

  private static object? Id(object value) => value is Guid ? value.ToString() : null;

  // a member of this enum, and of no other
  private static object? Member<T>(object value) where T : struct, Enum => value is T x && Enum.IsDefined(x) ? x.ToString() : null;

  // a text of this kind, and of no other
  private static object? Text<T>(object value) where T : SafeText => value is T x ? x.Text : null;

  // a constant of the app's code: a reason, a role
  private static object? Code(object value) => value is not string x ? null : Own.Value.Texts.TryGetValue(x, out var text) ? text : ErrorName(x);

  // the type of an error
  private static object? Error(object value) => ErrorName(value as string);

  // one of these texts
  private static Func<object, object?> OneOf(params string[] words) => value => value is string x ? words.FirstOrDefault(y => y == x) : null;

  private static Func<object, object?> Any(params Func<object, object?>[] rules) => value => rules.Select(x => x(value)).FirstOrDefault(x => x != null);

  private static object? HttpStatus(object value) => value is int and >= 100 and <= 599 ? value : null;

  private static object? GatewayStatus(object value) => value is string x && GatewayStates.TryGetValue(x, out var status) ? status : null;

  // The events and the statuses in the documents of the gateway. A new event of a known family is still seen.
  private static readonly string[] GatewayFamilies =
  [
    "payout.transfer.funding", "payout.transfer", "transfer.funding", "transfer", "payment_intent", "payment_attempt", "payment_dispute",
    "dispute", "refund",
  ];

  private static readonly HashSet<string> GatewayStates = [.. Words("""
    ACCEPTED APPROVAL_BLOCKED APPROVAL_RECALLED APPROVAL_REJECTED AUTHENTICATION_FAILED AUTHENTICATION_REDIRECTED
    AUTHORIZATION_FAILED AUTHORIZED CANCELLATION_REQUESTED CANCELLED CAPTURE_FAILED CAPTURE_REQUESTED CHALLENGED CREATED
    EXPIRED FAILED FAILED_TO_PROCESS FUNDED IN_APPROVAL LOST OVERDUE PAID PAYMENT_FAILED PENDING PENDING_AUTHORIZATION
    PENDING_CLOSURE PENDING_DECISION PENDING_REVIEW PROCESSING RECEIVED REQUIRES_CAPTURE REQUIRES_CUSTOMER_ACTION
    REQUIRES_FUNDING_CONFIRMATION REQUIRES_PAYMENT_METHOD REQUIRES_RESPONSE REVERSED RISK_DECLINED SCHEDULED SENT SETTLED
    SUCCEEDED UPDATED WON
    """)];

  private static object? GatewayEvent(object value)
  {
    if (value is not string x || GatewayFamilies.FirstOrDefault(y => x.StartsWith(y + ".", StringComparison.OrdinalIgnoreCase)) is not { } family) return null;
    return GatewayStates.TryGetValue(x[(family.Length + 1)..].ToUpperInvariant(), out var state) ? $"{family}.{state.ToLowerInvariant()}" : $"{family}.other";
  }

  // how long ago, also for a time in the future; a caller gives the time, so it has a bound
  private static object? Age(object value) => value is TimeSpan x ? TimeSpan.FromTicks(Math.Clamp(x.Ticks, -MostAge.Ticks, MostAge.Ticks)).ToString() : null;

  private static readonly TimeSpan MostAge = TimeSpan.FromDays(3650);

  private static object? Flag(object value) => value is bool ? value : null;

  private static object? When(object value) => value switch
  {
    TimeSpan x when x >= TimeSpan.Zero && x < TimeSpan.FromDays(3650) => x.ToString(),
    DateTime { Year: >= 2020 and < 2100 } or DateTimeOffset { Year: >= 2020 and < 2100 } or DateOnly { Year: >= 2020 and < 2100 } =>
      ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
    _ => null,
  };

  private static Func<object, object?> UpTo(long most) => value =>
    value is byte or short or int or long && Convert.ToInt64(value, CultureInfo.InvariantCulture) is var x && x >= 0 && x <= most ? value
    : value is double y && y >= 0 && y <= most ? value
    : null;

  // a number that a caller can choose
  private static object? Size(object value) =>
    value is not (int or long) ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture) switch
    {
      < 0 => null,
      0 => "0",
      < 10 => "1-9",
      < 100 => "10-99",
      < 1000 => "100-999",
      _ => "1000+",
    };

  private static readonly string[] PaidWith = [PaymentMethods.Card, PaymentMethods.PayNow, PaymentMethods.GooglePay];

  // The texts that a line gives as they are in the code. LogLinesTests compares them with it.
  public static readonly string[] WatchGroups =
    ["recent-returned", "parked-open-late", "hand-refunds", "held-paynow-failed", "hand-paid-paynow", "retained-live-open"];

  public static readonly string[] LookedAtBy = ["request id", "transfer id", "open payout sweep"];

  public static readonly string[] StoppedBy =
  [
    "Airwallex answered 429 (worker paused)", "the per-minute Airwallex call budget is spent", "event and gateway disagree",
    "gateway request id differs", "request, intent, amount or currency differ from the fragment",
  ];

  public static readonly string[] SkippedSweeps = ["account-level fee sweep and KTMB top-up sweep", "KTMB top-up sweep"];

  private static readonly Dictionary<string, Func<object, object?>> Names = List(
    (Id, """
      Id WalletId BookingId PaymentId TransactionId WithdrawalId TransferId RequestId SourceId SubjectId ObjectId
      FragmentId LegId CheckId RefundId
      """),
    (Code, "Reason Action View Field Role"),
    (Any(Member<DiscountType>, Member<DiscountMatchMode>, Member<FeeType>, Member<TransactionType>, Code), "Type"),
    (Member<WithdrawalEmailDeliveryState>, "State"),
    (Any(Member<TransferOutcome>, Member<PaymentSyncOutcome>, Member<EmailSendOutcome>), "Outcome"),
    (Member<EmailAttemptResult>, "Result"),
    (Member<GatewayFeeSourceType>, "SourceType"),
    (Member<BookingEmailNotificationType>, "NotificationType"),
    (Text<RouteName>, "Route"),
    (Error, "Failure ErrorType"),
    (Any(Text<GatewayError>, Error), "Error"),
    (Any(HttpStatus, Member<BookStatus>, Member<WithdrawStatus>, Member<RefundFragmentStatus>, GatewayStatus), "Status"),
    (GatewayStatus, "GatewayStatus Incoming"),
    (GatewayEvent, "Event Name"),
    (Any(Text<MethodName>, Member<WithdrawalMethod>, OneOf(PaidWith)), "Method"),
    (OneOf(PaidWith), "IncomingMethod"),
    (OneOf(MainDbContext.Key), "Database DatabaseName"),
    (OneOf(BlockStorages.Main), "BlockStorageName BucketName"),
    (OneOf(SmtpProviders.Transactional), "Mailbox"),
    (Any(Member<FundingLossKind>, Member<WithdrawalEmailKind>, OneOf(AutoReconcileKinds.Payment, AutoReconcileKinds.Withdrawal)), "Kind"),
    (OneOf(ReconcileWorker.LockKey, GatewayFeeSyncWorker.LockKey, LateSettlementWatchWorker.LockKey, RefundArnBackfillWorker.LockKey,
      WithdrawalEmailRetryWorker.LockKey, NotRunningRefundWorker.LockKey), "Job"),
    (OneOf(WatchGroups), "Group"),
    (OneOf(LookedAtBy), "Hint"),
    (OneOf(StoppedBy), "Why"),
    (Any(OneOf(SkippedSweeps), UpTo(99_999)), "Skipped"),
    (Age, "Age"),
    (Flag, """
      HasMore HasRecord HasComplete HasStatus HasTarget HasEmail EmailVerified RateLimited Frozen Enabled Active Test
      TargetPass FieldPass BucketExist M1 M2
      """),
    (When, "Timeout MinGap Delay At Since Until Next First FirstMiss ClaimedAt EffectiveAt Before After From To Watermark Horizon Month"),
    (Size, "Limit Skip"),
    (Any(When, UpTo(99_999)), "Requested"),
    (UpTo(1_000), "Attempt Attempts ReconcileAttempts Tries Try Misses LegNo RoleCount"),
    (UpTo(99_999), """
      Count Total Batch Batches Calls Days Scanned Pending Matched Attached Ambiguous Unowned Unbackfillable
      Inserted Updated Excluded Synced Missing Wrote Checked Listed Looked Left Due Done Stale Sent Failed Seconds
      Captured Cap Max
      """),
    (UpTo(3_600_000), "Ms")
  );

  private static Dictionary<string, Func<object, object?>> List(params (Func<object, object?> Rule, string Names)[] lists) =>
    lists.SelectMany(x => Words(x.Names).Select(y => (Name: y, x.Rule)))
      .ToDictionary(x => x.Name, x => x.Rule, StringComparer.OrdinalIgnoreCase);

  private static string[] Words(string words) => words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

  // The value to export under a name, or null.
  public static object? Value(string name, object? value) =>
    value != null && Names.TryGetValue(name.TrimStart('@'), out var rule) ? rule(value) : null;

  // ---- the attributes of a span and of a metric

  private static readonly HashSet<string> Versions = ["1.0", "1.1", "2", "2.0", "3", "3.0"];
  private static readonly HashSet<string> Stores = ["postgresql", "mssql", "redis"];

  private static readonly HashSet<string> NetworkErrors = [.. Words("""
    name_resolution_error connection_error secure_connection_error http_protocol_error extended_connect_not_supported
    version_negotiation_error user_authentication_error proxy_tunnel_error invalid_response response_ended
    configuration_limit_exceeded _OTHER
    """)];

  public static object? SpanValue(string name, object? value) => name switch
  {
    "http.request.method" => MethodName.Of(value as string).Text,
    "http.response.status_code" when value is int and >= 100 and <= 599 => value,
    "network.protocol.version" when value is string x && Versions.Contains(x) => x,
    "db.system" when value is string x && Stores.Contains(x) => x,
    "rpc.system" when value is "grpc" => value,
    "rpc.grpc.status_code" when value is int and >= 0 and <= 16 => value,
    "error.type" => ErrorType(value as string),
    _ => null,
  };

  // the name in the list, not the text that was compared with it
  private static string ErrorType(string? value) =>
    value == null ? "other"
    : NetworkErrors.TryGetValue(value, out var network) ? network
    : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var status) && status is >= 400 and <= 599
      ? status.ToString(CultureInfo.InvariantCulture)
    : ErrorName(value[(value.LastIndexOf('.') + 1)..]) ?? "other";

  // The libraries choose the values of these from closed sets. An address, a host or a port is not one of them.
  public static readonly string[] MetricNames = Words("""
    http.request.method http.response.status_code http.route network.protocol.version error.type http.connection.state
    generation type state cpu.mode process.cpu.state
    """);

  // ---- the names of a category, a source and a span

  private static readonly string[] Libraries =
    ["Microsoft.AspNetCore", "Microsoft.EntityFrameworkCore", "Microsoft.Extensions", "Microsoft.Hosting", "Npgsql", "System.Net.Http"];

  // The class in the app, or the library alone: what is sent is the entry of the list, never the name that came in.
  public static string Category(string? name)
  {
    if (name == null) return Other;
    if (Own.Value.Texts.TryGetValue(name, out var text)) return text;
    if (Own.Value.Categories.TryGetValue(name, out var type)) return type;
    return Libraries.FirstOrDefault(x => name == x || name.StartsWith(x + ".", StringComparison.Ordinal)) ?? Other;
  }

  private const string AutoTrace = "AutoTrace.";

  private static readonly Dictionary<string, string> Sources = new()
  {
    ["Microsoft.AspNetCore"] = "HTTP",
    ["OpenTelemetry.Instrumentation.AspNetCore"] = "HTTP",
    ["System.Net.Http"] = "HTTP",
    ["OpenTelemetry.Instrumentation.Http"] = "HTTP",
    ["OpenTelemetry.Instrumentation.GrpcNetClient"] = "grpc",
    ["OpenTelemetry.Instrumentation.SqlClient"] = "sql",
    ["OpenTelemetry.Contrib.Instrumentation.EntityFrameworkCore"] = "sql",
  };

  public static bool IsSource(string name) => Sources.ContainsKey(name) || IsOwnText(name)
    || (name.StartsWith(AutoTrace, StringComparison.Ordinal) && Own.Value.Types.ContainsKey(name[AutoTrace.Length..]));

  public static string SpanName(Activity span)
  {
    var method = MethodName.Of(span.GetTagItem("http.request.method") as string);
    if (span.GetCustomProperty(nameof(RouteName)) is RouteName route) return $"{method} {route}";
    if (Sources.TryGetValue(span.Source.Name, out var name)) return name == "HTTP" ? $"{name} {method}" : name;
    return Own.Value.Texts.TryGetValue(span.DisplayName, out var text) ? text : OwnMethod(span.DisplayName) ?? Other;
  }

  private static readonly ConcurrentDictionary<string, string> Methods = new();

  // Class.Method of the app, as TraceDecorator names its spans
  private static string? OwnMethod(string name)
  {
    if (Methods.TryGetValue(name, out var seen)) return seen;
    var dot = name.LastIndexOf('.');
    if (dot < 0 || !Own.Value.Types.TryGetValue(name[..dot], out var type)) return null;
    const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    var method = type.GetMethods(any).FirstOrDefault(x => x.Name == name[(dot + 1)..]);
    return method == null ? null : Methods[name] = $"{type.FullName}.{method.Name}";
  }

  // ---- what is in the app's own code

  // Types by their full name; Categories holds the names that a logger gives them (a dot before a nested class).
  private static readonly Lazy<(HashSet<string> Texts, Dictionary<string, Type> Types, HashSet<string> Categories)> Own = new(() =>
  {
    var texts = new HashSet<string>(StringComparer.Ordinal);
    var types = new Dictionary<string, Type>(StringComparer.Ordinal);
    var categories = new HashSet<string>(StringComparer.Ordinal);
    foreach (var assembly in OwnAssemblies)
    {
      foreach (var type in Types(assembly))
      {
        if (type.FullName is { } name && !type.IsGenericTypeDefinition)
        {
          types[name] = type;
          categories.Add(name.Replace('+', '.'));
        }

        if (type.IsEnum) texts.UnionWith(Enum.GetNames(type));
      }

      texts.UnionWith(Texts(assembly.Location));
    }

    return (texts, types, categories);
  });

  private static readonly Assembly[] OwnAssemblies = [typeof(ExportPolicy).Assembly, typeof(RefundCreateFailedException).Assembly];

  private static Type[] Types(Assembly assembly)
  {
    try { return assembly.GetTypes(); }
    catch (ReflectionTypeLoadException e) { return [.. e.Types.OfType<Type>()]; }
  }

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

  public static bool IsOwnText(string text) => Own.Value.Texts.Contains(text);

  public static bool IsOwnCode(Assembly assembly) => OwnAssemblies.Contains(assembly);

  // the errors that the app and its libraries raise
  private static readonly Lazy<HashSet<string>> Errors = new(() =>
  [
    .. Own.Value.Types.Values.Where(typeof(Exception).IsAssignableFrom).Select(x => x.Name),
    .. Words("""
      Exception AggregateException ApplicationException ArgumentException ArgumentNullException ArgumentOutOfRangeException
      BadHttpRequestException CannotInsertNullException DbUpdateConcurrencyException DbUpdateException DbException
      EndOfStreamException FormatException HttpIOException HttpRequestException IndexOutOfRangeException
      InvalidCastException InvalidDataException InvalidOperationException IOException JsonException JsonReaderException
      JsonSerializationException KeyNotFoundException MaxLengthExceededException NotSupportedException
      NpgsqlException NpgsqlOperationInProgressException NullReferenceException NumericOverflowException
      ObjectDisposedException OperationCanceledException OverflowException PostgresException RedisConnectionException
      RedisException RedisServerException RedisTimeoutException ReferenceConstraintException RetryLimitExceededException
      SmtpException SmtpFailedRecipientException SmtpFailedRecipientsException SocketException TaskCanceledException
      TimeoutException UnauthorizedAccessException UniqueConstraintException
      """),
  ]);

  private static string? ErrorName(string? name) => name != null && Errors.Value.TryGetValue(name, out var error) ? error : null;
}

// Runs before the exporters: they send what it leaves on the record.
public class LogExportProcessor : BaseProcessor<LogRecord>
{
  public override void OnEnd(LogRecord data)
  {
    var given = data.Attributes ?? [];
    var kept = new List<KeyValuePair<string, object?>>(given.Count + 3);
    string? template = null;
    for (var i = 0; i < given.Count; i++)
    {
      var (name, value) = given[i];
      if (name == "{OriginalFormat}") template = value as string;
      else if (ExportPolicy.Value(name, value) is { } safe) kept.Add(new(name, safe));
    }

    if (data.Exception is { } error) kept.AddRange(ErrorTelemetry.Attributes(error));

    // a text that is formatted before it is logged, or that a library wrote, is not in the code of the app
    data.Body = template != null && ExportPolicy.IsOwnText(template) ? template : ExportPolicy.NoText;
    data.FormattedMessage = null;
    data.Attributes = kept;
    data.Exception = null;
    data.CategoryName = ExportPolicy.Category(data.CategoryName);
    data.EventId = data.EventId.Id is >= 0 and <= 99_999 ? new EventId(data.EventId.Id) : default;
    data.TraceState = null;
  }
}

// Runs before the exporters: they send what it leaves on the span.
public class SpanExportProcessor : BaseProcessor<Activity>
{
  public override void OnEnd(Activity data)
  {
    data.DisplayName = ExportPolicy.SpanName(data);
    foreach (var (name, value) in data.TagObjects.ToArray())
      data.SetTag(name, ExportPolicy.SpanValue(name, value));
    if (data.GetCustomProperty(nameof(RouteName)) is RouteName route) data.SetTag("http.route", route.Text);
    // the text beside an error status is the message of the error
    if (data.StatusDescription != null) data.SetStatus(data.Status);
    // comes from the caller
    data.TraceStateString = null;

    // a source, an event and a link cannot be changed on a span: one with anything unknown there is not exported
    if (!ExportPolicy.IsSource(data.Source.Name)
        || data.Events.Count() != ErrorTelemetry.Count(data)
        || data.Links.Any(x => x.Tags?.Any() == true || !string.IsNullOrEmpty(x.Context.TraceState)))
      data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
  }
}
