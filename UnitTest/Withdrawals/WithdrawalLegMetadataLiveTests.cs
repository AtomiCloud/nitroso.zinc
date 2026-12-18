using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Withdrawal;
using Domain.Wallet.Lots;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Uses the existing isolated Unix-socket PostgreSQL fixture and synthetic
// funding only. These tests persist caller-provided evidence; they never
// decide whether a gateway response is a definitive refusal.
public class WithdrawalLegMetadataLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  private readonly LegLiveKit kit = new(postgres);

  private async Task<(Guid Wallet, string User, WithdrawalPrincipal Principal)> Create()
  {
    var (wallet, user) = await kit.NewWallet();
    var money = await kit.Deposit(wallet, 10, LotSource.PayNow);
    var p = await kit.Principal(wallet, null, new LegLiveKit.Line(money, 6, 0, WithdrawalLegRail.PayNow));
    await using var db = postgres.Context();
    var saved = await kit.Reserve(db, user, p);
    saved.IsSuccess().Should().BeTrue(saved.FailureOrDefault()?.ToString());
    return (wallet, user, saved.Get());
  }

  private async Task<WithdrawalPrincipal> Save(Guid id, string user, Func<WithdrawalPrincipal, WithdrawalPrincipal> change)
  {
    await using var db = postgres.Context();
    var saved = await kit.Manager.Start<WithdrawalPrincipal>(async () => {
      var locked = await kit.Legs(db).Lock(id, user);
      if (locked.IsFailure()) return locked.FailureOrDefault()!;
      return await kit.Legs(db).Save(change(locked.Get()!.Principal));
    });
    saved.IsSuccess().Should().BeTrue(saved.FailureOrDefault()?.ToString());
    return saved.Get();
  }

  [LocalPostgresFact]
  public async Task New_legs_default_to_no_manual_completer_and_ambiguous_errors_do_not_infer_create_refusal()
  {
    var (wallet, user, p) = await Create();
    p.Legs.Single().CompleterId.Should().BeNull();
    p.Legs.Single().CreateRefused.Should().BeFalse();
    var saved = await Save(p.Id, user, principal => principal with {
      Legs = principal.Legs.Select(l => l with {
        Attempt = 1, Status = WithdrawalLegStatus.Processing,
        Payout = new WithdrawalPayout { Fee = l.Fee, Attempt = 1, ConfirmationNumber = null,
          LastError = "Synthetic timeout: the create result is unknown", GatewayStatus = null },
      }).ToArray(),
    });
    saved.Legs.Single().CreateRefused.Should().BeFalse();
    await using var verify = postgres.Context();
    var row = await verify.WithdrawalLegs.AsNoTracking().SingleAsync(l => l.WithdrawalId == p.Id);
    row.PayoutLastError.Should().Contain("unknown");
    row.CreateRefused.Should().BeFalse();
    row.CompleterId.Should().BeNull();
    await kit.AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Supplied_refusal_evidence_and_manual_completer_persist_without_changing_slice_or_wallet_money()
  {
    var (wallet, user, p) = await Create();
    // An actor may no longer have a User row. The audit value is plain text.
    var actor = "former-admin-" + new string('a', 300);
    var before = p.Legs.Single();
    var saved = await Save(p.Id, user, principal => principal with {
      Legs = principal.Legs.Select(l => l with { CompleterId = actor, CreateRefused = true }).ToArray(),
    });
    saved.Legs.Single().CompleterId.Should().Be(actor);
    saved.Legs.Single().CreateRefused.Should().BeTrue();
    saved.Legs.Single().Slices.Should().BeEquivalentTo(before.Slices);
    (saved.Legs.Single().Gross, saved.Legs.Single().Fee, saved.Legs.Single().Net)
      .Should().Be((before.Gross, before.Fee, before.Net));

    await using var verify = postgres.Context();
    (await verify.Users.AnyAsync(u => u.Id == actor)).Should().BeFalse();
    var row = await verify.WithdrawalLegs.AsNoTracking().SingleAsync(l => l.WithdrawalId == p.Id);
    row.CompleterId.Should().Be(actor); row.CreateRefused.Should().BeTrue();
    var read = await kit.Manager.Start(async () => await kit.Legs(verify).Lock(p.Id, user));
    read.IsSuccess().Should().BeTrue(read.FailureOrDefault()?.ToString());
    read.Get()!.Principal.Legs.Single().CompleterId.Should().Be(actor);
    read.Get()!.Principal.Legs.Single().CreateRefused.Should().BeTrue();
    var books = await kit.Books(wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((4m, 6m));
    await kit.AssertInvariant(wallet);
  }
}
