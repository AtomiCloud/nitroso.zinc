using CSharp_Result;
using Domain.Audit;

namespace Domain.Discount;

public class DiscountService(
  IDiscountRepository repo,
  ITransactionManager? transaction = null,
  IAdminAuditLog? audit = null
) : IDiscountService
{
  // pricing config change + its admin audit row commit together or not at all (no transaction manager:
  // tests that do not wire one run the action directly and record nothing)
  private Task<Result<T>> InTransaction<T>(Func<Task<Result<T>>> action) =>
    transaction == null ? action() : transaction.Start(action);

  public Task<Result<IEnumerable<DiscountPrincipal>>> Search(DiscountSearch search)
  {
    return repo.Search(search);
  }

  public Task<Result<DiscountPrincipal?>> Get(Guid id)
  {
    return repo.Get(id);
  }

  public Task<Result<DiscountPrincipal>> Create(DiscountRecord record, DiscountTarget target)
  {
    return this.InTransaction(() =>
      repo.Create(record, target).ThenAwait(d => audit.Pass(d, PricingAudit.DiscountCreated(d))));
  }

  public Task<Result<DiscountPrincipal?>> Update(
    Guid id,
    DiscountStatus? status,
    DiscountRecord? record,
    DiscountTarget? target
  )
  {
    return this.InTransaction<DiscountPrincipal?>(async () =>
    {
      var before = await this.Before(id);
      if (before.IsFailure()) return before.FailureOrDefault()!;
      var updated = await repo.Update(id, status, record, target);
      // an unknown discount changes nothing and so leaves no row
      if (updated.IsFailure() || updated.SuccessOrDefault() is not { } d) return updated;
      return await audit.Pass<DiscountPrincipal?>(d, PricingAudit.DiscountUpdated(d, before.SuccessOrDefault()));
    });
  }

  // the discount as it is now (null when unknown), for the audit row of an update or delete
  private async Task<Result<DiscountPrincipal?>> Before(Guid id)
  {
    if (audit == null) return (DiscountPrincipal?)null;
    return await repo.Get(id);
  }

  public Task<Result<Unit?>> Delete(Guid id)
  {
    return this.InTransaction<Unit?>(async () =>
    {
      var before = await this.Before(id);
      if (before.IsFailure()) return before.FailureOrDefault()!;
      var deleted = await repo.Delete(id);
      if (deleted.IsFailure() || deleted.SuccessOrDefault() == null) return deleted;
      return await audit.Pass<Unit?>(deleted.SuccessOrDefault(), PricingAudit.DiscountDeleted(id, before.SuccessOrDefault()));
    });
  }
}
