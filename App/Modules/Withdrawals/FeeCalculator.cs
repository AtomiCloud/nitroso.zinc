using CSharp_Result;
using Domain;

namespace App.Modules.Withdrawals;

public class FeeCalculator(IFeeRepository repo) : IFeeCalculator
{
  // no effective row = zero-zero: fees only exist once an admin queues one
  public Task<Result<FeeSpec>> Current(FeeType type)
  {
    return repo.GetCurrent(type)
      .Then(
        c =>
          c == null
            ? FeeSpec.None
            : new FeeSpec
            {
              Percentage = c.Percentage,
              FlatAmount = c.FlatAmount,
              Cap = c.Cap,
            },
        Errors.MapNone
      );
  }

  // Rounded to even cents so the ledger, the payout and the user-visible
  // numbers always agree; capped at the amount so a fee can never exceed
  // what is being moved (e.g. a flat fee on a tiny amount), and at the
  // admin-set Cap when one exists
  public Task<Result<decimal>> Compute(FeeType type, decimal amount)
  {
    return this.Current(type)
      .Then(
        spec => spec.Fee(amount),
        Errors.MapNone
      );
  }
}
