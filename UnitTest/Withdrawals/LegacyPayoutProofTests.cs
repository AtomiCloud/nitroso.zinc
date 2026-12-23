using System.Net;
using System.Text;
using App.Modules.Payments.Airwallex;
using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Withdrawals;

// The legacy stuck-Pending proof rule and the strict Airwallex listing it rests
// on. "Absent" may only ever come from a definite empty 200 for EVERY request id
// the withdrawal could have used; everything else proves nothing.
public class LegacyPayoutProofTests
{
  private static readonly Guid Id = Guid.Parse("934afa7f-5230-42a8-ab69-2ff81c459b12");

  [Fact]
  public void Candidates_cover_the_bare_id_zero_every_attempt_and_a_margin()
  {
    LegacyPayoutProof.CandidateRequestIds(Id, 2).Should().Equal(
      "934afa7f-5230-42a8-ab69-2ff81c459b12",
      "934afa7f-5230-42a8-ab69-2ff81c459b12-0", "934afa7f-5230-42a8-ab69-2ff81c459b12-1",
      "934afa7f-5230-42a8-ab69-2ff81c459b12-2", "934afa7f-5230-42a8-ab69-2ff81c459b12-3",
      "934afa7f-5230-42a8-ab69-2ff81c459b12-4", "934afa7f-5230-42a8-ab69-2ff81c459b12-5");
    // the exact request id zinc builds for a legacy transfer (Service.Approve)
    LegacyPayoutProof.CandidateRequestIds(Id, 7).Should().Contain($"{Id}-7").And.Contain($"{Id}-10");
    LegacyPayoutProof.CandidateRequestIds(Id, 0).Should().HaveCount(1 + 1 + LegacyPayoutProof.AttemptMargin);
  }

  private static GatewayPayout T(string requestId, PayoutOutcome outcome, string id = "trf_1") =>
    new() { Id = id, RequestId = requestId, Outcome = outcome, GatewayStatus = outcome.ToString().ToUpperInvariant() };

  private static Dictionary<string, IReadOnlyList<GatewayPayout>?> AllEmpty(IReadOnlyList<string> ids) =>
    ids.ToDictionary(x => x, _ => (IReadOnlyList<GatewayPayout>?)Array.Empty<GatewayPayout>());

  private static readonly (bool, bool, GatewayPayout?) NotAsked = (false, false, null);

  [Fact]
  public void Every_id_definitely_empty_is_retired()
  {
    var ids = LegacyPayoutProof.CandidateRequestIds(Id, 2);
    LegacyPayoutProof.Decide(Id, ids, AllEmpty(ids), null, NotAsked).Verdict.Should().Be(LegacyPayoutProof.Verdict.Retired);
  }

  [Fact]
  public void One_unknown_or_missing_id_proves_nothing()
  {
    var ids = LegacyPayoutProof.CandidateRequestIds(Id, 2);
    var listings = AllEmpty(ids);
    listings[$"{Id}-4"] = null;
    LegacyPayoutProof.Decide(Id, ids, listings, null, NotAsked).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
    var partial = AllEmpty(ids);
    partial.Remove(Id.ToString());
    LegacyPayoutProof.Decide(Id, ids, partial, null, NotAsked).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
  }

  [Theory]
  [InlineData(PayoutOutcome.InFlight, LegacyPayoutProof.Verdict.Live)]
  [InlineData(PayoutOutcome.NotFound, LegacyPayoutProof.Verdict.Live)]
  [InlineData(PayoutOutcome.Settled, LegacyPayoutProof.Verdict.Paid)]
  [InlineData(PayoutOutcome.Failed, LegacyPayoutProof.Verdict.Retired)]
  public void A_found_transfer_decides_by_its_state(PayoutOutcome outcome, LegacyPayoutProof.Verdict verdict)
  {
    var ids = LegacyPayoutProof.CandidateRequestIds(Id, 2);
    var listings = AllEmpty(ids);
    listings[$"{Id}-1"] = [T($"{Id}-1", outcome)];
    LegacyPayoutProof.Decide(Id, ids, listings, null, NotAsked).Verdict.Should().Be(verdict);
  }

