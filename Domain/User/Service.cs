using CSharp_Result;
using Domain.Audit;

namespace Domain.User;

public class UserService(
  IUserRepository repo,
  ITransactionManager? transaction = null,
  IAdminAuditLog? audit = null
) : IUserService
{
  private Task<Result<T>> InTransaction<T>(Func<Task<Result<T>>> action) =>
    transaction == null ? action() : transaction.Start(action);

  public Task<Result<IEnumerable<UserPrincipal>>> Search(UserSearch search)
  {
    return repo.Search(search);
  }

  public Task<Result<User?>> GetById(string id)
  {
    return repo.GetById(id);
  }

  public Task<Result<User?>> GetByUsername(string username)
  {
    return repo.GetByUsername(username);
  }

  public Task<Result<bool>> Exists(string username)
  {
    return repo.Exists(username);
  }

  public Task<Result<UserPrincipal>> Create(string id, UserRecord record)
  {
    return repo.Create(id, record);
  }

  public Task<Result<UserPrincipal?>> Update(string id, UserRecord record)
  {
    return repo.Update(id, record);
  }

  // Extra roles feed discount and priority targeting (what a user is charged), so granting or removing one is a
  // pricing change: audited in the same transaction. Granting a role the user already has, or removing one they
  // do not, changes nothing and so writes no row.
  public Task<Result<UserPrincipal?>> AddExtraRole(string id, string role)
  {
    return this.InTransaction<UserPrincipal?>(async () =>
    {
      var before = await repo.GetById(id);
      if (before.IsFailure()) return before.FailureOrDefault()!;
      var had = before.SuccessOrDefault()?.Principal.Record.ExtraRoles.Contains(role) == true;
      var granted = await repo.AddExtraRole(id, role);
      if (granted.IsFailure() || granted.SuccessOrDefault() == null || had) return granted;
      return await audit.Pass<UserPrincipal?>(granted.SuccessOrDefault(), PricingAudit.ExtraRoleGranted(id, role));
    });
  }

  public Task<Result<UserPrincipal?>> RemoveExtraRole(string id, string role)
  {
    return this.InTransaction<UserPrincipal?>(async () =>
    {
      var removed = await repo.RemoveExtraRole(id, role);
      if (removed.IsFailure() || removed.SuccessOrDefault() == null) return removed;
      return await audit.Pass<UserPrincipal?>(removed.SuccessOrDefault(), PricingAudit.ExtraRoleRemoved(id, role));
    });
  }

  public Task<Result<UserPrincipal?>> SetEmailNotifications(string id, bool enabled)
  {
    return repo.SetEmailNotifications(id, enabled);
  }

  public Task<Result<Unit?>> Delete(string id)
  {
    return repo.Delete(id);
  }
}
