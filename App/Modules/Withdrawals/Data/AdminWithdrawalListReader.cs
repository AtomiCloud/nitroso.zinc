using App.StartUp.Database;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// One card payment an old-style back-to-card withdrawal could be refunded to (database only: no gateway call)
public record PlannedCard(Guid PaymentId, DateTime TopUpAt, decimal Amount, string? Method, string? CardBrand, string? CardLast4);

// One row of the admin list: the withdrawal with its wallet, user, refunds and every leg (with the lots behind its slices)
public record AdminListRow(Withdrawal Withdrawal, IReadOnlyList<PlannedCard> Planned);

public record AdminListPage(int Total, IReadOnlyList<AdminListRow> Rows);

public interface IAdminWithdrawalListReader
{
  Task<AdminListPage> List(WithdrawalSearch search, string? text, int refundWindowDays, CancellationToken ct);
}

// The admin withdrawals list in a FIXED number of SQL commands, however many rows the page has (no per-row read):
//   1 count, 1 page (withdrawal + wallet + user + completer), 1 refunds, 1 legs (+ leg refund), 1 slices (+ lot)
//   and, only when the page holds a Pending old-style card refund, 2 more for ALL of those wallets together
//   (their captured payments in the refund window, the refunds already planned against them).
// Pending first and oldest first (the queue the owner works through), then the rest newest first.
// Read-only; nothing here calls the gateway, so the old-style card list is a database estimate of the plan Approve makes.
public class AdminWithdrawalListReader(MainDbContext db) : IAdminWithdrawalListReader
{
  private const string Gateway = "Airwallex";
  private const string CapturedStatus = "SUCCEEDED";
  private const int MaxText = 100;

  public async Task<AdminListPage> List(WithdrawalSearch search, string? text, int refundWindowDays, CancellationToken ct)
  {
    var query = WithdrawalRepository.Filter(db.Withdrawals.AsNoTracking(), search);
    query = this.Text(query, text);
    var total = await query.CountAsync(ct);
    var pending = (byte)WithdrawStatus.Pending;
    var data = await query
      .OrderBy(x => x.Status == pending ? 0 : 1)
      .ThenBy(x => x.Status == pending ? x.CreatedAt : (DateTime?)null)
      .ThenByDescending(x => x.CreatedAt)
      .ThenBy(x => x.Id)
      .Skip(search.Skip)
      .Take(search.Limit)
      .Include(x => x.Wallet).ThenInclude(x => x.User)
      .Include(x => x.Completer)
      .Include(x => x.Refunds)
      .Include(x => x.Legs).ThenInclude(x => x.Slices).ThenInclude(x => x.Lot)
      .Include(x => x.Legs).ThenInclude(x => x.Refund)
      .AsSplitQuery()
      .ToArrayAsync(ct);

    var withdrawals = data.Select(x => x.ToDomain()).ToArray();
    var planned = await this.Plan(withdrawals, refundWindowDays, ct);
    return new AdminListPage(
      total,
      withdrawals.Select(w => new AdminListRow(w, planned.TryGetValue(w.Principal.Id, out var p) ? p : [])).ToArray()
    );
  }

  // search box: the withdrawal id, the PayNow number, the payout confirmation, the amount, or the customer's username
  private IQueryable<WithdrawalData> Text(IQueryable<WithdrawalData> query, string? text)
  {
    var t = (text ?? string.Empty).Trim();
    if (t.Length == 0)
      return query;
    if (t.Length > MaxText)
      t = t[..MaxText];
    var like = "%" + t.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
    var amount = decimal.TryParse(t, global::System.Globalization.NumberStyles.Number, global::System.Globalization.CultureInfo.InvariantCulture, out var a) ? a : (decimal?)null;
    var id = Guid.TryParse(t, out var g) ? g : (Guid?)null;
    return query.Where(x =>
      (id != null && x.Id == id)
      || EF.Functions.ILike(x.PayNowNumber, like)
      || (x.ConfirmationNumber != null && EF.Functions.ILike(x.ConfirmationNumber, like))
      || (amount != null && x.Amount == amount)
      || EF.Functions.ILike(x.Wallet.User.Username, like)
    );
  }

  // Pending old-style back-to-card withdrawals: the card payments their wallet could be refunded to (captured, inside the
  // refund window, card payments only, minus the refunds zinc already planned), oldest first, filled up to the amount.
  private async Task<Dictionary<Guid, IReadOnlyList<PlannedCard>>> Plan(Withdrawal[] withdrawals, int refundWindowDays, CancellationToken ct)
  {
    var result = new Dictionary<Guid, IReadOnlyList<PlannedCard>>();
    var open = withdrawals
      .Where(w => w.Principal.Flow == WithdrawalFlow.Legacy
        && w.Principal.Record.Method == WithdrawalMethod.CardRefund
        && w.Principal.Status.Status == WithdrawStatus.Pending)
      .ToArray();
    if (open.Length == 0)
      return result;
    var wallets = open.Select(w => w.Wallet.Id).Distinct().ToArray();
    var since = DateTime.UtcNow.AddDays(-refundWindowDays);
    var payments = await db.Payments.AsNoTracking()
      .Where(p => wallets.Contains(p.WalletId) && p.Gateway == Gateway && p.Status == CapturedStatus
        && p.CreatedAt >= since && p.CapturedAmount > 0)
      .OrderBy(p => p.CreatedAt)
      .Select(p => new { p.Id, p.WalletId, p.CreatedAt, p.CapturedAmount, p.Method, p.CardBrand, p.CardLast4 })
      .ToArrayAsync(ct);
    var cardPayments = payments.Where(p => WithdrawalSources.IsCardRefundable(p.Method)).ToArray();
    var ids = cardPayments.Select(p => p.Id).ToArray();
    var failed = (byte)RefundFragmentStatus.Failed;
    var taken = (await db.WithdrawalRefunds.AsNoTracking()
        .Where(r => ids.Contains(r.PaymentId) && r.Status != failed)
        .GroupBy(r => r.PaymentId)
        .Select(g => new { PaymentId = g.Key, Amount = g.Sum(r => r.Amount) })
        .ToArrayAsync(ct))
      .ToDictionary(x => x.PaymentId, x => x.Amount);
    foreach (var w in open)
    {
      var remaining = w.Principal.Record.Amount;
      var cards = new List<PlannedCard>();
      foreach (var p in cardPayments.Where(p => p.WalletId == w.Wallet.Id))
      {
        if (remaining <= 0)
          break;
        var room = p.CapturedAmount - (taken.TryGetValue(p.Id, out var t) ? t : 0m);
        if (room <= 0)
          continue;
        var take = Math.Min(remaining, room);
        cards.Add(new PlannedCard(p.Id, p.CreatedAt, take, p.Method, p.CardBrand, p.CardLast4));
        remaining -= take;
      }
      result[w.Principal.Id] = cards;
    }
    return result;
  }

}
