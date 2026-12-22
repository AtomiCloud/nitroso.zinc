using CSharp_Result;

namespace Domain.CashFloat;

// The owner's "cash float" view: what BunnyBooker owes its customers, summed over every customer wallet
// EXCEPT the wallets on the owner's exclusion list (the owner's own and internal / test wallets).
// Usable + WithdrawReserve is cash a customer can ask back; BookingReserve is cash tied to open bookings.
public record CashFloatTotals
{
  // every wallet row in the group, empty wallets included
  public required int WalletCount { get; init; }
  // wallets holding a NON-ZERO amount in that part (Any = at least one of the three parts non-zero)
  public int UsableWallets { get; init; }
  public int WithdrawingWallets { get; init; }
  public int InBookingsWallets { get; init; }
  public int AnyMoneyWallets { get; init; }
  public required decimal Usable { get; init; }
  public required decimal WithdrawReserve { get; init; }
  public required decimal BookingReserve { get; init; }
  public decimal Total => this.Usable + this.WithdrawReserve + this.BookingReserve;
}

// One wallet the owner chose to leave out of the float. Shown with its own balances so nothing disappears.
public record CashFloatExclusion
{
  public required string UserId { get; init; }
  public string? Username { get; init; }
  public string? Email { get; init; }
  public required string Note { get; init; }
  public required string AddedBy { get; init; }
  public required DateTime AddedAt { get; init; }
  // null when the user has no wallet row (yet)
  public Guid? WalletId { get; init; }
  public required decimal Usable { get; init; }
  public required decimal WithdrawReserve { get; init; }
  public required decimal BookingReserve { get; init; }
}

public record AirwallexBalance
{
  public required string Currency { get; init; }
  public required decimal Available { get; init; }
  public required decimal Pending { get; init; }
  public required decimal Total { get; init; }
}

// The gateway side. Unavailable (Balances empty) when the call failed: the page still shows the float.
public record AirwallexFloat
{
  public required bool Available { get; init; }
  public required IReadOnlyList<AirwallexBalance> Balances { get; init; }
  public DateTime? AsOf { get; init; }
}

// "Covers?" = Airwallex available (SGD) minus what customers can still draw (Usable + WithdrawReserve).
// BookingReserve is not subtracted: it is already committed to booking costs, not owed back as cash.
public record CashFloatCover
{
  public required decimal AirwallexAvailable { get; init; }
  public required decimal Owed { get; init; }
  public required decimal Margin { get; init; }
  public bool Covers => this.Margin >= 0;
}

public record CashFloatOverview
{
  public required DateTime GeneratedAt { get; init; }
  public required string Currency { get; init; }
  public required CashFloatTotals Customers { get; init; }
  public required CashFloatTotals Excluded { get; init; }
  public required IReadOnlyList<CashFloatExclusion> Exclusions { get; init; }
  public required AirwallexFloat Airwallex { get; init; }
  public CashFloatCover? Cover { get; init; }
}

public static class CashFloatMath
{
  public const string Currency = "SGD";

  // null when the Airwallex SGD balance is not known
  public static CashFloatCover? Cover(AirwallexFloat airwallex, CashFloatTotals customers)
  {
    if (!airwallex.Available) return null;
    var sgd = airwallex.Balances.FirstOrDefault(b => string.Equals(b.Currency, Currency, StringComparison.OrdinalIgnoreCase));
    if (sgd == null) return null;
    var owed = customers.Usable + customers.WithdrawReserve;
    return new CashFloatCover { AirwallexAvailable = sgd.Available, Owed = owed, Margin = sgd.Available - owed };
  }
}

public static class CashFloatCodes
{
  public const string UserNotFound = "cash_float_user_not_found";
  public const string AlreadyExcluded = "cash_float_already_excluded";
  public const string NotExcluded = "cash_float_not_excluded";
  public const string NoteRequired = "cash_float_note_required";
  public const string ActorNotOwner = "cash_float_actor_not_owner";
}

public class CashFloatException(string code, int status, string message) : Exception(message)
{
  public string Code => code;
  public int Status => status;

  public static CashFloatException UserNotFound(string userId) =>
    new(CashFloatCodes.UserNotFound, 404, $"User '{userId}' does not exist");

  public static CashFloatException AlreadyExcluded(string userId) =>
    new(CashFloatCodes.AlreadyExcluded, 409, $"User '{userId}' is already excluded from the cash float");

  public static CashFloatException NotExcluded(string userId) =>
    new(CashFloatCodes.NotExcluded, 404, $"User '{userId}' is not on the exclusion list");

  public static CashFloatException NoteRequired() =>
    new(CashFloatCodes.NoteRequired, 400, "A note is required (say why this wallet is excluded)");
}

public interface IAirwallexBalanceSource
{
  // never throws: a failure is an Unavailable answer (cached 60 s)
  Task<AirwallexFloat> Current(CancellationToken ct = default);
}

public interface ICashFloatRepository
{
  Task<Result<CashFloatOverview>> Overview(IAirwallexBalanceSource gateway, CancellationToken ct = default);

  // identifier is a user id or an email (exact, case-insensitive); resolves to one user
  Task<Result<CashFloatExclusion>> Exclude(string identifier, string note, string actorId);

  Task<Result<CashFloatExclusion>> Include(string userId, string actorId);
}
