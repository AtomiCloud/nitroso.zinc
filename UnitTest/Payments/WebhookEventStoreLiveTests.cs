using System.Text;
using App.Modules.Payments.Airwallex;
using Microsoft.EntityFrameworkCore;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

// Real-Postgres tests of the webhook event-id fence (opt-in: ZINC_TEST_POSTGRES_BIN).
public class WebhookEventStoreLiveTests
{
  [PaymentRacePostgresFact]
  public async Task Concurrent_claims_of_one_event_id_let_exactly_one_delivery_through()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var claims = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
      {
        await gate.Task;
        await using var db = PaymentRepositoryRaceTests.Ctx(o);
        return await new WebhookEventStore(db).Claim("evt-race", "payment_intent.succeeded");
      })).ToArray();
      gate.SetResult();
      var results = await Task.WhenAll(claims);

      results.Count(r => r == WebhookClaim.Fresh).Should().Be(1);
      results.Count(r => r == WebhookClaim.InProgress).Should().Be(11);
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_processed_event_is_a_duplicate_a_failed_one_is_reclaimable_and_a_dead_lease_expires()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      async Task<WebhookClaim> Claim(string id) { await using var db = PaymentRepositoryRaceTests.Ctx(o); return await new WebhookEventStore(db).Claim(id, "n"); }
      async Task Do(Func<WebhookEventStore, Task> f) { await using var db = PaymentRepositoryRaceTests.Ctx(o); await f(new WebhookEventStore(db)); }

      (await Claim("a")).Should().Be(WebhookClaim.Fresh);
      await Do(s => s.Complete("a"));
      (await Claim("a")).Should().Be(WebhookClaim.Duplicate);
      await Do(s => s.Fail("a")); // a late Fail can never un-spend a processed id
      (await Claim("a")).Should().Be(WebhookClaim.Duplicate);

      (await Claim("b")).Should().Be(WebhookClaim.Fresh);
      await Do(s => s.Fail("b"));
      (await Claim("b")).Should().Be(WebhookClaim.Fresh, "a failed handling is retryable");
      (await Claim("b")).Should().Be(WebhookClaim.InProgress);

      await using (var db = PaymentRepositoryRaceTests.Ctx(o))
      {
        var old = DateTime.UtcNow - WebhookEventStore.Lease - TimeSpan.FromMinutes(1);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WebhookEvents\" SET \"UpdatedAt\" = {old} WHERE \"EventId\" = 'b'");
      }
      (await Claim("b")).Should().Be(WebhookClaim.Fresh, "a claim whose handler died is taken over after the lease");
    });
  }

  [PaymentRacePostgresFact]
  public async Task Simultaneous_identical_deliveries_of_a_success_event_credit_the_wallet_once()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var tasks = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
      {
        await gate.Task;
        return await WebhookRig.DeliverRaw(o, WebhookRig.SucceededJson(id, "evt-same"));
      })).ToArray();
      gate.SetResult();
      await Task.WhenAll(tasks);

      // a late redelivery after everything settled is a clean duplicate
      (await WebhookRig.DeliverRaw(o, WebhookRig.SucceededJson(id, "evt-same"))).IsSuccess().Should().BeTrue();

      await using var c = PaymentRepositoryRaceTests.Ctx(o);
      (await c.Transactions.CountAsync(t => t.PaymentId == id)).Should().Be(1);
      (await c.PaymentCredits.CountAsync(x => x.PaymentId == id)).Should().Be(1);
      (await c.WalletLots.CountAsync(l => l.PaymentId == id)).Should().Be(1);
      (await c.WebhookEvents.SingleAsync(e => e.EventId == "evt-same")).State.Should().Be(1);
      (await c.Payments.Where(x => x.Id == id).Select(x => x.Wallet.Usable).SingleAsync()).Should().Be(40m);
    });
  }
}
