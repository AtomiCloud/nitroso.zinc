using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// One fresh DI scope's worth of services for ONE step of the remake tool (see IRemakeUnit).
public sealed class RemakeUnit(
  MainDbContext db,
  IWithdrawalService withdrawals,
  IWithdrawalLegService legs,
  IWithdrawalEmailService mail,
  // the REAL pieces repository, built without the settler: reads only, never writes
  IWithdrawalPiecesRepository readOnlyPieces,
  // builds the pieces service over a given repository (same sync, settings, fee, config as the customer's quote)
  Func<IWithdrawalPiecesRepository, IWithdrawalPiecesService> piecesOver
) : IRemakeUnit
{
  public IWithdrawalService Withdrawals => withdrawals;
  public IWithdrawalLegService Legs => legs;
  public IWithdrawalEmailService Mail => mail;

  public async Task<RemakeWalletState> WalletState(Guid walletId)
  {
    var w = await db.Wallets.AsNoTracking().Where(x => x.Id == walletId)
      .Select(x => new { x.PiecesVersion, x.PiecesBroken }).SingleAsync();
    return new RemakeWalletState(w.PiecesVersion > 0, w.PiecesBroken);
  }

  public async Task<Withdrawal?> FindByClientRequest(Guid walletId, Guid clientRequestId)
  {
    var id = await db.Withdrawals.AsNoTracking().Where(x => x.WalletId == walletId && x.ClientRequestId == clientRequestId)
      .Select(x => (Guid?)x.Id).SingleOrDefaultAsync();
    if (id == null) return null;
    var got = await withdrawals.Get(id.Value, null);
    return got.IsSuccess() ? got.SuccessOrDefault() : throw got.FailureOrDefault()!;
  }

  public async Task<bool> NoticeClaimed(Guid withdrawalId)
  {
    if (await db.Withdrawals.AsNoTracking().AnyAsync(x => x.Id == withdrawalId && x.RemadeEmailClaimedAt != null)) return true;
    return await db.WithdrawalEmailDeliveries.AsNoTracking()
      .AnyAsync(x => x.WithdrawalId == withdrawalId && x.Kind == nameof(WithdrawalEmailKind.Remade));
  }

  // a Dropped delivery row: the job only reads Retry rows and never retries Remade, so this only marks the id as finished
  public async Task MarkRemade(Guid withdrawalId)
  {
    var now = DateTime.UtcNow;
    var kind = nameof(WithdrawalEmailKind.Remade);
    var state = nameof(WithdrawalEmailDeliveryState.Dropped);
    await db.Database.ExecuteSqlInterpolatedAsync($@"
      INSERT INTO ""WithdrawalEmailDeliveries"" (""WithdrawalId"", ""Kind"", ""LegId"", ""State"", ""Attempts"", ""LastError"", ""CreatedAt"", ""UpdatedAt"")
      VALUES ({withdrawalId}, {kind}, {Guid.Empty}, {state}, 0, {"not_notified"}, {now}, {now})
      ON CONFLICT (""WithdrawalId"", ""Kind"", ""LegId"") DO NOTHING");
  }

  // the same predicate as WithdrawalLegRepository.HasOpenLateSettlement (that one needs the wallet lock of a create)
  public Task<bool> HasOpenLateSettlement(Guid walletId) =>
    db.WithdrawalLegs.AsNoTracking()
      .AnyAsync(l => l.Withdrawal.WalletId == walletId && l.LateSettledAt != null && l.LateResolvedAt == null);

  private static readonly short[] BookingTypes =
    [(short)TransactionType.BookingRequest, (short)TransactionType.BookingDuplicate, (short)TransactionType.PriorityFee];

  public async Task<string?> MovedSinceCancel(Withdrawal cancelled)
  {
    var id = cancelled.Principal.Id;
    var walletId = cancelled.Wallet.Id;
    var cancelType = (short)TransactionType.WithdrawCancelled;
    var rows = await db.Transactions.AsNoTracking()
      .Where(t => t.WalletId == walletId && t.WithdrawalId == id && t.TransactionType == cancelType)
      .Select(t => new { t.Id, t.CreatedAt }).ToArrayAsync();
    if (rows.Length == 0) return "the cancel's ledger row was not found";
    var at = rows.Min(r => r.CreatedAt);
    var cancelIds = rows.Select(r => r.Id).ToArray();

    // money that left Usable on one of the released pieces after the cancel (a withdrawal, a booking, anything)
    var lots = (await RemakeSlices.Released(db, walletId, id, CancellationToken.None)).Select(s => s.LotId).ToArray();
    var usable = (short)LotContainer.Usable;
    if (await db.LotMovements.AsNoTracking().AnyAsync(m => lots.Contains(m.LotId) && m.FromContainer == usable
        && m.Transaction.CreatedAt >= at && !cancelIds.Contains(m.TransactionId)))
      return "money of this withdrawal was used after the cancel";

    // any withdrawal or booking of the wallet since, even on other pieces
    var request = WithdrawalRemakeService.CardRequestId(id);
    if (await db.Withdrawals.AsNoTracking().AnyAsync(x => x.WalletId == walletId && x.Id != id && x.CreatedAt >= at
        && (x.ClientRequestId == null || x.ClientRequestId != request)))
      return "the wallet has a newer withdrawal";
    if (await db.Transactions.AsNoTracking().AnyAsync(t => t.WalletId == walletId && t.CreatedAt >= at && BookingTypes.Contains(t.TransactionType)))
      return "the wallet has a newer booking";
    return null;
  }

  // refusals of the card source that mean "this part cannot go to a card" (the money stays in the wallet);
  // any other problem is a failure to plan, never a quiet "wallet only"
  private static readonly string[] Refusals =
    [PiecesProblem.AmountBelowMinimum, PiecesProblem.AmountBelowFee, PiecesProblem.SourceNotFound];

  public async Task<Result<RemakeQuote>> Quote(Withdrawal w, bool cancelledAlready, bool fresh)
  {
    var userId = w.Wallet.UserId;
    var original = w.Principal.Record.Amount;
    var overlay = cancelledAlready ? null : new AsIfCancelledPiecesRepository(db, readOnlyPieces, w.Principal.Id);
    var pieces = piecesOver(overlay ?? readOnlyPieces);

    var view = await pieces.Pieces(userId, fresh);
    if (view.IsFailure()) return view.FailureOrDefault()!;
    IReadOnlyList<LotSlice> slices;
    try
    {
      slices = overlay != null
        ? overlay.Slices
        : await RemakeSlices.Released(db, w.Wallet.Id, w.Principal.Id, CancellationToken.None);
    }
    catch (InvalidOperationException e) { return e; }
    if (slices.Sum(s => s.Amount) != original)
      return new InvalidOperationException(
        $"{RemakeReasons.ReserveMismatch}: the pieces of withdrawal {w.Principal.Id} hold {slices.Sum(s => s.Amount):0.00}, not {original:0.00}");

    var chain = RemakeSplit.Chain(view.Get().Pieces, slices, original);
    if (chain.CardAmount <= 0m) return new RemakeQuote(NoCard(original, chain, null, view.Get().Verified), null);
    var payNowable = chain.Remainder.All(r => r.PayNowable);

    // fresh: false: the Pieces read above just read the gateway (cached 60 s), so this quote reuses it
    var quote = await pieces.QuoteSource(userId, WithdrawalRemakeService.CardSource, chain.CardAmount, false);
    if (quote.IsFailure())
    {
      if (quote.FailureOrDefault() is WithdrawalPiecesException { Code: var code } && Refusals.Contains(code))
        return new RemakeQuote(NoCard(original, chain with { CardAmount = 0m }, code, view.Get().Verified), null);
      return quote.FailureOrDefault()!;
    }
    var q = quote.Get();
    // the quote must have drawn only this withdrawal's own money, exactly as the split planned
    var mine = slices.ToDictionary(s => s.LotId, s => s.Amount);
    if (q.TotalGross != chain.CardAmount || q.CardLegs.Any(l => l.Gross > mine.GetValueOrDefault(l.LotId)))
      return new InvalidOperationException(
        $"{RemakeReasons.AllocationMismatch}: the card source would draw other money than withdrawal {w.Principal.Id}'s");

    var legs = q.CardLegs.Select(l => new RemakeLeg(l.Card.Brand, l.Card.Last4, l.Via, l.Gross, l.Fee, l.Net,
      l.PieceCreatedAt, l.AbsorbedByFee)).ToArray();
    return new RemakeQuote(new RemakePlan
    {
      CardAmount = chain.CardAmount,
      Legs = legs,
      Fee = q.TotalFee,
      Net = q.TotalNet,
      Remainder = original - chain.CardAmount,
      RemainderReasons = chain.Remainder.Select(r => r.Reason).Distinct().OrderBy(r => r, StringComparer.Ordinal).ToArray(),
      Verified = q.Verified,
      RemainderPayNowable = payNowable,
    }, q.QuoteHash);
  }

  private static RemakePlan NoCard(decimal original, RemakeChain chain, string? refusal, bool verified) => new()
  {
    CardAmount = 0m, Legs = [], Fee = 0m, Net = 0m, Remainder = original, CardRefusal = refusal, Verified = verified,
    // a refused card part (minimum, fee) is card money: PayNow details would not release it
    RemainderPayNowable = refusal == null && chain.Remainder.All(r => r.PayNowable),
    RemainderReasons = (refusal != null ? [refusal] : chain.Remainder.Select(r => r.Reason))
      .Distinct().OrderBy(r => r, StringComparer.Ordinal).ToArray(),
  };
}
