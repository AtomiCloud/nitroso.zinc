using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using App.Modules.CashFloat.Data;
using App.Modules.Payments.Airwallex;
using App.StartUp;
using App.StartUp.BlockStorage;
using App.StartUp.Database;
using App.StartUp.Migrator;
using App.StartUp.Options;
using App.StartUp.Options.Logging;
using App.StartUp.Options.Metrics;
using App.StartUp.Options.Traces;
using App.StartUp.Services;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Payment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using UnitTest.Payments;

namespace UnitTest.Telemetry;

// The providers listen process-wide, so no other test class runs at the same time.
[CollectionDefinition("TelemetryAlone", DisableParallelization = true)]
public class TelemetryAloneCollection;

// TraceService, MetricService and LogsService as the server switches them on, with every instrumentation, sending over
// gRPC to a small collector on this machine: a package update that no longer loads, no longer sends, or renames a span,
// an attribute or a metric is red here.
[Collection("TelemetryAlone")]
public class TelemetryWireTests
{
  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  private sealed class SpanSink : BaseExporter<Activity>
  {
    public ConcurrentQueue<Activity> Spans { get; } = new();

    public override ExportResult Export(in Batch<Activity> batch)
    {
      foreach (var a in batch) this.Spans.Enqueue(a);
      return ExportResult.Success;
    }
  }

  private sealed class MetricSink : BaseExporter<Metric>
  {
    public ConcurrentDictionary<string, bool> Names { get; } = new();

    public override ExportResult Export(in Batch<Metric> batch)
    {
      foreach (var m in batch) this.Names[m.Name] = true;
      return ExportResult.Success;
    }
  }

  // answers every recipient with a refusal that repeats the address
  private sealed class RefusingMailServer : IDisposable
  {
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);

    public RefusingMailServer()
    {
      this.listener.Start();
      _ = this.Serve();
    }

    public int Port => ((IPEndPoint)this.listener.LocalEndpoint).Port;

    public void Dispose() => this.listener.Dispose();

