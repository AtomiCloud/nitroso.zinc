using App.Modules.Withdrawals.Data;
using App.Modules.Withdrawals;

namespace UnitTest.Withdrawals;

public class Rr156WatchSelectionTests
{
  [Theory]
  [InlineData(80)]
  [InlineData(200)]
  public void Watch_selection_covers_a_stable_eligible_group_at_the_worker_cadence(int groupCount)
  {
    var cap = LateSettlementWatchWorker.MaxPerRun;
    var recent = Enumerable.Range(0, cap).Select(_ => Guid.NewGuid()).ToList();
    var group = Enumerable.Range(0, groupCount).Select(_ => Guid.NewGuid()).ToList();
    var checkedIds = new HashSet<Guid>();
    var start = DateTime.UnixEpoch;
    for (var i = 0; i < 56; i++)
    {
      var now = start + LateSettlementWatchWorker.BaseInterval * i;
      var page = LateSettlementWatchRepository.Rotate(group, cap, now);
      checkedIds.UnionWith(LateSettlementWatchRepository.Pick(recent, [page], cap));
    }
    Assert.Equal(group.Count, group.Count(checkedIds.Contains));
  }
}
