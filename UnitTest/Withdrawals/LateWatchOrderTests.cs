using App.Modules.Withdrawals.Data;

namespace UnitTest.Withdrawals;

// Round 3 (D): the watch's persistent least-recently-looked-at-first order, as a pure function (no database, no clock)
public class LateWatchOrderTests
{
  [Fact]
  public void Never_looked_at_goes_first_then_the_oldest_stamp_then_the_newest_arrival_then_the_id()
  {
    var a = Guid.Parse("00000000-0000-0000-0000-00000000000a"); var b = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    var c = Guid.Parse("00000000-0000-0000-0000-00000000000c"); var d = Guid.Parse("00000000-0000-0000-0000-00000000000d");
    var t = new DateTime(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
    var picked = LateSettlementWatchRepository.Select(
      [(a, t), (b, t), (c, t.AddHours(1)), (d, t)],
      new Dictionary<Guid, DateTime?> { [a] = t.AddHours(5), [b] = t.AddHours(2) }, 3);
    picked.Should().Equal(c, d, b);
  }

  [Fact]
  public void The_same_id_listed_by_two_groups_takes_one_place()
  {
    var a = Guid.NewGuid(); var t = DateTime.UtcNow;
    LateSettlementWatchRepository.Select([(a, t), (a, t.AddMinutes(1))], new Dictionary<Guid, DateTime?>(), 5).Should().Equal(a);
  }

  // N eligible > the cap, membership changing between runs: every id is looked at again within ceil(N / (cap - arrivals)) runs
  [Theory]
  [InlineData(250, 100, 10)]
  [InlineData(500, 100, 0)]
  [InlineData(120, 100, 20)]
  public void Every_eligible_id_is_reached_within_the_bound_while_ids_come_and_go(int total, int cap, int churn)
  {
    var bound = (int)Math.Ceiling(total / (double)(cap - churn));
    var rng = new Random(2026);
    var members = Enumerable.Range(0, total).Select(_ => Guid.NewGuid()).ToList();
    var arrived = members.ToDictionary(x => x, _ => 0);
    var stamp = new Dictionary<Guid, DateTime?>();
    var stampTick = new Dictionary<Guid, int>();
    var start = new DateTime(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
    for (var tick = 1; tick <= 40; tick++)
    {
      var picked = LateSettlementWatchRepository.Select(members.Select(m => (m, start)), stamp, cap);
      picked.Should().HaveCount(Math.Min(cap, members.Count)).And.OnlyHaveUniqueItems();
      foreach (var id in picked) { stamp[id] = start.AddHours(tick); stampTick[id] = tick; }
      foreach (var id in members)
        (tick - stampTick.GetValueOrDefault(id, arrived[id])).Should().BeLessThanOrEqualTo(bound, $"tick {tick}: an id is never left unlooked-at for more than {bound} runs");
      // membership changes between runs: some leave, new ones arrive
      for (var i = 0; i < churn; i++)
      {
        members.RemoveAt(rng.Next(members.Count));
        var fresh = Guid.NewGuid(); members.Add(fresh); arrived[fresh] = tick;
      }
    }
  }
}
