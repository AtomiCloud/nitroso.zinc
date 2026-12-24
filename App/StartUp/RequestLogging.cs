using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using OpenTelemetry.Logs;

namespace App.StartUp;

// What the app writes to its logs about requests: ONE short line per request (method, route template, status,
// milliseconds). The framework's own per-request lines stay at Warning and up, in code, for every log provider and
// whatever the log level settings say.
public static class RequestLogging
{
  public const string Category = "App.Request";

  // the whole framework: below Warning its lines hold addresses, headers, bound values and bodies
  public const string Quiet = "Microsoft.AspNetCore";

  private static readonly string[] Methods =
    [HttpMethods.Get, HttpMethods.Post, HttpMethods.Put, HttpMethods.Patch, HttpMethods.Delete, HttpMethods.Head, HttpMethods.Options];

  public static ILoggingBuilder AddRequestLogPolicy(this ILoggingBuilder builder)
  {
    // runs after the rules of the settings files and the environment are read (also on a reload)
    builder.Services.PostConfigure<LoggerFilterOptions>(Apply);
    // a scope cannot be cut down on the record, and the rendered text holds every value
    builder.Services.PostConfigure<OpenTelemetryLoggerOptions>(x =>
    {
      x.IncludeScopes = false;
      x.IncludeFormattedMessage = false;
    });
    // the lines and the scope of the client factory hold full addresses; the spans describe the calls
    builder.Services.ConfigureHttpClientDefaults(x => x.RemoveAllLoggers());
    return builder;
  }

  public static void Apply(LoggerFilterOptions options)
  {
    // the longest matching category wins, so a rule that could win over the one added below goes
    foreach (var rule in options.Rules.Where(CouldWin).ToList())
      options.Rules.Remove(rule);

    // a rule that names a provider wins over one that does not, so each named provider gets its own
    var providers = options.Rules.Select(x => x.ProviderName).Append(null).Distinct().ToList();
    foreach (var provider in providers)
      options.Rules.Add(new LoggerFilterRule(provider, Quiet, LogLevel.Warning, null));
  }

  private static bool CouldWin(LoggerFilterRule rule)
  {
    if (rule.CategoryName is not { } name) return false;
    if (name.StartsWith(Quiet, StringComparison.OrdinalIgnoreCase)) return true;
    // a wildcard stands for anything, so a long enough one can match a quiet category
    var star = name.IndexOf('*');
    return star >= 0 && name.Length > Quiet.Length && Quiet.StartsWith(name[..star], StringComparison.OrdinalIgnoreCase);
  }

  // before UseExceptionHandler, so the status is the one the client got
  public static IApplicationBuilder UseRequestLine(this IApplicationBuilder app) =>
    app.Use(async (context, next) =>
    {
      var start = Stopwatch.GetTimestamp();
      try
      {
        await next();
      }
      finally
      {
        // the exception handler clears the endpoint and keeps it in its feature
        var endpoint = context.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? context.GetEndpoint();
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(Category).LogInformation(
          "{Method} {Route} {Status} {Ms}ms",
          new Known(Methods.FirstOrDefault(x => HttpMethods.Equals(x, context.Request.Method)) ?? "OTHER"),
          new Known((endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "(no route)"),
          context.Response.StatusCode,
          (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds
        );
      }
    });
}
