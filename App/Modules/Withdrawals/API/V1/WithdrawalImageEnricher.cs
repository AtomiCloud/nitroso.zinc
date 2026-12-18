using App.Modules.Bookings.API.V1;
using CSharp_Result;
using Domain.Booking;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.API.V1;

public interface IWithdrawalImageEnricher
{
  Task<Result<WithdrawalPrincipalRes>> Enrich(WithdrawalPrincipalRes booking);
  Task<Result<IEnumerable<WithdrawalPrincipalRes>>> Enrich(
    IEnumerable<WithdrawalPrincipalRes> booking
  );
  Task<Result<WithdrawalRes>> Enrich(WithdrawalRes booking);
}

public class WithdrawalImageEnricher(IWithdrawalStorage storage) : IWithdrawalImageEnricher
{
  public async Task<Result<WithdrawalPrincipalRes>> Enrich(WithdrawalPrincipalRes booking)
  {
    if (booking.PayoutReceipt is { } receipt)
    {
      var signed = await storage.Get(receipt.Key);
      if (signed.IsFailure()) return signed.FailureOrDefault();
      booking = booking with { PayoutReceipt = receipt with { Url = signed.SuccessOrDefault() } };
    }
    if (booking.Complete?.Receipt == null)
      return booking;

    return await storage
      .Get(booking.Complete.Receipt)
      .Select(link => booking with { Complete = booking.Complete with { Receipt = link } });
  }

  public async Task<Result<IEnumerable<WithdrawalPrincipalRes>>> Enrich(
    IEnumerable<WithdrawalPrincipalRes> booking
  )
  {
    var r = booking.Select(x => this.Enrich(x));
    var ret = await Task.WhenAll(r);
    return ret.ToResultOfSeq();
  }

  public async Task<Result<WithdrawalRes>> Enrich(WithdrawalRes booking)
  {
    var principal = await this.Enrich(booking.Principal);
    if (principal.IsFailure()) return principal.FailureOrDefault();
    var legs = new List<WithdrawalLegRes>();
    foreach (var leg in booking.Legs)
    {
      if (leg.Receipt is not { } receipt) { legs.Add(leg); continue; }
      var signed = await storage.Get(receipt.Key);
      if (signed.IsFailure()) return signed.FailureOrDefault();
      legs.Add(leg with { Receipt = receipt with { Url = signed.Get() } });
    }
    return booking with { Principal = principal.Get(), Legs = legs };
  }
}
