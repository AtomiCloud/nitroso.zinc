using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Exceptions;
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

  public Task<bool> NoticeClaimed(Guid withdrawalId) =>
    db.Withdrawals.AsNoTracking().AnyAsync(x => x.Id == withdrawalId && x.RemadeEmailClaimedAt != null);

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
    }, q.QuoteHash);
  }

  private static RemakePlan NoCard(decimal original, RemakeChain chain, string? refusal, bool verified) => new()
  {
    CardAmount = 0m, Legs = [], Fee = 0m, Net = 0m, Remainder = original, CardRefusal = refusal, Verified = verified,
    RemainderReasons = (refusal != null ? [refusal] : chain.Remainder.Select(r => r.Reason))
      .Distinct().OrderBy(r => r, StringComparer.Ordinal).ToArray(),
  };
}
