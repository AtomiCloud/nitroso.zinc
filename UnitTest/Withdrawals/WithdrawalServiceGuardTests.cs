using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using FluentAssertions;

namespace UnitTest.Withdrawals;

// Guards + money movement on WithdrawalService for the automated payout flow.
// The invariants mirror the booking recovery spec: a withdrawal's reserve is
// collected at most once, a payout is created at most once per attempt, and
// the fee ledger always matches the transfer actually created.
public class WithdrawalServiceGuardTests
{
  private const decimal Amount = 100m;
  private const decimal Fee = 4m;

  internal enum GatewayMode
  {
    Succeeds,
    RejectsDefinitively,
    FailsAmbiguously,
  }

  internal static (
    WithdrawalService Service,
    FakeWithdrawalRepository Repo,
    FakeWalletRepository Wallet,
    FakeTransactionRepository Txn,
    FakePayoutGateway Gateway
  ) Make(Withdrawal? withdrawal, GatewayMode mode = GatewayMode.Succeeds,
    PayNowMode payNowMode = PayNowMode.Enabled, IWithdrawalSettlementEffects? effects = null,
    IWithdrawalRefundRepository? refunds = null)
  {
    var repo = new FakeWithdrawalRepository(withdrawal);
    var wallet = new FakeWalletRepository();
    var txn = new FakeTransactionRepository();
    var gateway = new FakePayoutGateway(mode);
    var emptyRefunds = new UnusedRefundRepository();
    var service = new WithdrawalService(
      repo,
      wallet,
      txn,
      new TransactionGenerator(),
      new FakeWithdrawalStorage(),
      new PassThroughTransactionManager(),
      new FourPercentFeeCalculator(),
      gateway,
      refunds ?? new UnusedRefundRepository(),
      new UnusedRefundGateway(),
      // both rails wide open: this suite exercises the PayNow rail's guards
      // and money movement, not the method policy
      // (WithdrawalSettingsPolicyTests)
      new FakeWithdrawalSettingsRepository(
        new WithdrawalSettingsRecord
        {
          CardRefundEnabled = true,
          PayNowMode = payNowMode,
          SweepEnabled = false,
        }
      ),
      new SequentialRoomReader(repo, refunds ?? emptyRefunds),
      effects
    );
    return (service, repo, wallet, txn, gateway);
  }

  internal static Withdrawal WithdrawalWith(
    WithdrawStatus status,
    WithdrawalPayout? payout = null
  )
  {
    var id = Guid.NewGuid();
    return new Withdrawal
    {
      Principal = new WithdrawalPrincipal
      {
        Id = id,
        CreatedAt = DateTime.UtcNow,
        Status = new WithdrawalStatus { Status = status },
        Record = new WithdrawalRecord
        {
          Amount = Amount,
          Method = WithdrawalMethod.PayNow,
          PayNowNumber = "91234567",
          PayeeName = "Jane Tan",
        },
        Complete = null,
        Payout = payout,
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        Record = new WalletRecord
        {
          Usable = 0m,
          WithdrawReserve = Amount,
          BookingReserve = 0m,
        },
      },
      User = new UserPrincipal
      {
        Id = "user-1",
        Record = new UserRecord { Username = "tester" },
      },
      Completer = null,
    };
  }

