using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using App.StartUp;
using App.StartUp.Database;
using Domain.Booking;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace UnitTest.Telemetry;

public class ExportPolicyTests
{
  private const int Number = 81234567;
  private static readonly Guid Id = new("11111111-1111-1111-1111-111111111111");

  private static readonly RouteName Route = RouteName.Of(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/things/{id}"), 0, null, null));

  public static TheoryData<string, object?, object?> Values => new()
  {
    { "Id", Id, $"{Id}" },
    { "id", Id, $"{Id}" },
    { "HasMore", true, true },
    { "@Status", BookStatus.Completed, "Completed" },
    { "Reason", "Completed", "Completed" },
    { "Status", "SUCCEEDED", "SUCCEEDED" },
    // the text of another list
    { "Status", "Completed", null },
    { "Status", 409, 409 },
    { "Failure", "TimeoutException", "TimeoutException" },
    { "Until", new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc), "2030-01-02T03:04:05.0000000Z" },
    { "Route", Route, "/things/{id}" },
    { "Method", MethodName.Of("GET"), "GET" },
    { "Method", MethodName.Of("field-name"), "OTHER" },
    { "Attempt", 3, 3 },
    { "Count", 1234L, 1234L },
    // a number of a caller is a size
    { "Skip", 0, "0" },
    { "Skip", Number, "1000+" },
    { "Limit", 20, "10-99" },
    { "Limit", -1, null },
    // a number out of the range of its name
    { "Count", Number, null },
    { "Count", -1, null },
    { "Attempt", Number, null },
    { "Status", Number, null },
    { "Status", (BookStatus)200, null },
    { "Ms", (long)Number, null },
    { "Seconds", (double)Number, null },
    { "Until", new DateTime(1980, 1, 2, 0, 0, 0, DateTimeKind.Utc), null },
    // a name that is not listed
    { "Email", "Completed", null },
    { "UserId", Id, null },
    { "Whatever", 5, null },
    { "Date", new DateOnly(2030, 1, 2), null },
    // an id is a guid, no text that looks like one
    { "Id", $"{Id}", null },
    { "Id", "U3bfj90tnUDRKlL1ZFlzhCHoVgpT", null },
    { "RequestId", $"{Id}-L2-1", null },
    { "Id", Number, null },
    // text that is not in the code
    { "Name", "field-name", null },
    { "Failure", "FieldNameException", null },
    { "Status", new[] { "Completed" }, null },
    { "Status", new InvalidOperationException("field-note"), null },
    { "Status", null, null },
  };

  [Theory]
  [MemberData(nameof(Values))]
  public void A_value_goes_out_under_a_listed_name_and_by_its_rule(string name, object? value, object? sent) =>
    ExportPolicy.Value(name, value).Should().Be(sent);

  [Theory]
  [InlineData("http.response.status_code", 200, 200)]
  [InlineData("http.response.status_code", Number, null)]
  [InlineData("http.request.method", "field-name", "OTHER")]
  [InlineData("network.protocol.version", "field-name", null)]
  [InlineData("error.type", "System.TimeoutException", "TimeoutException")]
  [InlineData("error.type", "field-name.TimeoutException", "TimeoutException")]
  [InlineData("error.type", "TimeoutException.field-name", "other")]
  [InlineData("error.type", "connection_error", "connection_error")]
  [InlineData("error.type", "81234567", "other")]
  [InlineData("error.type", "500", "500")]
  [InlineData("error.type", "field-name", "other")]
  [InlineData("error.type", "FieldException", "other")]
  [InlineData("db.system", "postgresql", "postgresql")]
  [InlineData("db.system", "field-name", null)]
  [InlineData("server.port", 443, null)]
  [InlineData("server.address", "field-name", null)]
  [InlineData("http.route", "/field-name", null)]
  public void A_span_attribute_goes_out_by_its_rule(string name, object value, object? sent) =>
    ExportPolicy.SpanValue(name, value).Should().Be(sent);

  [Theory]
  [InlineData("App.Request", "App.Request")]
  [InlineData("App.Modules.Bookings.Data.BookingRepository", "App.Modules.Bookings.Data.BookingRepository")]
  [InlineData("Microsoft.EntityFrameworkCore.Database.Command", "Microsoft.EntityFrameworkCore")]
  [InlineData("Microsoft.Hosting.field-name", "Microsoft.Hosting")]
  [InlineData("field-name", ExportPolicy.Other)]
  [InlineData("App.Modules.field-name", ExportPolicy.Other)]
  [InlineData("App.Modules.Bookings.Data.BookingRepository<field-name>", ExportPolicy.Other)]
  [InlineData("App.Modules.Bookings.Data.BookingRepository`field-name", ExportPolicy.Other)]
  [InlineData("App.Modules.Bookings.Data.BookingRepository.field-name", ExportPolicy.Other)]
  public void A_category_is_a_class_of_the_app_or_a_library(string name, string sent) => ExportPolicy.Category(name).Should().Be(sent);

