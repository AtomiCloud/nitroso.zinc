using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using App.StartUp;
using App.StartUp.Options.Logging;
using App.StartUp.Options.Metrics;
using App.StartUp.Options.Traces;
using App.StartUp.Services;
using App.StartUp.Smtp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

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

  private sealed record Sent(Activity[] Spans, string[] Metrics, IReadOnlyDictionary<string, string> Collector);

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

  private static async Task<Sent> Run(string path = "/ping/7?page=2&size=10", HttpStatusCode expected = HttpStatusCode.OK)
  {
    var received = new ConcurrentDictionary<string, string>();
    await using var collector = await Listen(HttpProtocols.Http2, _ => { }, app => app.MapPost("/{service}/Export", async (string service, HttpContext ctx) =>
    {
      using var body = new MemoryStream();
      await ctx.Request.Body.CopyToAsync(body);
      var text = Encoding.UTF8.GetString(body.ToArray());
      received.AddOrUpdate(service, text, (_, x) => x + text);
      ctx.Response.ContentType = "application/grpc";
      await ctx.Response.Body.WriteAsync(new byte[5]);
      ctx.Response.AppendTrailer("grpc-status", "0");
    }));
    await using var upstream = await Listen(HttpProtocols.Http1, _ => { }, app => app.MapGet("/data", () => "ok"));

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
        SqlClient = new() { Enabled = true },
        EFCore = new() { Enabled = true },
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
      b.Logging.AddOpenTelemetry(o => o.AddLogsService(new Monitor<LogsOption>(log)));
      b.Services.AddHttpClient("up");
      b.Services.AddHttpClient("down").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
      {
        ConnectCallback = (_, _) => throw new IOException("field-note"),
      });
      b.Services.AddProblemDetails();
      b.Services.AddOpenTelemetry()
        .AddMetricService(new Monitor<MetricOption>(metric), "test.meter")
        .AddTraceService(new Monitor<TraceOption>(trace))
        .WithTracing(x => x.AddProcessor(new SimpleActivityExportProcessor(spans)))
        .WithMetrics(x => x.AddReader(new BaseExportingMetricReader(metrics)));
    }, app =>
    {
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
      app.MapGet("/ping/{id}", async (string id, IHttpClientFactory f, ILogger<TelemetryWireTests> logger) =>
    {
      logger.LogInformation("ping");
      return await f.CreateClient("up").GetStringAsync($"{Url(upstream)}/data?page=2&size=10");
    });
    }))
    {
      // suppressed, so the call of the test itself is not a span
      using (SuppressInstrumentationScope.Begin())
      using (var client = new HttpClient())
        (await client.GetAsync($"{Url(app)}{path}")).StatusCode.Should().Be(expected);
      await app.StopAsync();
      app.Services.GetRequiredService<TracerProvider>().ForceFlush(10000).Should().BeTrue();
      app.Services.GetRequiredService<MeterProvider>().ForceFlush(10000).Should().BeTrue();
      app.Services.GetRequiredService<LoggerProvider>().ForceFlush(10000).Should().BeTrue();
    }

    return new Sent([.. spans.Spans], [.. metrics.Names.Keys.Order(StringComparer.Ordinal)], received);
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
      "Client GET [http.request.method,http.response.status_code,network.protocol.version,server.address,server.port,url.full]",
      "Server GET /ping/{id} [http.request.method,http.response.status_code,http.route,network.protocol.version,server.address,server.port,url.path,url.query,url.scheme]");

    own.Single(x => x.Kind == ActivityKind.Server).GetTagItem("url.query").Should().Be("?page=Redacted&size=Redacted");
    own.Single(x => x.Kind == ActivityKind.Client).GetTagItem("url.full").As<string>().Should().EndWith("/data?page=Redacted&size=Redacted");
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
        text.Should().Contain(type).And.Contain(detail).And.Contain("   at ");
      foreach (var field in new[] { "field-title", "field-note", "field-mail" })
        text.Should().NotContain(field);
    }
  }

  [Fact]
  public void A_span_status_is_sent_without_its_description()
  {
    using var span = new Activity("work").Start();
    span.SetStatus(ActivityStatusCode.Error, "field-note").SetTag("otel.status_description", "field-note");
    span.Stop();

    using var processor = new ErrorSpanProcessor();
    processor.OnEnd(span);

    span.Status.Should().Be(ActivityStatusCode.Error);
    span.StatusDescription.Should().BeNull();
    span.TagObjects.Should().BeEmpty();
  }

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
