using System.Diagnostics;
using System.Reflection;
using App.Modules.Withdrawals.API.V1;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Withdrawal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Wallets;
namespace UnitTest.Withdrawals;

public class WithdrawalUpgradeCancelTests
{
  private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
  private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
  private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");
  private static readonly Guid Missing = Guid.Parse("00000000-0000-0000-0000-0000000000ff");

  private static Withdrawal W(Guid id, WithdrawStatus status = WithdrawStatus.Pending, decimal? amountOrNull = null,
    string? email = "u@example.com", bool notifications = true, string? note = null) => WithAmount(id, status, amountOrNull ?? 100 + id.ToByteArray()[15], email, notifications, note);

  // distinct default amounts per id: equal amounts in one wallet are (rightly) ambiguous
  private static Withdrawal WithAmount(Guid id, WithdrawStatus status, decimal amount, string? email, bool notifications, string? note) => new()
  {
    Principal = new()
    {
      Id = id, CreatedAt = DateTime.UtcNow, Status = new() { Status = status },
      Record = new() { Amount = amount, Method = WithdrawalMethod.PayNow, PayNowNumber = "91234567", PayeeName = "Jane" },
      Payout = null,
      Complete = note == null ? null : new() { CompletedAt = DateTime.UtcNow, CompleterId = "u1", Note = note, Receipt = null },
    },
    User = new() { Id = "u1", Record = new() { Username = "u", Email = email, EmailNotifications = notifications } },
    Wallet = new() { Id = Guid.NewGuid(), UserId = "u1", Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = amount } },
    Completer = null,
  };

  private sealed class Clock : TimeProvider
  {
    public DateTimeOffset Now = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
  }

  private sealed class Harness
  {
    public Dictionary<Guid, Withdrawal> Store { get; } = [];
    public List<Guid> Cancels { get; } = [];
    public HashSet<Guid> FailCancel { get; } = [];
    public List<Guid> Emails { get; } = [];
    public List<string?> EmailTo { get; } = [];
    public string? EmailAfterCancel;
    public HashSet<Guid> EmailClaimed { get; } = [];
    public bool Gate = true;
    public bool Pieces;
    public Clock Time { get; } = new();
    public IWithdrawalUpgradeCancelService Service = null!;
    public bool SearchFails;
    public int SearchCount;
    public int SiblingAtSearch;
    public Withdrawal? Sibling;
    public List<WithdrawalSearch> Searches { get; } = [];
    // runs right AFTER a sibling read is answered: a concurrent status change between reads
    public Action? AfterSearch;
    public string? EmailThrows;
    public int Scopes;
    public int OpenScopes;
    public int MaxOpenScopes;
  }

  private class ServiceProxy : DispatchProxy
  {
    public Harness H { get; set; } = null!;
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
      switch (m!.Name)
      {
        case nameof(IWithdrawalService.Get):
          return Task.FromResult<Result<Withdrawal?>>(H.Store.TryGetValue((Guid)a![0]!, out var w) ? w : null);
        case nameof(IWithdrawalService.Cancel):
          var id = (Guid)a![0]!;
          H.Cancels.Add(id);
          if (H.FailCancel.Contains(id)) return Task.FromResult<Result<WithdrawalPrincipal>>(new InvalidOperationException("boom " + id));
          var cur = H.Store[id];
          if (cur.Principal.Status.Status != WithdrawStatus.Pending)
            return Task.FromResult<Result<WithdrawalPrincipal>>(new InvalidWithdrawalOperationException(cur.Principal.Status.Status, "Cancel"));
          var done = cur with { Principal = cur.Principal with
          {
            Status = new() { Status = WithdrawStatus.Cancel },
            Complete = new() { CompletedAt = DateTime.UtcNow, CompleterId = (string)a[1]!, Note = (string)a[2]!, Receipt = null },
          } };
          if (H.EmailAfterCancel != null)
            done = done with { User = done.User with { Record = done.User.Record with { Email = H.EmailAfterCancel } } };
          H.Store[id] = done;
          return Task.FromResult<Result<WithdrawalPrincipal>>(done.Principal);
        case nameof(IWithdrawalService.Search):
          var search = (WithdrawalSearch)a![0]!;
          H.Searches.Add(search);
          if (++H.SearchCount == H.SiblingAtSearch) H.Store[H.Sibling!.Principal.Id] = H.Sibling!;
          if (H.SearchFails) return Task.FromResult<Result<IEnumerable<WithdrawalPrincipal>>>(new InvalidOperationException("search down"));
          var answer = H.Store.Values.Where(x => x.User.Id == search.UserId
                && (search.Status == null || x.Principal.Status.Status == search.Status)
                && (search.Statuses == null || search.Statuses.Contains(x.Principal.Status.Status))
                && (search.Min == null || x.Principal.Record.Amount >= search.Min) && (search.Max == null || x.Principal.Record.Amount <= search.Max))
              .OrderBy(x => x.Principal.Id).Select(x => x.Principal).Skip(search.Skip).Take(search.Limit).ToArray();
          H.AfterSearch?.Invoke();
          return Task.FromResult<Result<IEnumerable<WithdrawalPrincipal>>>(answer);
        default: throw new InvalidOperationException("Unexpected service call " + m.Name);
      }
    }
  }

  private sealed class FakeEmail(Harness h) : IWithdrawalEmailService
  {
    public Task<Result<EmailSendOutcome>> SendWithdrawalCompleted(Withdrawal w, IReadOnlyList<WithdrawalEmailLeg> legs) => throw new NotSupportedException();
    public Task<Result<EmailSendOutcome>> SendPayNowDetailsRequired(Withdrawal w) => throw new NotSupportedException();
    public Task<Result<EmailSendOutcome>> SendCardRefundReturned(Withdrawal w, WithdrawalLeg leg) => throw new NotSupportedException();
    public Task<Result<EmailSendOutcome>> SendCancelledUpgrade(Withdrawal w)
    {
      if (h.EmailThrows != null) throw new IOException(h.EmailThrows);
      // same decisions as the real service: address + policy, then an at-most-once claim
      if (!WithdrawalEmailPolicy.HasAddress(w.User.Record)) return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.SkippedNoEmail);
      if (!WithdrawalEmailPolicy.ShouldSend(w.User.Record, WithdrawalEmailKind.CancelledUpgrade)) return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.SkippedOptOut);
      if (!h.EmailClaimed.Add(w.Principal.Id)) return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.SkippedAlreadySent);
      h.Emails.Add(w.Principal.Id);
      h.EmailTo.Add(w.User.Record.Email);
      return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.Sent);
    }
  }

  // one unit of work per call, like a fresh DI scope / DbContext
  private sealed class Scope(Harness h, IWithdrawalService svc, IWithdrawalEmailService mail) : IUpgradeCancelScope
  {
    public async Task<T> Run<T>(Func<IWithdrawalService, IWithdrawalEmailService, Task<T>> work)
    {
      h.Scopes++; h.OpenScopes++; h.MaxOpenScopes = Math.Max(h.MaxOpenScopes, h.OpenScopes);
      try { return await work(svc, mail); } finally { h.OpenScopes--; }
    }
  }

  private sealed class Gate(Harness h) : IUpgradeCancelGate { public bool Open => h.Gate; }
  private sealed class Probe(Harness h) : IWithdrawalFlowProbe { public bool IsLegacy(Withdrawal w) => !h.Pieces; }

  private static Harness Make(params Withdrawal[] ws)
  {
    var h = new Harness();
    foreach (var w in ws) h.Store[w.Principal.Id] = w;
    var proxy = DispatchProxy.Create<IWithdrawalService, ServiceProxy>();
    ((ServiceProxy)(object)proxy).H = h;
    h.Service = new WithdrawalUpgradeCancelService(new Scope(h, proxy, new FakeEmail(h)), new Gate(h), new Probe(h), h.Time);
    return h;
  }

  private static async Task<UpgradeCancelReport> Dry(Harness h, params Guid[] ids) =>
    (await h.Service.Run(ids, true, null)).SuccessOrDefault()!;

  [Fact]
  public async Task Dry_run_lists_every_id_and_writes_nothing()
  {
    var h = Make(W(A, amountOrNull: 12.5m), W(B, WithdrawStatus.Processing), W(C, email: null));
    var r = await Dry(h, A, B, C, Missing);
    r.DryRun.Should().BeTrue();
    r.ConfirmToken.Should().NotBeEmpty();
    var byId = r.Entries.ToDictionary(e => e.WithdrawalId);
    byId[A].Should().BeEquivalentTo(new { Outcome = UpgradeCancelOutcome.WouldCancel, Eligible = true, Amount = (decimal?)12.5m, UserEmailPresent = true, Status = (WithdrawStatus?)WithdrawStatus.Pending });
    byId[B].Outcome.Should().Be(UpgradeCancelOutcome.NotEligible);
    byId[B].Eligible.Should().BeFalse();
    byId[B].Reason.Should().Contain("Processing");
    byId[C].UserEmailPresent.Should().BeFalse();
    byId[Missing].Outcome.Should().Be(UpgradeCancelOutcome.NotFound);
    h.Cancels.Should().BeEmpty();
    h.Emails.Should().BeEmpty();
    h.Store.Values.Select(x => x.Principal.Status.Status).Should().Equal(WithdrawStatus.Pending, WithdrawStatus.Processing, WithdrawStatus.Pending);
  }

  [Fact]
  public async Task Equal_amount_pending_withdrawals_in_one_wallet_are_ambiguous_and_never_cancelled()
  {
    // A and B have the same amount; the third equal-amount one is NOT in the request but still counts
    var h = Make(W(A, amountOrNull: 40), W(B, amountOrNull: 40), W(C, amountOrNull: 41), W(Missing, amountOrNull: 41));
    var r = await Dry(h, A, B, C);
    r.Entries.Should().OnlyContain(e => e.Outcome == UpgradeCancelOutcome.AmbiguousLineage && !e.Eligible);
    r.Entries.Should().OnlyContain(e => e.Reason!.StartsWith("ambiguous_lineage"));
    var applied = (await h.Service.Run([A, B, C], false, r.ConfirmToken, default, true)).SuccessOrDefault()!;
    applied.Entries.Should().OnlyContain(e => e.Outcome == UpgradeCancelOutcome.AmbiguousLineage);
    h.Cancels.Should().BeEmpty();
    h.Emails.Should().BeEmpty();
  }

  [Fact]
  public async Task Apply_sends_no_email_by_default_and_a_rerun_neither_recancels_nor_emails()
  {
    var h = Make(W(A, amountOrNull: 40), W(B, amountOrNull: 41));
    var token = (await Dry(h, A, B)).ConfirmToken;
    var applied = (await h.Service.Run([A, B], false, token)).SuccessOrDefault()!;
    applied.Entries.Should().OnlyContain(e => e.Outcome == UpgradeCancelOutcome.Cancelled && e.Email == null && e.EmailError == null);
    h.Cancels.Should().HaveCount(2);
    h.Emails.Should().BeEmpty("owner rule: no customer email from a migration tool unless asked for");
    // the re-run (even with notifyCustomers=false again) is quiet too
    var token2 = (await Dry(h, A, B)).ConfirmToken;
    (await h.Service.Run([A, B], false, token2)).SuccessOrDefault()!.Entries
      .Should().OnlyContain(e => e.Outcome == UpgradeCancelOutcome.AlreadyCancelled && e.Email == null);
    h.Emails.Should().BeEmpty();
    h.Cancels.Should().HaveCount(2);
  }

  [Fact]
  public async Task A_unique_amount_is_cancelled_while_its_ambiguous_siblings_are_left_alone()
  {
    var h = Make(W(A, amountOrNull: 40), W(B, amountOrNull: 40), W(C, amountOrNull: 99));
    var token = (await Dry(h, A, B, C)).ConfirmToken;
    var r = (await h.Service.Run([A, B, C], false, token, default, true)).SuccessOrDefault()!;
    r.Entries.ToDictionary(e => e.WithdrawalId, e => e.Outcome).Should().BeEquivalentTo(new Dictionary<Guid, UpgradeCancelOutcome>
    {
      [A] = UpgradeCancelOutcome.AmbiguousLineage, [B] = UpgradeCancelOutcome.AmbiguousLineage, [C] = UpgradeCancelOutcome.Cancelled,
    });
    h.Cancels.Should().Equal(C);
  }

  [Theory]
  [InlineData(WithdrawStatus.Processing)]
  [InlineData(WithdrawStatus.RequireManualIntervention)]
  public async Task An_equal_amount_sibling_that_still_holds_a_reserve_makes_the_target_ambiguous(WithdrawStatus siblingStatus)
  {
    var h = Make(W(A, amountOrNull: 40), W(B, siblingStatus, amountOrNull: 40));
    (await Dry(h, A)).Entries[0].Outcome.Should().Be(UpgradeCancelOutcome.AmbiguousLineage);
    // settled siblings hold no reserve
    var done = Make(W(A, amountOrNull: 40), W(B, WithdrawStatus.Completed, amountOrNull: 40), W(C, WithdrawStatus.Cancel, amountOrNull: 40));
    (await Dry(done, A)).Entries[0].Outcome.Should().Be(UpgradeCancelOutcome.WouldCancel);
  }

  [Fact]
  public async Task A_sibling_beyond_any_page_size_still_counts()
  {
    var h = Make(W(A, amountOrNull: 40));
    // 450 other pending rows with distinct amounts; the equal-amount sibling sorts last
    for (var i = 0; i < 450; i++)
    {
      var id = Guid.Parse($"00000000-0000-0000-0000-{i + 1000:D12}");
      h.Store[id] = W(id, amountOrNull: 1000 + i);
    }
    var sibling = Guid.Parse("ffffffff-0000-0000-0000-000000000001");
    h.Store[sibling] = W(sibling, amountOrNull: 40);
    var r = await Dry(h, A);
    r.Entries[0].Outcome.Should().Be(UpgradeCancelOutcome.AmbiguousLineage);
  }

  [Fact]
  public async Task A_sibling_that_returns_to_pending_after_the_plan_is_caught_just_before_the_cancel()
  {
    var h = Make(W(A, amountOrNull: 40));
    var token = (await Dry(h, A)).ConfirmToken;
    h.SearchCount = 0;
    h.SiblingAtSearch = 2; // search 1 = the apply-time plan, search 2 = the check right before Cancel
    h.Sibling = W(B, amountOrNull: 40);
    var e = (await h.Service.Run([A], false, token, default, true)).SuccessOrDefault()!.Entries[0];
    e.Outcome.Should().Be(UpgradeCancelOutcome.AmbiguousLineage);
    h.Cancels.Should().BeEmpty();
  }

  // Review residual: the guard used to read each reserve-holding status in its own query, so a
  // sibling moving Processing -> Pending (payout rejected, requeue) between the Pending read and the
  // Processing read was in neither answer. It now reads all of them in ONE query.
  [Fact]
  public async Task A_sibling_moving_processing_to_pending_between_reads_cannot_slip_through()
  {
    var h = Make(W(A, amountOrNull: 40), W(B, WithdrawStatus.Processing, amountOrNull: 40));
    h.AfterSearch = () => h.Store[B] = W(B, WithdrawStatus.Pending, amountOrNull: 40);
    (await Dry(h, A)).Entries[0].Outcome.Should().Be(UpgradeCancelOutcome.AmbiguousLineage);
    var read = h.Searches.Should().ContainSingle("one consistent read per check, never one per status").Subject;
    read.Status.Should().BeNull();
    read.Statuses.Should().BeEquivalentTo([WithdrawStatus.Pending, WithdrawStatus.Processing, WithdrawStatus.RequireManualIntervention]);
    read.Min.Should().Be(40);
    read.Max.Should().Be(40);
  }

  [Fact]
  public async Task When_the_pending_list_cannot_be_read_everything_fails_closed()
  {
    var h = Make(W(A));
    h.SearchFails = true;
    (await Dry(h, A)).Entries[0].Outcome.Should().Be(UpgradeCancelOutcome.AmbiguousLineage);
  }

  [Fact]
  public async Task Email_delivery_errors_are_reported_without_leaking_the_exception_text()
  {
    var h = Make(W(A));
    h.EmailThrows = "550 rejected <someone@example.com>";
    var token = (await Dry(h, A)).ConfirmToken;
    var e = (await h.Service.Run([A], false, token, default, true)).SuccessOrDefault()!.Entries[0];
    e.Outcome.Should().Be(UpgradeCancelOutcome.Cancelled);
    e.EmailError.Should().Be(WithdrawalUpgradeCancelService.DeliveryFailed).And.NotContain("example.com");
  }

  [Fact]
  public async Task Pieces_flow_withdrawals_are_not_eligible()
  {
    var h = Make(W(A));
    h.Pieces = true;
    var r = await Dry(h, A);
    r.Entries[0].Outcome.Should().Be(UpgradeCancelOutcome.NotEligible);
    r.Entries[0].Reason.Should().Contain("legacy");
  }

  [Fact]
  public async Task Apply_needs_a_token_and_refuses_mismatches()
  {
    var h = Make(W(A), W(B));
    var token = (await Dry(h, A, B)).ConfirmToken;

    (await h.Service.Run([A, B], false, null)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    (await h.Service.Run([A, B], false, "garbage")).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    // a token for a different id set
    (await h.Service.Run([A], false, token)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    // a token for the same count of different ids
    (await h.Service.Run([A, C], false, token)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    // state changed after the dry run
    h.Store[B] = W(B, WithdrawStatus.Processing);
    (await h.Service.Run([A, B], false, token)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    // expired
    h.Store[B] = W(B);
    h.Time.Now = h.Time.Now.AddMinutes(31);
    (await h.Service.Run([A, B], false, token)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    h.Cancels.Should().BeEmpty();
    h.Emails.Should().BeEmpty();
  }

  [Fact]
  public async Task Apply_is_refused_while_pieces_are_off_but_dry_run_works()
  {
    var h = Make(W(A));
    h.Gate = false;
    var token = (await Dry(h, A)).ConfirmToken;
    (await h.Service.Run([A], false, token)).FailureOrDefault().Should().BeOfType<InvalidResyncRequestException>();
    h.Cancels.Should().BeEmpty();
  }

  [Fact]
  public async Task Apply_cancels_through_the_normal_path_with_the_note_and_emails_once()
  {
    var h = Make(W(A), W(B, notifications: false), W(C, email: null));
    var token = (await Dry(h, A, B, C)).ConfirmToken;
    var r = (await h.Service.Run([C, B, A], false, token, default, true)).SuccessOrDefault()!;
    r.Entries.Should().OnlyContain(e => e.Outcome == UpgradeCancelOutcome.Cancelled);
    h.Cancels.Should().BeEquivalentTo([A, B, C]);
    h.Store.Values.Should().OnlyContain(w => w.Principal.Status.Status == WithdrawStatus.Cancel
      && w.Principal.Complete!.Note == "Cancelled for the withdrawal upgrade");
    var email = r.Entries.ToDictionary(e => e.WithdrawalId, e => e.Email);
    email[A].Should().Be(EmailSendOutcome.Sent);
    email[B].Should().Be(EmailSendOutcome.Sent, "the cut-over notice is transactional and ignores the opt-out");
    email[C].Should().Be(EmailSendOutcome.SkippedNoEmail);
    h.Emails.Should().BeEquivalentTo([A, B]);
  }

  [Fact]
  public async Task One_failure_does_not_stop_the_others_and_a_rerun_neither_recancels_nor_reemails()
  {
    var h = Make(W(A), W(B), W(C));
    h.FailCancel.Add(B);
    var token = (await Dry(h, A, B, C)).ConfirmToken;
    var r = (await h.Service.Run([A, B, C], false, token, default, true)).SuccessOrDefault()!;
    var byId = r.Entries.ToDictionary(e => e.WithdrawalId);
    byId[A].Outcome.Should().Be(UpgradeCancelOutcome.Cancelled);
    byId[B].Outcome.Should().Be(UpgradeCancelOutcome.Failed);
    byId[B].Reason.Should().Contain("boom");
    byId[B].Email.Should().BeNull("no email for a withdrawal that was not cancelled");
    byId[C].Outcome.Should().Be(UpgradeCancelOutcome.Cancelled);
    h.Emails.Should().BeEquivalentTo([A, C]);

    // re-run (fresh dry run + token): A and C are skipped, B is retried
    h.FailCancel.Clear();
    var cancelsBefore = h.Cancels.Count;
    var token2 = (await Dry(h, A, B, C)).ConfirmToken;
    var r2 = (await h.Service.Run([A, B, C], false, token2, default, true)).SuccessOrDefault()!;
    var by2 = r2.Entries.ToDictionary(e => e.WithdrawalId);
    by2[A].Outcome.Should().Be(UpgradeCancelOutcome.AlreadyCancelled);
    by2[A].Email.Should().Be(EmailSendOutcome.SkippedAlreadySent);
    by2[C].Email.Should().Be(EmailSendOutcome.SkippedAlreadySent);
    by2[B].Outcome.Should().Be(UpgradeCancelOutcome.Cancelled);
    h.Cancels.Skip(cancelsBefore).Should().Equal(B);
    h.Emails.Should().BeEquivalentTo([A, C, B]);
    h.Emails.Count(x => x == A).Should().Be(1);
  }

  [Fact]
  public async Task A_withdrawal_cancelled_by_someone_else_is_not_touched_or_emailed()
  {
    var h = Make(W(A, WithdrawStatus.Cancel, note: "user cancelled"));
    var token = (await Dry(h, A)).ConfirmToken;
    var r = (await h.Service.Run([A], false, token, default, true)).SuccessOrDefault()!;
    r.Entries[0].Outcome.Should().Be(UpgradeCancelOutcome.NotEligible);
    h.Cancels.Should().BeEmpty();
    h.Emails.Should().BeEmpty();
  }

  [Fact]
  public async Task Every_id_is_read_and_cancelled_in_its_own_scope_so_a_failed_cancel_cannot_leak_into_the_next()
  {
    var h = Make(W(A), W(B), W(C));
    h.FailCancel.Add(A);
    var token = (await Dry(h, A, B, C)).ConfirmToken;
    var scopesAfterDry = h.Scopes;
    scopesAfterDry.Should().Be(6, "a read and a pending-list check per id");
    h.Scopes = 0;
    await h.Service.Run([A, B, C], false, token, default, true);
    // 3 reads + 3 pending-list checks (plan) + 3 apply units of work, never nested or shared
    h.Scopes.Should().Be(9);
    h.MaxOpenScopes.Should().Be(1);
  }

  [Fact]
  public async Task The_notice_goes_to_the_address_on_file_after_the_cancel_not_the_planned_snapshot()
  {
    var h = Make(W(A, email: "old@example.com"));
    h.EmailAfterCancel = "new@example.com";
    var token = (await Dry(h, A)).ConfirmToken;
    await h.Service.Run([A], false, token, default, true);
    h.EmailTo.Should().Equal("new@example.com");
  }

  [Fact]
  public async Task The_token_is_bound_to_the_email_presence_the_reviewer_saw()
  {
    var h = Make(W(A));
    var token = (await Dry(h, A)).ConfirmToken;
    h.Store[A] = W(A, email: null);
    (await h.Service.Run([A], false, token)).FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
  }

  [Theory]
  [InlineData("Cancelled for the withdrawal upgrade")]
  [InlineData("  cancelled FOR the withdrawal upgrade - sneaky")]
  public void Customers_cannot_forge_the_system_cancellation_note(string note)
  {
    new CancelWithdrawalReqValidator().Validate(new CancelWithdrawalReq(note)).IsValid.Should().BeFalse();
    new CancelWithdrawalReqValidator().Validate(new CancelWithdrawalReq("changed my mind")).IsValid.Should().BeTrue();
  }

  [Fact]
  public async Task Id_list_is_validated_and_deduplicated()
  {
    var h = Make(W(A));
    (await h.Service.Run([], true, null)).FailureOrDefault().Should().BeOfType<InvalidResyncRequestException>();
    (await h.Service.Run(Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).ToArray(), true, null))
      .FailureOrDefault().Should().BeOfType<InvalidResyncRequestException>();
    (await Dry(h, A, A, A)).Entries.Should().ContainSingle();
  }

  [Fact]
  public void Endpoint_is_admin_only_and_defaults_to_dry_run()
  {
    new CancelForUpgradeReq().DryRun.Should().BeTrue();
    var action = typeof(WithdrawalUpgradeController).GetMethod(nameof(WithdrawalUpgradeController.CancelForUpgrade))!;
    action.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
    action.GetCustomAttribute<Microsoft.AspNetCore.Mvc.HttpPostAttribute>()!.Template.Should().Be("cancel-for-upgrade");
    typeof(WithdrawalUpgradeController).GetCustomAttribute<Microsoft.AspNetCore.Mvc.RouteAttribute>()!.Template
      .Should().Be("api/v{version:apiVersion}/admin/withdrawals");
  }

  // ---------- real Postgres: migration + at-most-once claims ----------

  [LocalPostgresFact]
  public Task Isolated_postgres_claims_are_at_most_once_and_status_guarded() => WithIsolatedPostgres(async root =>
  {
    {
      await using var db = new MainDbContext(new LocalOptions(root), NullLoggerFactory.Instance);
      db.Users.Add(new UserData { Id = "z7-user", Username = "z7" });
      var wallet = Guid.NewGuid();
      db.Wallets.Add(new WalletData { Id = wallet, UserId = "z7-user" });
      var completed = Guid.NewGuid(); var manual = Guid.NewGuid(); var cancelled = Guid.NewGuid(); var pending = Guid.NewGuid();
      foreach (var (id, status) in new[] { (completed, WithdrawStatus.Completed), (manual, WithdrawStatus.RequireManualIntervention),
        (cancelled, WithdrawStatus.Cancel), (pending, WithdrawStatus.Pending) })
        db.Withdrawals.Add(new WithdrawalData { Id = id, CreatedAt = DateTime.UtcNow, Status = (byte)status, Amount = 10, WalletId = wallet });
      await db.SaveChangesAsync();

      var claims = new WithdrawalEmailClaimRepository(db);
      (await claims.Claim(completed, WithdrawalEmailKind.Completed) != null).Should().BeTrue();
      (await claims.Claim(completed, WithdrawalEmailKind.Completed) != null).Should().BeFalse("replays never double-claim");
      await db.Withdrawals.Where(x => x.Id == manual).ExecuteUpdateAsync(s => s.SetProperty(x => x.ManualReason, "leg_failed"));
      (await claims.Claim(manual, WithdrawalEmailKind.PayNowDetailsRequired) != null).Should().BeFalse("another manual reason must not send a stale details notice");
      await db.Withdrawals.Where(x => x.Id == manual).ExecuteUpdateAsync(s => s.SetProperty(x => x.ManualReason, "paynow_details_required"));
      (await claims.Claim(manual, WithdrawalEmailKind.PayNowDetailsRequired) != null).Should().BeTrue();
      (await claims.Claim(manual, WithdrawalEmailKind.PayNowDetailsRequired) != null).Should().BeFalse();
      (await claims.Claim(cancelled, WithdrawalEmailKind.CancelledUpgrade) != null).Should().BeTrue();
      (await claims.Claim(cancelled, WithdrawalEmailKind.CancelledUpgrade) != null).Should().BeFalse();
      // wrong status: nothing is claimed
      (await claims.Claim(pending, WithdrawalEmailKind.Completed) != null).Should().BeFalse();
      (await claims.Claim(pending, WithdrawalEmailKind.CancelledUpgrade) != null).Should().BeFalse();
      (await claims.Claim(pending, WithdrawalEmailKind.PayNowDetailsRequired) != null).Should().BeFalse();
      // concurrent claimers: exactly one wins
      var raced = Guid.NewGuid();
      db.Withdrawals.Add(new WithdrawalData { Id = raced, CreatedAt = DateTime.UtcNow, Status = (byte)WithdrawStatus.Cancel, Amount = 1, WalletId = wallet });
      await db.SaveChangesAsync();
      var wins = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
      {
        await using var other = new MainDbContext(new LocalOptions(root), NullLoggerFactory.Instance);
        return await new WithdrawalEmailClaimRepository(other).Claim(raced, WithdrawalEmailKind.CancelledUpgrade) != null;
      }));
      wins.Count(x => x).Should().Be(1);
      // the claims are independent columns
      var row = await db.Withdrawals.AsNoTracking().SingleAsync(x => x.Id == completed);
      row.PayoutEmailClaimedAt.Should().NotBeNull();
      row.PayNowDetailsEmailClaimedAt.Should().BeNull();
      row.UpgradeCancelEmailClaimedAt.Should().BeNull();
    }
  });

  // The real repository behind the guard, with a CONCURRENT committed transaction moving the
  // equal-amount sibling Processing -> Pending right after each read the guard makes.
  [LocalPostgresFact]
  public Task Isolated_postgres_guard_reads_every_reserve_holding_status_in_one_snapshot() => WithIsolatedPostgres(async root =>
  {
    await using var db = new MainDbContext(new LocalOptions(root), NullLoggerFactory.Instance);
    db.Users.Add(new UserData { Id = "z7-user", Username = "z7" });
    db.Users.Add(new UserData { Id = "z7-other", Username = "z7o" });
    var wallet = Guid.NewGuid(); var otherWallet = Guid.NewGuid();
    db.Wallets.Add(new WalletData { Id = wallet, UserId = "z7-user" });
    db.Wallets.Add(new WalletData { Id = otherWallet, UserId = "z7-other" });
    var target = Guid.NewGuid(); var sibling = Guid.NewGuid(); var parked = Guid.NewGuid();
    var rows = new[]
    {
      (target, WithdrawStatus.Pending, 40m, wallet), (sibling, WithdrawStatus.Processing, 40m, wallet),
      (Guid.NewGuid(), WithdrawStatus.Completed, 40m, wallet), (Guid.NewGuid(), WithdrawStatus.Cancel, 40m, wallet),
      (Guid.NewGuid(), WithdrawStatus.Rejected, 40m, wallet), (Guid.NewGuid(), WithdrawStatus.Pending, 41m, wallet),
      (Guid.NewGuid(), WithdrawStatus.Pending, 40m, otherWallet), (parked, WithdrawStatus.RequireManualIntervention, 40m, otherWallet),
    };
    foreach (var (id, status, amount, w) in rows)
      db.Withdrawals.Add(new WithdrawalData { Id = id, CreatedAt = DateTime.UtcNow, Status = (byte)status, Amount = amount, WalletId = w });
    await db.SaveChangesAsync();

    var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);
    async Task SetSibling(WithdrawStatus status)
    {
      await using var other = new MainDbContext(new LocalOptions(root), NullLoggerFactory.Instance);
      await other.Withdrawals.Where(x => x.Id == sibling)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)status));
    }
    async Task RejectThePayout() => await SetSibling(WithdrawStatus.Pending);

    // the multi-status filter runs in SQL: only this user's reserve-holding rows of exactly 40
    var found = (await repo.Search(new WithdrawalSearch
    {
      UserId = "z7-user", Min = 40, Max = 40, Limit = 50,
      Statuses = [WithdrawStatus.Pending, WithdrawStatus.Processing, WithdrawStatus.RequireManualIntervention],
    })).SuccessOrDefault()!.Select(x => x.Id);
    found.Should().BeEquivalentTo([target, sibling]);

    // the OLD shape (one query per status, Pending first) misses the sibling under this race
    var missed = new List<Guid>();
    foreach (var status in new[] { WithdrawStatus.Pending, WithdrawStatus.Processing, WithdrawStatus.RequireManualIntervention })
    {
      missed.AddRange((await repo.Search(new WithdrawalSearch { UserId = "z7-user", Status = status, Min = 40, Max = 40 }))
        .SuccessOrDefault()!.Select(x => x.Id));
      await RejectThePayout();
    }
    missed.Should().Equal([target], "the separate reads each saw the sibling in the status the next read does not cover");

    // the guard itself: one read, so the sibling is seen whichever side of the race it lands on
    await SetSibling(WithdrawStatus.Processing);
    var proxy = DispatchProxy.Create<IWithdrawalService, RepoServiceProxy>();
    var backing = (RepoServiceProxy)(object)proxy;
    backing.Repo = repo;
    backing.AfterSearch = RejectThePayout;
    var h = new Harness();
    var service = new WithdrawalUpgradeCancelService(new Scope(h, proxy, new FakeEmail(h)), new Gate(h), new Probe(h), h.Time);
    var dry = (await service.Run([target], true, null)).SuccessOrDefault()!;
    dry.Entries[0].Outcome.Should().Be(UpgradeCancelOutcome.AmbiguousLineage);
    backing.Searches.Should().Be(1, "the guard decides on a single statement, i.e. a single snapshot");
    (await db.Withdrawals.AsNoTracking().SingleAsync(x => x.Id == sibling)).Status
      .Should().Be((byte)WithdrawStatus.Pending, "the concurrent change really landed after the guard's read");
  });

  private class RepoServiceProxy : DispatchProxy
  {
    public WithdrawalRepository Repo { get; set; } = null!;
    public Func<Task>? AfterSearch { get; set; }
    public int Searches { get; private set; }
    protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name switch
    {
      nameof(IWithdrawalService.Get) => this.Repo.Get((Guid)a![0]!, (string?)a[1]),
      nameof(IWithdrawalService.Search) => this.SearchThenRace((WithdrawalSearch)a![0]!),
      _ => throw new InvalidOperationException("Unexpected service call " + m.Name),
    };

    private async Task<Result<IEnumerable<WithdrawalPrincipal>>> SearchThenRace(WithdrawalSearch search)
    {
      this.Searches++;
      var answer = await this.Repo.Search(search);
      if (this.AfterSearch != null) await this.AfterSearch();
      return answer;
    }
  }

  // Unix socket only: these tests cannot connect to a remote database.
  private static async Task WithIsolatedPostgres(Func<string, Task> body)
  {
    var bin = Environment.GetEnvironmentVariable("ZINC_TEST_POSTGRES_BIN")!;
    var root = Path.Combine(Path.GetTempPath(), $"zinc-z7-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    var data = Path.Combine(root, "data");
    var started = false;
    try
    {
      await Run(bin, "initdb", "-D", data, "-U", "z7_test", "-A", "trust", "--no-locale", "--encoding=UTF8");
      await Run(bin, "pg_ctl", "-D", data, "-l", Path.Combine(root, "postgres.log"), "-o", $"-h '' -k {root}", "-w", "start");
      started = true;
      await using (var db = new MainDbContext(new LocalOptions(root), NullLoggerFactory.Instance))
        await db.Database.MigrateAsync();
      await body(root);
    }
    finally
    {
      if (started) await Run(bin, "pg_ctl", "-D", data, "-m", "immediate", "stop");
      Directory.Delete(root, true);
    }
  }

  private static async Task Run(string bin, string command, params string[] args)
  {
    var start = new ProcessStartInfo(Path.Combine(bin, command)) { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    process.ExitCode.Should().Be(0, await output + await error);
  }

  private sealed class LocalOptions(string socket) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue { get; } = new()
    {
      [MainDbContext.Key] = new() { Host = socket, Port = 5432, Database = "postgres", User = "z7_test" },
    };
    public Dictionary<string, DatabaseOption> Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }
}
