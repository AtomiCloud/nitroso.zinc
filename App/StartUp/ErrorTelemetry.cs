using System.Diagnostics;
using System.Net.Mail;
using System.Text;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace App.StartUp;

// An exported error is its type, its status and the frames it passed. The message is free text that others write (a
// server's answer, a parser's input), so it stays in the local console.
public static class ErrorTelemetry
{
  private const string Type = "exception.type";
  private const string Status = "exception.status";
  private const string Frames = "exception.stacktrace";

  public static KeyValuePair<string, object?>[] Attributes(Exception error)
  {
    var frames = new StringBuilder();
    string? status = null;
    for (var e = error; e != null; e = e.InnerException)
    {
      if (frames.Length > 0) frames.Append("\n ---> ");
      frames.Append(e.GetType().FullName);
      if (StatusOf(e) is { } s)
      {
        frames.Append(" (").Append(s).Append(')');
        status ??= s;
      }

      if (e.StackTrace is { } trace) frames.Append('\n').Append(trace);
    }

    var all = new List<KeyValuePair<string, object?>> { new(Type, error.GetType().Name), new(Frames, frames.ToString()) };
    if (status != null) all.Add(new(Status, status));
    return [.. all];
  }

  public static void AddError(this Activity activity, Exception error) =>
    activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection(Attributes(error))));

  private static string? StatusOf(Exception error) => error switch
  {
    SmtpException smtp => smtp.StatusCode.ToString(),
    PostgresException sql => sql.SqlState,
    HttpRequestException { StatusCode: { } code } => ((int)code).ToString(),
    _ => null,
  };
}

// Runs before the exporters: they send what it leaves on the record.
public class ErrorLogProcessor : BaseProcessor<LogRecord>
{
  public override void OnEnd(LogRecord data)
  {
    if (data.Exception is not { } error) return;
    data.Exception = null;
    data.Attributes = [.. data.Attributes ?? [], .. ErrorTelemetry.Attributes(error)];
  }
}

// Some instrumentations put the message of an exception in the status of the span.
public class ErrorSpanProcessor : BaseProcessor<Activity>
{
  public override void OnEnd(Activity data)
  {
    if (data.StatusDescription != null) data.SetStatus(data.Status);
    if (data.GetTagItem("otel.status_description") != null) data.SetTag("otel.status_description", null);
  }
}
