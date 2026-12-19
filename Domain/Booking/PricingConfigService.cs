using CSharp_Result;
using Domain.Audit;
using Domain.Timings;

namespace Domain.Booking;

// Admin mutations of the pricing configuration that lives next to bookings: priority-queue settings and
// allowlist, KTMB cost and KTMB FX. Each change is written together with its admin audit row (one
// transaction): the config row commits with its trail row or not at all.
public interface IPricingConfigService
{
  Task<Result<PrioritySettingsPrincipal>> SetPrioritySettings(PrioritySettingsRecord record);

  Task<Result<PriorityAccess>> AddPriorityAccess(string userId);

  Task<Result<Unit?>> RemovePriorityAccess(string userId);

  Task<Result<KtmbCostChange>> SetKtmbCost(TrainDirection direction, decimal cost, DateTime? effectiveAt);

  Task<Result<KtmbFxRateChange>> SetKtmbFxRate(decimal rate, DateTime? effectiveAt);
}

public class PricingConfigService(
  IPrioritySettingsRepository prioritySettings,
  IPriorityAccessRepository priorityAccess,
  IKtmbCostRepository ktmbCost,
  IKtmbFxRateRepository ktmbFx,
  ITransactionManager? transaction = null,
  IAdminAuditLog? audit = null
) : IPricingConfigService
{
  private Task<Result<T>> InTransaction<T>(Func<Task<Result<T>>> action) =>
    transaction == null ? action() : transaction.Start(action);

  public Task<Result<PrioritySettingsPrincipal>> SetPrioritySettings(PrioritySettingsRecord record) =>
    this.InTransaction<PrioritySettingsPrincipal>(async () =>
    {
      var before = await prioritySettings.GetCurrent();
      if (before.IsFailure()) return before.FailureOrDefault()!;
      var created = await prioritySettings.Create(record);
      if (created.IsFailure()) return created;
      return await audit.Pass(created.SuccessOrDefault(),
        PricingAudit.PrioritySettingsSet(created.SuccessOrDefault(), before.SuccessOrDefault()));
    });

  public Task<Result<PriorityAccess>> AddPriorityAccess(string userId) =>
    this.InTransaction<PriorityAccess>(async () =>
    {
      // adding a user who is already allowlisted changes nothing and so leaves no row
      var had = await priorityAccess.Contains(userId);
      if (had.IsFailure()) return had.FailureOrDefault()!;
      var added = await priorityAccess.Add(userId);
      if (added.IsFailure() || had.SuccessOrDefault()) return added;
      return await audit.Pass(added.SuccessOrDefault(), PricingAudit.PriorityAccessAdded(userId));
    });

  public Task<Result<Unit?>> RemovePriorityAccess(string userId) =>
    this.InTransaction<Unit?>(async () =>
    {
      var removed = await priorityAccess.Remove(userId);
      // a user who was not allowlisted changes nothing and so leaves no row
      if (removed.IsFailure() || removed.SuccessOrDefault() == null) return removed;
      return await audit.Pass<Unit?>(removed.SuccessOrDefault(), PricingAudit.PriorityAccessRemoved(userId));
    });

  public Task<Result<KtmbCostChange>> SetKtmbCost(TrainDirection direction, decimal cost, DateTime? effectiveAt) =>
    this.InTransaction(() => ktmbCost.Add(direction, cost, effectiveAt)
      .ThenAwait(c => audit.Pass(c, PricingAudit.KtmbCostQueued(c))));

  public Task<Result<KtmbFxRateChange>> SetKtmbFxRate(decimal rate, DateTime? effectiveAt) =>
    this.InTransaction(() => ktmbFx.Add(rate, effectiveAt)
      .ThenAwait(c => audit.Pass(c, PricingAudit.KtmbFxQueued(c))));
}
