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
    var statuses = new List<string>();
    Describe(error, frames, statuses);

    var all = new List<KeyValuePair<string, object?>> { new(Type, error.GetType().Name), new(Frames, frames.ToString()) };
    if (statuses.Count > 0) all.Add(new(Status, string.Join(", ", statuses.Distinct())));
    return [.. all];
  }

  private static void Describe(Exception error, StringBuilder frames, List<string> statuses)
  {
    if (frames.Length > 0) frames.Append("\n ---> ");
    frames.Append(error.GetType().FullName);
    if (StatusOf(error) is { } status)
    {
      frames.Append(" (").Append(status).Append(')');
      statuses.Add(status);
    }

    if (error.StackTrace is { } trace) frames.Append('\n').Append(trace);

    // an aggregate has several causes, every other error at most one
    if (error is AggregateException several)
      foreach (var cause in several.InnerExceptions) Describe(cause, frames, statuses);
    else if (error.InnerException is { } inner)
      Describe(inner, frames, statuses);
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
    if (data.Attributes is { } given && given.Any(x => x.Value is Exception))
    {
      data.Attributes = [.. given.Select(x => x.Value is Exception e ? new(x.Key, e.GetType().Name) : x)];
      // the rendered text holds the error too: the template goes out in its place
      data.FormattedMessage = given.FirstOrDefault(x => x.Key == "{OriginalFormat}").Value as string;
    }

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