  [Fact]
  public void Paid_wins_over_failed_and_live()
  {
    var ids = LegacyPayoutProof.CandidateRequestIds(Id, 3);
    var listings = AllEmpty(ids);
    listings[$"{Id}-1"] = [T($"{Id}-1", PayoutOutcome.Failed, "a")];
    listings[$"{Id}-2"] = [T($"{Id}-2", PayoutOutcome.InFlight, "b")];
    listings[$"{Id}-3"] = [T($"{Id}-3", PayoutOutcome.Settled, "c")];
    LegacyPayoutProof.Decide(Id, ids, listings, null, NotAsked).Verdict.Should().Be(LegacyPayoutProof.Verdict.Paid);
  }

  [Fact]
  public void A_listed_transfer_under_another_request_id_proves_nothing()
  {
    var ids = LegacyPayoutProof.CandidateRequestIds(Id, 1);
    var listings = AllEmpty(ids);
    listings[$"{Id}-1"] = [T("someone-else", PayoutOutcome.Failed)];
    LegacyPayoutProof.Decide(Id, ids, listings, null, NotAsked).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
  }

  [Fact]
  public void A_prefix_matched_item_is_judged_under_its_own_id_and_one_outside_the_candidates_proves_nothing()
  {
    var ids = LegacyPayoutProof.CandidateRequestIds(Id, 2);
    var listings = AllEmpty(ids);
    // a prefix filter: asking for the bare id also returns "{id}-1"
    listings[Id.ToString()] = [T($"{Id}-1", PayoutOutcome.Failed, "a")];
    listings[$"{Id}-1"] = [T($"{Id}-1", PayoutOutcome.Failed, "a")];
    var e = LegacyPayoutProof.Decide(Id, ids, listings, null, NotAsked);
    (e.Verdict, e.Found.Count).Should().Be((LegacyPayoutProof.Verdict.Retired, 1));
    listings[$"{Id}-1"] = [T($"{Id}-1", PayoutOutcome.Failed, "a"), T($"{Id}-10", PayoutOutcome.Failed, "b")];
    LegacyPayoutProof.Decide(Id, ids, listings, null, NotAsked).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
    listings[$"{Id}-1"] = [T($"{Id}-L1-1", PayoutOutcome.Failed, "c")];
    LegacyPayoutProof.Decide(Id, ids, listings, null, NotAsked).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
  }

  // Review blocker: a terminal word is only ever written for the LATEST attempt.
  [Fact]
  public void A_terminal_word_retires_alone_only_when_there_was_one_attempt()
  {
    static WithdrawalPayout P(int attempt, string? word, int? proven = null) =>
      new() { ConfirmationNumber = null, Fee = 0.25m, Attempt = attempt, GatewayStatus = word, ProvenAttempt = proven };
    LegacyPayoutProof.IsRetired(P(1, "REJECTED")).Should().BeTrue();
    LegacyPayoutProof.IsRetired(P(1, null)).Should().BeFalse();
    LegacyPayoutProof.IsRetired(P(2, "FAILED")).Should().BeFalse("attempt 1 may be in flight or paid behind it");
    LegacyPayoutProof.IsRetired(P(2, "FAILED", proven: 1)).Should().BeFalse("the proof covered an older counter");
    LegacyPayoutProof.IsRetired(P(2, "FAILED", proven: 2)).Should().BeTrue();
    LegacyPayoutProof.IsRetired(P(2, null, proven: 2)).Should().BeFalse();
    LegacyPayoutProof.IsRetired(P(2, "FAILED", proven: 2) with { PostSettlementFailure = true }).Should().BeFalse();

    // argon's flag follows the same rule for a stuck-Pending row, and the bare word elsewhere
    var pending = Row() with { Payout = P(2, "FAILED") };
    LegacyPayoutProof.DefinitivelyFailed(pending, pending.Payout!).Should().BeFalse();
    var proven = Row() with { Payout = P(2, "FAILED", proven: 2) };
    LegacyPayoutProof.DefinitivelyFailed(proven, proven.Payout!).Should().BeTrue();
    var parked = Row(status: WithdrawStatus.RequireManualIntervention) with { Payout = P(2, "FAILED") };
    LegacyPayoutProof.DefinitivelyFailed(parked, parked.Payout!).Should().BeTrue();
  }