  [Fact]
  public async Task Approve_requires_a_payee_name_before_claiming_or_sending()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = null } } };
    var (service, repo, _, _, gateway) = Make(w);
    var result = await service.Approve(w.Principal.Id);
    result.FailureOrDefault().Should().BeOfType<PayeeNameException>()
      .Which.Code.Should().Be("payee_name_required");
    gateway.Requests.Should().BeEmpty();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Theory]
  [InlineData("J")]
  [InlineData("Jane123")]
  [InlineData("<script>")]
  [InlineData("\u3164\u3164")]
  [InlineData("Jane\uFE0FTan")]
  [InlineData("\u0301Jane")]
  public async Task Approve_validates_provided_names_without_sending(string name)
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, _, _, gateway) = Make(w);
    var result = await service.Approve(w.Principal.Id, payeeName: name);
    result.IsFailure().Should().BeTrue();
    gateway.Requests.Should().BeEmpty();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task Approve_stores_trimmed_name_and_snapshots_full_reference_and_remarks()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id, payeeName: "  Jane Ann Tan  ")).IsSuccess().Should().BeTrue();
    var stored = (await repo.Get(w.Principal.Id, null)).SuccessOrDefault()!;
    stored.Principal.Record.PayeeName.Should().Be("Jane Ann Tan");
    gateway.Requests.Single().PayeeName.Should().Be("Jane Ann Tan");
    gateway.Requests.Single().Reference.Should().Contain(w.Principal.Id.ToString());
    repo.LastPayoutWritten!.Remarks.Should().Be(gateway.Requests.Single().Remarks);
  }

  [Theory]
  [InlineData("")]
  [InlineData("   ")]
  [InlineData(" \t\n ")]
  public async Task Approve_blank_override_falls_back_to_the_stored_name(string blank)
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id, payeeName: blank)).IsSuccess().Should().BeTrue();
    gateway.Requests.Single().PayeeName.Should().Be("Jane Tan");
    (await repo.Get(w.Principal.Id, null)).SuccessOrDefault()!.Principal.Record.PayeeName.Should().Be("Jane Tan");
  }

  [Fact]
  public async Task Approve_blank_override_with_no_stored_name_is_payee_name_required()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = null } } };
    var (service, repo, _, _, gateway) = Make(w);
    var result = await service.Approve(w.Principal.Id, payeeName: "  ");
    result.FailureOrDefault().Should().BeOfType<PayeeNameException>().Which.Code.Should().Be("payee_name_required");
    gateway.Requests.Should().BeEmpty();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Theory]
  [InlineData("  Jane \n Ann\t\tTan ", "Jane Ann Tan")]
  [InlineData("Jose\u0301 Tan", "Jos\u00E9 Tan")]
  public async Task Approve_override_is_cleaned_up_like_the_customer_name(string given, string sent)
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id, payeeName: given)).IsSuccess().Should().BeTrue();
    gateway.Requests.Single().PayeeName.Should().Be(sent);
    (await repo.Get(w.Principal.Id, null)).SuccessOrDefault()!.Principal.Record.PayeeName.Should().Be(sent);
  }

  [Fact]
  public async Task Approve_old_row_without_a_stored_name_takes_the_admin_name()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = null } } };
    var (service, repo, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id, payeeName: "Jane Ann Tan")).IsSuccess().Should().BeTrue();
    gateway.Requests.Single().PayeeName.Should().Be("Jane Ann Tan");
    (await repo.Get(w.Principal.Id, null)).SuccessOrDefault()!.Principal.Record.PayeeName.Should().Be("Jane Ann Tan");
  }

  [Fact]
  public async Task Machine_caller_cannot_approve_a_paynow_withdrawal()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, _, _, gateway) = Make(w);
    var result = await service.Approve(w.Principal.Id, byMachine: true);
    result.FailureOrDefault().Should().BeOfType<PayNowApprovalRequiresAdminException>();
    gateway.Requests.Should().BeEmpty();
    repo.StatusWrites.Should().BeEmpty();
    repo.LastPayoutWritten.Should().BeNull();
  }

  [Fact]
  public async Task Machine_caller_cannot_redrive_a_paynow_withdrawal()
  {
    var w = WithdrawalWith(WithdrawStatus.Processing,
      new WithdrawalPayout { Attempt = 1, Fee = Fee, ConfirmationNumber = null, ReconcileAttempts = 0, RequestedAt = DateTime.UtcNow });
    var (service, repo, _, _, gateway) = Make(w);
    var result = await service.Approve(w.Principal.Id, byMachine: true);
    result.FailureOrDefault().Should().BeOfType<PayNowApprovalRequiresAdminException>();
    gateway.Requests.Should().BeEmpty();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task Approve_without_override_pays_the_name_the_customer_stored()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = "Nguyễn Văn An" } } };
    var (service, repo, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id)).IsSuccess().Should().BeTrue();
    gateway.Requests.Single().PayeeName.Should().Be("Nguyễn Văn An");
    (await repo.Get(w.Principal.Id, null)).SuccessOrDefault()!.Principal.Record.PayeeName.Should().Be("Nguyễn Văn An");
  }

  [Fact]
  public async Task Approve_override_replaces_the_stored_name()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id, payeeName: "Tan Jane Ann (Mrs)")).IsSuccess().Should().BeTrue();
    gateway.Requests.Single().PayeeName.Should().Be("Tan Jane Ann (Mrs)");
    (await repo.Get(w.Principal.Id, null)).SuccessOrDefault()!.Principal.Record.PayeeName.Should().Be("Tan Jane Ann (Mrs)");
  }

  [Fact]
  public async Task FallbackOnly_still_allows_approval_of_existing_paynow_withdrawals()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    // no card money in the wallet: the whole PayNow amount is money the cards cannot take, so the re-check passes
    var (service, _, _, _, gateway) = Make(w, payNowMode: PayNowMode.FallbackOnly, refunds: new EmptyPoolRefundRepository());
    (await service.Approve(w.Principal.Id)).IsSuccess().Should().BeTrue();
    gateway.Requests.Should().ContainSingle();
  }

  // the machine identity (tin's sweep) never approves PayNow: that answer comes before the FallbackOnly re-check reads any pool
  [Fact]
  public async Task Machine_approve_of_paynow_is_refused_before_the_fallback_recheck_reads_the_pool()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, _, _, _, gateway) = Make(w, payNowMode: PayNowMode.FallbackOnly); // the Unused refund repository throws if the pool is read

    (await service.Approve(w.Principal.Id, byMachine: true)).FailureOrDefault().Should().BeOfType<PayNowApprovalRequiresAdminException>();
    gateway.Requests.Should().BeEmpty();
  }

  [Fact]
  public async Task Double_approve_with_confirmed_transfer_sends_once()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, _, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id)).IsSuccess().Should().BeTrue();
    (await service.Approve(w.Principal.Id)).IsFailure().Should().BeTrue();
    gateway.Requests.Should().ContainSingle();
  }

  [Fact]
  public async Task Redrive_does_not_change_name_or_reuse_expired_idempotency_window()
  {
    var w = WithdrawalWith(WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = null, Attempt = 1, Fee = Fee, RequestedAt = DateTime.UtcNow.AddDays(-8) });
    var (service, _, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id)).IsFailure().Should().BeTrue();
    (await service.Approve(w.Principal.Id, payeeName: "Another Person")).IsFailure().Should().BeTrue();
    gateway.Requests.Should().BeEmpty();
  }

  [Theory]
  [InlineData("IN_APPROVAL")]
  [InlineData("SCHEDULED")]
  [InlineData("PROCESSING")]
  [InlineData("SENT")]
  public async Task Reconcile_confirmed_inflight_keeps_processing_and_exposes_raw_status(string status)
  {
    var w = WithdrawalWith(WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Attempt = 1, Fee = Fee });
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { ConfirmationNumber = "transfer-9", Outcome = PayoutOutcome.InFlight, GatewayStatus = status };
    var result = await service.Reconcile(w.Principal.Id);
    result.IsSuccess().Should().BeTrue();
    repo.LastPayoutWritten!.GatewayStatus.Should().Be(status);
    repo.LastPayoutWritten.GatewayCheckedAt.Should().NotBeNull();
    repo.LastPayoutWritten.ReconcileAttempts.Should().Be(0);
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task Parked_unknown_attempt_can_be_redriven_with_the_same_request_id()
  {
    var w = WithdrawalWith(WithdrawStatus.RequireManualIntervention,
      new WithdrawalPayout { ConfirmationNumber = null, Attempt = 2, Fee = Fee, RequestedAt = DateTime.UtcNow.AddDays(-2) });
    var (service, _, _, _, gateway) = Make(w);
    (await service.Approve(w.Principal.Id)).IsSuccess().Should().BeTrue();
    gateway.Requests.Single().RequestId.Should().Be($"{w.Principal.Id}-2");
  }

  [Fact]
  public async Task A_paid_replay_repairs_legacy_gateway_status_without_collecting_again()
  {
    var w = WithdrawalWith(WithdrawStatus.Completed,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Attempt = 1, Fee = Fee });
    var (service, repo, wallet, txn, _) = Make(w);
    (await service.CompletePayout(w.Principal.Id, "transfer-9", 1)).IsSuccess().Should().BeTrue();
    repo.LastPayoutWritten!.GatewayStatus.Should().Be("PAID");
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  // ---- Approve ----

  [Fact]
  public async Task Approve_pending_claims_processing_and_pays_out_net_amount()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, _, _, gateway) = Make(w);

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().Contain(s => s.Status == WithdrawStatus.Processing);
    gateway.Requests.Should().ContainSingle();
    gateway.Requests[0].Amount.Should().Be(Amount - Fee, "the payout is net of the 4% fee");
    gateway.Requests[0].RequestId.Should().Be($"{w.Principal.Id}-1");
    repo.LastPayoutWritten!.ConfirmationNumber.Should().Be("transfer-1");
    repo.LastPayoutWritten.Fee.Should().Be(Fee);
  }

  [Theory]
  [InlineData(WithdrawStatus.Processing)]
  [InlineData(WithdrawStatus.Completed)]
  [InlineData(WithdrawStatus.Rejected)]
  [InlineData(WithdrawStatus.Cancel)]
  public async Task Approve_from_disallowed_status_is_rejected_and_never_hits_gateway(
    WithdrawStatus status
  )
  {
    var w = WithdrawalWith(status);
    var (service, repo, _, _, gateway) = Make(w);

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeFalse($"a '{status}' withdrawal must not be approved");
    result.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    gateway.Requests.Should().BeEmpty("no payout may be created when the claim guard fails");
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task Approve_releases_claim_only_on_definitive_gateway_rejection()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, wallet, _, gateway) = Make(w, GatewayMode.RejectsDefinitively);

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeFalse();
    gateway.Requests.Should().ContainSingle();
    repo.StatusWrites.Select(s => s.Status)
      .Should()
      .ContainInOrder(WithdrawStatus.Processing, WithdrawStatus.Pending);
    wallet.WithdrawCalls.Should().Be(0, "no money moves on approve, let alone on failure");
  }

  [Fact]
  public async Task Approve_keeps_claim_on_ambiguous_gateway_failure()
  {
    // A timeout/5xx does not prove the transfer was not created: releasing
    // the claim here would let a retry mint a fresh request id and pay twice
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, wallet, _, gateway) = Make(w, GatewayMode.FailsAmbiguously);

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeFalse();
    gateway.Requests.Should().ContainSingle();
    repo.StatusWrites.Select(s => s.Status)
      .Should()
      .Equal([WithdrawStatus.Processing], "the withdrawal must stay claimed in Processing");
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task Approve_redrives_processing_without_confirmation_reusing_the_request_id()
  {
    // After an ambiguous failure the withdrawal sits in Processing with no
    // confirmation number; a re-drive must reuse the SAME request id so the
    // gateway's idempotency collapses it into the original transfer
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = null, Fee = Fee, Attempt = 1 }
    );
    var (service, repo, _, _, gateway) = Make(w);

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    gateway.Requests[0].RequestId.Should().Be($"{w.Principal.Id}-1", "the attempt is reused");
    repo.LastPayoutWritten!.Attempt.Should().Be(1);
    repo.LastPayoutWritten.ConfirmationNumber.Should().Be("transfer-1");
  }

  [Fact]
  public async Task Approve_redrive_failure_never_releases_the_claim()
  {
    // On a re-drive even a definitive-looking 4xx may just be the gateway
    // deduplicating the original request id — the claim must survive
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = null, Fee = Fee, Attempt = 1 }
    );
    var (service, repo, _, _, _) = Make(w, GatewayMode.RejectsDefinitively);

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeFalse();
    repo.StatusWrites.Select(s => s.Status)
      .Should()
      .Equal([WithdrawStatus.Processing], "no rollback to Pending on a re-drive");
  }

  [Fact]
  public async Task Approve_of_processing_with_confirmation_is_rejected()
  {
    // A confirmed transfer is in flight; approving again is meaningless and
    // must not touch the gateway
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-1", Fee = Fee, Attempt = 1 }
    );
    var (service, _, _, _, gateway) = Make(w);

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    gateway.Requests.Should().BeEmpty();
  }

  [Fact]
  public async Task Approve_retry_after_definitive_rejection_uses_a_fresh_request_id()
  {
    // a definitive rejection records REJECTED (Approve -> RecordPayoutProgress) before returning to Pending
    var w = WithdrawalWith(
      WithdrawStatus.Pending,
      new WithdrawalPayout { ConfirmationNumber = null, Fee = Fee, Attempt = 1, GatewayStatus = "REJECTED" }
    );
    var (service, _, _, _, gateway) = Make(w);

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    gateway.Requests[0].RequestId
      .Should()
      .Be($"{w.Principal.Id}-2", "a rejected attempt's request id is burned");
  }

  [Fact]
  public async Task Approve_phase3_never_clobbers_a_concurrent_transition()
  {
    // While the gateway call is in flight, a fast transfer.failed webhook
    // returns the withdrawal to Pending and clears the dead confirmation.
    // Phase 3 must NOT resurrect it by writing its stale snapshot.
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, _, _, _) = Make(w);
    repo.AfterFirstUpdate = r =>
      r.MutateState(
        WithdrawStatus.Pending,
        new WithdrawalPayout { ConfirmationNumber = null, Fee = Fee, Attempt = 1 }
      );

    var result = await service.Approve(w.Principal.Id);

    result.IsSuccess().Should().BeTrue("the withdrawal simply moved on; nothing to report");
    repo.LastPayoutWritten!.ConfirmationNumber
      .Should()
      .BeNull("the stale snapshot must not overwrite the concurrent transition");
  }

  // ---- CompletePayout (webhook success) ----

  [Fact]
  public async Task CompletePayout_processing_collects_reserve_and_writes_two_ledger_rows()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, txn, _) = Make(w);

    var result = await service.CompletePayout(w.Principal.Id, "transfer-9", 1);

    result.IsSuccess().Should().BeTrue();
    wallet.WithdrawCalls.Should().Be(2);
    wallet.WithdrawAmounts.Sum().Should().Be(Amount, "the full reserved amount is collected");
    txn.Records.Should().HaveCount(2);
    txn.Records[0].Type.Should().Be(TransactionType.WithdrawComplete);
    txn.Records[0].Amount.Should().Be(Amount - Fee);
    txn.Records[1].Type.Should().Be(TransactionType.WithdrawFee);
    txn.Records[1].Amount.Should().Be(Fee);
    txn.Records[1].To.Should().Be(Accounts.WithdrawalFee.DisplayName);
    wallet.WithdrawAmounts.Should().Equal(Amount - Fee, Fee);
    txn.Records.Should().OnlyContain(r => r.WithdrawalId == w.Principal.Id);
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
    repo.LastCompleteWritten!.CompleterId.Should().BeNull("automation has no human completer");
  }

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  [InlineData(WithdrawStatus.Completed)]
  [InlineData(WithdrawStatus.Rejected)]
  [InlineData(WithdrawStatus.Cancel)]
  public async Task CompletePayout_from_disallowed_status_moves_no_money(WithdrawStatus status)
  {
    // stored confirmation differs from the event's transfer, so even the
    // Completed case is NOT the idempotent-redelivery path (covered below)
    var w = WithdrawalWith(
      status,
      new WithdrawalPayout { ConfirmationNumber = "transfer-orig", Fee = Fee, Attempt = 1 }
    );
    var (service, _, wallet, txn, _) = Make(w);

    var result = await service.CompletePayout(w.Principal.Id, "transfer-9", 1);

    result.IsSuccess().Should().BeFalse(
      $"a '{status}' withdrawal must not be completed by the webhook (double-collect protection)"
    );
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  // ---- FailPayout (webhook failure) ----

  [Fact]
  public async Task FailPayout_processing_parks_for_manual_resolution_without_money()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, txn, _) = Make(w);

    var result = await service.FailPayout(w.Principal.Id, "transfer failed", 1);

    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.RequireManualIntervention);
    wallet.WithdrawCalls.Should().Be(0);
    wallet.CancelWithdrawCalls.Should().Be(0, "the reserve was never collected, nothing to refund");
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task Failure_after_paid_requires_manual_finance_reconciliation_and_cannot_pay_again()
  {
    var w = WithdrawalWith(WithdrawStatus.Completed,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1, GatewayStatus = "PAID" });
    var (service, repo, wallet, txn, gateway) = Make(w);
    var result = await service.FailPayout(w.Principal.Id, "Account closed", 1);
    result.IsSuccess().Should().BeTrue();
    repo.LastPayoutWritten!.PostSettlementFailure.Should().BeTrue();
    repo.LastPayoutWritten.LastError.Should().Contain("POST-SETTLEMENT FAILURE");
    repo.StatusWrites.Should().ContainSingle(x => x.Status == WithdrawStatus.RequireManualIntervention);
    (await service.CompletePayout(w.Principal.Id, "transfer-9", 1)).IsFailure().Should().BeTrue("older PAID replay cannot erase a bank return");
    (await service.Requeue(w.Principal.Id)).IsFailure().Should().BeTrue();
    (await service.ForceCompletePayout(w.Principal.Id, "admin")).IsFailure().Should().BeTrue();
    (await service.Approve(w.Principal.Id)).IsFailure().Should().BeTrue();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    gateway.Requests.Should().BeEmpty();
  }

  [Fact]
  public async Task FailPayout_preserves_failed_transfer_for_admin_diagnostics()
  {
    // Preserve the failed transfer id for diagnosis; raw status and the
    // last error clearly distinguish it from proof of payment.
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-dead", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, _, _, _) = Make(w);

    var result = await service.FailPayout(w.Principal.Id, "transfer failed", 1);

    result.IsSuccess().Should().BeTrue();
    repo.LastPayoutWritten!.ConfirmationNumber.Should().Be("transfer-dead");
    repo.LastPayoutWritten.LastError.Should().Be("transfer failed");
    repo.LastPayoutWritten.Attempt.Should().Be(1, "the attempt counter must survive for uniqueness");
  }

  [Theory]
  [InlineData(PayoutOutcome.Failed)]
  [InlineData(PayoutOutcome.InFlight)]
  [InlineData(PayoutOutcome.NotFound)]
  public async Task ForceComplete_requires_gateway_proof_of_payment(PayoutOutcome outcome)
  {
    var w = WithdrawalWith(WithdrawStatus.RequireManualIntervention,
      new WithdrawalPayout { ConfirmationNumber = "transfer-dead", Attempt = 1, Fee = Fee });
    var (service, _, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = outcome, ConfirmationNumber = "transfer-dead" };
    (await service.ForceCompletePayout(w.Principal.Id, "admin")).IsFailure().Should().BeTrue();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task A_historical_transfer_failure_does_not_undo_a_manual_payment()
  {
    var w = WithdrawalWith(WithdrawStatus.Completed,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 });
    w = w with { Principal = w.Principal with { Complete = new() {
      Receipt = "admin-receipt.pdf", Note = "Paid manually", CompleterId = "admin", CompletedAt = DateTime.UtcNow,
    } } };
    var (service, repo, wallet, txn, _) = Make(w);
    await service.RecordPayoutProgress(w.Principal.Id, 1, "transfer-9", "FAILED", "historical failure");
    (await service.FailPayout(w.Principal.Id, "historical failure", 1)).IsFailure().Should().BeTrue();
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  // ---- ForceCompletePayout (admin escape hatch) ----

  [Fact]
  public async Task ForceComplete_finalizes_a_confirmed_processing_withdrawal()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = "transfer-9" };

    var result = await service.ForceCompletePayout(w.Principal.Id, "admin-1");

    result.IsSuccess().Should().BeTrue();
    wallet.WithdrawCalls.Should().Be(2);
    wallet.WithdrawAmounts.Sum().Should().Be(Amount);
    txn.Records.Should().HaveCount(2);
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
    repo.LastCompleteWritten!.CompleterId
      .Should()
      .Be("admin-1", "the forcing admin is recorded for the audit trail");
  }

  [Fact]
  public async Task ForceComplete_of_unconfirmed_processing_is_rejected()
  {
    // without a confirmation number there is no verified transfer to settle
    // against — the re-drive path handles these instead
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = null, Fee = Fee, Attempt = 1 }
    );
    var (service, _, wallet, txn, _) = Make(w);

    var result = await service.ForceCompletePayout(w.Principal.Id, "admin-1");

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task ForceComplete_of_pending_is_rejected()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, _, wallet, _, _) = Make(w);

    var result = await service.ForceCompletePayout(w.Principal.Id, "admin-1");

    result.IsSuccess().Should().BeFalse();
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task CompletePayout_with_disabled_fee_books_no_fee_transaction()
  {
    // fee 0 = disabled: the ledger must not carry a "SGD 0.00 fee charged"
    // row that contradicts the fee being hidden everywhere else
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 0m, Attempt = 1 }
    );
    var (service, _, wallet, txn, _) = Make(w);

    var result = await service.CompletePayout(w.Principal.Id, "transfer-9", 1);

    result.IsSuccess().Should().BeTrue();
    wallet.WithdrawAmounts.Sum().Should().Be(Amount);
    txn.Records.Should().ContainSingle(r => r.Type == TransactionType.WithdrawComplete);
    txn.Records.Should().NotContain(r => r.Type == TransactionType.WithdrawFee);
    wallet.WithdrawCalls.Should().Be(1, "a disabled fee leaves only the net payout");
    wallet.WithdrawAmounts.Should().Equal(Amount);
  }

  // ---- Webhook idempotency and attempt fencing ----

  [Fact]
  public async Task CompletePayout_redelivered_settled_event_acks_without_moving_money()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Completed,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, txn, _) = Make(w);

    var result = await service.CompletePayout(w.Principal.Id, "transfer-9", 1);

    result.IsSuccess().Should().BeTrue("gateways redeliver webhooks at least once");
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task CompletePayout_for_superseded_attempt_is_stale_and_moves_no_money()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = null, Fee = Fee, Attempt = 2 }
    );
    var (service, _, wallet, txn, _) = Make(w);

    var result = await service.CompletePayout(w.Principal.Id, "transfer-old", 1);

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<StalePayoutEventException>();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task FailPayout_redelivered_failure_event_acks_idempotently()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Pending,
      new WithdrawalPayout { ConfirmationNumber = null, Fee = Fee, Attempt = 1 }
    );
    var (service, repo, _, _, _) = Make(w);

    var result = await service.FailPayout(w.Principal.Id, "redelivered failure", 1);

    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task FailPayout_for_superseded_attempt_never_releases_the_live_claim()
  {
    // a late failure event for attempt 1 must not knock attempt 2's live
    // claim back to Pending — that reopens the double-payout window
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-2", Fee = Fee, Attempt = 2 }
    );
    var (service, repo, _, _, _) = Make(w);

    var result = await service.FailPayout(w.Principal.Id, "late failure for attempt 1", 1);

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<StalePayoutEventException>();
    repo.StatusWrites.Should().BeEmpty();
  }

  // ---- Reconciliation (6h sweep) ----

  [Fact]
  public async Task Reconcile_settled_transfer_completes_and_collects_once()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus
    {
      Outcome = PayoutOutcome.Settled,
      ConfirmationNumber = "transfer-9",
    };

    var result = await service.Reconcile(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup!.Value.ConfirmationNumber.Should().Be("transfer-9");
    wallet.WithdrawCalls.Should().Be(2);
    wallet.WithdrawAmounts.Sum().Should().Be(Amount);
    txn.Records.Should().HaveCount(2, "settling via reconciliation books the same fee ledger");
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
  }

  [Fact]
  public async Task Reconcile_failed_transfer_parks_for_resolution_without_money()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus
    {
      Outcome = PayoutOutcome.Failed,
      ConfirmationNumber = "transfer-9",
    };

    var result = await service.Reconcile(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.RequireManualIntervention);
    repo.LastPayoutWritten!.ConfirmationNumber.Should().Be("transfer-9", "retain failure evidence for the admin");
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Theory]
  [InlineData(PayoutOutcome.InFlight)]
  [InlineData(PayoutOutcome.NotFound)]
  public async Task Reconcile_inconclusive_counts_the_sweep_and_stays_processing(
    PayoutOutcome outcome
  )
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = outcome, ConfirmationNumber = null };

    var result = await service.Reconcile(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.LastPayoutWritten!.ReconcileAttempts.Should().Be(1);
    repo.StatusWrites.Should().BeEmpty("below the cap the status is untouched");
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task Reconcile_lookup_failure_also_counts_as_inconclusive()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = null;

    var result = await service.Reconcile(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.LastPayoutWritten!.ReconcileAttempts.Should().Be(1);
  }

  [Fact]
  public async Task Reconcile_parks_for_a_human_at_the_attempt_cap()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout
      {
        ConfirmationNumber = "transfer-9",
        Fee = Fee,
        Attempt = 1,
        ReconcileAttempts = WithdrawalService.MaxReconcileAttempts - 1,
      }
    );
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus
    {
      Outcome = PayoutOutcome.InFlight,
      ConfirmationNumber = null,
    };

    var result = await service.Reconcile(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.LastPayoutWritten!.ReconcileAttempts.Should().Be(WithdrawalService.MaxReconcileAttempts);
    repo.StatusWrites
      .Should()
      .ContainSingle(s => s.Status == WithdrawStatus.RequireManualIntervention);
    wallet.WithdrawCalls.Should().Be(0, "parking moves no money");
  }

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  public async Task Reconcile_from_disallowed_status_is_rejected(WithdrawStatus status)
  {
    // no payout bookkeeping: nothing was ever sent, nothing to reconcile
    var w = WithdrawalWith(status);
    var (service, _, _, _, gateway) = Make(w);

    var result = await service.Reconcile(w.Principal.Id);

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    gateway.LastLookup.Should().BeNull("no gateway call for a non-Processing withdrawal");
  }

  // Legacy stuck-Pending: a Pending PayNow row WITH payout bookkeeping is the
  // legacy absence proof's job. A gateway that cannot answer strictly (this fake
  // does not implement the strict listing) proves nothing: no status lookup, no
  // retirement, no money, the row stays Pending and not definitively failed.
  [Fact]
  public async Task Reconcile_of_a_stuck_pending_row_with_a_gateway_that_cannot_list_changes_nothing()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Pending,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, _, gateway) = Make(w);

    var result = await service.Reconcile(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    result.Get().Status.Status.Should().Be(WithdrawStatus.Pending);
    result.Get().Payout!.GatewayStatus.Should().BeNull();
    gateway.LastLookup.Should().BeNull();
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Theory]
  [InlineData(PayoutOutcome.InFlight)]
  [InlineData(PayoutOutcome.Settled)]
  public async Task Requeue_refuses_live_or_settled_paynow_transfers(PayoutOutcome outcome)
  {
    var w = WithdrawalWith(WithdrawStatus.RequireManualIntervention,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Attempt = 1, Fee = Fee });
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = outcome, ConfirmationNumber = "transfer-9" };
    (await service.Requeue(w.Principal.Id)).IsFailure().Should().BeTrue();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task Definitive_failed_event_dominates_an_older_paid_event()
  {
    var w = WithdrawalWith(WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 });
    var (service, repo, wallet, txn, _) = Make(w);
    await service.RecordPayoutProgress(w.Principal.Id, 1, "transfer-9", "FAILED", "Bank rejected transfer");
    await service.FailPayout(w.Principal.Id, "Bank rejected transfer", 1);
    await service.RecordPayoutProgress(w.Principal.Id, 1, "transfer-9", "PAID");
    (await service.CompletePayout(w.Principal.Id, "transfer-9", 1)).IsFailure().Should().BeTrue();
    repo.LastPayoutWritten!.GatewayStatus.Should().Be("FAILED");
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task Not_found_does_not_retire_a_possibly_pending_create()
  {
    var w = WithdrawalWith(WithdrawStatus.RequireManualIntervention, ParkedPayout());
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };
    (await service.Requeue(w.Principal.Id)).IsFailure().Should().BeTrue();
    (await service.Complete(w.Principal.Id, "admin", "manual", new MemoryStream([1]), HandPayments.CashOut)).IsFailure().Should().BeTrue();
    (await service.Reject(w.Principal.Id, "admin", "reject")).IsFailure().Should().BeTrue();
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
    wallet.CancelWithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  // ---- RequireManualIntervention resolutions ----

  [Fact]
  public async Task Requeue_returns_a_parked_withdrawal_to_pending()
  {
    var w = WithdrawalWith(
      WithdrawStatus.RequireManualIntervention,
      new WithdrawalPayout
      {
        ConfirmationNumber = "transfer-9",
        Fee = Fee,
        Attempt = 2,
        ReconcileAttempts = 8,
      }
    );
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = "transfer-9" };

    var result = await service.Requeue(w.Principal.Id);

    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Pending);
    repo.LastPayoutWritten!.ConfirmationNumber.Should().BeNull();
    repo.LastPayoutWritten.ReconcileAttempts.Should().Be(0, "a fresh cycle starts clean");
    repo.LastPayoutWritten.Attempt.Should().Be(2, "the attempt counter survives for uniqueness");
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  [InlineData(WithdrawStatus.Processing)]
  [InlineData(WithdrawStatus.Completed)]
  public async Task Requeue_from_disallowed_status_is_rejected(WithdrawStatus status)
  {
    var w = WithdrawalWith(status);
    var (service, repo, _, _, _) = Make(w);

    var result = await service.Requeue(w.Principal.Id);

    result.IsSuccess().Should().BeFalse();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task Reject_from_manual_intervention_refunds_once()
  {
    var w = WithdrawalWith(
      WithdrawStatus.RequireManualIntervention,
      new WithdrawalPayout { ConfirmationNumber = null, Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = "transfer-9" };

    var result = await service.Reject(w.Principal.Id, "admin-1", "gateway shows no transfer");

    result.IsSuccess().Should().BeTrue();
    wallet.CancelWithdrawCalls.Should().Be(1, "rejecting a parked withdrawal refunds the reserve");
    txn.Records.Should().ContainSingle(r => r.Type == TransactionType.WithdrawRejected);
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Rejected);
  }

  [Fact]
  public async Task ForceComplete_from_manual_intervention_with_confirmation_completes()
  {
    var w = WithdrawalWith(
      WithdrawStatus.RequireManualIntervention,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = "transfer-9" };

    var result = await service.ForceCompletePayout(w.Principal.Id, "admin-1");

    result.IsSuccess().Should().BeTrue();
    wallet.WithdrawCalls.Should().Be(2);
    wallet.WithdrawAmounts.Sum().Should().Be(Amount);
    txn.Records.Should().HaveCount(2);
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
  }

  // ---- Manual flows keep their guards ----

  [Theory]
  [InlineData(WithdrawStatus.Processing)]
  [InlineData(WithdrawStatus.Completed)]
  [InlineData(WithdrawStatus.Rejected)]
  [InlineData(WithdrawStatus.Cancel)]
  public async Task Cancel_from_non_pending_is_rejected_and_refunds_nothing(WithdrawStatus status)
  {
    var w = WithdrawalWith(status);
    var (service, _, wallet, txn, _) = Make(w);

    var result = await service.Cancel(w.Principal.Id, "user-1", "changed my mind");

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    wallet.CancelWithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Theory]
  [InlineData(WithdrawStatus.Processing)]
  [InlineData(WithdrawStatus.Completed)]
  public async Task Reject_from_disallowed_status_is_rejected_and_refunds_nothing(
    WithdrawStatus status
  )
  {
    var w = WithdrawalWith(status);
    var (service, _, wallet, txn, _) = Make(w);

    var result = await service.Reject(w.Principal.Id, "admin-1", "suspicious");

    result.IsSuccess().Should().BeFalse();
    wallet.CancelWithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task Manual_complete_charges_the_same_fee_ledger()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, repo, wallet, txn, _) = Make(w);

    var result = await service.Complete(
      w.Principal.Id,
      "admin-1",
      "manual PayNow transfer",
      new MemoryStream([1, 2, 3])
    );

    result.IsSuccess().Should().BeTrue();
    wallet.WithdrawCalls.Should().Be(2);
    wallet.WithdrawAmounts.Sum().Should().Be(Amount);
    txn.Records.Should().HaveCount(2);
    txn.Records[0].Amount.Should().Be(Amount - Fee);
    txn.Records[1].Amount.Should().Be(Fee);
    repo.LastPayoutWritten!.Fee.Should().Be(Fee);
    repo.LastCompleteWritten!.CompleterId.Should().Be("admin-1");
  }

  [Fact]
  public async Task Manual_complete_from_processing_is_rejected()
  {
    // A Processing withdrawal has a live transfer at the gateway; a manual
    // completion on top of it would pay the user twice
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 1 }
    );
    var (service, _, wallet, txn, _) = Make(w);

    var result = await service.Complete(
      w.Principal.Id,
      "admin-1",
      "manual",
      new MemoryStream([1])
    );

    result.IsSuccess().Should().BeFalse();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  // ---- Manual complete of a parked PayNow withdrawal ----

  private static WithdrawalPayout ParkedPayout() =>
    new() { ConfirmationNumber = "transfer-9", Fee = Fee, Attempt = 2 };

  [Theory]
  [InlineData(PayoutOutcome.Failed)]
  public async Task Manual_complete_from_rmi_with_a_dead_transfer_collects_the_recorded_fee(
    PayoutOutcome outcome
  )
  {
    var w = WithdrawalWith(WithdrawStatus.RequireManualIntervention, ParkedPayout());
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = outcome, ConfirmationNumber = null };

    var result = await service.Complete(w.Principal.Id, "admin-1", "", new MemoryStream([1]), HandPayments.CashOut);

    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().Be(($"{w.Principal.Id}-2", "transfer-9"));
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
    wallet.WithdrawCalls.Should().Be(2);
    wallet.WithdrawAmounts.Sum().Should().Be(Amount);
    txn.Records.Should().HaveCount(2);
    txn.Records[1].Amount.Should().Be(Fee);
    repo.LastPayoutWritten!.Attempt.Should().Be(2);
  }

  [Theory]
  [InlineData(PayoutOutcome.NotFound)]
  [InlineData(PayoutOutcome.Settled)]
  [InlineData(PayoutOutcome.InFlight)]
  public async Task Manual_complete_from_rmi_with_a_live_transfer_is_refused(
    PayoutOutcome outcome
  )
  {
    var w = WithdrawalWith(WithdrawStatus.RequireManualIntervention, ParkedPayout());
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus
    {
      Outcome = outcome,
      ConfirmationNumber = "transfer-9",
    };

    var result = await service.Complete(w.Principal.Id, "admin-1", "", new MemoryStream([1]), HandPayments.CashOut);

    result.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task Manual_complete_from_rmi_is_refused_when_the_gateway_cannot_be_asked()
  {
    var w = WithdrawalWith(WithdrawStatus.RequireManualIntervention, ParkedPayout());
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = null;

    var result = await service.Complete(w.Principal.Id, "admin-1", "", new MemoryStream([1]), HandPayments.CashOut);

    result.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task Manual_complete_from_pending_never_asks_the_gateway()
  {
    var w = WithdrawalWith(WithdrawStatus.Pending);
    var (service, _, _, _, gateway) = Make(w);

    (await service.Complete(w.Principal.Id, "admin-1", "", new MemoryStream([1]), HandPayments.CashOut))
      .IsSuccess()
      .Should()
      .BeTrue();
    gateway.LastLookup.Should().BeNull();
  }

  [Theory]
  [InlineData(WithdrawStatus.Completed)]
  [InlineData(WithdrawStatus.Rejected)]
  [InlineData(WithdrawStatus.Cancel)]
  public async Task Manual_complete_from_a_terminal_status_is_rejected(WithdrawStatus status)
  {
    var w = WithdrawalWith(status, ParkedPayout());
    var (service, _, wallet, txn, _) = Make(w);

    var result = await service.Complete(w.Principal.Id, "admin-1", "", new MemoryStream([1]), HandPayments.CashOut);

    result.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  // ---- fakes ----

  // A wallet with no top-ups: the pool read the FallbackOnly re-check does (and nothing else) answers empty
  internal sealed class EmptyPoolRefundRepository : UnusedRefundRepository, IWithdrawalRefundRepository
  {
    public new Task<Result<List<FundingPayment>>> ListFundingPayments(Guid walletId, DateTime since) =>
      Task.FromResult<Result<List<FundingPayment>>>(new List<FundingPayment>());

    public new Task<Result<List<WithdrawalRefundFragment>>> ListActiveRefundsByPayment(IEnumerable<Guid> paymentIds) =>
      Task.FromResult<Result<List<WithdrawalRefundFragment>>>(new List<WithdrawalRefundFragment>());

    public new Task<Result<List<WithdrawalCandidate>>> ListCandidatesByWallets(IEnumerable<Guid> walletIds) =>
      Task.FromResult<Result<List<WithdrawalCandidate>>>(new List<WithdrawalCandidate>());
  }

  // the PayNow rail must never touch the card-refund collaborators
  internal class UnusedRefundRepository : IWithdrawalRefundRepository
  {
    public Task<Result<List<FundingPayment>>> ListFundingPayments(Guid walletId, DateTime since) =>
      throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> ListActiveRefundsByPayment(
      IEnumerable<Guid> paymentIds
    ) => throw new NotImplementedException();

    public Task<Result<WithdrawalRefundFragment?>> RecordGatewayProgress(
      Guid id,
      string gatewayStatus,
      DateTime checkedAt,
      string? acquirerReferenceNumber
    ) => throw new NotImplementedException();

    public Task<Result<WithdrawalRefundFragment?>> RecordCreateError(Guid id, string error) =>
      throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> ListByWithdrawal(Guid withdrawalId) =>
      throw new NotImplementedException();

    public Task<Result<WithdrawalRefundFragment?>> GetByRequestId(string requestId) =>
      throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> CreateMany(
      IEnumerable<WithdrawalRefundFragment> fragments
    ) => throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> ListSettledMissingArn(
      DateTime createdOnOrAfter,
      IEnumerable<Guid> excludeIds,
      int max
    ) => throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> ListByAirwallexRefundIds(
      IEnumerable<string> refundIds
    ) => throw new NotImplementedException();

    public Task<Result<List<PaymentIntentOwner>>> ListPaymentIntentOwners(
      IEnumerable<string> paymentIntentIds
    ) => throw new NotImplementedException();

    public Task<Result<List<WithdrawalCandidate>>> ListCandidatesByWallets(
      IEnumerable<Guid> walletIds
    ) => throw new NotImplementedException();

    public Task<Result<int>> CountUnbackfillableArn(DateTime createdBefore) =>
      throw new NotImplementedException();

    public Task<Result<WithdrawalRefundFragment?>> Update(
      Guid id,
      RefundFragmentStatus? status,
      string? airwallexRefundId,
      DateTime? settledAt,
      string? acquirerReferenceNumber
    ) => throw new NotImplementedException();
  }

  internal sealed class UnusedRefundGateway : IRefundGateway
  {
    public Task<Result<RefundConfirmation>> CreateRefund(RefundRequest request) =>
      throw new NotImplementedException();

    public Task<Result<RefundStatus>> GetRefundStatus(string refundId) =>
      throw new NotImplementedException();

    public Task<Result<List<GatewayRefund>>> ListRefunds(DateTime fromUtc, DateTime toUtc) =>
      throw new NotImplementedException();

    public Task<Result<List<GatewayRefund>>> ListRefundsByPaymentIntent(string paymentIntentId) =>
      throw new NotImplementedException();
  }

  internal sealed class PassThroughTransactionManager : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  internal sealed class FourPercentFeeCalculator : IFeeCalculator
  {
    public Task<Result<FeeSpec>> Current(FeeType type) =>
      Task.FromResult<Result<FeeSpec>>(new FeeSpec { Percentage = 4m, FlatAmount = 0m });

    public Task<Result<decimal>> Compute(FeeType type, decimal amount) =>
      Task.FromResult<Result<decimal>>(Math.Round(amount * 0.04m, 2, MidpointRounding.ToEven));
  }

  internal sealed class FakeWithdrawalStorage : IWithdrawalStorage
  {
    public Task<Result<string>> Save(Stream stream) =>
      Task.FromResult((Result<string>)"receipt-key");

    public Task<Result<string>> Get(string key) => Task.FromResult((Result<string>)"url");

    public Task<Result<string>> Get(string key, TimeSpan expiry) =>
      Task.FromResult((Result<string>)"url");
  }

  internal sealed class FakePayoutGateway(GatewayMode mode) : IPayoutGateway
  {
    public List<PayoutRequest> Requests { get; } = [];

    // null = the lookup itself fails (transport error); otherwise returned
    public PayoutStatus? LookupResult { get; set; }
    public (string RequestId, string? ConfirmationNumber)? LastLookup { get; private set; }
    public int LookupCount { get; private set; }
    public void ResetCounts() => LookupCount = 0;
    // the lookup THROWS instead of returning a failure
    public Exception? ThrowOnLookup { get; set; }

    public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
    {
      Requests.Add(request);
      return Task.FromResult<Result<PayoutConfirmation>>(
        mode switch
        {
          GatewayMode.RejectsDefinitively => new PayoutRejectedException("invalid beneficiary"),
          GatewayMode.FailsAmbiguously => new HttpRequestException("gateway timeout"),
          _ => new PayoutConfirmation { Id = "transfer-1" },
        }
      );
    }

    public Task<Result<PayoutStatus>> GetPayoutStatus(
      string requestId,
      string? confirmationNumber
    )
    {
      LastLookup = (requestId, confirmationNumber);
      LookupCount++;
      if (ThrowOnLookup != null)
        throw ThrowOnLookup;
      if (LookupResult == null)
        return Task.FromResult<Result<PayoutStatus>>(
          new HttpRequestException("lookup transport error")
        );
      return Task.FromResult<Result<PayoutStatus>>(LookupResult);
    }
  }

  internal sealed class FakeWithdrawalRepository(Withdrawal? withdrawal) : IWithdrawalRepository
  {
    private WithdrawalRecord? currentRecord;
    private WithdrawStatus? current;
    private WithdrawalPayout? currentPayout = withdrawal?.Principal.Payout;
    private bool payoutTouched;

    public List<WithdrawalStatus> StatusWrites { get; } = [];
    public WithdrawalPayout? LastPayoutWritten { get; private set; }
    public WithdrawalComplete? LastCompleteWritten { get; private set; }

    // simulates a concurrent, committed transition (e.g. a webhook) landing
    // between the caller's transactions
    public Action<FakeWithdrawalRepository>? AfterFirstUpdate { get; set; }

    public void MutateState(WithdrawStatus status, WithdrawalPayout? payout)
    {
      current = status;
      currentPayout = payout;
      payoutTouched = true;
    }

    public Task<Result<Withdrawal?>> Get(Guid id, string? userId)
    {
      if (withdrawal == null || id != withdrawal.Principal.Id)
        return Task.FromResult((Result<Withdrawal?>)(Withdrawal?)null);
      // reflect prior status/payout writes, as the DB would
      var status =
        current == null
          ? withdrawal.Principal.Status
          : withdrawal.Principal.Status with
          {
            Status = current.Value,
          };
      var w = withdrawal with
      {
        Principal = withdrawal.Principal with
        {
          Record = currentRecord ?? withdrawal.Principal.Record,
          Status = status,
          Payout = payoutTouched ? currentPayout : withdrawal.Principal.Payout,
        },
      };
      return Task.FromResult((Result<Withdrawal?>)w);
    }

    // simulates our own DB failing on a write
    public Exception? UpdateFailure { get; set; }
    public int UpdateCalls { get; private set; }

    public Task<Result<WithdrawalPrincipal?>> Update(
      string? userId,
      Guid id,
      WithdrawalRecord? record,
      WithdrawalStatus? status,
      WithdrawalComplete? complete,
      WithdrawalPayout? payout = null
    )
    {
      UpdateCalls++;
      if (UpdateFailure != null)
        return Task.FromResult((Result<WithdrawalPrincipal?>)UpdateFailure);
      if (record != null) currentRecord = record;
      if (status != null)
      {
        StatusWrites.Add(status);
        current = status.Status;
      }
      if (payout != null)
      {
        LastPayoutWritten = payout;
        currentPayout = payout;
        payoutTouched = true;
      }
      if (complete != null)
        LastCompleteWritten = complete;
      var principal = withdrawal!.Principal with
      {
        Status = status ?? withdrawal.Principal.Status,
        Payout = payout ?? withdrawal.Principal.Payout,
        Complete = complete ?? withdrawal.Principal.Complete,
      };

      var hook = AfterFirstUpdate;
      AfterFirstUpdate = null;
      hook?.Invoke(this);

      return Task.FromResult((Result<WithdrawalPrincipal?>)principal);
    }

    // webhook poke lookups (mirror the real repository for this one withdrawal)
    public int? LastOpenLimit { get; private set; }
    // how many times the open-payout list repeats this one withdrawal
    public int OpenIdsRepeat { get; set; } = 1;
    public int FindByTransferCalls { get; private set; }

    public Task<Result<Guid?>> FindIdByTransferId(string transferId)
    {
      FindByTransferCalls++;
      var payout = payoutTouched ? currentPayout : withdrawal?.Principal.Payout;
      return Task.FromResult((Result<Guid?>)(
        withdrawal != null && payout?.ConfirmationNumber == transferId ? withdrawal.Principal.Id : (Guid?)null));
    }

    public Task<Result<int>> TouchGatewayCheckedAt(Guid id, int attempt) => Task.FromResult<Result<int>>(0);
    public Task<Result<int>> MarkCardRefundEmailDue(Guid id) => Task.FromResult<Result<int>>(0);
    public LegacyFunding Funding { get; set; } = new(0m, 1_000_000m, 0m, null);
    public Task<Result<LegacyFunding>> LegacyFunding(Guid walletId, Guid? withdrawalId) =>
      Task.FromResult<Result<LegacyFunding>>(Funding);

    public Task<Result<IReadOnlyList<Guid>>> OpenPayoutIds(int limit)
    {
      LastOpenLimit = limit;
      var status = current ?? withdrawal?.Principal.Status.Status;
      var payout = payoutTouched ? currentPayout : withdrawal?.Principal.Payout;
      IReadOnlyList<Guid> ids =
        withdrawal != null && status == WithdrawStatus.Processing
        && withdrawal.Principal.Record.Method == WithdrawalMethod.PayNow && payout != null
          ? Enumerable.Repeat(withdrawal.Principal.Id, OpenIdsRepeat).Take(limit).ToList() : [];
      return Task.FromResult(new Result<IReadOnlyList<Guid>>(ids));
    }

    public Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search) =>
      throw new NotImplementedException();

    public Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalRecord record, Guid? id = null) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();

    public Task<Result<int>> ClearReconcileAttempts(Guid id, int attempt) =>
      throw new NotImplementedException();
  }

  internal sealed class FakeWalletRepository : IWalletRepository
  {
    public int WithdrawCalls { get; private set; }
    public int CancelWithdrawCalls { get; private set; }
    public List<decimal> WithdrawAmounts { get; } = [];

    private static WalletPrincipal Wallet(Guid id) =>
      new()
      {
        Id = id,
        UserId = "user-1",
        Record = new WalletRecord
        {
          Usable = 0m,
          WithdrawReserve = 0m,
          BookingReserve = 0m,
        },
      };

    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal amount, WalletMutation? mutation = null)
    {
      WithdrawCalls++;
      WithdrawAmounts.Add(amount);
      return Task.FromResult((Result<WalletPrincipal?>)Wallet(id));
    }

    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal amount, WalletMutation? mutation = null)
    {
      CancelWithdrawCalls++;
      return Task.FromResult((Result<WalletPrincipal?>)Wallet(id));
    }

    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search) =>
      throw new NotImplementedException();

    public Task<Result<Wallet?>> Get(Guid id, string? userId) =>
      throw new NotImplementedException();

    public Task<Result<Wallet?>> GetByUserId(string userId) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal revert, decimal collect, WalletMutation? mutation = null) =>
      throw new NotImplementedException();
  }

  internal sealed class FakeTransactionRepository : ITransactionRepository
  {
    public List<TransactionRecord> Records { get; } = [];

    public Task<Result<TransactionPrincipal>> Create(
      Guid walletId,
      TransactionRecord record,
      Guid? paymentId = null
    )
    {
      Records.Add(record);
      var principal = new TransactionPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Record = record,
      };
      return Task.FromResult((Result<TransactionPrincipal>)principal);
    }

    public Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch search) =>
      throw new NotImplementedException();

    public Task<Result<Transaction?>> Get(Guid id, string? userId) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();
  }
}
