using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;

namespace App.StartUp;

// What the app writes to its logs about requests: ONE short line per request (method, route template, status,
// milliseconds). The framework's own per-request lines stay at Warning and up, in code, for every log provider and
// whatever the log level settings say.
public static class RequestLogging
{
  public const string Category = "App.Request";

  public static readonly string[] Quiet =
  [
    "Microsoft.AspNetCore.Hosting.Diagnostics",
    "System.Net.Http.HttpClient",
    "Microsoft.AspNetCore.Routing",
    "Microsoft.AspNetCore.Mvc.ModelBinding",
    "Microsoft.AspNetCore.Http.Result",
    "Microsoft.AspNetCore.Server.Kestrel",
  ];

  public static ILoggingBuilder AddRequestLogPolicy(this ILoggingBuilder builder)
  {
    // runs after the rules of the settings files and the environment are read (also on a reload)
    builder.Services.PostConfigure<LoggerFilterOptions>(Apply);
    return builder;
  }

  public static void Apply(LoggerFilterOptions options)
  {
    // the longest matching category wins, so a rule for a quiet category or one below it goes
    foreach (var rule in options.Rules.Where(IsQuiet).ToList())
      options.Rules.Remove(rule);

    // a rule that names a provider wins over one that does not, so each named provider gets its own
    var providers = options.Rules.Select(x => x.ProviderName).Append(null).Distinct().ToList();
    foreach (var provider in providers)
      foreach (var category in Quiet)
        options.Rules.Add(new LoggerFilterRule(provider, category, LogLevel.Warning, null));
  }

  private static bool IsQuiet(LoggerFilterRule rule) =>
    rule.CategoryName is { } name
    && Quiet.Any(x => name.Trim('*').StartsWith(x, StringComparison.OrdinalIgnoreCase));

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
          context.Request.Method,
          (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "(no route)",
          context.Response.StatusCode,
          (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds
        );
      }
    });
}