    private async Task Serve()
    {
      using var client = await this.listener.AcceptTcpClientAsync();
      using var reader = new StreamReader(client.GetStream());
      await using var writer = new StreamWriter(client.GetStream()) { NewLine = "\r\n", AutoFlush = true };
      await writer.WriteLineAsync("220 ready");
      while (await reader.ReadLineAsync() is { } line)
        await writer.WriteLineAsync(line.StartsWith("RCPT", StringComparison.Ordinal) ? "550 5.1.1 <field-mail@example.invalid> refused" : "250 ok");
    }
  }

  // a gateway, a fee store and a block store whose every call fails with free text
  private sealed class Failing : HttpMessageHandler, IHttpClientFactory, IGatewayAuthenticator, IGatewayFeeRepository, IGatewayFeeSource, IBlockStorageFactory
  {
    private static HttpRequestException Error => new("field-title", new IOException("field-note"), HttpStatusCode.BadGateway);

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
    public Task<Result<string>> GetToken() => Task.FromResult("token".ToResult());
    public IBlockStorage Get(string key) => throw Error;
    public Task<Result<int>> Upsert(IEnumerable<GatewayFeeRecord> records) => throw Error;
    public Task<Result<DateTime?>> LatestAccountFeeTransactedAt() => throw Error;
    public Task<Result<IEnumerable<GatewayFeeLine>>> BySource(PendingFeeSource source) => Task.FromResult<Result<IEnumerable<GatewayFeeLine>>>(Error);

    public Task<Result<IEnumerable<PendingFeeSource>>> ListPendingSources(DateTime after, DateTime before, IReadOnlyCollection<string> exclude, int max) =>
      Task.FromResult<Result<IEnumerable<PendingFeeSource>>>(new PendingFeeSource[] { new() { SourceType = default, SourceId = "source-1" } });

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw Error;
  }

  // what the settings files say for the logs on every landscape and on the biggest one
  private static IEnumerable<KeyValuePair<string, string?>> LogSettings()
  {
    var config = Path.Combine(Root(), "App", "Config");
    var settings = new ConfigurationBuilder()
      .AddYamlFile(Path.Combine(config, "settings.yaml"))
      .AddYamlFile(Path.Combine(config, "settings.raichu.yaml"))
      .Build().GetSection("Logging").AsEnumerable().ToArray();
    settings.Should().Contain(x => x.Key == "Logging:OpenTelemetry:IncludeScopes" && x.Value == "true")
      .And.Contain(x => x.Key == "Logging:OpenTelemetry:IncludeFormattedMessage" && x.Value == "true");
    return settings;
  }

  private static string Root()
  {
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (!File.Exists(Path.Combine(root.FullName, "App.sln"))) root = root.Parent ?? throw new DirectoryNotFoundException("App.sln");
    return root.FullName;
  }

  // free text in every place a line or a span has
  private static void Free(string id, ILogger logger)
  {
    var error = new InvalidOperationException("field-error", new IOException("field-inner"));
    var message = error.Message;
    using (logger.BeginScope("scope {Outer}", "field-scope"))
    using (logger.BeginScope(new Dictionary<string, object> { ["Id"] = "field-scope-id", ["Cause"] = new IOException("field-scope-error") }))
    {
      logger.LogInformation("Created {Id} of {UserId}: {Name}, {Reason}", id, "field-user", "field-listed", message);
      logger.LogInformation("Not listed {Whatever} {@Record}", "field-unlisted", new { Name = "field-record" });
      logger.LogInformation("Numbers {Skip} {Limit} {Count} {Status} {Attempt} {Ms}", Number, Number, (long)Number, Number, Number, (double)Number);
      logger.LogInformation("Ids {Id} {IntentId} {RequestId} {EventId}", "field-0000-U3bfj90tnUDRKlL1ZFlz", "int_field-0123456789", "field-1", "evt_field-1");
      logger.LogWarning("Values {Id} {Status} {Count}", new[] { "field-array" }, new StringBuilder("field-object"), 80000000m);
      logger.LogError(new EventId(7, "field-event-name"), $"Failed: {error}");
      logger.LogError(message + " field-joined");
      logger.Log(LogLevel.Error, default, "field-bare", null, (x, _) => x + " field-formatted");
    }

    Activity.Current!.SetTag("free", "field-tag").AddEvent(new ActivityEvent("field-event"));
    using var work = Activity.Current!.Source.StartActivity("work", ActivityKind.Internal, default(ActivityContext),
      links: [new ActivityLink(new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None), new() { ["free"] = "field-link" })]);
    work?.SetStatus(ActivityStatusCode.Error, "field-status").SetTag("server.port", Number);
  }

  // the services that catch a failure, write one line about it and go on
  private static async Task Service(string name, ILoggerFactory f)
  {
    var failing = new Failing();
    var client = new AirWallexClient(failing, failing, NullLogger<AirWallexClient>.Instance);
    switch (name)
    {
      case "balances":
        AirwallexBalanceSource.ResetCache();
        await new AirwallexBalanceSource(client, TimeProvider.System, f.CreateLogger<AirwallexBalanceSource>()).Current();
        AirwallexBalanceSource.ResetCache();
        break;
      case "payments":
        await new AirwallexPaymentSyncSource(client, new MemoryCache(new MemoryCacheOptions()), f.CreateLogger<AirwallexPaymentSyncSource>(), TimeSpan.FromSeconds(5))
          .Fetch(Guid.NewGuid(), ["intent-1"], fresh: true);
        break;
      case "fees":
        await new GatewayFeeSyncService(failing, failing, f.CreateLogger<GatewayFeeSyncService>()).Sync(new GatewayFeeSyncQuery());
        break;
      case "storage":
        await new BlockStorageMigrator(f.CreateLogger<BlockStorageMigrator>(), failing,
          new Monitor<Dictionary<string, BlockStorageOption>>(new() { ["store-1"] = new() { EnsureBucketCreation = true } })).Migrate();
        break;
      case "database":
        var services = new ServiceCollection().AddScoped<MainDbContext>(_ => throw new IOException("field-title", new HttpRequestException("field-note"))).BuildServiceProvider();
        await new DatabaseMigrator(services, new Monitor<Dictionary<string, DatabaseOption>>(new() { [MainDbContext.Key] = new() { AutoMigrate = true } }),
          f.CreateLogger<DatabaseMigrator>()).Migrate();
        break;
      case "argument":
        f.CreateLogger("field-category").LogWarning("Work failed: {Cause}", new HttpRequestException("field-note"));
        break;
      case "several":
        f.CreateLogger("field-category").LogError(new AggregateException("field-title",
          new HttpRequestException("field-note", null, HttpStatusCode.Conflict),
          new IOException("field-note", new HttpRequestException("field-note", null, HttpStatusCode.BadGateway)),
          new TimeoutException("field-note")), "Work failed");
        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(name), name, null);
    }
  }

  // a number as long as a phone number
  private const int Number = 81234567;

  // as an integer or a double of the wire format
  private static bool HasNumber(byte[][] bodies)
  {
    var varint = new List<byte>();
    for (uint x = Number; x > 0; x >>= 7) varint.Add((byte)(x > 0x7f ? (x & 0x7f) | 0x80 : x));
    byte[][] forms = [[.. varint], BitConverter.GetBytes((long)Number), BitConverter.GetBytes((double)Number)];
    return bodies.Any(x => forms.Any(y => x.AsSpan().IndexOf(y) >= 0));
  }

  // over a plain socket: a client library does not send a host like this one
  private static async Task<HttpStatusCode> Get(int port, string path)
  {
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port);
    await using var stream = client.GetStream();
    await stream.WriteAsync(Encoding.ASCII.GetBytes(string.Join("\r\n",
      $"GET {path.Replace(" ", "%20")} HTTP/1.1",
      $"Host: field-host.invalid:{Number}",
      "Connection: close",
      "traceparent: 00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
      "tracestate: field-state=1",
      "baggage: field-baggage=field-baggage",
      "User-Agent: field-agent",
      "", "")));
    using var reader = new StreamReader(stream);
    var status = await reader.ReadLineAsync();
    await reader.ReadToEndAsync();
    return (HttpStatusCode)int.Parse(status!.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
  }

  private sealed record Sent(Activity[] Spans, string[] Metrics, IReadOnlyDictionary<string, string> Collector, byte[][] Bytes);

  private static async Task<WebApplication> Listen(HttpProtocols protocols, Action<WebApplicationBuilder> setup, Action<WebApplication> map)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0, l => l.Protocols = protocols));
    setup(builder);
    var app = builder.Build();
    map(app);
    await app.StartAsync();
    return app;
  }

  private static string Url(WebApplication app) =>
    app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

  private static Task<Sent> Run(string path = "/ping/7?page=2&size=10", HttpStatusCode expected = HttpStatusCode.OK) =>
    Run([(path, expected)]);

  private static async Task<Sent> Run((string Path, HttpStatusCode Expected)[] calls, bool policy = true)
  {
    var received = new ConcurrentDictionary<string, string>();
    var bytes = new ConcurrentQueue<byte[]>();
    await using var collector = await Listen(HttpProtocols.Http2, _ => { }, app => app.MapPost("/{service}/Export", async (string service, HttpContext ctx) =>
    {
      using var body = new MemoryStream();
      await ctx.Request.Body.CopyToAsync(body);
      bytes.Enqueue(body.ToArray());
      var text = Encoding.UTF8.GetString(body.ToArray());
      received.AddOrUpdate(service, text, (_, x) => x + text);
      ctx.Response.ContentType = "application/grpc";
      await ctx.Response.Body.WriteAsync(new byte[5]);
      ctx.Response.AppendTrailer("grpc-status", "0");
    }));
    await using var upstream = await Listen(HttpProtocols.Http1, _ => { }, app =>
    {
      app.MapGet("/data", () => "ok");
      app.MapGet("/moved", () => Results.Redirect("http://field-redirect.invalid/data"));
    });

    var spans = new SpanSink();
    var metrics = new MetricSink();
    var endpoint = Url(collector);
    var trace = new TraceOption
    {
      Instrument = new TraceInstrumentOption
      {
        AspNetCore = new() { Enabled = true, RecordException = true },
        HttpClient = new() { Enabled = true, RecordException = true },
        GrpcClient = new() { Enabled = true, SuppressDownstreamInstrumentation = true },
        SqlClient = new() { Enabled = true, RecordException = true },
        EFCore = new() { Enabled = true, SetDbStatementForText = true, SetDbStatementForStoredProcedure = true },
      },
      Exporter = new TraceExporterOption
      {
        Otlp = new() { Enabled = true, Endpoint = endpoint, Timeout = 30000, BatchSize = 512, QueueSize = 2048, Delay = 5000 },
      },
    };
    var metric = new MetricOption
    {
      Instrument = new MetricInstrumentOption { AspNetCore = true, HttpClient = true, Process = true, Runtime = true },
      Exporter = new MetricExporterOption
      {
        Otlp = new() { Enabled = true, Endpoint = endpoint, ExportInterval = 60000, Timeout = 30000, BatchSize = 512, QueueSize = 2048, Delay = 5000 },
      },
    };
    var log = new LogsOption
    {
      Exporter = new LogsExporterOption
      {
        Otlp = new() { Enabled = true, Endpoint = endpoint, Timeout = 30000, BatchSize = 512, QueueSize = 2048, Delay = 5000 },
      },
    };

    await using (var app = await Listen(HttpProtocols.Http1, b =>
    {
      b.Configuration.AddInMemoryCollection(LogSettings());
      b.Services.AddHttpClient("up");
      b.Services.AddHttpClient("down").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
      {
        ConnectCallback = (_, _) => throw new IOException("field-note"),
      });
      b.Services.AddProblemDetails();
      if (!policy)
      {
        b.Logging.AddOpenTelemetry(o => o.AddOtlpExporter(x => x.Endpoint = new Uri(endpoint)));
        b.Services.AddOpenTelemetry()
          .WithMetrics(x => x.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddOtlpExporter(y => y.Endpoint = new Uri(endpoint)))
          .WithTracing(x => x.AddAspNetCoreInstrumentation().AddOtlpExporter(y => y.Endpoint = new Uri(endpoint)));
        return;
      }

      b.Logging.AddOpenTelemetry(o => o.AddLogsService(new Monitor<LogsOption>(log)));
      b.Logging.AddRequestLogPolicy();
      b.Services.AddOpenTelemetry()
        .AddMetricService(new Monitor<MetricOption>(metric), "test.meter")
        .AddTraceService(new Monitor<TraceOption>(trace))
        .WithTracing(x => x.AddProcessor(new SimpleActivityExportProcessor(spans)))
        .WithMetrics(x => x.AddReader(new BaseExportingMetricReader(metrics)));
    }, app =>
    {
      app.UseRequestLine();
      app.UseWhen(x => x.Request.Path != "/fail/unhandled", x => x.UseExceptionHandler());
      app.MapGet("/fail/in", string () => throw new InvalidOperationException("field-title", new FormatException("field-note")));
      app.MapGet("/fail/unhandled", string () => throw new InvalidOperationException("field-title", new FormatException("field-note")));
      app.MapGet("/fail/out", (IHttpClientFactory f) => f.CreateClient("down").GetStringAsync("http://127.0.0.1:1/data"));
      app.MapGet("/fail/mail", async (ILogger<NativeSmtpClient> logger) =>
      {
        using var server = new RefusingMailServer();
        await new NativeSmtpClient(new() { Host = "127.0.0.1", Port = server.Port, Username = "none", Password = "none", FromEmail = "none@example.invalid", FromName = "none", EnableSsl = false, Timeout = 10000 }, "BOX", logger)
          .SendAsync(new() { To = "field-mail@example.invalid", Subject = "A subject", Body = "field-note", MessageId = "message-1" });
      });
      app.MapGet("/sql", () =>
      {
        var command = new { Connection = new { DataSource = "server", Database = "store" }, CommandType = CommandType.Text, CommandText = "select 1" };
        using var events = new DiagnosticListener("SqlClientDiagnosticListener");
        events.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = command });
        events.Write("Microsoft.Data.SqlClient.WriteCommandError", new { Command = command, Exception = new InvalidOperationException("field-note") });
      });
      app.MapGet("/record/{call}", async (string call, ILoggerFactory f) =>
      {
        await using var db = new MainDbContext(new RecordLogLinesTests.Closed(), f);
        try { await RecordLogLinesTests.Call(call, db, f); }
        catch (Exception e) when (e is not ArgumentOutOfRangeException) { }
      });
      app.MapGet("/gateway/{call}", async (string call, ILoggerFactory f) =>
      {
        await AirwallexErrorTextTests.Refused(call, HttpStatusCode.BadRequest, AirwallexErrorTextTests.Refusal, f);
      });
      app.MapGet("/moved", async (IHttpClientFactory f) =>
      {
        try { await f.CreateClient("up").GetAsync($"{Url(upstream)}/moved"); }
        catch (HttpRequestException) { }
      });
      app.MapGet("/free/{id}", (string id, ILogger<TelemetryWireTests> logger) => Free(id, logger));
      app.MapGet("/service/{name}", (string name, ILoggerFactory f) => Service(name, f));
      app.MapGet("/ping/{id}", async (string id, IHttpClientFactory f, ILogger<TelemetryWireTests> logger) =>
    {
      logger.LogInformation("ping");
      return await f.CreateClient("up").GetStringAsync($"{Url(upstream)}/data?page=field-2&size=10");
    });
    }))
    {
      // suppressed, so the call of the test itself is not a span
      using (SuppressInstrumentationScope.Begin())
        foreach (var (path, expected) in calls)
          (await Get(new Uri(Url(app)).Port, path)).Should().Be(expected, path);
      await app.StopAsync();
      app.Services.GetRequiredService<TracerProvider>().ForceFlush(10000).Should().BeTrue();
      app.Services.GetRequiredService<MeterProvider>().ForceFlush(10000).Should().BeTrue();
      app.Services.GetRequiredService<LoggerProvider>().ForceFlush(10000).Should().BeTrue();
    }

    // whatever a test sends: no message, argument, scope, span attribute, event or status holds free text
    if (policy)
    {
      foreach (var (service, text) in received)
        text.Should().NotContain("field-", service).And.NotContain($"{Number}", service);
      HasNumber([.. bytes]).Should().BeFalse();
    }

    return new Sent([.. spans.Spans], [.. metrics.Names.Keys.Order(StringComparer.Ordinal)], received, [.. bytes]);
  }

  [Fact]
  public async Task Traces_metrics_and_logs_reach_the_collector()
  {
    var sent = await Run();

    sent.Collector.Keys.Should().BeEquivalentTo(
      "opentelemetry.proto.collector.trace.v1.TraceService",
      "opentelemetry.proto.collector.metrics.v1.MetricsService",
      "opentelemetry.proto.collector.logs.v1.LogsService");
    sent.Collector.Values.Should().OnlyContain(x => x.Length > 5);
    sent.Collector.Single(x => x.Key.Contains(".logs.")).Value.Should().Contain("Application started. Press Ctrl+C to shut down.");
  }

  [Fact]
  public async Task The_spans_keep_their_names_and_attributes()
  {
    var sent = await Run();

    // the collector and the upstream run in this process too: only the app's own request and its outgoing call count
    var own = sent.Spans.Where(x => x.Kind == ActivityKind.Client || (x.GetTagItem("http.route") as string) == "/ping/{id}").ToArray();
    var spans = own.OrderBy(x => x.Kind.ToString(), StringComparer.Ordinal).Select(x =>
      $"{x.Kind} {x.DisplayName} [{string.Join(",", x.TagObjects.Select(t => t.Key).Order(StringComparer.Ordinal))}]").ToArray();
    spans.Should().Equal(
      "Client HTTP GET [http.request.method,http.response.status_code,network.protocol.version]",
      "Server GET /ping/{id} [http.request.method,http.response.status_code,http.route,network.protocol.version]");
  }

  // the message of an error is free text: its type, status and frames are sent, the message is not
  [Theory]
  [InlineData("/fail/in", "InvalidOperationException", "System.FormatException", false)]
  [InlineData("/fail/unhandled", "InvalidOperationException", "System.FormatException", true)]
  [InlineData("/fail/out", "HttpRequestException", "System.IO.IOException", true)]
  [InlineData("/fail/mail", "SmtpFailedRecipientException", "MailboxUnavailable", false)]
  public async Task An_error_is_sent_without_its_message(string path, string type, string detail, bool onSpan)
  {
    var sent = await Run(path, HttpStatusCode.InternalServerError);

    foreach (var service in new[] { "trace", "logs" })
    {
      var text = sent.Collector.Single(x => x.Key.Contains($".{service}.")).Value;
      // an error the exception handler answers is on the log only
      if (service == "logs" || onSpan)
        text.Should().Contain(type).And.Contain(detail);
      if (service == "logs")
        text.Should().Contain(path == "/fail/unhandled"
          ? "An unhandled exception was thrown by the application."
          : "An unhandled exception has occurred while executing the request.");
      if (service == "logs" && path == "/fail/mail")
        text.Should().Contain("   at App.StartUp.Smtp.NativeSmtpClient");
    }
  }

  [Theory]
  [InlineData("balances", "HttpRequestException", "System.IO.IOException", "502")]
  [InlineData("payments", "HttpRequestException", "Payment sync gateway call", "502")]
  [InlineData("fees", "HttpRequestException", "Gateway fee lookup failed", "502")]
  [InlineData("storage", "HttpRequestException", "Bucket check failed", "502")]
  [InlineData("database", "IOException", "System.Net.Http.HttpRequestException", "Database migration failed")]
  [InlineData("argument", ExportPolicy.NoText)]
  [InlineData("several", "AggregateException", "System.TimeoutException", "409, 502")]
  public async Task A_caught_error_is_logged_by_its_type_and_status(string service, params string[] expected)
  {
    var sent = await Run($"/service/{service}");

    sent.Collector.Single(x => x.Key.Contains(".logs.")).Value.Should().ContainAll(expected);
  }

  // Every path above in one run, with free text in every field, search, address, answer and error.
  [Fact]
  public async Task Free_text_is_in_nothing_the_app_sends()
  {
    var ok = RecordLogLinesTests.Calls.Select(x => $"/record/{x[0]}")
      .Concat(new[] { "transfer", "refund", "intent", "refund lookup", "balances" }.Select(x => $"/gateway/{x}"))
      .Concat(new[] { "balances", "payments", "fees", "storage", "database", "argument", "several" }.Select(x => $"/service/{x}"))
      .Concat(["/sql", "/ping/field-id", "/moved"]).ToArray();
    var failed = new[] { "/fail/in", "/fail/unhandled", "/fail/out", "/fail/mail" };
    const string query = "?q=field-query&name=field-name";

    // Run itself looks for the free text
    var sent = await Run([.. ok.Select(x => (x + query, HttpStatusCode.OK)), .. failed.Select(x => (x + query, HttpStatusCode.InternalServerError))]);

    var logs = sent.Collector.Single(x => x.Key.Contains(".logs.")).Value;
    logs.Split("/fail/out").Should().HaveCount(2, "the route of the request line");
    logs.Split("{Method} {Route} {Status} {Ms}ms").Should().HaveCount(ok.Length + failed.Length + 1);
    logs.Should().ContainAll("Creating Booking", "Creating Passenger", "Updating User", "Searching for User", "Creating Withdrawal", "Failed to create transfer", "Failed to send email",
      "validation_failed", "22222222-2222-2222-2222-222222222222", "   at App.Modules.Bookings.Data.BookingRepository");
    sent.Spans.Count(x => x.Kind == ActivityKind.Server && x.GetTagItem("http.route") != null).Should().BeGreaterThanOrEqualTo(ok.Length + failed.Length);
  }

  // The same request with and without the policy: what the first sends shows that the check of Run can see it.
  [Fact]
  public async Task Free_text_is_sent_without_the_policy_and_not_with_it()
  {
    var call = ("/free/field-id?q=field-query", HttpStatusCode.OK);

    var open = await Run([call, ("/moved", HttpStatusCode.OK), ("/nowhere/field-path", HttpStatusCode.NotFound)], policy: false);
    HasNumber(open.Bytes).Should().BeTrue();
    open.Collector.Single(x => x.Key.Contains(".metrics.")).Value.Should().Contain("field-redirect");
    open.Collector.Single(x => x.Key.Contains(".logs.")).Value.Should().ContainAll("field-id", "field-user", "field-listed", "field-error", "field-inner",
      "field-scope", "field-scope-id", "field-scope-error", "field-unlisted", "field-record", "field-array", "field-object", "field-joined", "field-formatted", "field-query", "field-path");
    open.Collector.Single(x => x.Key.Contains(".trace.")).Value.Should().ContainAll("field-tag", "field-event", "field-link", "field-status", "field-state", "field-agent", "field-path", "field-id");

    var sent = await Run([call, ("/moved", HttpStatusCode.OK), ("/nowhere/field-path", HttpStatusCode.NotFound)]);
    sent.Collector.Single(x => x.Key.Contains(".metrics.")).Value.Should().ContainAll("http.client.request.duration", "http.route", "/free/{id}");
    sent.Collector.Single(x => x.Key.Contains(".logs.")).Value.Should().Contain("{Method} {Route} {Status} {Ms}ms").And.Contain("(no route)").And.Contain(ExportPolicy.NoText);
  }

  // the events the SQL client writes, without a server
  [Fact]
  public async Task A_failed_sql_command_is_a_span_with_an_error_status_alone()
  {
    var sent = await Run("/sql");

    var span = sent.Spans.Single(x => x.GetTagItem("db.system") != null);
    span.Status.Should().Be(ActivityStatusCode.Error);
    span.StatusDescription.Should().BeNull();
    span.Events.Should().BeEmpty();
  }

  // A message of an error is not an argument of a line: pass the error itself, first.
  [Fact]
  public void No_line_is_given_the_message_of_an_error()
  {
    var files = new[] { "App", "Domain" }.SelectMany(x => Directory.EnumerateFiles(Path.Combine(Root(), x), "*.cs", SearchOption.AllDirectories))
      .Where(x => !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")).ToArray();
    files.Should().HaveCountGreaterThan(300);
    files.SelectMany(x => LinesWithMessage(File.ReadAllText(x)).Select(y => $"{Path.GetFileName(x)}: {y}")).Should().BeEmpty();

    LinesWithMessage("logger.LogError(e, \"Failed (once): {Message}\", Id(1), e.Message);").Should().ContainSingle();
    LinesWithMessage("logger.BeginScope(\"x {Cause}\", r.FailureOrDefault()?.Message);").Should().ContainSingle();
    LinesWithMessage("logger.LogError(e, \"Failed '{MessageId}'\", mail.MessageId); x = e.Message;").Should().BeEmpty();
  }

  private static IEnumerable<string> LinesWithMessage(string source) =>
    Regex.Matches(source, @"\.(Log(Trace|Debug|Information|Warning|Error|Critical)|BeginScope)\((?>[^()""]+|""(\\.|[^""\\])*""|\((?<d>)|\)(?<-d>))*(?(d)(?!))\)")
      .Select(x => x.Value).Where(x => Regex.IsMatch(x, @"\.Message\b"));

  [Fact]
  public async Task The_metrics_keep_their_names()
  {
    var sent = await Run();

    sent.Metrics.Should().Contain([
      "http.client.active_requests",
      "http.client.open_connections",
      "http.client.request.duration",
      "http.client.request.time_in_queue",
      "http.server.active_requests",
      "http.server.request.duration",
      "process.cpu.time",
      "process.memory.usage",
      "process.runtime.dotnet.gc.collections.count",
    ]);
  }
}
