using CSharp_Result;
using Domain.Payment;
using Domain.Wallet.Lots;

namespace Domain.Withdrawal.Pieces;

// A funding payment behind a Card piece (lot.PaymentId -> Payments row)
public record PiecePayment
{
  public required Guid PaymentId { get; init; }

  // Payments.ExternalReference: the gateway's payment intent id
  public required string IntentId { get; init; }
  public required string Gateway { get; init; }
  public required string Status { get; init; }
  public required decimal CapturedAmount { get; init; }
  public string? CardBrand { get; init; }
  public string? CardLast4 { get; init; }

  // the gateway's card fingerprint (one card source per fingerprint)
  public string? CardFingerprint { get; init; }

  // Payments.Method (card / googlepay / ...): wallet payments group by (method, brand)
  public string? Method { get; init; }

  // EVERY refund fragment zinc ever made on this payment, any status. Active
  // ones (not Failed) claim refund room; a Failed one is a definitively failed
  // card refund on this intent (Z6's legs will add theirs).
  public required IReadOnlyList<WithdrawalRefundFragment> Fragments { get; init; }
}

// One consistent read of a user's pieces
public record PiecesSnapshot
{
  public required Guid WalletId { get; init; }
  public required IReadOnlyList<WalletLot> Lots { get; init; }

  // PaymentId -> payment, for the lots that have one
  public required IReadOnlyDictionary<Guid, PiecePayment> Payments { get; init; }
}

public interface IWithdrawalPiecesRepository
{
  // Read-only. null = the user has no wallet. Fails with
  // WithdrawalPiecesException(pieces_unavailable) when the wallet's pieces are
  // flagged broken or do not add up to the wallet numbers: nothing is offered
  // from pieces that cannot be trusted.
  Task<Result<PiecesSnapshot?>> Load(string userId, CancellationToken ct = default);
}

// What the per-user gateway sync learned
public record PiecesSyncResult
{
  // when the facts were read (for a fallback to last-known data: when THAT was)
  public required DateTime SyncedAt { get; init; }

  // every requested intent was read fresh from the gateway
  public required bool Verified { get; init; }

  // per intent id; an intent missing here has never been read
  public required IReadOnlyDictionary<string, GatewayIntentFact> Facts { get; init; }

  // per intent: when its fact was read (wall time). Each intent keeps its own
  // 60 s freshness; refreshing one never invalidates another.
  public IReadOnlyDictionary<string, DateTime> FetchedAt { get; init; } = new Dictionary<string, DateTime>();
}

// The per-user Airwallex sync (Z2 IPaymentSyncSource, GET only) with a 60 s
// per-user cache and an overall timeout (SyncTimeoutSeconds). Never throws:
// on failure / timeout it answers the last-known facts with Verified = false.
public interface IWithdrawalPiecesSync
{
  // intentIds: sync ONLY these (approve passes just the intents of its executable
  // card legs). fresh = re-read every one of them; otherwise an intent read less
  // than 60 s ago (by anyone, e.g. earlier in the same approve) is reused and only
  // the rest is read. exhaustive = no overall deadline: every requested intent is
  // read, four at a time, each backed by its own timeout (approve: a long list
  // must be able to verify). Customer reads (pieces / quote) stay time-boxed to
  // SyncTimeoutSeconds and rotate through a long list over repeated requests.
  Task<PiecesSyncResult> Sync(
    Guid walletId,
    string userId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default,
    bool exhaustive = false
  );

}

public interface IWithdrawalPiecesConfig
{
  // App:WalletPiecesEnabled; everything here is inert when false
  bool Enabled { get; }
  // App:PayByHand:Enabled (default false): Start / submit / release of a hand payment are refused while off
  bool PayByHandEnabled { get; }
  int CardRefundMaxAgeDays { get; }
  int CardRefundSafetyDays { get; }

  // Withdrawal:MinWithdrawalAmount (default 1.00): no withdrawal request below this, on any path
  decimal MinWithdrawalAmount { get; }

  // overall budget of one gateway sync (SyncTimeoutSeconds, default 5)
  TimeSpan SyncTimeout { get; }

  // secret the quoteHash is signed with (QuoteInput.Key)
  byte[] QuoteKey { get; }
}

public interface IWithdrawalPiecesService
{
  // GET /Withdrawal/pieces. fresh = bypass the 60 s sync cache.
  Task<Result<PiecesView>> Pieces(string userId, bool fresh = false, CancellationToken ct = default);

  // POST /Withdrawal/quote
  Task<Result<WithdrawalQuote>> Quote(
    string userId,
    IEnumerable<QuotePick> picks,
    bool fresh = false,
    CancellationToken ct = default
  );

  // The same re-sync + pieces + fee as Quote, but returns the pure quoter's
  // input (IssuedAt = now). Z6 create: call this with the customer's picks and
  // pass the result to WithdrawalQuoter.Check(quoteHash, input, now, out fresh).
  Task<Result<QuoteInput>> BuildQuoteInput(
    string userId,
    IEnumerable<QuotePick> picks,
    bool fresh = false,
    CancellationToken ct = default,
    bool exhaustive = false
  );

  // contract v2.0: GET /Withdrawal/sources
  Task<Result<WithdrawalSourcesView>> Sources(string userId, bool fresh = false, CancellationToken ct = default);

  // contract v2.0: POST /Withdrawal/quote with { source, amount }
  Task<Result<WithdrawalQuote>> QuoteSource(
    string userId,
    string? source,
    decimal amount,
    bool fresh = false,
    CancellationToken ct = default
  );

  // The same as BuildQuoteInput, but the picks are allocated server-side from
  // (source, amount): oldest piece first inside that source. Create (v2) calls this
  // under the wallet lock and checks the customer's quoteHash against it.
  Task<Result<QuoteInput>> BuildSourceQuoteInput(
    string userId,
    string? source,
    decimal amount,
    bool fresh = false,
    CancellationToken ct = default,
    bool exhaustive = false
  );
}

// D1: with pieces ON, a wallet whose pieces cannot be built exactly (the legacy replay refuses it, or
// they are marked broken / do not add up) keeps the classic withdrawal form, so no customer is ever
// locked out of their money. Read-only.
public interface IWalletPiecesFallback
{
  Task<Result<bool>> LegacyWithdrawalAllowed(Guid walletId, CancellationToken ct = default);
}

// D1 review: what IWalletPiecesSettler left the wallet as.
public enum PiecesSettled
{
  Off, // wallet pieces are disabled: nothing was done
  NoWallet,
  Ready, // the wallet's pieces are usable (activated now, or already)
  Broken, // PiecesBroken is set and committed: the wallet keeps the classic withdrawal form
}

// D1 review: brings ONE wallet's pieces to a settled state in its own committed transaction, exactly
// as a money operation's lazy activation (EnsureLots) would: a wallet whose legacy replay converts is
// activated, one EnsureLots refuses is marked PiecesBroken for good. An exact pieces withdrawal cannot
// do it itself: its refusal rolls back the whole transaction, PiecesBroken included.
public interface IWalletPiecesSettler
{
  Task<Result<PiecesSettled>> Settle(string userId, CancellationToken ct = default);
}

public static class PiecesFallbackProblem
{
  // 409 pieces_unavailable with legacyWithdrawal: true: argon shows the classic withdrawal form
  public static Domain.Exceptions.WithdrawalPiecesException LegacyWithdrawal() => new(
    PiecesProblem.PiecesUnavailable,
    409,
    "Your wallet uses the classic withdrawal form for now: choose a card refund or PayNow and an amount.",
    legacyWithdrawal: true
  );
}
