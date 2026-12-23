using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using App.Error.V1;
using App.Modules.Withdrawals.API.V1;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Withdrawals;

public class WithdrawalResponsePrivacyTests
{
  private const string UserId = "user-1";
  private const string RawError = "provider-body-with-private-payout-details";

  // tin may approve a legacy CARD REFUND; a legacy PayNow payout and every
  // pieces withdrawal need a human admin
  [Theory]
  [InlineData(WithdrawalFlow.Legacy, WithdrawalMethod.CardRefund, 200, 1)]
  [InlineData(WithdrawalFlow.Legacy, WithdrawalMethod.PayNow, 403, 1)]
  [InlineData(WithdrawalFlow.Pieces, WithdrawalMethod.PayNow, 403, 0)]
  public async Task Tin_can_approve_legacy_card_refunds_but_paynow_and_pieces_require_a_human_admin(
    WithdrawalFlow flow, WithdrawalMethod method, int status, int approveCalls)
  {
    var withdrawal = Example();
    withdrawal = withdrawal with { Principal = withdrawal.Principal with {
      Flow = flow,
      Record = withdrawal.Principal.Record with { Method = method, PayNowNumber = method == WithdrawalMethod.PayNow ? "91234567" : null },
    } };
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>(); var proxy = (ServiceProxy)(object)service;
    proxy.Withdrawal = withdrawal;
    var c = new WithdrawalController(service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!, new Snapshot<WithdrawalOption>(new()), new Auth("tin")) {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "tin")], "test")),
      } },
    };
    var result = await c.Approve(withdrawal.Principal.Id, new(null, []));
    var actual = result.Result is ObjectResult body ? body.StatusCode : ((StatusCodeResult)result.Result!).StatusCode;
    actual.Should().Be(status);
    proxy.Calls.Count(x => x == nameof(IWithdrawalService.Approve)).Should().Be(approveCalls);
    if (approveCalls > 0) proxy.ApproveByMachine.Should().BeTrue("tin is the machine identity");
  }

  // a token that carries tin is the machine even when it also carries admin:
  // it may not approve a pieces withdrawal; a plain admin may
  [Theory]
  [InlineData(new[] { "admin", "tin" }, 403, 0)]
  [InlineData(new[] { "admin" }, 200, 1)]
  public async Task Pieces_approval_refuses_any_token_carrying_tin(string[] roles, int status, int approveCalls)
  {
    var withdrawal = Example();
    withdrawal = withdrawal with { Principal = withdrawal.Principal with { Flow = WithdrawalFlow.Pieces } };
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>(); var proxy = (ServiceProxy)(object)service;
    proxy.Withdrawal = withdrawal;
    var c = new WithdrawalController(service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!, new Snapshot<WithdrawalOption>(new()), new Auth(roles)) {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "caller")], "test")),
      } },
    };
    var result = await c.Approve(withdrawal.Principal.Id, new(null, []));
    var actual = result.Result is ObjectResult body ? body.StatusCode ?? 200 : ((StatusCodeResult)result.Result!).StatusCode;
    actual.Should().Be(status);
    proxy.Calls.Count(x => x == nameof(IWithdrawalService.Approve)).Should().Be(approveCalls);
  }

  // review N3 of #145: the pool and the PayNow room come from ONE service call (each computation reads the gateway once
  // per card top-up), never from RefundablePool + PayNowRoom
  [Fact]
  public async Task The_refundable_endpoint_asks_the_service_once_for_the_pool_and_the_paynow_room()
  {
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>();
    var proxy = (ServiceProxy)(object)service;
    var controller = new WithdrawalController(service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!, new Snapshot<WithdrawalOption>(new()), new Auth("admin")) {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserId)], "test")),
      } },
    };

    var result = await controller.Refundable(UserId);

    var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<RefundablePoolRes>().Subject;
    (body.Pool, body.PayNowRoom, body.RefundRejectedByCard).Should().Be((35m, 12.34m, 1m), "the room is floored to cents");
    proxy.Calls.Should().Equal(nameof(IWithdrawalService.RefundableOverview), nameof(IWithdrawalService.RefundRejectedByCard));
  }

  [Fact]
  public async Task A_null_approval_snapshot_element_returns_conflict_before_execution()
  {
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>();
    var proxy = (ServiceProxy)(object)service;
    var controller = new WithdrawalController(service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!, new Snapshot<WithdrawalOption>(new()), new Auth("admin")) {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserId)], "test")),
      } },
    };
    var req = JsonSerializer.Deserialize<ApproveWithdrawalReq>("{\"expectedLegs\":[null]}", new JsonSerializerOptions(JsonSerializerDefaults.Web));
    var result = await controller.Approve(Guid.NewGuid(), req);
    result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(409);
    proxy.Calls.Should().BeEmpty();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task Root_create_returns_201_with_an_authorized_location_and_200_on_replay(bool replayed)
  {
    var withdrawal = Example();
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>();
    ((ServiceProxy)(object)service).Withdrawal = withdrawal;
    var legs = DispatchProxy.Create<IWithdrawalLegService, CreateProxy>();
    ((CreateProxy)(object)legs).Created = new(withdrawal.Principal, replayed);
    var controller = new WithdrawalController(service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!, new Snapshot<WithdrawalOption>(new()), new Auth("customer")) {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserId)], "test")),
      } },
    };
    var result = await controller.CreatePieces(new(Amount: 20m, Source: "paynow", ClientRequestId: Guid.NewGuid()), legs,
      new Pieces.FakePiecesConfig { Enabled = true });
    if (replayed) result.Result.Should().BeOfType<OkObjectResult>();
    else
    {
      var created = result.Result.Should().BeOfType<CreatedAtActionResult>().Subject;
      created.RouteValues!["userId"].Should().Be(UserId);
      created.RouteValues["id"].Should().Be(withdrawal.Principal.Id);
      (await controller.Get(withdrawal.Principal.Id, (string)created.RouteValues["userId"]!)).Result.Should().BeOfType<OkObjectResult>();
    }
  }

  public class CreateProxy : DispatchProxy
  {
    public CreatedPiecesWithdrawal Created { get; set; } = null!;
    public List<CreatePiecesWithdrawal> Requests { get; } = [];
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
      if (targetMethod!.Name != nameof(IWithdrawalLegService.CreateWithOutcome)) throw new InvalidOperationException("Unexpected call");
      Requests.Add((CreatePiecesWithdrawal)args![1]!);
      return Task.FromResult<Result<CreatedPiecesWithdrawal>>(Created);
    }
  }

  // Contract v2.0 follow-up: a v1 picks create whose answer was lost just before the upgrade
  // must replay on retry (200 with the original), never answer use_sources for it.
  [Fact]
  public async Task A_retried_v1_picks_create_reaches_the_service_as_replay_only_and_returns_the_original()
  {
    var withdrawal = Example();
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>();
    ((ServiceProxy)(object)service).Withdrawal = withdrawal;
    var legs = DispatchProxy.Create<IWithdrawalLegService, CreateProxy>();
    var proxy = (CreateProxy)(object)legs;
    proxy.Created = new(withdrawal.Principal, true);
    var controller = new WithdrawalController(service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!, new Snapshot<WithdrawalOption>(new()), new Auth("customer")) {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserId)], "test")),
      } },
    };
    var key = Guid.NewGuid();
    var lot = Guid.NewGuid();
    var result = await controller.CreatePieces(new(Picks: [new QuotePickReq(lot, 10m)], QuoteHash: "old", ClientRequestId: key), legs,
      new Pieces.FakePiecesConfig { Enabled = true });
    result.Result.Should().BeOfType<OkObjectResult>();
    var sent = proxy.Requests.Should().ContainSingle().Subject;
    sent.ReplayOnly.Should().BeTrue();
    sent.SingleSource.Should().BeFalse();
    (sent.ClientRequestId, sent.Picks.Single().LotId, sent.Picks.Single().Amount).Should().Be((key, lot, 10m));

    // without a client request id there is nothing to replay: use_sources, the service is never called
    var refused = await controller.CreatePieces(new(Picks: [new QuotePickReq(lot, 10m)]), legs, new Pieces.FakePiecesConfig { Enabled = true });
    (refused.Result as StatusCodeResult)!.StatusCode.Should().Be(400);
    proxy.Requests.Should().ContainSingle();
  }

  [Theory]
  [InlineData("cancel", "customer")]
  [InlineData("cancel", "admin")]
  [InlineData("cancel", "owner")]
  [InlineData("create", "customer")]
  [InlineData("create", "admin")]
  [InlineData("create", "owner")]
  [InlineData("get", "customer")]
  [InlineData("get", "admin")]
  [InlineData("get", "owner")]
  [InlineData("search", "customer")]
  [InlineData("search", "admin")]
  [InlineData("search", "owner")]
  public async Task Customer_actions_redact_gateway_diagnostics_and_staff_keep_them(string action, string role)
  {
    var withdrawal = Example();
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>();
    var proxy = (ServiceProxy)(object)service;
    proxy.Withdrawal = withdrawal;
    var controller = new WithdrawalController(
      service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!,
      new Snapshot<WithdrawalOption>(new()), new Auth(role))
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext
        {
          User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserId)], "test")),
        },
      }
    };

    var body = action switch {
      "cancel" => Body(await controller.Cancel(withdrawal.Principal.Id, UserId, new("Cancel after the first-send rejection"))),
      "create" => Body(await controller.Create(UserId, new(100, "91234567", "PayNow"))),
      "get" => Body(await controller.Get(withdrawal.Principal.Id, UserId)),
      "search" => Body(await controller.Search(new(null, UserId, null, null, null, null, null, null, 20, 0))),
      _ => throw new InvalidOperationException(action),
    };
    var principal = body switch {
      WithdrawalPrincipalRes p => p,
      WithdrawalRes w => w.Principal,
      IEnumerable<WithdrawalPrincipalRes> items => items.Single(),
      _ => throw new InvalidOperationException("Unexpected response type"),
    };
    proxy.Calls.Should().ContainSingle();
    principal.Payout!.LastError.Should().Be(role == "customer" ? null : RawError);
    var json = JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    if (role == "customer") json.Should().NotContain(RawError);
    else json.Should().Contain(RawError);
  }

  [Fact]
  public void Default_domain_mapping_is_safe_even_when_a_caller_omits_the_audience()
  {
    var withdrawal = Example();
    withdrawal.Principal.Payout!.ToRes().LastError.Should().BeNull();
    withdrawal.Principal.ToRes().Payout!.LastError.Should().BeNull();
    withdrawal.ToRes().Principal.Payout!.LastError.Should().BeNull();
    withdrawal.ToRes(includePayoutDiagnostics: true).Principal.Payout!.LastError.Should().Be(RawError);
  }

  [Theory]
  [InlineData(null, false, false)]
  [InlineData("IN_APPROVAL", false, false)]
  [InlineData("PROCESSING", false, false)]
  [InlineData("SENT", false, false)]
  [InlineData("NOT_FOUND", false, false)]
  [InlineData("PAID", false, false)]
  [InlineData("FAILED", false, true)]
  [InlineData("failed", false, true)]
  [InlineData("CANCELLED", false, true)]
  [InlineData("REJECTED", false, true)]
  [InlineData("RETURNED", false, true)]
  [InlineData("FAILED", true, false)]
  [InlineData("CANCELLED", true, false)]
  [InlineData("REJECTED", true, false)]
  [InlineData("RETURNED", true, false)]
  public void Definitively_failed_requires_terminal_evidence_without_a_post_settlement_failure(
    string? status, bool postSettlementFailure, bool expected)
  {
    var payout = Example().Principal.Payout! with {
      GatewayStatus = status, PostSettlementFailure = postSettlementFailure,
      LastError = "A diagnostic alone is not failure evidence",
    };
    payout.ToRes().DefinitivelyFailed.Should().Be(expected);
    payout.ToRes().LastError.Should().BeNull();
  }

  [Theory]
  [InlineData(true, "payee_name_required")]
  [InlineData(false, "payee_name_invalid")]
  public async Task Create_payee_name_failures_are_a_400_payee_name_problem(bool required, string code)
  {
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>();
    var proxy = (ServiceProxy)(object)service;
    proxy.Withdrawal = Example();
    proxy.CreateFailure = required ? PayeeNameException.RequiredOnRequest() : PayeeNameException.InvalidOnRequest();
    var controller = new WithdrawalController(
      service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!,
      new Snapshot<WithdrawalOption>(new()), new Auth("customer"))
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext
        {
          User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserId)], "test")),
        },
      }
    };

    var response = await controller.Create(UserId, new(100, "91234567", "PayNow"));

    response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(400);
    var problem = controller.HttpContext.Items["DomainProblemContext"].Should().BeOfType<PayeeNameProblem>().Which;
    problem.Code.Should().Be(code);
    problem.Id.Should().Be(code);
  }

  [Theory]
  [InlineData("tin", WithdrawalMethod.PayNow, true, 403)]
  [InlineData("admin", WithdrawalMethod.PayNow, false, 200)]
  // fails closed: a caller that is not plainly an admin counts as a machine
  [InlineData("owner", WithdrawalMethod.PayNow, true, 403)]
  [InlineData("tin", WithdrawalMethod.CardRefund, true, 200)]
  [InlineData("admin", WithdrawalMethod.CardRefund, false, 200)]
  public async Task Approve_marks_tin_as_a_machine_caller_and_paynow_refusal_is_403(
    string role, WithdrawalMethod method, bool byMachine, int status)
  {
    var service = DispatchProxy.Create<IWithdrawalService, ServiceProxy>();
    var proxy = (ServiceProxy)(object)service;
    var w = Example();
    proxy.Withdrawal = w with { Principal = w.Principal with { Record = w.Principal.Record with { Method = method } } };
    var controller = new WithdrawalController(
      service, new(), new(), new(), new(), new(), new(),
      new WithdrawalImageEnricher(new NoFilesStorage()), null!, null!,
      new Snapshot<WithdrawalOption>(new()), new Auth(role))
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext
        {
          User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, UserId)], "test")),
        },
      }
    };

    var response = await controller.Approve(proxy.Withdrawal.Principal.Id);

    proxy.ApproveByMachine.Should().Be(byMachine);
    if (status == 200)
    {
      response.Result.Should().BeOfType<OkObjectResult>();
      return;
    }
    response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);
    controller.HttpContext.Items["DomainProblemContext"].Should().BeOfType<PayNowRequiresAdmin>()
      .Which.Code.Should().Be("paynow_requires_admin");
  }

  private static object Body<T>(ActionResult<T> response) =>
    response.Result.Should().BeOfType<OkObjectResult>().Subject.Value!;

  private static Withdrawal Example() => new() {
    Principal = new() {
      Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow,
      Status = new() { Status = WithdrawStatus.Cancel },
      Record = new() { Method = WithdrawalMethod.PayNow, Amount = 100, PayNowNumber = "91234567", PayeeName = "Jane Tan" },
      Payout = new() { Attempt = 1, Fee = 4, ConfirmationNumber = null, GatewayStatus = "REJECTED", LastError = RawError },
      Complete = new() { CompletedAt = DateTime.UtcNow, CompleterId = UserId, Note = "Cancelled", Receipt = null },
    },
    User = new() { Id = UserId, Record = new() { Username = "Jane" } },
    Wallet = new() { Id = Guid.NewGuid(), UserId = UserId, Record = new() { Usable = 100, WithdrawReserve = 0, BookingReserve = 0 } },
    Completer = null,
  };

  public class ServiceProxy : DispatchProxy
  {
    public Withdrawal Withdrawal { get; set; } = null!;
    public Exception? CreateFailure { get; set; }
    public bool? ApproveByMachine { get; private set; }
    public List<string> Calls { get; } = [];
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
      var method = targetMethod!.Name;
      Calls.Add(method);
      return method switch {
        // both Approve overloads take byMachine as their LAST argument
        nameof(IWithdrawalService.Approve) => Approve((bool)args![^1]!),
        nameof(IWithdrawalService.Create) when CreateFailure != null =>
          Task.FromResult<Result<WithdrawalPrincipal>>(CreateFailure),
        nameof(IWithdrawalService.Cancel) or nameof(IWithdrawalService.Create) =>
          Task.FromResult<Result<WithdrawalPrincipal>>(Withdrawal.Principal),
        nameof(IWithdrawalService.RefundableOverview) => Task.FromResult<Result<RefundableOverview>>(new RefundableOverview(35m, 12.345m)),
        nameof(IWithdrawalService.RefundRejectedByCard) => Task.FromResult<Result<decimal>>(1m),
        nameof(IWithdrawalService.Get) => Task.FromResult<Result<Withdrawal?>>(Withdrawal),
        nameof(IWithdrawalService.Search) => Task.FromResult<Result<IEnumerable<WithdrawalPrincipal>>>(new[] { Withdrawal.Principal }),
        _ => throw new InvalidOperationException("Unexpected service call: " + method),
      };
    }
    private Task<Result<WithdrawalPrincipal>> Approve(bool byMachine)
    {
      ApproveByMachine = byMachine;
      // mirrors WithdrawalService.Approve's machine-caller guard
      return Task.FromResult<Result<WithdrawalPrincipal>>(
        byMachine && Withdrawal.Principal.Record.Method == WithdrawalMethod.PayNow
          ? (Result<WithdrawalPrincipal>)new PayNowApprovalRequiresAdminException()
          : Withdrawal.Principal);
    }
  }

  private sealed class Auth(params string[] roles) : IAuthHelper
  {
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => roles;
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.All(roles.Contains);
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.Any(roles.Contains);
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }
  private sealed class Snapshot<T>(T value) : IOptionsSnapshot<T> where T : class
  {
    public T Value => value;
    public T Get(string? name) => value;
  }
  private sealed class NoFilesStorage : IWithdrawalStorage
  {
    public Task<Result<string>> Save(Stream stream) => throw new InvalidOperationException("No file expected");
    public Task<Result<string>> Get(string key) => throw new InvalidOperationException("No receipt expected");
    public Task<Result<string>> Get(string key, TimeSpan expiry) => Get(key);
  }
}