  [Fact]
  public void The_entry_of_the_list_is_sent_and_not_the_name_that_came_in()
  {
    var given = new string("App.Modules.Bookings.Data.BookingRepository".ToCharArray());
    ExportPolicy.Category(given).Should().Be(given).And.NotBeSameAs(given);
    var error = new string("TimeoutException".ToCharArray());
    ExportPolicy.SpanValue("error.type", error).Should().Be(error).And.NotBeSameAs(error);
  }

  // ---- spans, one place at a time

  private static Activity Span(Action<Activity>? work = null, string source = "Microsoft.AspNetCore", string name = "GET /field-name", ActivityLink[]? links = null)
  {
    using var from = new ActivitySource(source);
    using var listener = new ActivityListener { ShouldListenTo = x => ReferenceEquals(x, from), Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded };
    ActivitySource.AddActivityListener(listener);
    var span = from.StartActivity(name, ActivityKind.Server, default(ActivityContext), links: links)!;
    work?.Invoke(span);
    span.Stop();
    using var processor = new SpanExportProcessor();
    processor.OnEnd(span);
    return span;
  }

  [Fact]
  public void A_span_is_named_after_the_route_in_the_code()
  {
    var known = Span(x => x.SetTag("http.request.method", "GET").SetTag("http.route", "/field-name").SetCustomProperty(nameof(RouteName), Route));
    known.DisplayName.Should().Be("GET /things/{id}");
    known.GetTagItem("http.route").Should().Be("/things/{id}");
    known.Recorded.Should().BeTrue();

    var unknown = Span(x => x.SetTag("http.request.method", "GET").SetTag("http.route", "/field-name"));
    unknown.DisplayName.Should().Be("HTTP GET");
    unknown.GetTagItem("http.route").Should().BeNull();
  }

  [Fact]
  public void A_span_of_a_class_keeps_the_names_in_the_code()
  {
    const string type = "App.Modules.Bookings.Data.BookingRepository";
    Span(source: $"AutoTrace.{type}", name: $"{type}.Search").DisplayName.Should().Be($"{type}.Search");
    Span(source: $"AutoTrace.{type}", name: $"{type}.field-name").DisplayName.Should().Be(ExportPolicy.Other);
    Span(source: $"AutoTrace.{type}", name: $"{type}`field-name.Search").DisplayName.Should().Be(ExportPolicy.Other);
    Span(source: $"AutoTrace.{type}", name: "field-name").DisplayName.Should().Be(ExportPolicy.Other);
    Span(source: $"AutoTrace.{type}").Recorded.Should().BeTrue();
  }

  [Theory]
  [InlineData("AutoTrace.field-name")]
  [InlineData("AutoTrace.App.Modules.Bookings.Data.BookingRepository`field-name")]
  [InlineData("AutoTrace.App.Modules.Bookings.Data.BookingRepository<field-name>")]
  [InlineData("field-name")]
  public void A_span_from_an_unknown_source_is_not_sent(string source) => Span(source: source).Recorded.Should().BeFalse();

  [Fact]
  public void A_span_status_is_sent_without_its_description()
  {
    var span = Span(x => x.SetStatus(ActivityStatusCode.Error, "field-note").SetTag("otel.status_description", "field-note"));

    span.Status.Should().Be(ActivityStatusCode.Error);
    span.StatusDescription.Should().BeNull();
    span.TagObjects.Should().BeEmpty();
    span.Recorded.Should().BeTrue();
  }

  [Fact]
  public void A_span_with_an_event_of_another_origin_is_not_sent()
  {
    var error = new InvalidOperationException("field-note");
    Span(x => x.AddError(error)).Recorded.Should().BeTrue();
    Span(x => x.AddEvent(new ActivityEvent("field-name"))).Recorded.Should().BeFalse();
    // the same name and the same attributes, with other values
    Span(x => x.AddEvent(new ActivityEvent("exception", tags: new() { ["exception.type"] = "field-note" }))).Recorded.Should().BeFalse();
    Span(x =>
    {
      x.AddError(error);
      x.AddEvent(new ActivityEvent("exception", tags: new() { ["exception.stacktrace"] = "field-note" }));
    }).Recorded.Should().BeFalse();
  }

  [Fact]
  public void A_span_with_a_link_that_says_more_than_its_ids_is_not_sent()
  {
    static ActivityContext Context(string? state) => new(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None, state);
    Span(links: [new ActivityLink(Context(null))]).Recorded.Should().BeTrue();
    Span(links: [new ActivityLink(Context("field=note"))]).Recorded.Should().BeFalse();
    Span(links: [new ActivityLink(Context(null), new() { ["free"] = "field-note" })]).Recorded.Should().BeFalse();
  }

