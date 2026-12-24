using System.Net;
using System.Reflection;
using App.Modules.Payments.Airwallex;
using App.StartUp;
using App.StartUp.Database;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace UnitTest.Telemetry;

// Reads every log line in the source and sends it through the export. A new value in a line fails here until it is
// listed in ExportPolicy, or below as one that stays in the console.
public class LogLinesTests
{
  private const string Marker = "field-value";

  // ---- values that stay in the console on purpose: "name : type"

  private static readonly HashSet<string> Hidden = [.. new Dictionary<string, string>
  {
    ["the id of a person"] = """
      UserId Id Sub GrantedBy CompleterId ClaimedBy HeldBy ReleasedBy WipedById
      """,
    ["an id or a text of another system"] = """
      IntentId EventId RefundId HandRefundId Bound Other ConfirmationNumber ObjectId SourceId TransferId RequestId
      Reference What MessageId Subject Key KtmbBookingNo KtmbTicketNo KeyPaths
      """,
    ["a whole record or a query"] = "Query Record Records Search",
    ["built from other values"] = "Tally Message",
    ["a file of a caller"] = "Allowed Ext Extension Mime AcceptedFileSizeFriendly ReceivedFileSizeFriendly",
    ["a setting of a partner"] = "Suffix",
    ["the field of a token"] = "RequireField",
  }.Values.SelectMany(x => x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Select(x => $"{x} : string"),
    // money
    .. "Amount Captured IncomingCaptured Cap Collect Cost Fee Flat Infra NetProfit PerBoost PerTicket Percentage Pool Rate Revert Share"
      .Split(' ').Select(x => $"{x} : decimal"),
    // the trip
    "Direction : Domain.Timings.TrainDirection", "Date : System.DateOnly", "DateOnly : System.DateOnly", "EndDate : System.DateOnly",
    "FromDate : System.DateOnly", "StartDate : System.DateOnly", "FromTime : System.TimeOnly", "Time : System.TimeOnly",
    "TimeOnly : System.TimeOnly", "Timings : System.TimeOnly[]",
    // files
    "AcceptedFileSize : long", "ReceivedFileSize : long", "StreamSize : long",
    // the scopes and the roles of a token
    "Require : string[]", "Require : System.Collections.Generic.IEnumerable<string>", "Token : System.Collections.Generic.IEnumerable<string>",
    "TokenRoles : string[]", "Roles : string[]", "Value : string[]",
    // whole records
    "Discounts : Domain.Discount.DiscountPrincipal[]", "Policies : Domain.Cost.CostPolicyLine[]", "Spec : Domain.Cost.BookingCostSpec",
    "Values : Domain.Discount.DiscountMatch[]",
  ];

  // ---- values that go out, each with its type: a wider type fails here

  private static readonly HashSet<string> Sent = [.. new Dictionary<string, string>
  {
    ["int"] = """
      Ambiguous Attached Attempt Attempts Batch Batches Calls Cap Captured Checked Count Days Done Due Excluded Failed Inserted Left
      LegNo Limit Listed Looked Matched Max Misses Missing Pending ReconcileAttempts RoleCount Scanned Sent Skip Stale Status Synced
      Total Tries Try Unbackfillable Unowned Updated Wrote
      """,
    ["bool"] = """
      Active BucketExist EmailVerified Enabled FieldPass Frozen HasComplete HasEmail HasMore HasRecord HasStatus HasTarget M1 M2
      RateLimited TargetPass Test
      """,
    ["System.DateTime"] = "After At Before ClaimedAt EffectiveAt First FirstMiss From Horizon Next Requested Since To Until Watermark",
    ["System.Guid"] = "BookingId CheckId FragmentId Id LegId PaymentId RefundId SubjectId TransactionId WalletId WithdrawalId",
    ["System.TimeSpan"] = "Age Delay MinGap Timeout",
    ["App.Modules.Payments.Airwallex.GatewayError"] = "Error",
    ["App.Modules.Payments.Airwallex.TransferOutcome"] = "Outcome",
    ["App.StartUp.MethodName"] = "Method",
    ["App.StartUp.RouteName"] = "Route",
    ["Domain.Booking.BookingEmailNotificationType"] = "NotificationType",
    ["Domain.Booking.BookStatus"] = "Status",
    ["Domain.Discount.DiscountMatchMode"] = "Type",
    ["Domain.Discount.DiscountType"] = "Type",
    ["Domain.FeeType"] = "Type",
    ["Domain.Payment.FundingLossKind"] = "Kind",
    ["Domain.Payment.GatewayFeeSourceType"] = "SourceType",
    ["Domain.Payment.PaymentSyncOutcome"] = "Outcome",
    ["Domain.Transaction.TransactionType"] = "Type",
    ["Domain.Withdrawal.EmailAttemptResult"] = "Result",
    ["Domain.Withdrawal.EmailSendOutcome"] = "Outcome",
    ["Domain.Withdrawal.RefundFragmentStatus"] = "Status",
    ["Domain.Withdrawal.WithdrawalEmailDeliveryState"] = "State",
    ["Domain.Withdrawal.WithdrawalEmailKind"] = "Kind",
    ["Domain.Withdrawal.WithdrawalMethod"] = "Method",
    ["Domain.Withdrawal.WithdrawStatus"] = "Status",
    ["double"] = "Seconds",
    ["long"] = "Ms",
    ["string"] = "View",
    ["System.DateOnly"] = "Month",
  }.SelectMany(x => x.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(y => $"{y} : {x.Key}"))];

  // ---- texts: log-texts.txt has each place that gives one: the name, the expression and the variable it names, the class,
  // and the template. A new place, another source at a place, or a second line like it fails. LogPathsTests runs their code.

  private static readonly string[] Texts = File.ReadAllLines(Path.Combine(LogCalls.Root(), "UnitTest", "Telemetry", "log-texts.txt"));

  private static readonly HashSet<string> TextNames = [.. Texts.Select(x => x.Split(' ')[0])];

  // a value of the type that the compiler sees at the call
  private static object? Sample(LogCalls.Arg arg)
  {
    if (arg.Constant != null && arg.Type?.TypeKind != TypeKind.Enum) return arg.Constant;
    if (arg.Type?.TypeKind == TypeKind.Enum)
      return Enum.GetValues(new[] { typeof(ExportPolicy), typeof(Domain.Booking.BookStatus) }
        .Select(x => x.Assembly.GetType(arg.Type.ContainingType == null ? arg.TypeName : $"{arg.Type.ContainingType.ToDisplayString()}+{arg.Type.Name}"))
        .OfType<Type>().First()).GetValue(0);
    return arg.TypeName switch
    {
      "System.Guid" => Guid.Parse("11111111-1111-1111-1111-111111111111"),
      "bool" => true,
      "int" => arg.Name.TrimStart('@') == "Status" ? 409 : 3,
      "long" => 3L,
      "double" => 3.0,
      "decimal" => 3m,
      "System.TimeSpan" => TimeSpan.FromMinutes(3),
      "System.DateTime" => new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc),
      "System.DateTimeOffset" => new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero),
      "System.DateOnly" => new DateOnly(2030, 1, 2),
      "App.StartUp.MethodName" => MethodName.Of("GET"),
      "App.StartUp.RouteName" => RouteName.None,
      "App.Modules.Payments.Airwallex.GatewayError" => GatewayError.Describe(new HttpResponseMessage(HttpStatusCode.Conflict), """{"code":"validation_failed"}"""),
      "string" => Marker,
      _ => new object(),
    };
  }

  private static string Entry(LogCalls.Arg arg) => $"{char.ToUpperInvariant(arg.Name.TrimStart('@')[0])}{arg.Name.TrimStart('@')[1..]} : {arg.TypeName}";

  private static bool IsText(LogCalls.Arg arg) => arg.TypeName == "string" && arg.Constant == null && TextNames.Contains(arg.Name.TrimStart('@'));

  private static string Place(LogCalls.Call call, LogCalls.Arg arg) => $"{arg.Name.TrimStart('@')} = {arg.Text.ReplaceLineEndings(" ")} @ {call.Class}: {call.Template}";

  // the second line that is the same is not the first one
  private static string[] Numbered(IEnumerable<string> places) => [.. places.GroupBy(x => x).SelectMany(x => x.Select((y, i) => i == 0 ? y : $"{y} (#{i + 1})"))];

  [Fact]
  public void Every_value_in_a_line_is_sent_or_stays_in_the_console_on_purpose()
  {
    LogCalls.All.Length.Should().BeGreaterThan(600);
    LogCalls.All.SelectMany(x => x.Args).Should().NotContain(x => x.Type == null || x.Type.TypeKind == TypeKind.Error);

    // a line whose template is made at run time cannot be read here, and goes out without its text
    LogCalls.All.Where(x => x.Template == null && x.Level != "BeginScope").Should().BeEmpty();

    var values = LogCalls.All.SelectMany(x => x.Args.Select(y => (Call: x, Arg: y))).ToArray();
    var typed = values.Where(x => !IsText(x.Arg)).ToLookup(x => ExportPolicy.Value(x.Arg.Name, Sample(x.Arg)) != null);
    typed[true].Where(x => !Sent.Contains(Entry(x.Arg))).Select(x => $"{Entry(x.Arg)} at {x.Call}").Should().BeEmpty();
    typed[false].Where(x => !Hidden.Contains(Entry(x.Arg))).Select(x => $"{Entry(x.Arg)} at {x.Call}").Should().BeEmpty();
    var places = Numbered(values.Where(x => IsText(x.Arg)).Select(x => Place(x.Call, x.Arg)));
    places.Except(Numbered(Texts)).Should().BeEmpty("a place in the code is not in log-texts.txt");
    Numbered(Texts).Except(places).Should().BeEmpty("a place in log-texts.txt is not in the code");
    // and the lists have nothing that is gone from the code
    Sent.Except(typed[true].Select(x => Entry(x.Arg))).Should().BeEmpty();
    Hidden.Except(typed[false].Select(x => Entry(x.Arg))).Should().BeEmpty();
  }

  [Fact]
  public void A_text_without_a_place_in_the_list_of_its_name_stays_in_the_console()
  {
    foreach (var name in TextNames) ExportPolicy.Value(name, Marker).Should().BeNull(name);

    // each name has a list of its own: a text of the code, or of another name, is not enough
    foreach (var name in new[] { "Database", "BucketName", "Group", "Job", "Kind", "Mailbox", "Method", "Hint", "Why", "Skipped", "Name", "Event", "GatewayStatus", "Failure", "Error" })
      foreach (var text in new[] { "Completed", "Transaction failed", "roles" })
        ExportPolicy.Value(name, text).Should().BeNull(name);
    ExportPolicy.Value("Database", "PAID").Should().BeNull();
    // the key of a file, also when it reads like the name of a database
    ExportPolicy.Value("Key", MainDbContext.Key).Should().BeNull();
    ExportPolicy.Value("GatewayStatus", "MAIN").Should().BeNull();
    ExportPolicy.Value("Cap", 100_000).Should().BeNull();
    ExportPolicy.Value("Cap", "5000").Should().BeNull();
  }

  // A label is a constant where it is given. One that is made at run time shows here as "= ...".
  [Fact]
  public void The_lists_of_texts_are_the_texts_in_the_code()
  {
    LogCalls.Given("LateSettlementWatchRepository", "group").Should().BeEquivalentTo(ExportPolicy.WatchGroups);
    LogCalls.Given("GatewayFeeSyncWorker", "skipped").Should().BeEquivalentTo(ExportPolicy.SkippedSweeps);
    // two of the three are first kept in a list
    LogCalls.Given("AirwallexWebhookService", "hint").Should().BeEquivalentTo("open payout sweep", "= hint");
    LogCalls.Given("AirwallexWebhookService", "item").Should().BeEquivalentTo("= byRequest!.Value", "request id", "= withdrawalId.Value", "transfer id");
    ExportPolicy.LookedAtBy.Should().BeEquivalentTo("open payout sweep", "request id", "transfer id");
    LogCalls.Given("AirwallexWebhookService.Ingress", "why")
      .Concat(LogCalls.All.Where(x => x.Class == "ReconcileWorker").SelectMany(x => x.Args).Where(x => x.Name == "Why").SelectMany(x => x.Values))
      .Should().BeEquivalentTo(ExportPolicy.StoppedBy);
  }

  // The rule of a name takes the texts and the types that its lines have, and no others.
  [Fact]
  public void A_value_of_another_name_stays_in_the_console()
  {
    object[] others = [Domain.Booking.BookStatus.Completed, Domain.Withdrawal.WithdrawalEmailKind.Completed, Domain.Withdrawal.WithdrawalMethod.PayNow,
      Domain.Transaction.TransactionType.Deposit, RouteName.None, MethodName.Of("GET"), GatewayError.Describe(new HttpResponseMessage(HttpStatusCode.Conflict), "{}")];
    var sent = LogCalls.All.SelectMany(x => x.Args).Where(x => x.Type != null).Select(x => (Name: x.Name.TrimStart('@'), Type: x.TypeName)).ToHashSet();
    foreach (var name in sent.Select(x => x.Name).Distinct())
      foreach (var value in others.Where(x => !sent.Contains((name, x.GetType().FullName!))))
        ExportPolicy.Value(name, value).Should().BeNull($"{name} has no {value.GetType().Name}");
  }

  // ---- the lines themselves

  private static LogLevel Level(LogCalls.Call call) => Enum.TryParse<LogLevel>(call.Level["Log".Length..], out var level) ? level : LogLevel.Information;

  [Fact]
  public void Every_line_goes_out_with_its_template_its_level_and_its_listed_values()
  {
    var calls = LogCalls.All.Where(x => x.Template != null && x.Level != "BeginScope").ToArray();
    using var exported = new ExportedLines();
    var logger = exported.Factory.CreateLogger("App.Request");
    foreach (var x in calls)
      logger.Log(Level(x), x.Error ? new TimeoutException(Marker) : null, x.Template, [.. x.Args.Select(Sample)]);
    var lines = exported.All;

    lines.Should().HaveSameCount(calls);
    foreach (var (call, line) in calls.Zip(lines))
    {
      line.Body.Should().Be(call.Template, $"{call}");
      line.Level.Should().Be(Level(call), $"{call}");
      var error = call.Error ? new[] { "exception.type", "exception.stacktrace" } : [];
      line.Values.Keys.Where(x => !x.StartsWith("exception.")).Should()
        .BeEquivalentTo(call.Args.Where(x => !IsText(x) && !Hidden.Contains(Entry(x))).Select(x => x.Name.TrimStart('@')).Distinct(), $"{call}");
      if (call.Error) line.Values["exception.type"].Should().Be("TimeoutException", $"{call}");
      string.Join(",", line.Values).Should().NotContain(Marker, $"{call}");
    }
  }

  // The lines that somebody may be woken up for: class, start of the line, and the values that must be there. Their texts are
  // in LogPathsTests, from the code itself.
  [Theory]
  // start-up
  [InlineData("Server", "Starting in Server Mode", "")]
  [InlineData("Server", "Starting in Migration Mode", "")]
  [InlineData("Server", "Migrations completed successfully", "")]
  [InlineData("Server", "Migrators not resolved", "M1 M2")]
  [InlineData("Server", "Failed to migrate", "")]
  [InlineData("DatabaseMigrator", "Cannot Connect", "")]
  [InlineData("DatabaseMigrator", "Failed to contact DB", "")]
  [InlineData("DatabaseMigrator", "Failed to migrate DB", "")]
  [InlineData("DatabaseMigrator", "Database migration failed: '{Database}'", "")]
  [InlineData("DbMigratorHostedService", "Failed to migrate or contact databases", "")]
  [InlineData("BlockStorageMigrator", "Bucket check failed", "")]
  [InlineData("BlockStorageHostedService", "Failed to migrate or contact block storage", "")]
  // bookings
  [InlineData("BookingRepository", "{Count} bookings are still Buying over 30 minutes", "Count")]
  [InlineData("BookingRepository", "Updating Booking", "Id Status HasRecord HasComplete")]
  [InlineData("BookingRepository", "Failed to update Booking", "Id Status")]
  [InlineData("KtmbCheck", "Booking {BookingId} was refunded", "BookingId Status")]
  [InlineData("KtmbCheck", "Could not start the KTMB check", "BookingId")]
  [InlineData("KtmbWalletAlertService", "KTMB wallet is empty but nobody was told: App", "")]
  [InlineData("KtmbWalletAlertService", "KTMB wallet alert sent", "Test")]
  [InlineData("KtmbWalletAlertService", "KTMB wallet alert failed", "")]
  // payments
  [InlineData("Service", "Payment '{PaymentId}' already carries a credit marker", "PaymentId WalletId")]
  [InlineData("PaymentRepository", "Payment '{Id}' was credited at captured", "Id")]
  [InlineData("PaymentRepository", "Payment '{Id}' already has method", "Id")]
  [InlineData("AirwallexWebhookService", "Funding loss recorded", "Kind WalletId Frozen")]
  [InlineData("AirwallexWebhookService", "Airwallex {Kind} event '{Name}'", "Kind")]
  [InlineData("AirwallexWebhookService", "Payment '{PaymentId}' (intent '{IntentId}') is being credited", "PaymentId")]
  [InlineData("AirwallexWebhookService", "Could not look up the withdrawal for payout event", "")]
  [InlineData("AirwallexWebhookService", "Failed re-checking Withdrawal", "WithdrawalId")]
  [InlineData("AirwallexWebhookService.Ingress", "Rejecting signed Airwallex webhook", "Age")]
  [InlineData("AirwallexWebhookService.Ingress", "Ignoring Airwallex refund event '{Event}' ('{EventId}') for request", "")]
  [InlineData("Client", "Failed to authenticate with Airwallex (HTTP Error)", "Error")]
  [InlineData("Client", "Failed to look up Airwallex transfer, Status", "Status")]
  [InlineData("WalletPiecesWriter", "Wallet pieces disabled", "WalletId")]
  // refunds and withdrawals
  [InlineData("LegLate", "Both the hand refund", "WithdrawalId LegNo")]
  [InlineData("LegLate", "Refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} turned up", "WithdrawalId LegNo")]
  [InlineData("LegLate", "Transfer {TransferId}", "WithdrawalId LegNo")]
  [InlineData("LegExecution", "Transfer {TransferId}", "WithdrawalId LegNo")]
  [InlineData("LegExecution", "Returning failed card legs", "WithdrawalId")]
  [InlineData("LegHandPay", "Hand refund {RefundId}", "WithdrawalId LegNo")]
  [InlineData("LegHandPay", "Could not stamp the watch time", "RefundId WithdrawalId")]
  [InlineData("LegOperations", "Manual-resolution claim", "LegId WithdrawalId")]
  [InlineData("LegService", "Post-commit withdrawal effects or refresh failed", "WithdrawalId")]
  [InlineData("WithdrawalRepository", "Updating Withdrawal", "Id Status HasRecord Attempt ReconcileAttempts")]
  [InlineData("ReconcileWorker", "Automatic reconcile GAVE UP", "SubjectId Misses FirstMiss")]
  [InlineData("ReconcileWorker", "Automatic reconcile stopped after {Done} of {Total}: {Why}", "Done Total")]
  [InlineData("ReconcileWorker", "Automatic reconcile could not list open deposits", "")]
  [InlineData("LateSettlementWatchRepository", "Late-settlement watch is falling behind", "At")]
  [InlineData("LateSettlementWatchRepository", "Late-settlement watch: {Count}", "Count Days At")]
  [InlineData("RefundReconciliationRunner", "Refund reconciliation: requested window", "Requested Horizon")]
  // mails
  [InlineData("WithdrawalEmailClaimRepository", "Withdrawal money email {Kind} for {WithdrawalId} leg {LegId} GAVE UP", "Kind WithdrawalId LegId Attempts First")]
  [InlineData("WithdrawalEmailClaimRepository", "Withdrawal money email {Kind} for {WithdrawalId} leg {LegId}: the send's outcome is UNKNOWN", "Kind WithdrawalId LegId")]
  [InlineData("WithdrawalEmailClaimRepository", "Withdrawal money email {Kind} for {WithdrawalId} leg {LegId}: claimed at", "Kind WithdrawalId LegId ClaimedAt")]
  [InlineData("WithdrawalEmailClaimRepository", "Withdrawal money email {Kind} for {WithdrawalId} leg {LegId} is now", "Kind WithdrawalId LegId State")]
  [InlineData("SmtpClient", "Failed to send email", "")]
  // jobs
  [InlineData("SingleRunnerJob", "Background job '{Job}' tick crashed", "")]
  [InlineData("TransactionManager", "Transaction failed", "")]
  public void A_line_of_an_alert_goes_out_with_what_the_alert_needs(string type, string start, string needs)
  {
    var calls = LogCalls.All.Where(x => x.Class == type && x.Template?.StartsWith(start, StringComparison.Ordinal) == true).ToArray();
    calls.Should().NotBeEmpty();
    foreach (var call in calls)
    {
      using var lines = new ExportedLines();
      lines.Factory.CreateLogger("App.Request").Log(Level(call), call.Template, [.. call.Args.Select(Sample)]);
      var line = lines.All.Should().ContainSingle().Subject;
      line.Body.Should().Be(call.Template);
      needs.Split(' ', StringSplitOptions.RemoveEmptyEntries).Except(line.Values.Keys).Should().BeEmpty($"{call}");
    }
  }

  [Fact]
  public async Task The_lines_of_a_failed_query_go_out()
  {
    using var lines = new ExportedLines();
    // nothing listens on the port
    await using var db = new MainDbContext(new RecordLogLinesTests.Closed(), lines.Factory);
    await RecordLogLinesTests.Call("booking search", db, lines.Factory);

    lines.All.Where(x => x.Category == "Microsoft.EntityFrameworkCore" && x.Level == LogLevel.Error).Select(x => x.Body)
      .Should().BeEquivalentTo(ExportPolicy.LibraryLines.Where(x => x.StartsWith("An error occurred using") || x.StartsWith("An exception occurred while iterating")));
  }

  // a line of a library is known by its text, so an update of the library that changes it fails here
  [Fact]
  public void The_lines_of_the_libraries_are_still_theirs()
  {
    var texts = new[] { "Microsoft.Extensions.Hosting", "Microsoft.AspNetCore.Diagnostics", "Microsoft.AspNetCore.Server.Kestrel.Core" }
      .SelectMany(x => ExportPolicy.Texts(Assembly.Load(x).Location)).ToHashSet();
    // the lines of the database library are not constants: The_lines_of_a_failed_query_go_out has them from a real failure
    ExportPolicy.LibraryLines.Where(x => !x.StartsWith("An error occurred using") && !x.StartsWith("An exception occurred while iterating"))
      .Where(x => !texts.Contains(x)).Should().BeEmpty();
  }
}
