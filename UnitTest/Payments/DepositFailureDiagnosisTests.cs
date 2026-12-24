using System.Net;
using App.Modules.Payments;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.API.V1;
using App.Modules.Withdrawals.Data;
using Microsoft.Extensions.Caching.Memory;

namespace UnitTest.Payments;

// lookups share two slots per process: the classes that make them take turns
[Collection("deposit diagnosis slots")]
public class DepositFailureDiagnosisTests
{
  [Fact]
  public async Task A_finished_lookup_has_given_its_slot_back_before_it_answers()
  {
    for (var i = 0; i < 2000; i++)
    {
      var rig = new DepositDiagnosisTestRig();
      await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller);
      AirwallexDepositFailureDiagnosis.FreeSlots.Should().Be(2, "lookup {0} is over", i);
    }
  }

  [Fact]
  public async Task A_stalled_token_fetch_keeps_its_slot_after_the_deadline_until_it_ends()
  {
    var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var rig = new DepositDiagnosisTestRig(coldToken: true);
    rig.Gateway.Before = path => path.Contains("authentication/login") ? stalled.Task : Task.CompletedTask;

    try
    {
      (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).Should().Be(DepositFailureCache.Unknown);
      AirwallexDepositFailureDiagnosis.FreeSlots.Should().Be(1, "the call is still open");
    }
    finally
    {
      // also when a check above fails: the next tests need the slot
      stalled.SetResult();
      for (var i = 0; i < 200 && AirwallexDepositFailureDiagnosis.FreeSlots < 2; i++) await Task.Delay(10);
    }

    AirwallexDepositFailureDiagnosis.FreeSlots.Should().Be(2);
  }

  [Fact]
  public async Task Earlier_paid_attempt_in_a_cancelled_intent_is_found_even_when_latest_attempt_failed()
  {
    var rig = new DepositDiagnosisTestRig();
    rig.Gateway.Body = path => path.Contains("payment_attempts")
      ? """{"has_more":false,"items":[{"id":"old","status":"PAID","captured_amount":30},{"id":"att_1","status":"FAILED","failure_code":"fraud_rejected"}]}"""
      : DepositDiagnosisTestRig.Handler.Intent.Replace("REQUIRES_PAYMENT_METHOD", "CANCELLED");
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).NothingCharged.Should().BeFalse();
    rig.Gateway.Requests.Should().HaveCount(2);
  }

  [Fact]
  public async Task The_same_user_gets_only_two_provider_calls_across_instances_and_payments()
  {
    var budget = new DepositDiagnosisTestRig.Budget();
    var a = new DepositDiagnosisTestRig(budget);
    var b = new DepositDiagnosisTestRig(budget);
    var c = new DepositDiagnosisTestRig(budget);
    (await a.Diagnosis.Read(a.Id, "int_own", "same-user")).NothingCharged.Should().BeTrue();
    (await b.Diagnosis.Read(b.Id, "int_own", "same-user")).Should().Be(DepositFailureCache.Unknown);
    b.Gateway.Requests.Should().BeEmpty();
    (await c.Diagnosis.Read(c.Id, "int_own", "another-user")).NothingCharged.Should().BeTrue();
    budget.Takes.Should().Be(4);
  }
  [Fact]
  public async Task Reads_complete_history_then_caches_the_safe_answer_for_ten_minutes()
  {
    var rig = new DepositDiagnosisTestRig();
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).Should().Be(new PaymentFailureRes("RiskBlocked", true));
    rig.Gateway.Requests.Should().HaveCount(2);
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).NothingCharged.Should().BeFalse("a cached retryable intent is not fresh evidence against a later retry");
    rig.Gateway.Requests.Should().HaveCount(2, "reloads use the per-payment cache");
    rig.Time.Now += TimeSpan.FromMinutes(11);
    rig.OwnBudget.Reset();
    await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller);
    rig.Gateway.Requests.Should().HaveCount(4);
  }

  [Fact]
  public async Task A_long_paginated_history_exceeding_the_user_budget_is_unverified()
  {
    var rig = new DepositDiagnosisTestRig();
    rig.Gateway.Body = path => !path.Contains("payment_attempts")
      ? DepositDiagnosisTestRig.Handler.Intent.Replace("REQUIRES_PAYMENT_METHOD", "CANCELLED")
      : path.Contains("page_num=0")
        ? DepositDiagnosisTestRig.Handler.Attempts.Replace("\"has_more\":false", "\"has_more\":true")
        : """{"has_more":false,"items":[{"id":"att_old","status":"PAID","captured_amount":30}]}""";
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).NothingCharged.Should().BeFalse();
    rig.Gateway.Requests.Should().HaveCount(2);
    rig.Gateway.Requests.Last().Should().Contain("page_num=0");
  }

  [Theory]
  [InlineData("{}")]
  [InlineData("{\"has_more\":false}")]
  [InlineData("{\"items\":[]}")]
  [InlineData("{\"has_more\":true,\"items\":[]}")]
  public async Task Incomplete_or_malformed_attempt_list_cannot_prove_no_charge(string list)
  {
    var rig = new DepositDiagnosisTestRig();
    rig.Gateway.Body = path => path.Contains("payment_attempts") ? list : DepositDiagnosisTestRig.Handler.Intent;
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).Should().Be(DepositFailureCache.Unknown);
  }

  [Fact]
  public async Task A_capture_failure_after_authorization_is_not_a_no_charge_promise()
  {
    var rig = new DepositDiagnosisTestRig();
    rig.Gateway.Body = path => (path.Contains("payment_attempts") ? DepositDiagnosisTestRig.Handler.Attempts : DepositDiagnosisTestRig.Handler.Intent)
      .Replace("fraud_rejected", "capture_failed");
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).NothingCharged.Should().BeFalse();
  }

  [Fact]
  public async Task Separate_instances_share_at_most_five_provider_calls_and_never_use_the_worker_key()
  {
    var budget = new DepositDiagnosisTestRig.Budget();
    var rigs = Enumerable.Range(0, 4).Select(_ => new DepositDiagnosisTestRig(budget)).ToArray();
    foreach (var rig in rigs) await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller);
    rigs.Sum(r => r.Gateway.Requests.Count).Should().Be(5);
    rigs.Last().Gateway.Requests.Should().BeEmpty("an exhausted budget sends no Airwallex request");
    budget.Takes.Should().Be(5);
    PostgresDepositDiagnosisBudget.BudgetKey.Should().NotBe(PostgresGatewayCallBudget.WorkerKey);
  }

  [Fact]
  public async Task Budget_refusal_and_provider_errors_are_cached_and_unverified()
  {
    foreach (var exhausted in new[] { true, false })
    {
      var rig = new DepositDiagnosisTestRig();
      if (exhausted) rig.OwnBudget.Left = 0;
      else rig.Gateway.Status = HttpStatusCode.BadGateway;
      (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).Should().Be(DepositFailureCache.Unknown);
      await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller);
      rig.Gateway.Requests.Should().HaveCount(exhausted ? 0 : 1);
    }
  }

  [Fact]
  public async Task Rate_limit_pauses_only_the_diagnosis_budget()
  {
    var rig = new DepositDiagnosisTestRig();
    rig.Gateway.Status = HttpStatusCode.TooManyRequests;
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).Should().Be(DepositFailureCache.Unknown);
    rig.OwnBudget.Paused.Should().BeTrue();
  }

  [Fact]
  public async Task Shared_cache_coalesces_concurrent_diagnosis_for_one_payment()
  {
    var cache = new DepositFailureCache(new MemoryCache(new MemoryCacheOptions()));
    var budget = new DepositDiagnosisTestRig.Budget();
    var a = new DepositDiagnosisTestRig(budget, cache);
    var b = new DepositDiagnosisTestRig(budget, cache);
    var results = await Task.WhenAll(a.Diagnosis.Read(a.Id, "int_own", a.Caller), b.Diagnosis.Read(a.Id, "int_own", b.Caller));
    results.Should().OnlyContain(r => r.Reason == "RiskBlocked");
    (a.Gateway.Requests.Count + b.Gateway.Requests.Count).Should().Be(2);
  }

  [Fact]
  public async Task A_request_joining_an_inflight_cache_entry_is_unverified_too()
  {
    var cache = new DepositFailureCache(new MemoryCache(new MemoryCacheOptions()));
    var budget = new DepositDiagnosisTestRig.Budget();
    var a = new DepositDiagnosisTestRig(budget, cache);
    var b = new DepositDiagnosisTestRig(budget, cache);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    a.Gateway.Before = async path =>
    {
      if (!path.Contains("payment_intents")) return;
      entered.TrySetResult();
      await release.Task;
    };
    var fresh = a.Diagnosis.Read(a.Id, "int_own", a.Caller);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var joined = b.Diagnosis.Read(a.Id, "int_own", b.Caller);
    release.TrySetResult();
    (await fresh).NothingCharged.Should().BeTrue();
    (await joined).NothingCharged.Should().BeFalse("every cache hit includes coalesced in-flight requests");
    b.Gateway.Requests.Should().BeEmpty();
  }

  [Fact]
  public async Task Verified_terminal_cancellation_is_cached_longer_than_retryable_failures()
  {
    var rig = new DepositDiagnosisTestRig();
    rig.Gateway.Body = path => path.Contains("payment_attempts") ? """{"has_more":false,"items":[]}"""
      : """{"id":"int_own","status":"CANCELLED","captured_amount":0}""";
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).Should().Be(new PaymentFailureRes("Cancelled", true));
    rig.Time.Now += TimeSpan.FromMinutes(20);
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).NothingCharged.Should().BeFalse("a terminal cache hit is still not fresh proof");
    rig.Gateway.Requests.Should().HaveCount(2);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Budget_and_provider_failures_expire_after_thirty_seconds(bool exhausted)
  {
    var rig = new DepositDiagnosisTestRig();
    if (exhausted) rig.OwnBudget.Left = 0;
    else rig.Gateway.Status = HttpStatusCode.BadGateway;
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).Should().Be(DepositFailureCache.Unknown);
    var before = rig.Gateway.Requests.Count;
    rig.Time.Now += TimeSpan.FromSeconds(29);
    await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller);
    rig.Gateway.Requests.Should().HaveCount(before);
    rig.Time.Now += TimeSpan.FromSeconds(2);
    rig.OwnBudget.Reset();
    rig.Gateway.Status = HttpStatusCode.OK;
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).NothingCharged.Should().BeTrue();
    rig.Gateway.Requests.Should().HaveCount(before + 2);
  }

  [Fact]
  public async Task Cold_authentication_uses_the_user_budget_but_does_not_cache_uncertainty_for_ten_minutes()
  {
    var rig = new DepositDiagnosisTestRig(coldToken: true);
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).Should().Be(DepositFailureCache.Unknown);
    rig.Gateway.Requests.Should().HaveCount(2);
    rig.Gateway.Requests.First().Should().Contain("authentication/login");
    rig.OwnBudget.UserLookups.Should().Be(1);
    rig.Time.Now += TimeSpan.FromSeconds(29);
    await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller);
    rig.OwnBudget.UserLookups.Should().Be(1);
    rig.Time.Now += TimeSpan.FromSeconds(2);
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).NothingCharged.Should().BeFalse();
    rig.OwnBudget.UserLookups.Should().Be(2, "the transient cache expires at thirty seconds");
    rig.Time.Now += TimeSpan.FromSeconds(31);
    rig.OwnBudget.Reset(); // over a minute has passed: both user permits have refilled
    (await rig.Diagnosis.Read(rig.Id, "int_own", rig.Caller)).NothingCharged.Should().BeTrue();
    rig.Gateway.Requests.Should().HaveCount(4);
    rig.Gateway.Requests.Count(p => p.Contains("authentication/login")).Should().Be(1);
  }
}
