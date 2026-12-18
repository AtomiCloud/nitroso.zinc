using App.StartUp.Database;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Payments.Airwallex;

public enum WebhookClaim
{
  // first time (or a retryable failure / expired lease): process it
  Fresh,

  // already handled successfully: drop the replay (acknowledge, do nothing)
  Duplicate,

  // another delivery of the same event is being handled right now
  InProgress,
}

// Persists unique webhook event ids so an exact replay of a handled event is
// dropped idempotently. Claim -> (handle) -> Complete | Fail.
public interface IWebhookEventStore
{
  Task<WebhookClaim> Claim(string eventId, string name);

  Task Complete(string eventId);

  // handling failed: allow the gateway's redelivery to run it again
  Task Fail(string eventId);
}

public class WebhookEventStore(MainDbContext db) : IWebhookEventStore
{
  private const short Processing = 0;
  private const short Processed = 1;
  private const short Failed = 2;

  // a Processing claim older than this is presumed dead (crash mid-handling)
  public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

  public async Task<WebhookClaim> Claim(string eventId, string name)
  {
    var now = DateTime.UtcNow;
    var shortName = name.Length > 128 ? name[..128] : name;
    var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
      $"INSERT INTO \"WebhookEvents\" (\"EventId\", \"Name\", \"ReceivedAt\", \"UpdatedAt\", \"State\") VALUES ({eventId}, {shortName}, {now}, {now}, {Processing}) ON CONFLICT (\"EventId\") DO NOTHING"
    );
    if (inserted == 1)
      return WebhookClaim.Fresh;

    var expired = now - Lease;
    var reclaimed = await db.Database.ExecuteSqlInterpolatedAsync(
      $"UPDATE \"WebhookEvents\" SET \"State\" = {Processing}, \"UpdatedAt\" = {now} WHERE \"EventId\" = {eventId} AND (\"State\" = {Failed} OR (\"State\" = {Processing} AND \"UpdatedAt\" < {expired}))"
    );
    if (reclaimed == 1)
      return WebhookClaim.Fresh;

    var state = await db
      .WebhookEvents.AsNoTracking()
      .Where(x => x.EventId == eventId)
      .Select(x => (short?)x.State)
      .SingleOrDefaultAsync();
    return state == Processed ? WebhookClaim.Duplicate : WebhookClaim.InProgress;
  }

  public Task Complete(string eventId) => Set(eventId, Processed);

  public Task Fail(string eventId) => Set(eventId, Failed);

  private async Task Set(string eventId, short state)
  {
    var now = DateTime.UtcNow;
    await db.Database.ExecuteSqlInterpolatedAsync(
      $"UPDATE \"WebhookEvents\" SET \"State\" = {state}, \"UpdatedAt\" = {now} WHERE \"EventId\" = {eventId} AND \"State\" <> {Processed}"
    );
  }
}
