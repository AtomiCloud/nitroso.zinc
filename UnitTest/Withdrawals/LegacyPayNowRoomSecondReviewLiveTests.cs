using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;

namespace UnitTest.Withdrawals;

// Second review of #145 (N1 - N3), on real Postgres: classic PayNow under FallbackOnly takes only the money the cards
// cannot take, also when the customer splits the request and also after earlier payouts. Synthetic rows only.
public partial class LegacyWithdrawalLiveTests
{
  private static void RefusedByRoom(Result<WithdrawalPrincipal> r, string contains = "PayNow can carry up to") =>
    r.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain(contains);

  // N1: young unknown-method money that a PayNow payout was booked against (oldest pieces first) must keep blocking
  [LocalPostgresFact]
  public async Task N1_splitting_a_paynow_request_never_takes_young_unknown_money()
  {
    var rig = await NewRig();
    await rig.Topup(100, null);
    await rig.Topup(5, "pay_now");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    // 21 requests of 5: the first takes the real PayNow money, the next 20 are refused (they used to be paid out of the no-method 100)
    var accepted = 0;
    for (var i = 0; i < 21; i++)
    {
      var created = await rig.CreatePayNow(5);
      if (created.IsFailure()) { RefusedByRoom(created); continue; }
      accepted++;
      Rig.Ok(await rig.Run(s => s.Approve(created.Get().Id)));
    }

    accepted.Should().Be(1);
    rig.Gateway.PayoutCalls.Should().ContainSingle("only the 5 of real PayNow money goes (the payout is its net of the fee)");
  }