  [Fact]
  public void A_stored_transfer_id_must_be_read_found_and_ours()
  {
    var ids = LegacyPayoutProof.CandidateRequestIds(Id, 1);
    var listings = AllEmpty(ids);
    var ours = T($"{Id}-1", PayoutOutcome.Failed, "trf_s");
    LegacyPayoutProof.Decide(Id, ids, listings, "trf_s", NotAsked).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
    LegacyPayoutProof.Decide(Id, ids, listings, "trf_s", (true, true, null)).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
    LegacyPayoutProof.Decide(Id, ids, listings, "trf_s", (true, false, null)).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown, "a 404 for an id zinc was given is no proof");
    LegacyPayoutProof.Decide(Id, ids, listings, "trf_s", (true, false, ours with { RequestId = "foreign" })).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
    // positive control: found by id but missing from its own listing = the listing is incomplete
    LegacyPayoutProof.Decide(Id, ids, listings, "trf_s", (true, false, ours)).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
    LegacyPayoutProof.Decide(Id, ids, listings, "trf_s", (true, false, ours with { Outcome = PayoutOutcome.Settled })).Verdict.Should().Be(LegacyPayoutProof.Verdict.Unknown);
    listings[$"{Id}-1"] = [ours];
    LegacyPayoutProof.Decide(Id, ids, listings, "trf_s", (true, false, ours)).Verdict.Should().Be(LegacyPayoutProof.Verdict.Retired);
    listings[$"{Id}-1"] = [ours with { Outcome = PayoutOutcome.Settled }];
    LegacyPayoutProof.Decide(Id, ids, listings, "trf_s", (true, false, ours with { Outcome = PayoutOutcome.Settled })).Verdict.Should().Be(LegacyPayoutProof.Verdict.Paid);
  }

  private static WithdrawalPrincipal Row(WithdrawStatus status = WithdrawStatus.Pending, WithdrawalFlow flow = WithdrawalFlow.Legacy,
    WithdrawalMethod method = WithdrawalMethod.PayNow, bool payout = true) => new()
  {
    Id = Id, CreatedAt = DateTime.UtcNow.AddMonths(-5), Flow = flow,
    Status = new WithdrawalStatus { Status = status },
    Record = new WithdrawalRecord { Amount = 10, Method = method, PayNowNumber = "+65-91234567" },
    Complete = null,
    Payout = payout ? new WithdrawalPayout { ConfirmationNumber = null, Fee = 0.25m, Attempt = 1 } : null,
  };

  [Fact]
  public void Only_a_pending_legacy_paynow_row_with_a_payout_is_in_scope()
  {
    LegacyPayoutProof.Applies(Row()).Should().BeTrue();
    LegacyPayoutProof.Applies(Row(flow: WithdrawalFlow.Pieces)).Should().BeFalse();
    LegacyPayoutProof.Applies(Row(method: WithdrawalMethod.CardRefund)).Should().BeFalse();
    LegacyPayoutProof.Applies(Row(status: WithdrawStatus.Processing)).Should().BeFalse();
    LegacyPayoutProof.Applies(Row(payout: false)).Should().BeFalse();
    var never = Row();
    LegacyPayoutProof.Applies(never with { Payout = never.Payout! with { Attempt = 0 } }).Should().BeFalse("attempt 0 never reached the gateway");
    LegacyPayoutProof.Applies(never with { Payout = never.Payout! with { Attempt = 0, ConfirmationNumber = "trf" } }).Should().BeTrue();
    LegacyPayoutProof.ListingFrom(never).Should().Be(never.CreatedAt.AddDays(-1));
  }

  [Fact]
  public void Post_settlement_failures_receipts_and_recent_attempts_are_refused()
  {
    var now = DateTime.UtcNow;
    LegacyPayoutProof.Refusal(Row(), now).Should().BeNull();
    var r = Row();
    LegacyPayoutProof.Refusal(r with { Payout = r.Payout! with { PostSettlementFailure = true } }, now).Should().NotBeNull();
    LegacyPayoutProof.Refusal(r with { Payout = r.Payout! with { RequestedAt = now.AddHours(-1) } }, now).Should().NotBeNull();
    LegacyPayoutProof.Refusal(r with { Payout = r.Payout! with { RequestedAt = now.AddDays(-2) } }, now).Should().BeNull();
    LegacyPayoutProof.Refusal(r with { Complete = new WithdrawalComplete { CompletedAt = now, CompleterId = "a", Note = "", Receipt = "k" } }, now)
      .Should().NotBeNull();
  }

  // ---------------------------------------------------------------- strict listing

  private const string Rq = "934afa7f-5230-42a8-ab69-2ff81c459b12-1";

  [Theory]
  [InlineData(200, """{"items":[],"has_more":false}""", 0)]
  [InlineData(200, """{"items":[]}""", 0)]
  [InlineData(200, """{"items":[],"page_after":null}""", 0)]
  [InlineData(200, """{"items":[],"page_after":""}""", 0)]
  [InlineData(200, """{"items":[],"page_after":"cursor"}""", 0)]
  [InlineData(200, """{"items":[{"id":"tr_1","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b12-1","status":"FAILED"}],"page_after":"cursor"}""", 1)]
  [InlineData(200, """{"items":[{"id":"tr_1","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b12-12","status":"FAILED"}]}""", 1)]
  [InlineData(200, """{"items":[{"id":"tr_1","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b12-1","status":"FAILED"}],"has_more":false}""", 1)]
  public void A_definite_listing_is_read(int status, string body, int count)
  {
    var r = AirWallexClient.ParseStrictTransferListing(status, body, Rq, Id.ToString());
    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.Message);
    r.Get().Should().HaveCount(count);
  }

  [Theory]
  [InlineData(404, """{"items":[]}""")]
  [InlineData(500, """{"items":[]}""")]
  [InlineData(401, "")]
  [InlineData(201, """{"items":[]}""")]
  [InlineData(200, "")]
  [InlineData(200, "not json")]
  [InlineData(200, "[]")]
  [InlineData(200, "{}")]
  [InlineData(200, """{"items":null}""")]
  [InlineData(200, """{"items":{}}""")]
  [InlineData(200, """{"items":[],"has_more":true}""")]
  [InlineData(200, """{"items":[],"has_more":"yes"}""")]
  [InlineData(200, """{"items":[],"page_after":7}""")]
  [InlineData(200, """{"items":[{"id":"tr_1","request_id":"someone-else-1","status":"PAID"}]}""")]
  [InlineData(200, """{"items":[{"id":"tr_1","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b13-1","status":"PAID"}]}""")]
  [InlineData(200, """{"items":[{"id":"tr_1","status":"PAID"}]}""")]
  [InlineData(200, """{"items":[{"id":"","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b12-1","status":"PAID"}]}""")]
  [InlineData(200, """{"items":[1]}""")]
  public void Anything_else_is_not_absent(int status, string body)
  {
    AirWallexClient.ParseStrictTransferListing(status, body, Rq, Id.ToString()).IsFailure().Should().BeTrue();
  }

  [Fact]
  public void A_cursor_on_a_full_page_means_more_and_a_prefix_item_needs_the_owner()
  {
    var one = """{"items":[{"id":"tr_1","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b12-1","status":"FAILED"}],"page_after":"c"}""";
    AirWallexClient.ParseStrictTransferListing(200, one, Rq, Id.ToString(), pageSize: 1).IsFailure().Should().BeTrue();
    var prefix = """{"items":[{"id":"tr_1","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b12-12","status":"FAILED"}]}""";
    AirWallexClient.ParseStrictTransferListing(200, prefix, Rq).IsFailure().Should().BeTrue("without an owner only the exact id is accepted");
  }

  [Fact]
  public void The_listing_window_is_explicit()
  {
    AirWallexClient.StrictListingPath(Rq, new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 19, 3, 4, 5, DateTimeKind.Utc))
      .Should().Be($"api/v1/transfers?request_id={Rq}&from_created_at=2026-07-01T00%3A00%3A00%2B0000&to_created_at=2026-12-19T03%3A04%3A05%2B0000&page=0&page_size=100");
  }

  private sealed class Handler(HttpStatusCode code, string body) : HttpMessageHandler
  {
    public readonly List<(string PathAndQuery, string? Version)> Calls = [];
    public Exception? Throw;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      Calls.Add((request.RequestUri!.PathAndQuery, request.Headers.TryGetValues("x-api-version", out var v) ? v.Single() : null));
      if (Throw != null) throw Throw;
      return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(h, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class TokenAuth : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("token".ToResult());
  }

  private static (AirwallexPayoutGateway Gateway, Handler Handler) Gateway(HttpStatusCode code, string body)
  {
    var h = new Handler(code, body);
    return (new AirwallexPayoutGateway(new AirWallexClient(new Factory(h), new TokenAuth(), NullLogger<AirWallexClient>.Instance)), h);
  }

  [Fact]
  public async Task The_gateway_asks_by_exact_request_id_with_the_pinned_version_and_maps_states()
  {
    var (gw, h) = Gateway(HttpStatusCode.OK,
      """{"items":[{"id":"tr_1","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b12-1","status":"PAID"}],"has_more":false}""");
    var listed = await gw.ListPayoutsByRequestId(Rq, Id.ToString(), new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));
    listed.IsSuccess().Should().BeTrue();
    listed.Get().Should().ContainSingle().Which.Outcome.Should().Be(PayoutOutcome.Settled);
    var call = h.Calls.Should().ContainSingle().Subject;
    call.Version.Should().Be(AirWallexClient.TransferApiVersion);
    call.PathAndQuery.Should().StartWith($"/api/v1/transfers?request_id={Rq}&from_created_at=2026-07-01T00%3A00%3A00%2B0000&to_created_at=")
      .And.EndWith("&page=0&page_size=100");
  }

  [Fact]
  public async Task A_404_or_a_timeout_from_the_listing_is_a_failure_not_absent()
  {
    var (gw404, _) = Gateway(HttpStatusCode.NotFound, "");
    (await gw404.ListPayoutsByRequestId(Rq, Id.ToString(), DateTime.UtcNow.AddDays(-200))).IsFailure().Should().BeTrue();
    var (gwT, h) = Gateway(HttpStatusCode.OK, """{"items":[]}""");
    h.Throw = new TaskCanceledException("timeout");
    (await gwT.ListPayoutsByRequestId(Rq, Id.ToString(), DateTime.UtcNow.AddDays(-200))).IsFailure().Should().BeTrue();
  }

  [Fact]
  public async Task A_transfer_looked_up_by_id_carries_its_request_id_and_a_404_is_null()
  {
    var (gw, _) = Gateway(HttpStatusCode.OK, """{"id":"tr_9","request_id":"934afa7f-5230-42a8-ab69-2ff81c459b12-1","status":"CANCELLED"}""");
    var t = (await gw.GetPayoutByTransferId("tr_9")).Get()!;
    (t.RequestId, t.Outcome).Should().Be((Rq, PayoutOutcome.Failed));
    var (gwOther, _) = Gateway(HttpStatusCode.OK, """{"id":"tr_other","request_id":"x","status":"PAID"}""");
    (await gwOther.GetPayoutByTransferId("tr_9")).IsFailure().Should().BeTrue();
    var (gw404, _) = Gateway(HttpStatusCode.NotFound, "");
    (await gw404.GetPayoutByTransferId("tr_9")).Get().Should().BeNull();
  }
}
