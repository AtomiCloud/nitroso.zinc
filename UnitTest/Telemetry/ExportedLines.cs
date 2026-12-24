using App.StartUp;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace UnitTest.Telemetry;

// Loggers whose lines go through the export: what is here is what the collector gets.
public sealed class ExportedLines : IDisposable
{
  public sealed record Line(LogLevel Level, string? Category, string? Body, Dictionary<string, object?> Values)
  {
    public string? this[string name] => this.Values.TryGetValue(name, out var value) ? $"{value}" : null;
  }

  private sealed class Sink(List<Line> lines) : BaseExporter<LogRecord>
  {
    public override ExportResult Export(in Batch<LogRecord> batch)
    {
      foreach (var x in batch)
        lock (lines) lines.Add(new(x.LogLevel, x.CategoryName, x.Body, (x.Attributes ?? []).ToDictionary(y => y.Key.TrimStart('@'), y => y.Value)));
      return ExportResult.Success;
    }
  }

  private readonly List<Line> lines = [];

  public ILoggerFactory Factory { get; }

  public ExportedLines() => this.Factory = LoggerFactory.Create(x => x.SetMinimumLevel(LogLevel.Trace)
    .AddOpenTelemetry(o => o.AddProcessor(new LogExportProcessor()).AddProcessor(new SimpleLogRecordExportProcessor(new Sink(this.lines)))));

  public Line[] All
  {
    get { lock (this.lines) return [.. this.lines]; }
  }

  public ILogger<T> For<T>() => this.Factory.CreateLogger<T>();

  // the one line that starts like this
  public Line One(string start) => this.All.Should().ContainSingle(x => x.Body!.StartsWith(start, StringComparison.Ordinal), start).Subject;

  public void Dispose() => this.Factory.Dispose();
}
