using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using CSharp_Result;
using Domain.Transaction;

namespace Domain.Wallet.Lots;

public record LedgerRow(Guid Id, TransactionType Type, decimal Amount, string From, string To,
  string Description, Guid? PaymentId, DateTime CreatedAt, Guid? BookingId = null,
  Guid? ReversesTransactionId = null, Guid? WithdrawalId = null, byte? WithdrawalStatus = null,
  DateTime? WithdrawalCompletedAt = null);
public record PaymentSource(LotSource Source, string? CardIntent = null)
{
  public static PaymentSource FromMethod(string? method, string? intent = null) => new(method?.ToLowerInvariant() switch
  {
    "card" or "googlepay" or "airi" => LotSource.Card,
    "pay_now" => LotSource.PayNow,
    _ => LotSource.Unknown,
  }, intent);
}
public record ReplayIssue(Guid TransactionId, string Reason);
public record ReplayLink(Guid TransactionId, Guid? BookingId, Guid? ReversesTransactionId);
public record ReplayReport(LotState State, ImmutableArray<LotMovement> Movements,
  ImmutableArray<ReplayIssue> Issues, ImmutableArray<ReplayLink> Links, bool Succeeded);

public static class LedgerReplay
{
  private record Open(LedgerRow Row, string? Key, Guid Id, Guid? SettlementId = null, bool LineageKnown = true);
  private static readonly Regex BookingKey = new(@"direction '([^']+)' on (.+?) at (\d{1,2}:\d{2}(?: [AP]M)?)", RegexOptions.CultureInvariant);
  private static readonly Regex WithdrawalAmount = new(@"withdrawal request of SGD ([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  public static string? KeyOf(string description)
  {
    var m = BookingKey.Match(description);
    return m.Success ? $"{m.Groups[1].Value}|{m.Groups[2].Value}|{m.Groups[3].Value}" : null;
  }

  // Callers supply ledger order (CreatedAt, Id for the database backfill).
  // Explicit identities win; legacy descriptions match key + amount, then amount.
  public static ReplayReport Replay(Guid walletId, IEnumerable<LedgerRow> rows, IReadOnlyDictionary<Guid, PaymentSource> payments)
  {
    var state = new LotState(walletId);
    var movements = ImmutableArray.CreateBuilder<LotMovement>();
    var issues = ImmutableArray.CreateBuilder<ReplayIssue>();
    var links = ImmutableArray.CreateBuilder<ReplayLink>();
    var bookings = new List<Open>();
    var collected = new List<Open>();
    var priority = new List<Open>();
    var withdrawals = new List<Open>();
    var withdrawalParts = new Dictionary<Guid, TransactionType>();
    var authoritative = true;
    void Taint(List<Open> list, IEnumerable<Open> affected)
    {
      var ids = affected.Select(o => o.Id).ToHashSet();
      for (var i = 0; i < list.Count; i++)
        if (ids.Contains(list[i].Id)) list[i] = list[i] with { LineageKnown = false };
    }
    Open? Find(List<Open> list, LedgerRow row, bool amount = true)
    {
      if (row.ReversesTransactionId != null)
        return list.FirstOrDefault(o => (o.Row.Id == row.ReversesTransactionId || o.SettlementId == row.ReversesTransactionId)
          && (!amount || o.Row.Amount == row.Amount));
      if (row.BookingId != null)
        return list.FirstOrDefault(o => o.Row.BookingId == row.BookingId && (!amount || o.Row.Amount == row.Amount));
      var key = KeyOf(row.Description);
      var candidates = list.Where(o => key != null && o.Key == key && (!amount || o.Row.Amount == row.Amount)).ToArray();
      if (candidates.Length > 1)
      {
        authoritative = false;
        Taint(list, candidates);
        issues.Add(new(row.Id, "Ambiguous booking key and amount; audit FIFO match used without persisting lineage"));
      }
      if (candidates.Length > 0) return list.First(o => o.Id == candidates[0].Id);
      var fallbacks = amount ? list.Where(o => o.Row.Amount == row.Amount).ToArray() : [];
      var fallback = fallbacks.FirstOrDefault();
      if (fallback != null)
      {
        authoritative = false;
        Taint(list, fallbacks);
        issues.Add(new(row.Id, "Amount-only legacy match; transaction lineage not persisted"));
      }
      return fallback == null ? null : list.First(o => o.Id == fallback.Id);
    }
    Result<LotChange> Unknown(LedgerRow row, string reason)
    {
      issues.Add(new(row.Id, reason));
      return LotEngine.Deposit(state, row.Id, row.CreatedAt, row.Amount, LotSource.Unknown);
    }
    foreach (var row in rows)
    {
      // PostgreSQL stores eight decimal places. Historical positive requests
      // below that precision can be zero rows with no movement to replay.
      if (row.Amount == 0) continue;
      Result<LotChange> change;
      var key = KeyOf(row.Description);
      authoritative = true;
      Open? matched = null;
      switch (row.Type)
      {
        case TransactionType.Deposit:
          var source = row.PaymentId is Guid p && payments.TryGetValue(p, out var info) ? info.Source : LotSource.Unknown;
          change = LotEngine.Deposit(state, row.Id, row.CreatedAt, row.Amount, source, row.PaymentId);
          break;
        case TransactionType.DepositFee:
          change = LotEngine.Collect(state, row.Id, row.Amount);
          break;
        case TransactionType.Promotional:
          change = LotEngine.Deposit(state, row.Id, row.CreatedAt, row.Amount, LotSource.Promo);
          break;
        case TransactionType.Transfer:
          change = row.To == Accounts.Usable.DisplayName
            ? LotEngine.Deposit(state, row.Id, row.CreatedAt, row.Amount, LotSource.AdminCredit)
            : LotEngine.Collect(state, row.Id, row.Amount);
          break;
        case TransactionType.BookingRequest:
          var booking = new Open(row, key, row.BookingId ?? row.Id);
          change = LotEngine.BookStart(state, row.Id, booking.Id, row.Amount);
          bookings.Add(booking);
          break;
        case TransactionType.BookingComplete:
        case TransactionType.BookingRefund:
        case TransactionType.BookingCancel:
        case TransactionType.BookingDuplicate:
          matched = Find(bookings, row);
          if (matched == null)
          {
            if (row.Type == TransactionType.BookingComplete)
            {
              issues.Add(new(row.Id, "Unmatched booking completion"));
              return new(state, movements.ToImmutable(), issues.ToImmutable(), links.ToImmutable(), false);
            }
            change = Unknown(row, "Unmatched booking reversal credited as Unknown");
          }
          else
          {
            var complete = row.Type == TransactionType.BookingComplete;
            change = LotEngine.BookEnd(state, row.Id, matched.Id, complete ? 0 : row.Amount, complete ? row.Amount : 0);
            bookings.Remove(matched);
            if (complete) collected.Add(matched with { SettlementId = row.Id, LineageKnown = matched.LineageKnown && authoritative });
          }
          break;
        case TransactionType.BookingTerminated:
          matched = row.ReversesTransactionId != null || row.BookingId != null
            ? Find(collected, row, false)
            : collected.LastOrDefault(o => key != null && o.Key == key);
          if (row.ReversesTransactionId == null && row.BookingId == null
            && collected.Count(o => key != null && o.Key == key) > 1)
          {
            authoritative = false;
            Taint(collected, collected.Where(o => key != null && o.Key == key));
            matched = matched! with { LineageKnown = false };
            issues.Add(new(row.Id, "Ambiguous termination; audit newest booking match used without persisting lineage"));
          }
          if (matched == null) change = Unknown(row, "Unmatched termination credited as Unknown");
          else
          {
            var available = state.CollectedBookings[matched.Id].Sum(s => s.Amount);
            var refund = Math.Min(available, row.Amount);
            change = LotEngine.Terminate(state, row.Id, matched.Id, refund);
            if (row.Amount > available)
            {
              issues.Add(new(row.Id, "Termination surplus credited as Unknown"));
              change = change.Then(c => LotEngine.Deposit(c.State, row.Id, row.CreatedAt, row.Amount - available, LotSource.Unknown)
                .Then(d => new LotChange(d.State, c.Movements.AddRange(d.Movements)), Errors.MapAll), Errors.MapAll);
            }
            collected.Remove(matched);
          }
          break;
        case TransactionType.PriorityFee:
          if (row.From == Accounts.Usable.DisplayName)
          {
            change = LotEngine.ChargePriorityFee(state, row.Id, row.Id, row.Amount);
            priority.Add(new(row, key, row.Id));
          }
          else
          {
            matched = Find(priority, row);
            change = matched == null ? Unknown(row, "Unmatched priority reversal credited as Unknown") : LotEngine.RefundPriorityFee(state, row.Id, matched.Id);
            if (matched != null) priority.Remove(matched);
          }
          break;
        case TransactionType.WithdrawRequest:
          var withdrawal = new Open(row, null, row.WithdrawalId ?? row.Id);
          change = LotEngine.PrepareWithdrawFifo(state, row.Id, withdrawal.Id, row.Amount, legacy: true);
          withdrawals.Add(withdrawal);
          break;
        case TransactionType.WithdrawReturned:
          // Single-source: part of a withdrawal returned to Usable (a card leg whose refund
          // failed). Always carries its withdrawal id; never more than is still reserved.
          matched = row.WithdrawalId == null ? null : withdrawals.FirstOrDefault(o => o.Id == row.WithdrawalId
            && state.Withdrawals.TryGetValue(o.Id, out var held) && held.Sum(s => s.Amount) >= row.Amount);
          change = matched == null
            ? Unknown(row, "Unmatched withdrawal return credited as Unknown")
            : LotEngine.ReturnWithdraw(state, row.Id, matched.Id, row.Amount);
          break;
        case TransactionType.WithdrawRejected:
        case TransactionType.WithdrawCancelled:
        case TransactionType.WithdrawComplete:
        case TransactionType.WithdrawFee:
          var cancel = row.Type is TransactionType.WithdrawRejected or TransactionType.WithdrawCancelled;
          var grossMatch = WithdrawalAmount.Match(row.Description);
          var gross = grossMatch.Success && decimal.TryParse(grossMatch.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var g) ? g : (decimal?)null;
          int StatusRank(Open o) => cancel ? o.Row.WithdrawalStatus is 2 or 3 ? 0 : 1 : o.Row.WithdrawalStatus == 1 ? 0 : 1;
          int PairRank(Open o) => !cancel && withdrawalParts.TryGetValue(o.Id, out var part) && part != row.Type ? 0 : 1;
          TimeSpan Distance(Open o) => o.Row.WithdrawalCompletedAt is DateTime completed ? (completed - row.CreatedAt).Duration() : TimeSpan.MaxValue;
          var candidates = withdrawals.Where(o => state.Withdrawals.TryGetValue(o.Id, out var sl)
              && (cancel ? sl.Sum(s => s.Amount) == row.Amount : sl.Sum(s => s.Amount) >= row.Amount)
              && (row.WithdrawalId != null ? o.Id == row.WithdrawalId
                : row.ReversesTransactionId != null ? o.Row.Id == row.ReversesTransactionId
                // Descriptions display cents, whereas the ledger stores eight
                // decimal places. Never compare a rounded display to exact gross.
                : gross == null || decimal.Round(o.Row.Amount, 2, MidpointRounding.AwayFromZero) == gross))
            .OrderBy(StatusRank).ThenBy(PairRank).ThenBy(Distance).ToArray();
          matched = candidates.FirstOrDefault();
          if (matched != null && candidates.Length > 1 && StatusRank(candidates[1]) == StatusRank(matched)
            && PairRank(candidates[1]) == PairRank(matched)
            && Distance(candidates[1]) == Distance(matched))
          {
            issues.Add(new(row.Id, "Ambiguous withdrawal outcome; wallet skipped rather than guessing reserve slices"));
            return new(state, movements.ToImmutable(), issues.ToImmutable(), links.ToImmutable(), false);
          }
          change = matched == null
            ? cancel ? Unknown(row, "Unmatched withdrawal reversal credited as Unknown") : new InvalidOperationException("Unmatched withdrawal debit")
            : cancel ? LotEngine.CancelWithdraw(state, row.Id, matched.Id) : LotEngine.Withdraw(state, row.Id, matched.Id, row.Amount);
          break;
        default:
          change = new InvalidOperationException("Unsupported ledger transaction type");
          break;
      }
      if (!change.IsSuccess())
      {
        issues.Add(new(row.Id, change.FailureOrDefault()?.Message ?? "Replay failed"));
        return new(state, movements.ToImmutable(), issues.ToImmutable(), links.ToImmutable(), false);
      }
      var applied = change.SuccessOrDefault();
      state = applied.State;
      if (matched != null && row.Type is TransactionType.WithdrawComplete or TransactionType.WithdrawFee)
        withdrawalParts[matched.Id] = row.Type;
      withdrawals.RemoveAll(o => !state.Withdrawals.ContainsKey(o.Id));
      movements.AddRange(applied.Movements);
      if (matched != null && authoritative && matched.LineageKnown) links.Add(new(row.Id, matched.Row.BookingId,
        row.Type == TransactionType.BookingComplete ? null : row.ReversesTransactionId ?? matched.Row.Id));
    }
    return new(state, movements.ToImmutable(), issues.ToImmutable(), links.ToImmutable(), true);
  }
}
