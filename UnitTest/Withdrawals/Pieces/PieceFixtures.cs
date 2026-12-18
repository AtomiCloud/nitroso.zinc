using Domain;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;

namespace UnitTest.Withdrawals.Pieces;

internal static class PieceFixtures
{
  public static readonly DateTime Now = new(2026, 12, 18, 3, 12, 44, DateTimeKind.Utc);
  public static readonly Guid WalletId0 = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
  public static readonly PieceSettings Defaults = new();
  public static readonly FeeSpec TwoAndHalf = new() { Percentage = 2.5m, FlatAmount = 0m };

  public static readonly byte[] Key = System.Text.Encoding.UTF8.GetBytes("test-quote-signing-key-0123456789");

  public static Guid Id(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");

  public static WalletLot Lot(int n, LotSource source, decimal usable, DateTime? createdAt = null, decimal? original = null) =>
    new(Id(n), WalletId0, source, source == LotSource.Card ? Id(1000 + n) : null,
      createdAt ?? Now.AddDays(-1), original ?? usable, usable, 0, 0);

  public static PieceInput Card(int n, decimal usable, decimal room, DateTime? createdAt = null,
    bool failed = false, bool verified = true) =>
    new()
    {
      Lot = Lot(n, LotSource.Card, usable, createdAt),
      Card = new PieceCard("visa", "4242"),
      RefundRoom = room,
      PriorCardLegFailed = failed,
      Verified = verified,
    };

  public static PieceInput Plain(int n, LotSource source, decimal usable, DateTime? createdAt = null) =>
    new() { Lot = Lot(n, source, usable, createdAt) };

  public static System.Collections.Immutable.ImmutableArray<WithdrawablePiece> Build(PieceSettings? settings, params PieceInput[] inputs) =>
    WithdrawalQuoter.Pieces(inputs, settings ?? Defaults, Now);

  public static QuoteInput Input(IReadOnlyList<WithdrawablePiece> pieces, decimal fee, params QuotePick[] picks) =>
    new()
    {
      UserId = "user-1",
      Pieces = pieces,
      Picks = picks,
      FeeSpec = TwoAndHalf,
      Fee = fee,
      SyncedAt = Now,
      IssuedAt = Now,
      Key = Key,
    };
}
