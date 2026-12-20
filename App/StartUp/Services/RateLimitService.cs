using System.Globalization;
using System.Threading.RateLimiting;
using App.StartUp.Options;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace App.StartUp.Services;

// names used with [EnableRateLimiting(...)] on the customer money endpoints
public static class RateLimitPolicies
{
  // payment intent / withdrawal creation
  public const string Create = "customer-create";

  // quote / pieces / sources / refundable pool (they may sync the gateway)
  public const string Read = "customer-read";

  // Diagnosis is optional and must not crowd out money operations (two requests/user/minute/pod).
  public const string DepositDiagnosis = "deposit-diagnosis";
}

public static class RateLimitService
{
  // One fixed window per (policy, caller): the JWT subject, else the client address.
  public static IServiceCollection AddCustomerRateLimiter(this IServiceCollection services)
  {
    services.AddRateLimiter(o =>
    {
      o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
      o.AddPolicy(
        RateLimitPolicies.Create,
        ctx => Partition(ctx, RateLimitPolicies.Create, l => l.CreateRequestsPerMinute)
      );
      o.AddPolicy(
        RateLimitPolicies.Read,
        ctx => Partition(ctx, RateLimitPolicies.Read, l => l.ReadRequestsPerMinute)
      );
      o.AddPolicy(RateLimitPolicies.DepositDiagnosis, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
          $"deposit-diagnosis:{ctx.User.Identity?.Name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}",
          _ => new FixedWindowRateLimiterOptions
          {
            PermitLimit = 2, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true,
          }));
      o.OnRejected = async (context, ct) =>
      {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
          context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString(
            CultureInfo.InvariantCulture
          );
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(
          new
          {
            // `type` ends with the code, like every other problem (Argon reads the type suffix)
            type = "rate_limited",
            title = "Too Many Requests",
            status = StatusCodes.Status429TooManyRequests,
            code = "rate_limited",
            detail = "Too many requests. Please wait a moment and try again.",
          },
          ct
        );
      };
    });
    return services;
  }

  private static RateLimitPartition<string> Partition(
    HttpContext ctx,
    string policy,
    Func<CustomerLimitsOption, int> permits
  )
  {
    var caller =
      ctx.User.Identity?.Name ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
    var limit = permits(ctx.RequestServices.GetRequiredService<IOptionsMonitor<CustomerLimitsOption>>().CurrentValue);
    return RateLimitPartition.GetFixedWindowLimiter(
      $"{policy}:{caller}",
      _ => new FixedWindowRateLimiterOptions
      {
        PermitLimit = limit,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true,
      }
    );
  }
}
