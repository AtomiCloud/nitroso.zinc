using System.Text.Json;
using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace UnitTest.Withdrawals;

// Owner rule: NO customer email from a migration tool unless the owner asked for it. The two admin tools (remake-as-pieces and
// cancel-for-upgrade) take `notifyCustomers`, default false, and the controllers must pass exactly what the request says.
public class MigrationToolNotifyFlagTests
{
  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

  private sealed class RemakeSpy : IWithdrawalRemakeService
  {
    public bool? Notify;
    public Task<Result<RemakeReport>> Run(IReadOnlyCollection<Guid> withdrawalIds, bool dryRun, string? confirm, CancellationToken ct = default,
      bool notifyCustomers = false)
    {
      this.Notify = notifyCustomers;
      return Task.FromResult<Result<RemakeReport>>(new RemakeReport { DryRun = dryRun, ConfirmToken = "t", Entries = [] });
    }
  }

  private sealed class UpgradeSpy : IWithdrawalUpgradeCancelService
  {
    public bool? Notify;
    public Task<Result<UpgradeCancelReport>> Run(IReadOnlyCollection<Guid> withdrawalIds, bool dryRun, string? confirm,
      CancellationToken ct = default, bool notifyCustomers = false)
    {
      this.Notify = notifyCustomers;
      return Task.FromResult<Result<UpgradeCancelReport>>(new UpgradeCancelReport { DryRun = dryRun, ConfirmToken = "t", Entries = [] });
    }
  }

  private static T WithContext<T>(T controller) where T : ControllerBase
  {
    controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
    return controller;
  }

  [Theory]
  [InlineData("{\"withdrawalIds\":[\"11111111-1111-1111-1111-111111111111\"],\"dryRun\":false,\"confirm\":\"t\"}", false)]
  [InlineData("{\"withdrawalIds\":[\"11111111-1111-1111-1111-111111111111\"],\"dryRun\":false,\"confirm\":\"t\",\"notifyCustomers\":false}", false)]
  [InlineData("{\"withdrawalIds\":[\"11111111-1111-1111-1111-111111111111\"],\"dryRun\":false,\"confirm\":\"t\",\"notifyCustomers\":true}", true)]
  public async Task Remake_as_pieces_passes_the_request_flag_through_and_defaults_to_no_email(string body, bool expected)
  {
    var spy = new RemakeSpy();
    var controller = WithContext(new WithdrawalRemakeController(spy, null!));
    await controller.RemakeAsPieces(JsonSerializer.Deserialize<RemakeAsPiecesReq>(body, Web)!);
    spy.Notify.Should().Be(expected);
  }

  [Theory]
  [InlineData("{\"withdrawalIds\":[\"11111111-1111-1111-1111-111111111111\"],\"dryRun\":false,\"confirm\":\"t\"}", false)]
  [InlineData("{\"withdrawalIds\":[\"11111111-1111-1111-1111-111111111111\"],\"dryRun\":false,\"confirm\":\"t\",\"notifyCustomers\":true}", true)]
  public async Task Cancel_for_upgrade_passes_the_request_flag_through_and_defaults_to_no_email(string body, bool expected)
  {
    var spy = new UpgradeSpy();
    var controller = WithContext(new WithdrawalUpgradeController(spy, null!));
    await controller.CancelForUpgrade(JsonSerializer.Deserialize<CancelForUpgradeReq>(body, Web)!);
    spy.Notify.Should().Be(expected);
  }
}
