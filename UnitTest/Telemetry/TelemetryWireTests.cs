using System.Collections.Concurrent;
using System.Diagnostics;
using App.StartUp.Options.Logging;
using App.StartUp.Options.Metrics;
using App.StartUp.Options.Traces;
using App.StartUp.Services;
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

  private sealed record Sent(Activity[] Spans, string[] Metrics, IReadOnlyDictionary<string, long> Collector);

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

  private static async Task<Sent> Run()
  {
    var received = new ConcurrentDictionary<string, long>();
    await using var collector = await Listen(HttpProtocols.Http2, _ => { }, app => app.MapPost("/{service}/Export", async (string service, HttpContext ctx) =>
    {
      using var body = new MemoryStream();
      await ctx.Request.Body.CopyToAsync(body);
      received.AddOrUpdate(service, body.Length, (_, x) => x + body.Length);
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
      b.Services.AddOpenTelemetry()
        .AddMetricService(new Monitor<MetricOption>(metric), "test.meter")
        .AddTraceService(new Monitor<TraceOption>(trace))
        .WithTracing(x => x.AddProcessor(new SimpleActivityExportProcessor(spans)))
        .WithMetrics(x => x.AddReader(new BaseExportingMetricReader(metrics)));
    }, app => app.MapGet("/ping/{id}", async (string id, IHttpClientFactory f, ILogger<TelemetryWireTests> logger) =>
    {
      logger.LogInformation("ping");
      return await f.CreateClient("up").GetStringAsync($"{Url(upstream)}/data?page=2&size=10");
    })))
    {
      // suppressed, so the call of the test itself is not a span
      using (SuppressInstrumentationScope.Begin())
      using (var client = new HttpClient())
        (await client.GetStringAsync($"{Url(app)}/ping/7?page=2&size=10")).Should().Be("ok");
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
    sent.Collector.Values.Should().OnlyContain(x => x > 5);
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
