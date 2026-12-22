using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

namespace Domain.Withdrawal;

// PayNowable: the PayNow rail of that piece covers this part (PayNowAmount), so "add your PayNow details" really releases it
public record RemakeRemainderPart(Guid LotId, decimal Amount, string Reason, bool PayNowable);

public record RemakeChain(decimal CardAmount, IReadOnlyList<RemakeRemainderPart> Remainder);

// The pure rule that decides how much of ONE withdrawal's money the "card" source may take.
//
// The card source allocates oldest card piece first over the WHOLE wallet. A re-made withdrawal must
// only ever take the money of the withdrawal it replaces (its reserved slices), so the card amount is
// the longest oldest-first run of card pieces that stays inside those slices:
//   - a card piece holding none of this withdrawal's money ends the run (taking more would draw money
//     the customer did not ask for);
//   - a piece holding more card money than this withdrawal's share of it ends the run after that share;
//   - per piece it takes at most min(slice, the piece's card part): the card part already carries the
//     177-day window, the refund room and the funding checks of WithdrawalQuoter;
//   - the total never exceeds the original amount.
// What the run does not take stays in the wallet, each part with the reason its piece gives.
public static class RemakeSplit
{
  public static RemakeChain Chain(IEnumerable<WithdrawablePiece> pieces, IReadOnlyList<LotSlice> slices, decimal original)
  {
    var all = pieces.ToArray();
    var slice = slices.GroupBy(s => s.LotId).ToDictionary(g => g.Key, g => g.Sum(s => s.Amount));
    var taken = new Dictionary<Guid, decimal>();
    var left = original;
    foreach (var p in all.Where(p => p.Available > 0m && p.CardAmount > 0m && p.CardSourceKey != null)
      .OrderBy(p => p.CreatedAt).ThenBy(p => p.LotId))
    {
      if (left <= 0m) break;
      var mine = slice.GetValueOrDefault(p.LotId);
      if (mine <= 0m) break;
      var take = Math.Min(Math.Min(mine, p.CardAmount), left);
      if (take <= 0m) break;
      taken[p.LotId] = take;
      left -= take;
      // this piece holds more card money than the withdrawal's share of it: the next piece cannot
      // be reached without taking the rest of this one first
      if (take < p.CardAmount) break;
    }

    var byLot = all.ToDictionary(p => p.LotId);
    var rest = new List<RemakeRemainderPart>();
    foreach (var (lot, mine) in slice.OrderBy(x => x.Key))
    {
      var left1 = mine - taken.GetValueOrDefault(lot);
      if (left1 <= 0m) continue;
      string reason;
      if (!byLot.TryGetValue(lot, out var p) || p.Available <= 0m) reason = RemakeReasons.NotWithdrawable;
      else if (p.CardAmount < mine) reason = p.PayNowReason ?? p.BlockedReason ?? RemakeReasons.NotOnCardRail;
      else reason = RemakeReasons.OtherCardMoneyFirst;
      // decided by RAIL, never by reason: only money the PayNow rail of its piece holds can be released by PayNow details
      var payNowable = byLot.TryGetValue(lot, out var q) && q.Available > 0m && q.PayNowAmount >= left1;
      rest.Add(new RemakeRemainderPart(lot, left1, reason, payNowable));
    }
    return new RemakeChain(taken.Values.Sum(), rest);
  }
}
