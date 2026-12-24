using System.Diagnostics;
using System.Net.Mail;
using System.Text;
using Npgsql;

namespace App.StartUp;

// An exported error is its type, its status and the methods of the app it passed. The message is free text that others
// write (a server's answer, a parser's input), so it stays in the local console.
public static class ErrorTelemetry
{
  private const string Type = "exception.type";
  private const string Status = "exception.status";
  private const string Frames = "exception.stacktrace";
  private const int MostErrors = 10;
  private const int MostFrames = 20;

  private static readonly Lazy<HashSet<string>> SqlStates = new(() =>
    [.. typeof(PostgresErrorCodes).GetFields().Where(x => x.IsLiteral).Select(x => x.GetRawConstantValue()).OfType<string>()]);

  public static KeyValuePair<string, object?>[] Attributes(Exception error)
  {
    var frames = new StringBuilder();
    var statuses = new List<string>();
    var left = MostErrors;
    Describe(error, frames, statuses, ref left);

    var all = new List<KeyValuePair<string, object?>> { new(Type, error.GetType().Name), new(Frames, frames.ToString()) };
    if (statuses.Count > 0) all.Add(new(Status, string.Join(", ", statuses.Distinct())));
    return [.. all];
  }

  private static void Describe(Exception error, StringBuilder frames, List<string> statuses, ref int left)
  {
    if (left-- <= 0) return;
    if (frames.Length > 0) frames.Append("\n ---> ");
    frames.Append(error.GetType().FullName);
    if (StatusOf(error) is { } status)
    {
      frames.Append(" (").Append(status).Append(')');
      statuses.Add(status);
    }

    // from the recorded frames: Exception.StackTrace is a text that an error can choose
    foreach (var frame in new StackTrace(error, true).GetFrames()
               .Where(x => x.GetMethod()?.DeclaringType is { } type && ExportPolicy.IsOwnCode(type.Assembly)).Take(MostFrames))
      frames.Append("\n   at ").Append(frame.GetMethod()!.DeclaringType!.FullName).Append('.').Append(frame.GetMethod()!.Name)
        .Append(':').Append(frame.GetFileLineNumber());

    // an aggregate has several causes, every other error at most one
    if (error is AggregateException several)
      foreach (var cause in several.InnerExceptions) Describe(cause, frames, statuses, ref left);
    else if (error.InnerException is { } inner)
      Describe(inner, frames, statuses, ref left);
  }

  public static void AddError(this Activity activity, Exception error)
  {
    activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection(Attributes(error))));
    activity.SetCustomProperty(nameof(ErrorTelemetry), Count(activity) + 1);
  }

  // how many events on the span are from AddError
  public static int Count(Activity activity) => activity.GetCustomProperty(nameof(ErrorTelemetry)) as int? ?? 0;

  private static string? StatusOf(Exception error) => error switch
  {
    SmtpException smtp when Enum.IsDefined(smtp.StatusCode) => smtp.StatusCode.ToString(),
    PostgresException sql when SqlStates.Value.Contains(sql.SqlState) => sql.SqlState,
    HttpRequestException { StatusCode: { } code } when (int)code is >= 100 and <= 599 => ((int)code).ToString(),
    _ => null,
  };
}
