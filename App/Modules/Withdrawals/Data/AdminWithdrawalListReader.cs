using App.StartUp.Database;
using Domain;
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
public class AdminWithdrawalListReader(MainDbContext db, IFeeCalculator fees) : IAdminWithdrawalListReader
{
  private const string Gateway = "Airwallex";
  private const string CapturedStatus = "SUCCEEDED";
  private const int MaxText = 100;

  public async Task<AdminListPage> List(WithdrawalSearch search, string? text, int refundWindowDays, CancellationToken ct)
  {
    // ONE RepeatableRead snapshot for every command: a row that enters or moves between the page read and the include
    // reads (a concurrent create / approve) must not make EF's merge lose the legs of the rows after it
    await using var tx = await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead, ct);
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
    await tx.CommitAsync(ct);
    return new AdminListPage(
      total,
      withdrawals.Select(w => new AdminListRow(w, planned.TryGetValue(w.Principal.Id, out var p) ? p : [])).ToArray()
    );
  }

  // search box: the withdrawal id, the PayNow number, the payout confirmation, the amount, or the customer's username
  private IQueryable<WithdrawalData> Text(IQueryable<WithdrawalData> query, string? text)
  {
    // the row shows "@alice": typing it must find her; a NUL byte is not valid text for Postgres (22021 -> 500)
    var t = (text ?? string.Empty).Replace("\0", string.Empty).Trim().TrimStart('@').Trim();
    if (t.Length == 0)
      return query;
    if (t.Length > MaxText)
      t = t[..MaxText];
    var like = "%" + t.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
    var amount = decimal.TryParse(t, global::System.Globalization.NumberStyles.Number, global::System.Globalization.CultureInfo.InvariantCulture, out var a) ? a : (decimal?)null;
    // a withdrawal id: whole, or any part of it (hex and dashes only, 4+ characters). A text that is ONLY digits (an amount,
    // a PayNow number, a year) must be 6+ characters to count as an id part, or "1234" would pull in ids by accident
    var idPart = t.Length >= 4 && t.All(c => Uri.IsHexDigit(c) || c == '-') && (t.Length >= 6 || !t.All(char.IsAsciiDigit)) ? like : null;
    return query.Where(x =>
      (idPart != null && EF.Functions.ILike(x.Id.ToString(), idPart))
      || EF.Functions.ILike(x.PayNowNumber, like)
      || (x.ConfirmationNumber != null && EF.Functions.ILike(x.ConfirmationNumber, like))
      // a new-style withdrawal keeps its payout confirmation on the LEG, not on the withdrawal
      || x.Legs.Any(l => l.ConfirmationNumber != null && EF.Functions.ILike(l.ConfirmationNumber, like))
      || (amount != null && x.Amount == amount)
      || EF.Functions.ILike(x.Wallet.User.Username, like)
    );
  }

  // Pending old-style back-to-card withdrawals: the card payments their wallet could be refunded to (captured, inside the
  // refund window, card payments only, minus the refunds zinc already planned and the money a card already refused),
  // oldest first, filled up to the NET (amount - the approval fee: that is what Approve refunds).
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
      .Select(p => new { p.Id, p.WalletId, p.ExternalReference, p.CreatedAt, p.CapturedAmount, p.Method, p.CardBrand, p.CardLast4 })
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
    // money a card refused on an intent comes off that intent's room, oldest payment of the intent first (RefundPool.Compute)
    var refused = (await db.CardRefundRefusals.AsNoTracking()
        .Where(r => wallets.Contains(r.WalletId))
        .GroupBy(r => r.PaymentIntentId)
        .Select(g => new { Intent = g.Key, Amount = g.Sum(r => r.ReturnedAmount) })
        .ToArrayAsync(ct))
      .ToDictionary(x => x.Intent, x => x.Amount, StringComparer.Ordinal);
    // the fee spec is read ONCE per list call (one SQL command), then applied per row: spec.Fee(amount)
    // an unknown fee is shown as no fee (Approve refuses a fee that eats the amount; the dialog shows the exact plan)
    var spec = await fees.Current(FeeType.Withdrawal);
    var feeSpec = spec.IsSuccess() ? spec.SuccessOrDefault() : FeeSpec.None;
    foreach (var w in open)
    {
      var amount = w.Principal.Record.Amount;
      var remaining = amount - feeSpec.Fee(amount);
      var refusedLeft = new Dictionary<string, decimal>(refused, StringComparer.Ordinal);
      var cards = new List<PlannedCard>();
      foreach (var p in cardPayments.Where(p => p.WalletId == w.Wallet.Id))
      {
        var room = p.CapturedAmount - (taken.TryGetValue(p.Id, out var t) ? t : 0m);
        if (room > 0 && refusedLeft.TryGetValue((p.ExternalReference ?? string.Empty), out var r) && r > 0)
        {
          var off = Math.Min(room, r);
          room -= off;
          refusedLeft[p.ExternalReference ?? string.Empty] = r - off;
        }
        if (remaining <= 0)
          break;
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
