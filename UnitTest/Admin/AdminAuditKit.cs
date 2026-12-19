using App.Modules.Admin.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Admin;

// A settable actor: who the audit log believes is calling (admin by default).
public sealed class TestAuditActor : IAdminAuditActor
{
  public string Id { get; set; } = "admin-auditor";
  public string Kind { get; set; } = AdminAuditActorKinds.Admin;
  public (string Id, string Kind) Current() => (Id, Kind);
}

// An audit log that fails every write: the action must roll back with it.
public sealed class FailingAuditLog : IAdminAuditLog
{
  public int Calls;
  public Task<Result<Unit>> Record(AdminAuditEntry entry)
  {
    Interlocked.Increment(ref Calls);
    return Task.FromResult<Result<Unit>>(new InvalidOperationException("audit store down"));
  }
  public Task<Result<AdminAuditPage>> Search(AdminAuditQuery query, CancellationToken ct = default) =>
    throw new NotSupportedException();
}

public static class AdminAuditKit
{
  public static readonly IOptions<EncryptionOption> Encryption =
    Options.Create(new EncryptionOption { Secret = "unit-test-secret-0123456789abcdef" });

  public static AdminAuditLog Log(MainDbContext db, IAdminAuditActor actor) =>
    new(db, actor, Encryption, NullLogger<AdminAuditLog>.Instance);

  public static async Task<List<AdminAuditEventData>> Rows(MainDbContext db, Func<IQueryable<AdminAuditEventData>, IQueryable<AdminAuditEventData>> filter) =>
    await filter(db.AdminAuditEvents.AsNoTracking()).OrderBy(x => x.Seq).ToListAsync();

  // every column of the rows as the database stores them (for the no-PII assertions)
  public static async Task<string> RawText(MainDbContext db, Guid? walletId = null, Guid? withdrawalId = null) =>
    string.Join("\n", await db.Database.SqlQuery<string>(
      $"SELECT row_to_json(a)::text AS \"Value\" FROM \"AdminAuditEvents\" a WHERE a.\"WalletId\" = {walletId} OR a.\"WithdrawalId\" = {withdrawalId}").ToListAsync());
}

// In-memory audit log for the fake-edge harnesses: refuses a write outside a (fake) transaction, like the
// real one, and its entries roll back with the harness snapshot.
public sealed class RecordingAuditLog(Func<bool>? inTransaction = null) : IAdminAuditLog
{
  public List<AdminAuditEntry> Entries { get; set; } = [];
  public TestAuditActor Actor { get; } = new();
  // the audit store is down: every write fails
  public bool Fail { get; set; }

  public Task<Result<Unit>> Record(AdminAuditEntry entry)
  {
    if (entry.StaffOnly && Actor.Kind is AdminAuditActorKinds.User or AdminAuditActorKinds.System)
      return Task.FromResult<Result<Unit>>(new Unit());
    if (Fail)
      return Task.FromResult<Result<Unit>>(new InvalidOperationException("audit store down"));
    if (inTransaction != null && !inTransaction())
      return Task.FromResult<Result<Unit>>(new InvalidOperationException($"'{entry.Type}' recorded outside a transaction"));
    Entries.Add(entry);
    return Task.FromResult<Result<Unit>>(new Unit());
  }

  public IReadOnlyList<AdminAuditEntry> Of(string type) => Entries.Where(e => e.Type == type).ToArray();

  public Task<Result<AdminAuditPage>> Search(AdminAuditQuery query, CancellationToken ct = default) =>
    throw new NotSupportedException();
}

// A fake transaction: tracks whether code runs inside one (for RecordingAuditLog's same-transaction check).
public sealed class FlagTransactionManager : Domain.ITransactionManager
{
  public bool InTx { get; private set; }
  public async Task<Result<T>> Start<T>(Func<Task<Result<T>>> func)
  {
    InTx = true;
    try { return await func(); }
    finally { InTx = false; }
  }
}
