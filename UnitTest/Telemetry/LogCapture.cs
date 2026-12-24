using Microsoft.Extensions.Logging;

namespace UnitTest.Telemetry;

// Every line written through it: the message, each argument, the scopes and the exception.
public class LogCapture : ILoggerProvider, ISupportExternalScope
{
  private readonly List<(LogLevel Level, string Category, string Text)> lines = [];
  private IExternalScopeProvider? scopes;

  public (LogLevel Level, string Category, string Text)[] Lines
  {
    get { lock (this.lines) return [.. this.lines]; }
  }

  public ILogger CreateLogger(string categoryName) => new Writer(this, categoryName);

  public void SetScopeProvider(IExternalScopeProvider scopeProvider) => this.scopes = scopeProvider;

  public void Dispose() => GC.SuppressFinalize(this);

  private static string Flat(object? state) => state is IEnumerable<KeyValuePair<string, object?>> pairs
    ? string.Join(" ", pairs.Select(x => $"{x.Key}={x.Value}"))
    : $"{state}";

  private sealed class Writer(LogCapture owner, string category) : ILogger
  {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
      Func<TState, Exception?, string> formatter)
    {
      var text = $"{formatter(state, exception)} | {Flat(state)} | {exception}";
      owner.scopes?.ForEachScope((scope, _) => text += $" | {Flat(scope)}", state);
      lock (owner.lines) owner.lines.Add((logLevel, category, text));
    }
  }
}