  // ---- log records

  private sealed class Sink : BaseExporter<LogRecord>
  {
    public List<string> Records { get; } = [];

    public override ExportResult Export(in Batch<LogRecord> batch)
    {
      foreach (var x in batch)
        this.Records.Add($"{x.CategoryName}|{x.EventId.Id}|{x.EventId.Name}|{x.Body}|{x.FormattedMessage}|{string.Join(",", x.Attributes ?? [])}|{x.Exception}");
      return ExportResult.Success;
    }
  }

  private static string Line(string category, Action<ILogger> write)
  {
    var sink = new Sink();
    using (var factory = LoggerFactory.Create(x => x.AddOpenTelemetry(o => o.AddProcessor(new LogExportProcessor()).AddProcessor(new SimpleLogRecordExportProcessor(sink)))))
      write(factory.CreateLogger(category));
    return sink.Records.Should().ContainSingle().Subject;
  }

  [Fact]
  public void A_line_keeps_no_name_that_is_not_in_the_code()
  {
    Line("field-name", x => x.Log(LogLevel.Error, new EventId(5, "field-event"), "field-note {Id} {Name}", Id, "field-value"))
      .Should().Be($"Other|5||{ExportPolicy.NoText}||[Id, {Id}]|");
    Line("App.Request", x => x.Log(LogLevel.Error, new EventId(Number, "field-event"), "Failed search for Booking"))
      .Should().Be("App.Request|0||Failed search for Booking|||");
  }

  [Theory]
  [InlineData("booking update", "Updating Booking")]
  [InlineData("booking update", "Failed to update Booking")]
  [InlineData("withdrawal update", "Updating Withdrawal")]
  [InlineData("withdrawal update", "Failed updating Withdrawal")]
  public async Task An_update_is_sent_with_its_id_and_its_status(string call, string line)
  {
    var sink = new Sink();
    using (var factory = LoggerFactory.Create(x => x.AddOpenTelemetry(o => o.AddProcessor(new LogExportProcessor()).AddProcessor(new SimpleLogRecordExportProcessor(sink)))))
    {
      await using var db = new MainDbContext(new RecordLogLinesTests.Closed(), factory);
      // nothing listens on the port
      try { await RecordLogLinesTests.Call(call, db, factory); }
      catch (Exception e) when (e is not ArgumentOutOfRangeException) { }
    }

    sink.Records.Should().ContainSingle(x => x.Contains($"|{line} ")).Which.Should().Contain($"[Id, {Id}]").And.Contain("[Status, Completed]");
  }

  // ---- errors

  private sealed class ChosenStack : Exception
  {
    public override string StackTrace => "   at field-stack";
  }

  private static string Error(Exception e) => string.Join("|", ErrorTelemetry.Attributes(e).Select(x => $"{x.Value}"));

  [Fact]
  public void The_frames_of_an_error_are_the_methods_of_the_app()
  {
    Error(new ChosenStack()).Should().NotContain("field");

    var thrown = Record.Exception(() => RequestLogging.Apply(null!));
    Error(thrown!).Should().Contain("\n   at App.StartUp.RequestLogging.Apply:").And.NotContain("UnitTest").And.NotContain(".cs");
  }

  [Theory]
  [InlineData("23505", true)]
  [InlineData("FIELD", false)]
  [InlineData("81234", false)]
  public void A_database_status_is_one_of_the_known_codes(string state, bool sent) =>
    Error(new PostgresException("field-note", "ERROR", "ERROR", state)).Contains(state).Should().Be(sent);

  [Fact]
  public void A_status_is_in_its_range()
  {
    Error(new HttpRequestException("field-note", null, (HttpStatusCode)Number)).Should().NotContain($"{Number}");
    Error(new SmtpException((SmtpStatusCode)Number)).Should().NotContain($"{Number}");
    Error(new HttpRequestException("field-note", null, HttpStatusCode.Conflict)).Should().Contain("409");
  }

  [Fact]
  public void A_long_chain_of_errors_is_cut()
  {
    var error = new Exception("field-note");
    for (var i = 0; i < 1000; i++) error = new AggregateException("field-note", error, new IOException("field-note"));
    Error(error).Split("--->").Length.Should().BeLessThanOrEqualTo(10);
  }

  [Fact]
  public void A_file_that_cannot_be_read_gives_no_texts()
  {
    ExportPolicy.Texts("").Should().BeEmpty();
    ExportPolicy.Texts("/none/App.dll").Should().BeEmpty();
    ExportPolicy.Texts(Path.Combine(AppContext.BaseDirectory, "UnitTest.runtimeconfig.json")).Should().BeEmpty();
    ExportPolicy.Texts(typeof(ExportPolicy).Assembly.Location).Should().Contain("{Method} {Route} {Status} {Ms}ms");
  }
}