  // N1: the same after the payouts SETTLED (the replay then shows the money leaving through the withdrawal)
  [LocalPostgresFact]
  public async Task N1_a_second_paynow_of_the_same_size_is_refused_before_and_after_the_first_one_settles()
  {
    var rig = await NewRig();
    await rig.Topup(100, null);
    await rig.Topup(100, "pay_now");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    var first = Rig.Ok(await rig.CreatePayNow(100));
    (await rig.CreatePayNow(200)).IsFailure().Should().BeTrue("200 in one request is refused");
    Rig.Ok(await rig.Run(s => s.Approve(first.Id)));
    RefusedByRoom(await rig.CreatePayNow(100)); // the first is Processing: its reserve still counts

    var sent = rig.Gateway.PayoutCalls.Single();
    rig.Gateway.PayoutStatuses[sent.RequestId] = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = (await rig.Read(first.Id)).Payout!.ConfirmationNumber, GatewayStatus = "PAID" };
    Rig.Ok(await rig.Run(s => s.Reconcile(first.Id)));
    (await rig.Read(first.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    RefusedByRoom(await rig.CreatePayNow(100)); // the first is paid out: the replay shows it leaving
    rig.Gateway.PayoutCalls.Should().ContainSingle();
  }

  // N1: card refund first, then PayNow of what is left: the card money is spoken for, the rest may be card money too
  [LocalPostgresFact]
  public async Task N1_a_card_refund_does_not_open_room_for_paynow_on_unknown_money()
  {
    var rig = await NewRig();
    await rig.Topup(100, null);
    await rig.Topup(100, "card");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    var card = await rig.CreateCard(100); // net 97.50 + fee 2.50
    RefusedByRoom(await rig.CreatePayNow(97.5m));
    Rig.Ok(await rig.Run(s => s.Approve(card.Id)));
    RefusedByRoom(await rig.CreatePayNow(97.5m));
    rig.Gateway.PayoutCalls.Should().BeEmpty();
  }

  // N1: a PayNow withdrawal that was already Pending (created when the rule did not exist) is refused at approve
  [LocalPostgresFact]
  public async Task N1_a_pending_paynow_on_unknown_money_is_refused_at_approve()
  {
    var rig = await NewRig();
    await rig.Topup(100, null);
    var id = await rig.Seed(100, WithdrawalMethod.PayNow);
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    RefusedByRoom(await rig.Run(s => s.Approve(id)), "PayNow can no longer carry this amount");
    rig.Gateway.PayoutCalls.Should().BeEmpty();
    (await rig.Read(id)).Status.Status.Should().Be(WithdrawStatus.Pending);
    (await rig.Books()).Should().Be((0m, 100m), "the money stays reserved");
  }

  // N2: "take everything out": card 100 + PayNow 20, PayNow 20 accepted, then a card refund of 100 (fee included): the PayNow still passes
  [LocalPostgresFact]
  public async Task N2_a_fair_paynow_passes_approve_after_the_customer_asks_a_card_refund_of_all_the_card_money()
  {
    foreach (var fee in new[] { PieceFixtures.TwoAndHalf, new Domain.FeeSpec { Percentage = 4m, FlatAmount = 0m } })
    {
      var rig = await NewRig();
      rig.Fee = fee;
      await rig.Topup(100, "card");
      await rig.Topup(20, "pay_now");
      rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
      rig.UseListing();

      var paynow = Rig.Ok(await rig.CreatePayNow(20));
      var card = await rig.CreateCard(100);
      Rig.Ok(await rig.Run(s => s.Approve(paynow.Id)));
      rig.Gateway.PayoutCalls.Should().ContainSingle($"fee {fee.Percentage}%: the PayNow 20 goes");

      // and the card refund itself still goes to the card
      Rig.Ok(await rig.Run(s => s.Approve(card.Id)));
      rig.Gateway.RefundCalls.Sum(r => r.Amount).Should().Be(100m - 100m * fee.Percentage / 100m);
    }
  }

  // N2: the same after the card refund finished: the fee it took is card money that is gone, so it is no card capacity either
  [LocalPostgresFact]
  public async Task N2_the_fee_of_a_finished_card_refund_is_no_card_capacity()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    var card = await rig.CreateCard(100); // net 97.50, fee 2.50
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Approve(card.Id)));
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.Completed}, \"CompletedAt\" = {DateTime.UtcNow} WHERE \"Id\" = {card.Id}");
    await rig.Topup(20, "pay_now");

    (await rig.RunAny(s => s.PayNowRoom(rig.User))).Get().Should().Be(20m, "the pool still shows the 2.50 fee, but that card money is gone");
    (await rig.CreatePayNow(20)).IsSuccess().Should().BeTrue();
  }

  // CodeRabbit on the second-review commit: the fee of a finished card refund is phantom capacity only while its source payment
  // is still in the pool; once that payment aged out of the window the fee must not shrink the capacity of NEWER card payments
  [LocalPostgresFact]
  public async Task N2_the_fee_of_a_finished_card_refund_counts_only_while_its_source_payment_is_in_the_pool()
  {
    var rig = await NewRig();
    var old = await rig.Topup(100, "card");
    var card = await rig.CreateCard(100); // net 97.50, fee 2.50
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Approve(card.Id)));
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.Completed}, \"CompletedAt\" = {DateTime.UtcNow} WHERE \"Id\" = {card.Id}");
    await rig.Backdate(old, 190); // the source payment left the 180 day window
    await rig.Topup(100, "card");

    (await rig.RunAny(s => s.PayNowRoom(rig.User))).Get().Should().Be(0m, "the new card payment can take all of its 100");
    RefusedByRoom(await rig.CreatePayNow(2.5m));
  }

  // ... and the same for a card refund still Processing (its fee is still part of Amount - attached fragments)
  [LocalPostgresFact]
  public async Task N2_the_fee_of_a_processing_card_refund_counts_only_while_its_source_payment_is_in_the_pool()
  {
    var rig = await NewRig();
    var old = await rig.Topup(100, "card");
    var card = await rig.CreateCard(100); // net 97.50, fee 2.50
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Approve(card.Id)));
    (await rig.Read(card.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
    await rig.Backdate(old, 190);
    await rig.Topup(100, "card");

    (await rig.RunAny(s => s.PayNowRoom(rig.User))).Get().Should().Be(0m, "the new card payment can take all of its 100");
  }

  // N3: GET refundable asks the gateway ONCE per card top-up, not twice
  [LocalPostgresFact]
  public async Task N3_the_pool_and_the_paynow_room_come_from_one_gateway_read_per_card_topup()
  {
    var rig = await NewRig();
    await rig.Topup(30, "card");
    await rig.Topup(30, "card");
    await rig.Topup(30, "card");
    await rig.Topup(10, "pay_now");
    var calls = 0;
    rig.Gateway.ListRefundsAnswer = intent => { Interlocked.Increment(ref calls); return Task.FromResult<Result<List<GatewayRefund>>>(rig.Listing(intent)); };

    foreach (var mode in new[] { PayNowMode.FallbackOnly, PayNowMode.Enabled, PayNowMode.Disabled })
    {
      rig.Settings = rig.Settings with { PayNowMode = mode };
      calls = 0;
      var overview = (await rig.RunAny(s => s.RefundableOverview(rig.User))).Get();
      calls.Should().Be(3, $"{mode}: three card top-ups, one list call each");
      overview.Pool.Should().Be(90m);
      overview.PayNowRoom.Should().Be(mode switch { PayNowMode.FallbackOnly => 10m, PayNowMode.Enabled => 100m, _ => 0m });
    }
  }

  // N5: the funding and the open card refunds are read in ONE RepeatableRead snapshot. A card refund that commits between
  // the two reads must not show up next to the older, higher usable figure (red when the reader runs at ReadCommitted)
  [LocalPostgresFact]
  public async Task N5_the_room_reader_reads_funding_and_open_card_refunds_in_one_snapshot()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    await rig.Topup(20, "pay_now");
    var fired = false;
    var factory = new CommandHookFactory(sql =>
    {
      // right after the reader's first statement (the wallet row): a card refund of 60 commits on another connection
      if (fired || !sql.Contains("FROM \"Wallets\"")) return;
      fired = true;
      rig.CreateCard(60).GetAwaiter().GetResult();
    });
    await using var db = postgres.Context(factory);

    var read = (await new PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance)
      .Read(rig.Wallet, null, TimeSpan.FromDays(177), DateTime.UtcNow)).Get();

    fired.Should().BeTrue("the interleaving happened");
    read.Funding.Usable.Should().Be(120m, "the wallet row as of the snapshot");
    read.Candidates.Should().NotContain(c => c.Method == WithdrawalMethod.CardRefund, "the refund committed after the snapshot began");
    (await rig.Books()).Usable.Should().Be(60m, "it did commit");
  }

  // N5: the room reader is a REQUIRED constructor argument of the service (no silent fallback to separate reads), and the
  // real container resolves it
  [Fact]
  public void N5_the_room_reader_is_registered_in_the_container_and_required_by_the_service()
  {
    var ctor = typeof(WithdrawalService).GetConstructors().Single();
    var param = ctor.GetParameters().Single(p => p.ParameterType == typeof(IPayNowRoomReader));
    param.HasDefaultValue.Should().BeFalse("a lost registration must fail loudly, not fall back to separate reads");

    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    App.Modules.DomainServices.AddDomainServices(services);
    services.Should().Contain(d => d.ServiceType == typeof(IPayNowRoomReader) && d.ImplementationType == typeof(PayNowRoomReader));
  }

  // EF logs every executed command at Information: a cheap way to run code at an exact point inside a DbContext's work
  private sealed class CommandHookFactory(Action<string> onCommand) : Microsoft.Extensions.Logging.ILoggerFactory
  {
    public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }
    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Hook(categoryName == "Microsoft.EntityFrameworkCore.Database.Command" ? onCommand : null);
    public void Dispose() { }

    private sealed class Hook(Action<string>? on) : Microsoft.Extensions.Logging.ILogger
    {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => on != null;
      public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      {
        // CommandExecuted is the Information one, written after the statement ran; CommandExecuting (Debug) comes before it
        if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Information) on?.Invoke(formatter(state, exception));
      }
    }
  }
}
