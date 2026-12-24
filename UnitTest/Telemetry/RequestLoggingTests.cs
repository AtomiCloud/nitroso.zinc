using App.StartUp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace UnitTest.Telemetry;

// One short line per request, and the framework's per-request lines off for every provider, whatever the settings say.
[Collection("TelemetryAlone")]
public class RequestLoggingTests
{
  [ProviderAlias("OpenTelemetry")]
  private sealed class Named : LogCapture;

  private sealed class Unnamed : LogCapture;

  public static TheoryData<string, string> Settings
  {
    get
    {
      var data = new TheoryData<string, string>();
      foreach (var category in new[]
      {
        "Default", "Microsoft", "Microsoft.AspNetCore", "Microsoft.AspNetCore.Hosting.Diagnostics",
        "Microsoft.AspNetCore.Hosting.Diagnostics*", "*Microsoft.AspNetCore.Hosting.Diagnostics",
        "Microsoft.AspNetCore.Routing.EndpointMiddleware", "Microsoft*Hosting.Diagnostics", "*AspNetCore.Hosting.Diagnostics",
        "Microsoft.AspNetCore.HttpLogging.HttpLoggingMiddleware", "System.Net.Http.HttpClient", "System.Net.Http.HttpClient.up.LogicalHandler",
      })
      {
        data.Add("Logging:LogLevel:", category);
        data.Add("Logging:OpenTelemetry:LogLevel:", category);
      }
      return data;
    }
  }

  [Theory]
  [MemberData(nameof(Settings))]
  public async Task One_short_line_per_request_whatever_the_settings_say(string section, string category)
  {
    using var named = new Named();
    using var unnamed = new Unnamed();
    await Serve(named, unnamed, true, new() { ["Logging:LogLevel:Default"] = "Information", [section + category] = "Trace" });

    foreach (var sink in new LogCapture[] { named, unnamed })
    {
      sink.Lines.Where(x => x.Category == RequestLogging.Category).Select(x => System.Text.RegularExpressions.Regex.Replace(x.Text.Split(" | ")[0], "\\d+ms", "Nms"))
        .Should().Equal("GET /things/{id} 200 Nms", "GET /broken/{id} 500 Nms", "GET (no route) 404 Nms", "POST /things/{id} 200 Nms");
      sink.Lines.Where(x => x.Level < LogLevel.Warning && x.Category.StartsWith(RequestLogging.Quiet)).Should().BeEmpty();
      // not one line of the client factory, at any level
      sink.Lines.Where(x => x.Category.StartsWith("System.Net.Http.HttpClient")).Should().BeEmpty();
      sink.Lines.Where(x => x.Text.Contains("field-")).Should().BeEmpty();
    }
    // the rest of the app still logs
    named.Lines.Should().Contain(x => x.Category == "App.Thing" && x.Level == LogLevel.Information);
  }

  [Fact]
  public async Task Without_the_policy_the_framework_writes_its_own_lines()
  {
    using var named = new Named();
    using var unnamed = new Unnamed();
    await Serve(named, unnamed, false, new() { ["Logging:LogLevel:Default"] = "Information" });

    named.Lines.Should().Contain(x => x.Category == "Microsoft.AspNetCore.Hosting.Diagnostics" && x.Text.Contains("field-1"));
    named.Lines.Should().Contain(x => x.Category.StartsWith("System.Net.Http.HttpClient") && x.Text.Contains("field-3"));
    named.Lines.Should().Contain(x => x.Category.StartsWith("Microsoft.AspNetCore.HttpLogging") && x.Text.Contains("field-5"));
  }

  private static async Task Serve(LogCapture named, LogCapture unnamed, bool policy, Dictionary<string, string?> settings)
  {
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders().AddProvider(named).AddProvider(unnamed);
    if (policy) builder.Logging.AddRequestLogPolicy();
    // after the policy on purpose: the order must not matter
    builder.Configuration.AddInMemoryCollection(settings);
    builder.Services.AddHttpClient("up");
    builder.Services.AddProblemDetails();
    builder.Services.AddHttpLogging(x => x.LoggingFields = HttpLoggingFields.All);
    await using var app = builder.Build();
    if (policy) app.UseRequestLine();
    // at Information it writes the bodies
    app.UseHttpLogging();
    app.UseExceptionHandler();
    app.MapPost("/things/{id}", async (HttpRequest request) => (await new StreamReader(request.Body).ReadToEndAsync()).Length);
    app.MapGet("/things/{id}", async (string id, IHttpClientFactory f, ILoggerFactory l) =>
    {
      l.CreateLogger("App.Thing").LogInformation("thing");
      try { await f.CreateClient("up").GetAsync("http://127.0.0.1:1/data?q=field-3"); }
      catch (HttpRequestException) { }
      return "ok";
    });
    app.MapGet("/broken/{id}", string (string id) => throw new InvalidOperationException("broken"));
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var client = new HttpClient();
    foreach (var path in new[] { "things", "broken", "nothing" })
      using (await client.GetAsync($"{url}/{path}/7?q=field-1")) { }
    using (await client.PostAsync($"{url}/things/7", new StringContent("field-5"))) { }
    await app.StopAsync();
  }
}
