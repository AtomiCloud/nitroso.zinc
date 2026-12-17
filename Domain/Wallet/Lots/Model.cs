using System.Collections.Immutable;

namespace Domain.Wallet.Lots;

public enum LotSource { Card, PayNow, AdminCredit, Promo, Unknown }
public enum LotContainer { Usable, BookingReserve, WithdrawReserve }

public record WalletLot(
  Guid Id, Guid WalletId, LotSource Source, Guid? PaymentId, DateTime CreatedAt,
  decimal Original, decimal Usable, decimal BookingReserve, decimal WithdrawReserve
);
public record LotMovement(Guid LotId, Guid TransactionId, LotContainer? From, LotContainer? To, decimal Amount);
public record LotSlice(Guid LotId, decimal Amount);
public record LotPick(Guid LotId, decimal Amount);
public record LotState(Guid WalletId)
{
  public ImmutableArray<WalletLot> Lots { get; init; } = [];
  public ImmutableDictionary<Guid, ImmutableArray<LotSlice>> Bookings { get; init; } = ImmutableDictionary<Guid, ImmutableArray<LotSlice>>.Empty;
  public ImmutableDictionary<Guid, ImmutableArray<LotSlice>> CollectedBookings { get; init; } = ImmutableDictionary<Guid, ImmutableArray<LotSlice>>.Empty;
  public ImmutableDictionary<Guid, ImmutableArray<LotSlice>> PriorityFees { get; init; } = ImmutableDictionary<Guid, ImmutableArray<LotSlice>>.Empty;
  public ImmutableDictionary<Guid, ImmutableArray<LotSlice>> Withdrawals { get; init; } = ImmutableDictionary<Guid, ImmutableArray<LotSlice>>.Empty;
  public WalletRecord Balance { get; init; } = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 };
}
public record LotChange(LotState State, ImmutableArray<LotMovement> Movements);
