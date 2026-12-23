using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Transactions;
using App.Modules.Bookings.Data;
using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.API.V1;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Admin;
using Domain.Payment;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TransactionManager = App.Modules.System.TransactionManager;

namespace UnitTest.Wallets;

// All data is synthetic. Opt-in starts a private, Unix-socket-only PostgreSQL;
// no application configuration, production database, gateway or secrets are read.
public class WalletPiecesLiveTests(WalletPiecesLivePostgres postgres)
  : IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Owner_example_keeps_three_funding_pieces_and_collects_oldest_first()
  {
    var wallet = await NewWallet();
    var card1 = await CompletePayment(wallet, "card");
    var payNow = await CompletePayment(wallet, "pay_now");
    var card2 = await CompletePayment(wallet, "googlepay");
    await using (var context = postgres.Context())
    {
      var service = new AdminService(
        new WalletRepository(context, NullLogger<WalletRepository>.Instance, Options.Create(new AppOption { WalletPiecesEnabled = true })),
        new TransactionRepository(context, NullLogger<TransactionRepository>.Instance),
        new TransactionGenerator(), Manager());
      var user = await context.Wallets.Where(w => w.Id == wallet).Select(w => w.UserId).SingleAsync();
      (await service.TransferOut(user, 3, "Synthetic owner example")).IsSuccess().Should().BeTrue();
    }

    var lots = await Lots(wallet);
    lots.Select(l => l.Id).Should().Equal(card1.Id, payNow.Id, card2.Id);
    lots.Select(l => l.Usable).Should().Equal(2, 5, 5);
    lots.Select(l => (LotSource)l.Source).Should().Equal(LotSource.Card, LotSource.PayNow, LotSource.Card);
    lots.Should().OnlyContain(l => l.PaymentId != null);
    await using var db = postgres.Context();
    var collect = await db.Transactions.SingleAsync(t => t.WalletId == wallet && t.TransactionType == (short)TransactionType.Transfer);
    var movements = await db.LotMovements.Where(m => m.TransactionId == collect.Id).ToArrayAsync();
    movements.Should().ContainSingle().Which.LotId.Should().Be(card1.Id);
    movements.Single().Amount.Should().Be(3);
    await AssertInvariant(wallet);
  }

  [Fact]
  public void Pieces_and_verify_endpoints_require_admin_authorization_and_keep_the_expected_routes()
  {
    var pieces = typeof(WalletPiecesController).GetMethod(nameof(WalletPiecesController.Pieces))!;
    var verify = typeof(WalletPiecesController).GetMethod(nameof(WalletPiecesController.Verify))!;
    pieces.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
    verify.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
    pieces.GetCustomAttribute<HttpGetAttribute>()!.Template.Should()
      .Be("/api/v{version:apiVersion}/admin/wallets/{walletId:guid}/pieces");
    verify.GetCustomAttribute<HttpPostAttribute>()!.Template.Should().Be("verify");
    new WalletPiecesVerifyRequest().Limit.Should().BeInRange(1, 500);
  }

  [LocalPostgresFact]
  public async Task Admin_reader_pages_movements_and_verification_scans_healthy_wallets_too()
  {
    var healthy = await NewWallet();
    var corrupt = await NewWallet();
    var flagged = await NewWallet();
    var funding = await Fund(healthy, 5, LotSource.Card);
    await Apply(healthy, Ledger(TransactionType.Transfer, 1));
    await Fund(corrupt, 5, LotSource.PayNow);
    await Fund(flagged, 2, LotSource.AdminCredit);
    await using var db = postgres.Context();
    await db.WalletLots.Where(l => l.WalletId == corrupt).ExecuteUpdateAsync(s => s.SetProperty(l => l.Usable, 4));
    await db.Wallets.Where(w => w.Id == flagged).ExecuteUpdateAsync(s => s.SetProperty(w => w.PiecesBroken, true));
    var reader = new WalletPiecesReader(db);
    var first = (await reader.Get(healthy, 0, 1, default))!;
    first.Pieces.Should().ContainSingle().Which.Id.Should().Be(funding.Id);
    first.Balance.Usable.Should().Be(4);
    first.PiecesBroken.Should().BeFalse();
    first.Movements.Should().ContainSingle().Which.TransactionId.Should().Be(funding.Id);
    first.NextMovementSkip.Should().Be(1);
    var second = (await reader.Get(healthy, first.NextMovementSkip!.Value, 1, default))!;
    second.Movements.Should().ContainSingle();
    second.Movements.Single().Id.Should().NotBe(first.Movements.Single().Id);
    second.NextMovementSkip.Should().BeNull();
    (await reader.Get(Guid.NewGuid(), 0, 1, default)).Should().BeNull();

    // The shared fixture may contain other tests' wallets. Scan the actual
    // ordered list and compare every page against independently loaded sums.
    var ordered = await db.Wallets.AsNoTracking().OrderBy(w => w.Id).ToArrayAsync();
    var sums = (await db.WalletLots.AsNoTracking().ToArrayAsync()).ToLookup(l => l.WalletId);
    var seen = new List<Guid>();
    var skip = 0;
    while (true)
    {
      var report = await reader.Verify(new() { Skip = skip, Limit = 37 }, default);
      var page = ordered.Skip(skip).Take(37).ToArray();
      report.Scanned.Should().Be(page.Length);
      var expected = page.Where(w => w.PiecesBroken || sums[w.Id].Sum(l => l.Usable) != w.Usable
        || sums[w.Id].Sum(l => l.BookingReserve) != w.BookingReserve
        || sums[w.Id].Sum(l => l.WithdrawReserve) != w.WithdrawReserve).Select(w => w.Id);
      report.Wallets.Select(w => w.WalletId).Should().BeEquivalentTo(expected);
      seen.AddRange(report.Wallets.Select(w => w.WalletId));
      if (skip + page.Length == ordered.Length)
      {
        report.NextSkip.Should().BeNull();
        break;
      }
      report.NextSkip.Should().Be(skip + 37);
      skip = report.NextSkip!.Value;
    }
    seen.Should().Contain(corrupt).And.Contain(flagged).And.NotContain(healthy);
    seen.Should().OnlyHaveUniqueItems();
  }

  [LocalPostgresFact]
  public async Task Refund_cancel_and_duplicate_restore_the_named_bookings_exact_slices()
  {
    foreach (var type in new[] { TransactionType.BookingRefund, TransactionType.BookingCancel, TransactionType.BookingDuplicate })
    {
      var wallet = await NewWallet();
      var card = await Fund(wallet, 5, LotSource.Card);
      var payNow = await Fund(wallet, 5, LotSource.PayNow);
      var a = await NewBooking(wallet);
      var b = await NewBooking(wallet);
      await Apply(wallet, Ledger(TransactionType.BookingRequest, 5, booking: a));
      var requestB = Ledger(TransactionType.BookingRequest, 5, booking: b);
      await Apply(wallet, requestB);
      var original = await Lots(wallet);
      var reversal = Ledger(type, 5, booking: b, reverses: requestB.Id);
      await Apply(wallet, reversal);

      var lots = await Lots(wallet);
      lots.Single(l => l.Id == card.Id).BookingReserve.Should().Be(5);
      lots.Single(l => l.Id == card.Id).Usable.Should().Be(0);
      lots.Single(l => l.Id == payNow.Id).Usable.Should().Be(5);
      lots.Single(l => l.Id == payNow.Id).BookingReserve.Should().Be(0);
      lots.Select(l => (l.Id, l.CreatedAt, l.Original, l.Source, l.PaymentId))
        .Should().Equal(original.Select(l => (l.Id, l.CreatedAt, l.Original, l.Source, l.PaymentId)));
      await AssertMovementLots(reversal.Id, [payNow.Id]);
      await AssertLedgerLinks(reversal, b, requestB.Id);
      await AssertInvariant(wallet);
    }
  }

  [LocalPostgresFact]
  public async Task Termination_refunds_newest_collected_slices_of_that_booking()
  {
    var wallet = await NewWallet();
    var card = await Fund(wallet, 5, LotSource.Card);
    var payNow = await Fund(wallet, 5, LotSource.PayNow);
    var booking = await NewBooking(wallet);
    var request = Ledger(TransactionType.BookingRequest, 7, booking: booking);
    await Apply(wallet, request);
    var complete = Ledger(TransactionType.BookingComplete, 7, booking: booking, reverses: request.Id);
    await Apply(wallet, complete);
    // A subsequent spend must not become the termination's refund source.
    await Apply(wallet, Ledger(TransactionType.Transfer, 1));
    var refund = Ledger(TransactionType.BookingTerminated, 3, booking: booking, reverses: complete.Id);
    await Apply(wallet, refund);

    var lots = await Lots(wallet);
    lots.Single(l => l.Id == card.Id).Usable.Should().Be(1);
    lots.Single(l => l.Id == payNow.Id).Usable.Should().Be(4);
    await using var db = postgres.Context();
    var movements = await db.LotMovements.Where(m => m.TransactionId == refund.Id).ToArrayAsync();
    movements.Single(m => m.LotId == payNow.Id).Amount.Should().Be(2);
    movements.Single(m => m.LotId == card.Id).Amount.Should().Be(1);
    movements.Should().OnlyContain(m => m.FromContainer == null && m.ToContainer == (short)LotContainer.Usable);
    await AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Priority_refund_restores_its_charge_instead_of_another_equal_charge()
  {
    var wallet = await NewWallet();
    var card = await Fund(wallet, 2, LotSource.Card);
    var payNow = await Fund(wallet, 2, LotSource.PayNow);
    var a = await NewBooking(wallet);
    var b = await NewBooking(wallet);
    var chargeA = Ledger(TransactionType.PriorityFee, 2, booking: a);
    var chargeB = Ledger(TransactionType.PriorityFee, 2, booking: b);
    await Apply(wallet, chargeA);
    await Apply(wallet, chargeB);
    var refund = Ledger(TransactionType.PriorityFee, 2, inflow: true, booking: b, reverses: chargeB.Id);
    await Apply(wallet, refund);

    var lots = await Lots(wallet);
    lots.Single(l => l.Id == card.Id).Usable.Should().Be(0);
    lots.Single(l => l.Id == payNow.Id).Usable.Should().Be(2);
    await AssertMovementLots(refund.Id, [payNow.Id]);
    await AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Priority_resolver_requires_authoritative_booking_identity_and_uncertain_refund_still_commits_money()
  {
    var wallet = await NewWallet();
    await Fund(wallet, 5, LotSource.Card);
    var a = await NewBooking(wallet);
    var b = await NewBooking(wallet);
    const string description = "direction 'same-trip' on 01 January 2026 at 05:00 AM";
    var explicitCharge = Ledger(TransactionType.PriorityFee, 2, booking: b) with { Description = description };
    await Apply(wallet, explicitCharge);
    await using var db = postgres.Context();
    var repo = new TransactionRepository(db, NullLogger<TransactionRepository>.Instance);
    var wrongBooking = await repo.ResolvePriorityFeeCharge(wallet, a, 2);
    wrongBooking.IsSuccess().Should().BeTrue();
    wrongBooking.SuccessOrDefault().Should().BeNull("an explicit different BookingId outranks a matching trip description");
    (await repo.ResolvePriorityFeeCharge(wallet, b, 2)).SuccessOrDefault().Should().Be(explicitCharge.Id);

    var legacyCharge = Ledger(TransactionType.PriorityFee, 2) with { Description = description };
    await Apply(wallet, legacyCharge);
    (await repo.ResolvePriorityFeeCharge(wallet, a, 2)).SuccessOrDefault().Should().BeNull(
      "matching descriptions on legacy charges cannot prove the booking's identity");
    await AssertInvariant(wallet);
    var refund = Ledger(TransactionType.PriorityFee, 2, inflow: true, booking: a) with { Description = description };
    await Apply(wallet, refund);
    await using var verify = postgres.Context();
    var row = await verify.Wallets.SingleAsync(w => w.Id == wallet);
    row.Usable.Should().Be(3, "the uncertain charge identity must not block refunding the customer");
    row.PiecesBroken.Should().BeTrue();
    var ledger = await verify.Transactions.SingleAsync(t => t.Id == refund.Id);
    ledger.ReversesTransactionId.Should().BeNull("live lineage must not be invented from the trip description");
    (await verify.LotMovements.AnyAsync(m => m.TransactionId == refund.Id)).Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task Rejected_and_cancelled_withdrawals_restore_their_original_lots_and_dates()
  {
    foreach (var type in new[] { TransactionType.WithdrawRejected, TransactionType.WithdrawCancelled })
    {
      var wallet = await NewWallet();
      var card = await Fund(wallet, 5, LotSource.Card);
      var payNow = await Fund(wallet, 5, LotSource.PayNow);
      var first = Guid.NewGuid();
      var second = Guid.NewGuid();
      await Apply(wallet, Ledger(TransactionType.WithdrawRequest, 5, withdrawal: first));
      var request = Ledger(TransactionType.WithdrawRequest, 5, withdrawal: second);
      await Apply(wallet, request);
      var before = await Lots(wallet);
      var reversal = Ledger(type, 5, withdrawal: second, reverses: request.Id);
      await Apply(wallet, reversal);

      var lots = await Lots(wallet);
      lots.Single(l => l.Id == card.Id).WithdrawReserve.Should().Be(5);
      lots.Single(l => l.Id == payNow.Id).Usable.Should().Be(5);
      lots.Select(l => (l.Id, l.CreatedAt, l.Original, l.Source, l.PaymentId))
        .Should().Equal(before.Select(l => (l.Id, l.CreatedAt, l.Original, l.Source, l.PaymentId)));
      await AssertMovementLots(reversal.Id, [payNow.Id]);
      await AssertInvariant(wallet);
    }
  }

  [LocalPostgresFact]
  public async Task Withdrawal_completion_and_fee_consume_only_the_named_reservation()
  {
    var wallet = await NewWallet();
    var card = await Fund(wallet, 5, LotSource.Card);
    var payNow = await Fund(wallet, 5, LotSource.PayNow);
    await Apply(wallet, Ledger(TransactionType.WithdrawRequest, 5, withdrawal: Guid.NewGuid()));
    var withdrawal = Guid.NewGuid();
    var request = Ledger(TransactionType.WithdrawRequest, 5, withdrawal: withdrawal);
    await Apply(wallet, request);
    var net = Ledger(TransactionType.WithdrawComplete, 4.8m, withdrawal: withdrawal, reverses: request.Id);
    var fee = Ledger(TransactionType.WithdrawFee, 0.2m, withdrawal: withdrawal, reverses: request.Id);
    await Apply(wallet, net);
    await Apply(wallet, fee);

    var lots = await Lots(wallet);
    lots.Single(l => l.Id == card.Id).WithdrawReserve.Should().Be(5);
    lots.Single(l => l.Id == payNow.Id).WithdrawReserve.Should().Be(0);
    await AssertMovementLots(net.Id, [payNow.Id]);
    await AssertMovementLots(fee.Id, [payNow.Id]);
    await AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Promo_can_fund_bookings_but_withdrawal_fifo_skips_it()
  {
    var wallet = await NewWallet();
    var promo = await Fund(wallet, 5, LotSource.Promo);
    var card = await Fund(wallet, 5, LotSource.Card);
    var reserve = Ledger(TransactionType.WithdrawRequest, 3, withdrawal: Guid.NewGuid());
    await Apply(wallet, reserve);
    var booking = Ledger(TransactionType.BookingRequest, 4);
    await Apply(wallet, booking);

    var lots = await Lots(wallet);
    lots.Single(l => l.Id == promo.Id).BookingReserve.Should().Be(4);
    lots.Single(l => l.Id == promo.Id).WithdrawReserve.Should().Be(0);
    lots.Single(l => l.Id == card.Id).WithdrawReserve.Should().Be(3);
    await AssertMovementLots(reserve.Id, [card.Id]);
    await AssertMovementLots(booking.Id, [promo.Id]);
    await AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Promo_only_withdrawal_is_rejected_without_changing_money_or_breaking_pieces()
  {
    var wallet = await NewWallet();
    var promo = await Fund(wallet, 5, LotSource.Promo);
    var request = Ledger(TransactionType.WithdrawRequest, 1, withdrawal: Guid.NewGuid());
    var result = await TryApply(wallet, request);
    result.IsSuccess().Should().BeFalse("promo money is spendable but cannot be withdrawn");
    await using var db = postgres.Context();
    var row = await db.Wallets.SingleAsync(w => w.Id == wallet);
    row.Usable.Should().Be(5);
    row.WithdrawReserve.Should().Be(0);
    row.PiecesBroken.Should().BeFalse("insufficient withdrawable funds are a normal rejection");
    var lot = await db.WalletLots.SingleAsync(l => l.Id == promo.Id);
    lot.Usable.Should().Be(5);
    lot.WithdrawReserve.Should().Be(0);
    (await db.Transactions.AnyAsync(t => t.Id == request.Id)).Should().BeFalse();
    (await db.LotMovements.AnyAsync(m => m.TransactionId == request.Id)).Should().BeFalse();
    await AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Lazy_legacy_withdrawal_migration_persists_actual_request_identity_for_current_cancel()
  {
    var history = new LedgerReplayTests.Ledger(710004);
    var card = history.Deposit(5, "card");
    var payNow = history.Deposit(5, "pay_now");
    var request = history.Add(TransactionType.WithdrawRequest, 7);
    await SeedHistory([history]);
    var withdrawal = Guid.NewGuid();
    await using (var db = postgres.Context())
    {
      db.Withdrawals.Add(new WithdrawalData
      {
        Id = withdrawal, WalletId = history.WalletId, CreatedAt = request.CreatedAt,
        Amount = 7, Method = 1, Status = 0,
      });
      await db.SaveChangesAsync();
    }
    await Fund(history.WalletId, 1, LotSource.AdminCredit);
    await using (var db = postgres.Context())
      (await db.Transactions.SingleAsync(t => t.Id == request.Id)).WithdrawalId.Should().Be(withdrawal);
    var before = await Lots(history.WalletId);
    var cancel = Ledger(TransactionType.WithdrawCancelled, 7, withdrawal: withdrawal, reverses: request.Id);
    await Apply(history.WalletId, cancel);
    var lots = await Lots(history.WalletId);
    lots.Single(l => l.Id == card).Usable.Should().Be(5);
    lots.Single(l => l.Id == payNow).Usable.Should().Be(5);
    lots.Should().OnlyContain(l => l.WithdrawReserve == 0);
    lots.Select(l => (l.Id, l.CreatedAt, l.Original, l.Source, l.PaymentId))
      .Should().Equal(before.Select(l => (l.Id, l.CreatedAt, l.Original, l.Source, l.PaymentId)));
    await AssertMovementLots(cancel.Id, [card, payNow]);
    await using (var db = postgres.Context())
      (await db.Transactions.SingleAsync(t => t.Id == cancel.Id)).ReversesTransactionId.Should().Be(request.Id);
    await AssertInvariant(history.WalletId);
  }

  [LocalPostgresFact]
  public async Task Ambiguous_same_trip_legacy_completions_disable_pieces_instead_of_activating_guessed_funding()
  {
    var history = new LedgerReplayTests.Ledger(710005);
    history.Deposit(5, "card");
    history.Deposit(5, "pay_now");
    var requestA = history.Add(TransactionType.BookingRequest, 5, "same-trip");
    var requestB = history.Add(TransactionType.BookingRequest, 5, "same-trip");
    // Booking B actually completed first, then A. The legacy descriptions
    // carry the same trip/time/amount and neither completion links a booking.
    var completeB = history.Add(TransactionType.BookingComplete, 5, "same-trip");
    var completeA = history.Add(TransactionType.BookingComplete, 5, "same-trip");
    history.Replay().Issues.Should().Contain(i => i.Reason.Contains("Ambiguous booking"));
    await SeedHistory([history]);
    await using (var db = postgres.Context())
    {
      var user = await db.Wallets.Where(w => w.Id == history.WalletId).Select(w => w.UserId).SingleAsync();
      foreach (var (request, complete) in new[] { (requestA, completeA), (requestB, completeB) })
        db.Bookings.Add(new BookingData
        {
          Id = Guid.NewGuid(), UserId = user, TransactionId = request.Id,
          CreatedAt = request.CreatedAt, CompletedAt = complete.CreatedAt, Status = 1,
          Date = new(2026, 1, 1), Time = new(5, 0),
          Passenger = new() { FullName = "Synthetic", PassportNumber = "synthetic", Gender = 0, PassportExpiry = new(2030, 1, 1) },
        });
      await db.SaveChangesAsync();
    }

    var credit = await Fund(history.WalletId, 1, LotSource.AdminCredit);
    await using var verify = postgres.Context();
    var wallet = await verify.Wallets.SingleAsync(w => w.Id == history.WalletId);
    wallet.Usable.Should().Be(1, "uncertain funding attribution must not stop the customer's money operation");
    wallet.PiecesBroken.Should().BeTrue("FIFO guesses are unsuitable as live refund lineage");
    (await verify.WalletLots.AnyAsync(l => l.WalletId == wallet.Id)).Should().BeFalse();
    (await verify.LotMovements.AnyAsync(m => m.Transaction.WalletId == wallet.Id)).Should().BeFalse();
    (await verify.Transactions.AnyAsync(t => t.Id == credit.Id)).Should().BeTrue();
    foreach (var completion in new[] { completeA, completeB })
    {
      var row = await verify.Transactions.SingleAsync(t => t.Id == completion.Id);
      row.BookingId.Should().BeNull();
      row.ReversesTransactionId.Should().BeNull();
    }
  }

  [LocalPostgresFact]
  public async Task Sub_storage_precision_admin_transfers_succeed_without_zero_movements_or_broken_pieces()
  {
    foreach (var initial in new[] { 0m, 5m })
    {
      var wallet = await NewWallet();
      if (initial > 0) await Fund(wallet, initial, LotSource.Card);
      await using (var db = postgres.Context())
      {
        var user = await db.Wallets.Where(w => w.Id == wallet).Select(w => w.UserId).SingleAsync();
        var service = new AdminService(
          new WalletRepository(db, NullLogger<WalletRepository>.Instance, Options.Create(new AppOption { WalletPiecesEnabled = true })),
          new TransactionRepository(db, NullLogger<TransactionRepository>.Instance), new TransactionGenerator(), Manager());
        (await service.TransferIn(user, 0.000000001m, "Synthetic sub-precision inflow")).IsSuccess().Should().BeTrue();
        (await service.TransferOut(user, 0.000000001m, "Synthetic sub-precision outflow")).IsSuccess().Should().BeTrue();
      }
      await using var verify = postgres.Context();
      var row = await verify.Wallets.SingleAsync(w => w.Id == wallet);
      row.Usable.Should().Be(initial);
      row.BookingReserve.Should().Be(0);
      row.WithdrawReserve.Should().Be(0);
      row.PiecesBroken.Should().BeFalse();
      var ledger = await verify.Transactions.Where(t => t.WalletId == wallet && t.TransactionType == (short)TransactionType.Transfer).ToArrayAsync();
      ledger.Should().HaveCount(2).And.OnlyContain(t => t.Amount == 0);
      (await verify.LotMovements.AnyAsync(m => m.Transaction.WalletId == wallet && m.Amount <= 0)).Should().BeFalse();
      var zeroIds = ledger.Select(t => t.Id).ToArray();
      (await verify.LotMovements.AnyAsync(m => zeroIds.Contains(m.TransactionId))).Should().BeFalse();
      await AssertInvariant(wallet);
    }
  }

  [LocalPostgresFact]
  public async Task Z3_backfilled_pending_withdrawal_is_upgraded_before_real_service_cancel_and_keeps_exact_lineage()
  {
    var history = new LedgerReplayTests.Ledger(710006);
    var card = history.Deposit(5, "card");
    var payNow = history.Deposit(5, "pay_now");
    var request = history.Add(TransactionType.WithdrawRequest, 7);
    await SeedHistory([history]);
    var withdrawal = Guid.NewGuid();
    await using (var db = postgres.Context())
    {
      db.Withdrawals.Add(new WithdrawalData
      {
        Id = withdrawal, WalletId = history.WalletId, CreatedAt = request.CreatedAt,
        Amount = 7, Method = 1, Status = 0,
      });
      await db.SaveChangesAsync();
      var result = await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [history.WalletId] });
      result.SuccessOrDefault().Wallets.Single().Status.Should().Be("applied");
      // Recreate the deployed Z3 shape: lots/movements already exist but
      // withdrawal request lineage and the live validation marker do not.
      await db.Transactions.Where(t => t.Id == request.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.WithdrawalId, (Guid?)null));
      await db.Wallets.Where(w => w.Id == history.WalletId)
        .ExecuteUpdateAsync(s => s.SetProperty(w => EF.Property<int>(w, "PiecesVersion"), 0));
    }
    var before = await Lots(history.WalletId);
    await using (var db = postgres.Context())
    {
      var user = await db.Wallets.Where(w => w.Id == history.WalletId).Select(w => w.UserId).SingleAsync();
      var result = await LiveWithdrawals(db).Cancel(withdrawal, user, "Synthetic upgraded Z3 cancellation");
      result.IsSuccess().Should().BeTrue();
    }
    var lots = await Lots(history.WalletId);
    lots.Single(l => l.Id == card).Usable.Should().Be(5);
    lots.Single(l => l.Id == payNow).Usable.Should().Be(5);
    lots.Should().OnlyContain(l => l.WithdrawReserve == 0);
    lots.Select(l => (l.Id, l.CreatedAt, l.Original, l.Source, l.PaymentId))
      .Should().Equal(before.Select(l => (l.Id, l.CreatedAt, l.Original, l.Source, l.PaymentId)));
    await using var verify = postgres.Context();
    var cancel = await verify.Transactions.SingleAsync(t => t.WalletId == history.WalletId && t.TransactionType == (short)TransactionType.WithdrawCancelled);
    cancel.ReversesTransactionId.Should().Be(request.Id);
    cancel.WithdrawalId.Should().Be(withdrawal);
    (await verify.Transactions.SingleAsync(t => t.Id == request.Id)).WithdrawalId.Should().Be(withdrawal);
    (await verify.Wallets.Where(w => w.Id == history.WalletId).Select(w => EF.Property<int>(w, "PiecesVersion")).SingleAsync()).Should().Be(1);
    await AssertMovementLots(cancel.Id, [card, payNow]);
    await AssertInvariant(history.WalletId);
  }

  [LocalPostgresFact]
  public async Task Z3_unknown_piece_with_now_known_payment_method_is_disabled_before_live_activation()
  {
    var history = new LedgerReplayTests.Ledger(710008);
    var payment = history.Deposit(5, "card");
    await SeedHistory([history]);
    await using (var db = postgres.Context())
    {
      var applied = await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [history.WalletId] });
      applied.SuccessOrDefault().Wallets.Single().Status.Should().Be("applied");
      // A deployed Z3 backfill may predate payment-method synchronization.
      await db.WalletLots.Where(l => l.WalletId == history.WalletId)
        .ExecuteUpdateAsync(s => s.SetProperty(l => l.Source, (short)LotSource.Unknown));
      await db.Wallets.Where(w => w.Id == history.WalletId)
        .ExecuteUpdateAsync(s => s.SetProperty(w => EF.Property<int>(w, "PiecesVersion"), 0));
    }
    var credit = await Fund(history.WalletId, 1, LotSource.AdminCredit);
    await using var verify = postgres.Context();
    var wallet = await verify.Wallets.SingleAsync(w => w.Id == history.WalletId);
    wallet.Usable.Should().Be(6);
    wallet.PiecesBroken.Should().BeTrue("a stale Unknown source must not become live withdrawable attribution");
    var lot = await verify.WalletLots.SingleAsync(l => l.WalletId == history.WalletId);
    lot.PaymentId.Should().Be(payment);
    lot.Usable.Should().Be(5);
    (await verify.LotMovements.CountAsync(m => m.Transaction.WalletId == history.WalletId)).Should().Be(1);
    (await verify.Transactions.AnyAsync(t => t.Id == credit.Id)).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Zero_legacy_withdrawal_requests_and_outcomes_do_not_break_lazy_replay()
  {
    var history = new LedgerReplayTests.Ledger(710009);
    history.Deposit(5, "card");
    foreach (var type in new[]
    {
      TransactionType.WithdrawRequest, TransactionType.WithdrawComplete, TransactionType.WithdrawFee,
      TransactionType.WithdrawRejected, TransactionType.WithdrawCancelled,
    }) history.Add(type, 0);
    await SeedHistory([history]);
    await Fund(history.WalletId, 1, LotSource.AdminCredit);
    var lots = await Lots(history.WalletId);
    lots.Should().HaveCount(2);
    lots.Sum(l => l.Usable).Should().Be(6);
    await using var verify = postgres.Context();
    var zeroRows = history.Rows.Where(r => r.Amount == 0).Select(r => r.Id).ToArray();
    (await verify.LotMovements.AnyAsync(m => zeroRows.Contains(m.TransactionId))).Should().BeFalse();
    await AssertInvariant(history.WalletId);
  }

  [LocalPostgresFact]
  public async Task First_live_operation_replays_legacy_ledger_before_adding_new_funding()
  {
    var history = new LedgerReplayTests.Ledger(710001);
    history.Deposit(5, "googlepay");
    history.Deposit(5, "pay_now");
    history.Add(TransactionType.BookingRequest, 3);
    await SeedHistory([history]);
    (await Lots(history.WalletId)).Should().BeEmpty();
    var deposit = await Fund(history.WalletId, 2, LotSource.AdminCredit);

    var lots = await Lots(history.WalletId);
    lots.Should().HaveCount(3);
    foreach (var old in history.Replay().State.Lots)
      lots.Single(l => l.Id == old.Id).ToDomain().Should().Be(old);
    lots.Single(l => l.Id == deposit.Id).Source.Should().Be((short)LotSource.AdminCredit);
    await using var db = postgres.Context();
    foreach (var row in history.Rows)
      (await db.LotMovements.AnyAsync(m => m.TransactionId == row.Id)).Should().BeTrue();
    await AssertInvariant(history.WalletId);
  }

  [LocalPostgresFact]
  public async Task Invalid_legacy_replay_marks_pieces_broken_and_money_still_commits()
  {
    var history = new LedgerReplayTests.Ledger(710002);
    history.Deposit(5, "card");
    await SeedHistory([history]);
    await using (var db = postgres.Context())
      await db.Wallets.Where(w => w.Id == history.WalletId).ExecuteUpdateAsync(s => s.SetProperty(w => w.Usable, 8));
    var deposit = await Fund(history.WalletId, 2, LotSource.AdminCredit);
    await using var verify = postgres.Context();
    var wallet = await verify.Wallets.SingleAsync(w => w.Id == history.WalletId);
    wallet.Usable.Should().Be(10);
    wallet.PiecesBroken.Should().BeTrue();
    (await verify.Transactions.AnyAsync(t => t.Id == deposit.Id)).Should().BeTrue();
    (await verify.WalletLots.AnyAsync(l => l.WalletId == wallet.Id)).Should().BeFalse();
    (await verify.LotMovements.AnyAsync(m => m.Transaction.WalletId == wallet.Id)).Should().BeFalse();
    await Apply(wallet.Id, Ledger(TransactionType.Transfer, 1));
    (await Lots(wallet.Id)).Should().BeEmpty("broken wallets must not be partially migrated on the next request");
  }

  [LocalPostgresFact]
  public async Task Disabled_switch_runs_all_seven_money_methods_without_any_piece_writes()
  {
    var wallet = await NewWallet();
    await Fund(wallet, 20, LotSource.Card, enabled: false);
    await Apply(wallet, Ledger(TransactionType.Transfer, 1), enabled: false);
    var book = Ledger(TransactionType.BookingRequest, 4);
    await Apply(wallet, book, enabled: false);
    await Apply(wallet, Ledger(TransactionType.BookingComplete, 4, reverses: book.Id), enabled: false);
    var withdrawal = Guid.NewGuid();
    var reserve = Ledger(TransactionType.WithdrawRequest, 5, withdrawal: withdrawal);
    await Apply(wallet, reserve, enabled: false);
    await Apply(wallet, Ledger(TransactionType.WithdrawComplete, 2, withdrawal: withdrawal, reverses: reserve.Id), enabled: false);
    await Apply(wallet, Ledger(TransactionType.WithdrawCancelled, 3, withdrawal: withdrawal, reverses: reserve.Id), enabled: false);

    await using var db = postgres.Context();
    var row = await db.Wallets.SingleAsync(w => w.Id == wallet);
    row.Usable.Should().Be(13);
    row.BookingReserve.Should().Be(0);
    row.WithdrawReserve.Should().Be(0);
    row.PiecesBroken.Should().BeFalse();
    (await db.WalletLots.AnyAsync(l => l.WalletId == wallet)).Should().BeFalse();
    (await db.LotMovements.AnyAsync(m => m.Transaction.WalletId == wallet)).Should().BeFalse();
    (await db.Transactions.CountAsync(t => t.WalletId == wallet)).Should().Be(7);
  }

  [LocalPostgresFact]
  public async Task Persisted_corruption_marks_pieces_broken_without_blocking_the_money_operation()
  {
    var wallet = await NewWallet();
    var funding = await Fund(wallet, 5, LotSource.Card);
    await using (var db = postgres.Context())
      await db.WalletLots.Where(l => l.Id == funding.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.Usable, 6));
    var collect = Ledger(TransactionType.Transfer, 1);
    await Apply(wallet, collect);
    await using var verify = postgres.Context();
    var row = await verify.Wallets.SingleAsync(w => w.Id == wallet);
    row.Usable.Should().Be(4);
    row.PiecesBroken.Should().BeTrue();
    (await verify.Transactions.AnyAsync(t => t.Id == collect.Id)).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Strict_mode_cancel_restores_exact_pieces_or_rolls_everything_back()
  {
    // healthy wallet: the strict cancel succeeds and the invariant holds
    var healthy = await NewWallet();
    await Fund(healthy, 10, LotSource.Card);
    var withdrawalA = Guid.NewGuid();
    var reserveA = Ledger(TransactionType.WithdrawRequest, 4, withdrawal: withdrawalA);
    await Apply(healthy, reserveA);
    using (PiecesStrictMode.Enter())
      await Apply(healthy, Ledger(TransactionType.WithdrawCancelled, 4, withdrawal: withdrawalA, reverses: reserveA.Id));
    await AssertInvariant(healthy);
    await using (var db = postgres.Context())
    {
      var row = await db.Wallets.SingleAsync(w => w.Id == healthy);
      (row.Usable, row.WithdrawReserve, row.PiecesBroken).Should().Be((10m, 0m, false));
    }

    // corrupted pieces: the strict cancel throws and NOTHING is committed
    var corrupt = await NewWallet();
    var funding = await Fund(corrupt, 10, LotSource.Card);
    var withdrawalB = Guid.NewGuid();
    var reserveB = Ledger(TransactionType.WithdrawRequest, 4, withdrawal: withdrawalB);
    await Apply(corrupt, reserveB);
    await using (var db = postgres.Context())
      await db.WalletLots.Where(l => l.Id == funding.Id).ExecuteUpdateAsync(l => l.SetProperty(x => x.Usable, x => x.Usable + 1));
    var cancelB = Ledger(TransactionType.WithdrawCancelled, 4, withdrawal: withdrawalB, reverses: reserveB.Id);
    using (PiecesStrictMode.Enter())
    {
      Func<Task> strictCancel = () => TryApply(corrupt, cancelB);
      await strictCancel.Should().ThrowAsync<PiecesStrictViolationException>();
    }
    await using (var db = postgres.Context())
    {
      var row = await db.Wallets.SingleAsync(w => w.Id == corrupt);
      (row.Usable, row.WithdrawReserve, row.PiecesBroken).Should().Be((6m, 4m, false), "the failed cancel rolled back, the wallet is not even flagged");
      (await db.Transactions.AnyAsync(t => t.Id == cancelB.Id)).Should().BeFalse();
    }

    // already-broken wallet: strict refuses; the ordinary (non-strict) path keeps its fail-soft behaviour
    await using (var db = postgres.Context())
      await db.Wallets.Where(w => w.Id == corrupt).ExecuteUpdateAsync(w => w.SetProperty(x => x.PiecesBroken, true));
    using (PiecesStrictMode.Enter())
    {
      Func<Task> strictCancel = () => TryApply(corrupt, cancelB);
      await strictCancel.Should().ThrowAsync<PiecesStrictViolationException>();
    }

    // pieces switched off: strict refuses too
    using (PiecesStrictMode.Enter())
    {
      Func<Task> strictCancel = () => TryApply(healthy, Ledger(TransactionType.Transfer, 1), enabled: false);
      await strictCancel.Should().ThrowAsync<PiecesStrictViolationException>();
    }

    // a rolled-back failure on one wallet does not affect the next wallet's strict cancel
    var next = await NewWallet();
    await Fund(next, 10, LotSource.Card);
    var withdrawalC = Guid.NewGuid();
    var reserveC = Ledger(TransactionType.WithdrawRequest, 3, withdrawal: withdrawalC);
    await Apply(next, reserveC);
    using (PiecesStrictMode.Enter())
      await Apply(next, Ledger(TransactionType.WithdrawCancelled, 3, withdrawal: withdrawalC, reverses: reserveC.Id));
    await AssertInvariant(next);
  }

  [LocalPostgresFact]
  public async Task Wallet_ledger_and_piece_changes_roll_back_together_when_request_fails()
  {
    var wallet = await NewWallet();
    var funding = await Fund(wallet, 5, LotSource.Card);
    var collect = Ledger(TransactionType.Transfer, 2);
    await using var db = postgres.Context();
    var manager = Manager();
    Func<Task> fail = async () =>
      await manager.Start<TransactionPrincipal>(async () =>
      {
        var result = await Mutate(db, wallet, collect);
        result.IsSuccess().Should().BeTrue();
        throw new InvalidOperationException("synthetic failure after the ledger flush");
      });
    await fail.Should().ThrowAsync<InvalidOperationException>();
    await using var verify = postgres.Context();
    (await verify.Wallets.SingleAsync(w => w.Id == wallet)).Usable.Should().Be(5);
    (await verify.WalletLots.SingleAsync(l => l.Id == funding.Id)).Usable.Should().Be(5);
    (await verify.Transactions.AnyAsync(t => t.Id == collect.Id)).Should().BeFalse();
    (await verify.LotMovements.AnyAsync(m => m.TransactionId == collect.Id)).Should().BeFalse();
    await AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Concurrent_bookings_on_one_piece_commit_one_winner_and_preserve_the_invariant()
  {
    var wallet = await NewWallet();
    await Fund(wallet, 5, LotSource.Card);
    var first = Ledger(TransactionType.BookingRequest, 5);
    var second = Ledger(TransactionType.BookingRequest, 5);
    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var winner = Task.Run(async () =>
    {
      await using var db = postgres.Context();
      return await Manager().Start(async () =>
      {
        var result = await Mutate(db, wallet, first);
        result.IsSuccess().Should().BeTrue();
        held.SetResult();
        await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return result;
      });
    });
    await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var loser = Task.Run(async () =>
    {
      await using var db = postgres.Context();
      try
      {
        return (await Manager().Start(async () =>
        {
          entered.SetResult();
          return await Mutate(db, wallet, second);
        })).IsSuccess();
      }
      catch (Exception e) when (IsSerializationFailure(e))
      {
        return false; // RepeatableRead loser is retried by the request path.
      }
    });
    try
    {
      await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
      await Task.Delay(150);
      loser.IsCompleted.Should().BeFalse("the winning transaction still holds the wallet row lock");
    }
    finally
    {
      release.TrySetResult();
    }
    (await winner).IsSuccess().Should().BeTrue();
    (await loser).Should().BeFalse();
    // A fresh request after a serialization failure must see exhausted funds.
    (await TryApply(wallet, second)).IsSuccess().Should().BeFalse();
    await using var verify = postgres.Context();
    (await verify.Transactions.CountAsync(t => t.Id == first.Id || t.Id == second.Id)).Should().Be(1);
    (await verify.Wallets.SingleAsync(w => w.Id == wallet)).BookingReserve.Should().Be(5);
    await AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Bulk_backfill_racing_lazy_migration_never_duplicates_funding_or_movements()
  {
    var history = new LedgerReplayTests.Ledger(710003);
    history.Deposit(5, "card");
    await SeedHistory([history]);
    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var collect = Ledger(TransactionType.Transfer, 1);
    var live = Task.Run(async () =>
    {
      await using var db = postgres.Context();
      return await Manager().Start(async () =>
      {
        var result = await Mutate(db, history.WalletId, collect);
        result.IsSuccess().Should().BeTrue();
        held.SetResult();
        await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return result;
      });
    });
    await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var bulk = Task.Run(async () =>
    {
      await using var db = postgres.Context();
      entered.SetResult();
      return await new WalletPiecesBackfill(db).Run(new() { DryRun = false, WalletIds = [history.WalletId] });
    });
    try
    {
      await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
      await Task.Delay(150);
      bulk.IsCompleted.Should().BeFalse("bulk and lazy migration must take the same wallet lock");
    }
    finally
    {
      release.TrySetResult();
    }
    (await live).IsSuccess().Should().BeTrue();
    (await bulk).SuccessOrDefault().Wallets.Single().Status.Should().Be("already-has-lots");
    await using var verify = postgres.Context();
    (await verify.WalletLots.CountAsync(l => l.WalletId == history.WalletId)).Should().Be(1);
    var movements = await verify.LotMovements.Where(m => m.Transaction.WalletId == history.WalletId).ToArrayAsync();
    movements.Should().HaveCount(2);
    movements.Select(m => (m.LotId, m.TransactionId, m.FromContainer, m.ToContainer)).Should().OnlyHaveUniqueItems();
    await AssertInvariant(history.WalletId);
  }

  [LocalPostgresFact]
  public async Task Zero_price_lazy_booking_updates_wallet_version_so_an_old_snapshot_cannot_double_migrate()
  {
    var history = new LedgerReplayTests.Ledger(710007);
    history.Deposit(5, "card");
    await SeedHistory([history]);
    var snapshots = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var allowSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var snapshotCount = 0;
    var first = Ledger(TransactionType.BookingRequest, 0);
    var second = Ledger(TransactionType.BookingRequest, 0);
    async Task Snapshot(MainDbContext db)
    {
      (await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == history.WalletId)).Usable.Should().Be(5);
      if (Interlocked.Increment(ref snapshotCount) == 2) snapshots.TrySetResult();
      await snapshots.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
    var winner = Task.Run(async () =>
    {
      await using var db = postgres.Context();
      return await Manager().Start(async () =>
      {
        await Snapshot(db);
        var result = await Mutate(db, history.WalletId, first);
        result.IsSuccess().Should().BeTrue();
        held.TrySetResult();
        await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return result;
      });
    });
    var loser = Task.Run(async () =>
    {
      await using var db = postgres.Context();
      try
      {
        return (await Manager().Start(async () =>
        {
          await Snapshot(db);
          await allowSecond.Task.WaitAsync(TimeSpan.FromSeconds(30));
          entered.TrySetResult();
          return await Mutate(db, history.WalletId, second);
        })).IsSuccess();
      }
      catch (Exception e) when (IsSerializationFailure(e))
      {
        return false;
      }
    });
    try
    {
      await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
      allowSecond.TrySetResult();
      await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
      await Task.Delay(150);
      loser.IsCompleted.Should().BeFalse("the zero-price request must retain the migration lock");
    }
    finally
    {
      allowSecond.TrySetResult();
      release.TrySetResult();
    }
    (await winner).IsSuccess().Should().BeTrue();
    (await loser).Should().BeFalse("a physical wallet update must invalidate the older RepeatableRead snapshot");
    await Apply(history.WalletId, second); // a fresh request safely retries
    await using var verify = postgres.Context();
    (await verify.Wallets.Where(w => w.Id == history.WalletId).Select(w => EF.Property<int>(w, "PiecesVersion")).SingleAsync()).Should().Be(1);
    (await verify.WalletLots.CountAsync(l => l.WalletId == history.WalletId)).Should().Be(1);
    (await verify.LotMovements.CountAsync(m => m.Transaction.WalletId == history.WalletId)).Should().Be(1);
    (await verify.Transactions.CountAsync(t => t.Id == first.Id || t.Id == second.Id)).Should().Be(2);
    await AssertInvariant(history.WalletId);
  }

  [LocalPostgresFact]
  public async Task Real_withdrawal_creates_lock_wallet_before_inserting_foreign_keys_and_retry_without_duplicates()
  {
    var wallet = await NewWallet();
    await Fund(wallet, 10, LotSource.Card);
    await using var lookup = postgres.Context();
    var user = await lookup.Wallets.Where(w => w.Id == wallet).Select(w => w.UserId).SingleAsync();
    var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var readers = 0;
    var settings = new EnabledWithdrawalSettings(async () =>
    {
      // GuardMethodPolicy is reached only after GetByUserId establishes the
      // snapshot. Both creates now race with the same pre-reserve wallet.
      if (Interlocked.Increment(ref readers) == 2) bothRead.TrySetResult();
      await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
    });
    var record = new WithdrawalRecord { Amount = 5, Method = WithdrawalMethod.PayNow, PayNowNumber = "synthetic", PayeeName = "  Synthetic   Payee " };
    async Task<Guid?> Create(IWithdrawalSettingsRepository policy)
    {
      await using var db = postgres.Context();
      try
      {
        var result = await LiveWithdrawals(db, policy).Create(user, record);
        result.IsSuccess().Should().BeTrue();
        return result.SuccessOrDefault().Id;
      }
      catch (Exception e) when (IsSerializationFailure(e))
      {
        return null; // only 40001 is expected; 40P01 deadlock must fail this test
      }
    }
    var results = await Task.WhenAll(Task.Run(() => Create(settings)), Task.Run(() => Create(settings)))
      .WaitAsync(TimeSpan.FromSeconds(30));
    results.Count(id => id != null).Should().Be(1);
    results.Count(id => id == null).Should().Be(1);
    var retry = await Create(new EnabledWithdrawalSettings());
    retry.Should().NotBeNull();
    var winner = results.Single(id => id != null)!.Value;
    retry.Should().NotBe(winner);
    await using var verify = postgres.Context();
    var withdrawals = await verify.Withdrawals.Where(w => w.WalletId == wallet).ToArrayAsync();
    withdrawals.Should().HaveCount(2);
    withdrawals.Should().OnlyContain(w => w.PayeeName == "Synthetic Payee", "the service stores the normalized payee name");
    withdrawals.Select(w => w.Id).Should().BeEquivalentTo(new[] { winner, retry!.Value });
    var requests = await verify.Transactions.Where(t => t.WalletId == wallet && t.TransactionType == (short)TransactionType.WithdrawRequest).ToArrayAsync();
    requests.Should().HaveCount(2);
    requests.Select(t => t.WithdrawalId).Should().BeEquivalentTo(withdrawals.Select(w => (Guid?)w.Id));
    var row = await verify.Wallets.SingleAsync(w => w.Id == wallet);
    row.Usable.Should().Be(0);
    row.WithdrawReserve.Should().Be(10);
    await AssertInvariant(wallet);
  }

  [LocalPostgresFact]
  public async Task Thousand_prod_shaped_legacy_wallets_migrate_and_run_live_operations_with_all_container_sums_matching()
  {
    var random = new Random(30261217);
    var histories = Enumerable.Range(1, 1000).Select(i => SyntheticHistory(720000 + i, random)).ToArray();
    await SeedHistory(histories);
    foreach (var history in histories)
    {
      var wallet = history.WalletId;
      await Fund(wallet, 2.25m, LotSource.AdminCredit);
      var request = Ledger(TransactionType.BookingRequest, 0.6m);
      await Apply(wallet, request);
      await Apply(wallet, Ledger(TransactionType.BookingComplete, 0.6m, reverses: request.Id));
      var withdrawal = Guid.NewGuid();
      var reserve = Ledger(TransactionType.WithdrawRequest, 0.4m, withdrawal: withdrawal);
      await Apply(wallet, reserve);
      await Apply(wallet, Ledger(TransactionType.WithdrawCancelled, 0.4m, withdrawal: withdrawal, reverses: reserve.Id));
    }

    await using var db = postgres.Context();
    var ids = histories.Select(h => h.WalletId).ToArray();
    var wallets = await db.Wallets.AsNoTracking().Where(w => ids.Contains(w.Id)).ToDictionaryAsync(w => w.Id);
    var groups = (await db.WalletLots.AsNoTracking().Where(l => ids.Contains(l.WalletId)).ToArrayAsync())
      .ToLookup(l => l.WalletId);
    wallets.Should().HaveCount(1000);
    foreach (var history in histories)
    {
      var wallet = wallets[history.WalletId];
      wallet.PiecesBroken.Should().BeFalse($"synthetic wallet {wallet.Id}");
      wallet.Usable.Should().Be(history.Balance.Usable + 1.65m);
      wallet.BookingReserve.Should().Be(history.Balance.BookingReserve);
      wallet.WithdrawReserve.Should().Be(history.Balance.WithdrawReserve);
      var lots = groups[wallet.Id].ToArray();
      lots.Sum(l => l.Usable).Should().Be(wallet.Usable, $"usable for {wallet.Id}");
      lots.Sum(l => l.BookingReserve).Should().Be(wallet.BookingReserve, $"booking reserve for {wallet.Id}");
      lots.Sum(l => l.WithdrawReserve).Should().Be(wallet.WithdrawReserve, $"withdraw reserve for {wallet.Id}");
      lots.Should().OnlyContain(l => l.Usable >= 0 && l.BookingReserve >= 0 && l.WithdrawReserve >= 0);
      lots.Select(l => l.Id).Should().OnlyHaveUniqueItems();
    }
  }

  private static TransactionRecord Ledger(TransactionType type, decimal amount, bool inflow = false,
    Guid? booking = null, Guid? reverses = null, Guid? withdrawal = null)
  {
    var (from, to) = type switch
    {
      TransactionType.Deposit or TransactionType.Promotional or TransactionType.BookingTerminated => (Accounts.BunnyBooker, Accounts.Usable),
      TransactionType.BookingRequest => (Accounts.Usable, Accounts.BookingReserve),
      TransactionType.BookingComplete => (Accounts.BookingReserve, Accounts.BunnyBooker),
      TransactionType.BookingRefund or TransactionType.BookingCancel or TransactionType.BookingDuplicate => (Accounts.BookingReserve, Accounts.Usable),
      TransactionType.WithdrawRequest => (Accounts.Usable, Accounts.WithdrawReserve),
      TransactionType.WithdrawComplete or TransactionType.WithdrawFee => (Accounts.WithdrawReserve, Accounts.BunnyBooker),
      TransactionType.WithdrawRejected or TransactionType.WithdrawCancelled => (Accounts.WithdrawReserve, Accounts.Usable),
      _ => inflow ? (Accounts.BunnyBooker, Accounts.Usable) : (Accounts.Usable, Accounts.BunnyBooker),
    };
    return new()
    {
      Name = $"Synthetic {type}", Description = "Synthetic live wallet test",
      Type = type, Amount = amount, From = from.DisplayName, To = to.DisplayName,
      BookingId = booking, ReversesTransactionId = reverses, WithdrawalId = withdrawal,
    };
  }

  private static TransactionManager Manager() => new(NullLogger<TransactionManager>.Instance);

  private async Task<Result<TransactionPrincipal>> Mutate(MainDbContext db, Guid wallet, TransactionRecord ledger,
    LotSource source = LotSource.Unknown, Guid? payment = null, bool enabled = true)
  {
    System.Transactions.Transaction.Current.Should().NotBeNull();
    System.Transactions.Transaction.Current!.IsolationLevel.Should().Be(IsolationLevel.RepeatableRead);
    var repo = new WalletRepository(db, NullLogger<WalletRepository>.Instance,
      Options.Create(new AppOption { WalletPiecesEnabled = enabled }));
    var mutation = new WalletMutation(ledger, source, payment);
    var result = ledger.Type switch
    {
      TransactionType.BookingRequest => await repo.BookStart(wallet, ledger.Amount, mutation),
      TransactionType.BookingComplete => await repo.BookEnd(wallet, 0, ledger.Amount, mutation),
      TransactionType.BookingRefund or TransactionType.BookingCancel or TransactionType.BookingDuplicate =>
        await repo.BookEnd(wallet, ledger.Amount, 0, mutation),
      TransactionType.WithdrawRequest => await repo.PrepareWithdraw(wallet, ledger.Amount, mutation),
      TransactionType.WithdrawComplete or TransactionType.WithdrawFee => await repo.Withdraw(wallet, ledger.Amount, mutation),
      TransactionType.WithdrawRejected or TransactionType.WithdrawCancelled => await repo.CancelWithdraw(wallet, ledger.Amount, mutation),
      _ => ledger.To == Accounts.Usable.DisplayName
        ? await repo.Deposit(wallet, ledger.Amount, mutation)
        : await repo.Collect(wallet, ledger.Amount, mutation),
    };
    if (!result.IsSuccess()) return result.FailureOrDefault();
    result.SuccessOrDefault().Should().NotBeNull();
    // The same context and exact ledger instance are essential: Create flushes
    // staged piece movements after their ledger FK has been added.
    return await new TransactionRepository(db, NullLogger<TransactionRepository>.Instance).Create(wallet, ledger, payment);
  }

  private async Task<Result<TransactionPrincipal>> TryApply(Guid wallet, TransactionRecord ledger,
    LotSource source = LotSource.Unknown, Guid? payment = null, bool enabled = true)
  {
    await using var db = postgres.Context();
    return await Manager().Start(() => Mutate(db, wallet, ledger, source, payment, enabled));
  }

  private async Task Apply(Guid wallet, TransactionRecord ledger, LotSource source = LotSource.Unknown,
    Guid? payment = null, bool enabled = true)
  {
    var result = await TryApply(wallet, ledger, source, payment, enabled);
    result.IsSuccess().Should().BeTrue($"{ledger.Type}: {result.FailureOrDefault()}");
    result.SuccessOrDefault().Id.Should().Be(ledger.Id);
  }

  private async Task<TransactionRecord> Fund(Guid wallet, decimal amount, LotSource source, bool enabled = true)
  {
    Guid? payment = null;
    if (source is LotSource.Card or LotSource.PayNow)
    {
      payment = Guid.NewGuid();
      await using var db = postgres.Context();
      db.Payments.Add(Payment(wallet, payment.Value, source, DateTime.UtcNow));
      await db.SaveChangesAsync();
    }
    var type = source == LotSource.Promo ? TransactionType.Promotional
      : source == LotSource.AdminCredit ? TransactionType.Transfer : TransactionType.Deposit;
    var ledger = Ledger(type, amount, inflow: true);
    await Apply(wallet, ledger, source, payment, enabled);
    return ledger;
  }

  private async Task<TransactionRecord> CompletePayment(Guid wallet, string method)
  {
    var id = Guid.NewGuid();
    await using var db = postgres.Context();
    var pending = Payment(wallet, id, method == "pay_now" ? LotSource.PayNow : LotSource.Card, DateTime.UtcNow);
    pending.Method = method;
    pending.Amount = 5;
    db.Payments.Add(pending);
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var service = new PaymentService(
      new PaymentRepository(db, NullLogger<PaymentRepository>.Instance), new UnusedGateway(),
      new WalletRepository(db, NullLogger<WalletRepository>.Instance, Options.Create(new AppOption { WalletPiecesEnabled = true })),
      new TransactionRepository(db, NullLogger<TransactionRepository>.Instance),
      new TransactionGenerator(), Manager(),
      new App.Modules.Withdrawals.FeeCalculator(new FeeRepository(db, NullLogger<FeeRepository>.Instance)));
    var captured = new PaymentRecord
    {
      Amount = 5, CapturedAmount = 5, Currency = "SGD", Method = method,
      Status = "SUCCEEDED", LastUpdated = DateTime.UtcNow, AdditionalData = JsonDocument.Parse("{}"),
    };
    (await service.CompleteById(id, captured)).IsSuccess().Should().BeTrue();
    db.ChangeTracker.Clear();
    // Webhook redelivery must not introduce a second piece or credit.
    (await service.CompleteById(id, captured)).IsSuccess().Should().BeTrue();
    (await db.WalletLots.CountAsync(l => l.PaymentId == id)).Should().Be(1);
    return (await db.Transactions.SingleAsync(t => t.PaymentId == id)).ToRecord();
  }

  private sealed class UnusedGateway : IPaymentGateway
  {
    public Task<Result<(PaymentReference, PaymentRecord, PaymentSecret)>> Create(Guid id, decimal amount, string currency) =>
      throw new InvalidOperationException("Live wallet tests must never call a payment gateway");
  }

  private Domain.Withdrawal.WithdrawalService LiveWithdrawals(MainDbContext db, IWithdrawalSettingsRepository? settings = null)
  {
    var edges = new UnusedWithdrawalEdges();
    return new(
      new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance),
      new WalletRepository(db, NullLogger<WalletRepository>.Instance, Options.Create(new AppOption { WalletPiecesEnabled = true })),
      new TransactionRepository(db, NullLogger<TransactionRepository>.Instance),
      new TransactionGenerator(), edges, Manager(),
      new App.Modules.Withdrawals.FeeCalculator(new FeeRepository(db, NullLogger<FeeRepository>.Instance)),
      edges, new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance), edges,
      settings ?? new EnabledWithdrawalSettings(),
      new App.Modules.Withdrawals.Data.PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance));
  }

  private sealed class EnabledWithdrawalSettings(Func<Task>? beforeRead = null) : IWithdrawalSettingsRepository
  {
    public async Task<Result<WithdrawalSettingsPrincipal?>> GetCurrent()
    {
      if (beforeRead != null) await beforeRead();
      return new WithdrawalSettingsPrincipal
      {
        Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow,
        Record = new() { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false },
      };
    }

    public Task<Result<WithdrawalSettingsPrincipal>> Create(WithdrawalSettingsRecord record) =>
      throw new NotSupportedException("Synthetic tests never change withdrawal settings");
  }

  private sealed class UnusedWithdrawalEdges : IWithdrawalStorage, IPayoutGateway, IRefundGateway
  {
    private static Exception Unexpected() => new InvalidOperationException("Live wallet tests must never access external storage or gateways");
    public Task<Result<string>> Save(Stream stream) => throw Unexpected();
    public Task<Result<string>> Get(string key) => throw Unexpected();
    public Task<Result<string>> Get(string key, TimeSpan expiry) => throw Unexpected();
    public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request) => throw Unexpected();
    public Task<Result<PayoutStatus>> GetPayoutStatus(string requestId, string? confirmationNumber) => throw Unexpected();
    public Task<Result<RefundConfirmation>> CreateRefund(RefundRequest request) => throw Unexpected();
    public Task<Result<RefundStatus>> GetRefundStatus(string refundId) => throw Unexpected();
    public Task<Result<List<GatewayRefund>>> ListRefunds(DateTime fromUtc, DateTime toUtc) => throw Unexpected();
    public Task<Result<List<GatewayRefund>>> ListRefundsByPaymentIntent(string paymentIntentId) => throw Unexpected();
  }

  [LocalPostgresFact]
  public async Task Withdrawal_pieces_repository_reads_pieces_payments_and_refuses_broken_wallets()
  {
    var wallet = await NewWallet();
    var payNow = await Fund(wallet, 7, LotSource.PayNow);
    var card = await Fund(wallet, 50, LotSource.Card);
    await Fund(wallet, 3, LotSource.Promo);
    await using var db = postgres.Context();
    var user = await db.Wallets.Where(w => w.Id == wallet).Select(w => w.UserId).SingleAsync();
    var cardPayment = await db.WalletLots.Where(l => l.WalletId == wallet && l.Source == (short)LotSource.Card)
      .Select(l => l.PaymentId!.Value).SingleAsync();
    await db.Payments.Where(p => p.Id == cardPayment).ExecuteUpdateAsync(s => s
      .SetProperty(p => p.Gateway, "Airwallex").SetProperty(p => p.ExternalReference, "int_live")
      .SetProperty(p => p.Status, "SUCCEEDED").SetProperty(p => p.CapturedAmount, 50m)
      .SetProperty(p => p.CardBrand, "visa").SetProperty(p => p.CardLast4, "4242"));

    var repo = new WithdrawalPiecesRepository(db, NullLogger<WithdrawalPiecesRepository>.Instance);
    var snapshot = (await repo.Load(user)).Get()!;
    snapshot.WalletId.Should().Be(wallet);
    snapshot.Lots.Select(l => (l.Source, l.Usable)).Should().Equal(
      (LotSource.PayNow, 7m), (LotSource.Card, 50m), (LotSource.Promo, 3m));
    snapshot.Payments[cardPayment].Should().Match<PiecePayment>(p => p.IntentId == "int_live" && p.CardLast4 == "4242"
      && p.CapturedAmount == 50m && p.Fragments.Count == 0);

    // the whole read path, with the gateway answering a 30 refund already issued
    var config = new App.Modules.Withdrawals.Data.WithdrawalPiecesConfig(Options.Create(new AppOption { WalletPiecesEnabled = true }),
      new LiveSnapshot(new WithdrawalOption()), Options.Create(new EncryptionOption { Secret = Convert.ToHexString(global::System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)) }));
    var sync = new LiveSync(new GatewayIntentFact
    {
      IntentId = "int_live", Status = "SUCCEEDED", CapturedAmount = 50m,
      Refunds = [new GatewayRefundFact { Amount = 30m, Status = "SETTLED" }],
    });
    var service = new WithdrawalPiecesService(repo, sync, new EnabledWithdrawalSettings(),
      new App.Modules.Withdrawals.FeeCalculator(new FeeRepository(db, NullLogger<FeeRepository>.Instance)), config);
    var view = (await service.Pieces(user)).Get();
    view.Verified.Should().BeTrue();
    view.Pieces.Select(p => (p.Source, p.CardAmount, p.PayNowAmount, p.BlockedAmount)).Should().Equal(
      // review #3: 30 left the intent outside zinc: the whole card piece is quarantined, on every rail
      (LotSource.PayNow, 0m, 7m, 0m), (LotSource.Card, 0m, 0m, 50m), (LotSource.Promo, 0m, 0m, 3m));
    var cardLot = snapshot.Lots.Single(l => l.Source == LotSource.Card).Id;
    foreach (var amount in new[] { 25m, 20m })
      (await service.Quote(user, [new QuotePick(cardLot, amount)])).FailureOrDefault().Should().BeOfType<Domain.Exceptions.WithdrawalPiecesException>()
        .Which.Code.Should().Be(PiecesProblem.PieceNotWithdrawable);
    (await service.Quote(user, [new QuotePick(snapshot.Lots.Single(l => l.Source == LotSource.PayNow).Id, 7m)])).IsSuccess().Should().BeTrue();
    (await repo.Load("nobody-" + wallet)).Get().Should().BeNull();

    // a same-wallet sibling payment row on the same intent WITHOUT a lot is still read
    var sibling = Guid.NewGuid();
    db.Payments.Add(Payment(wallet, sibling, LotSource.Card, DateTime.UtcNow));
    await db.SaveChangesAsync();
    await db.Payments.Where(p => p.Id == sibling).ExecuteUpdateAsync(s => s
      .SetProperty(p => p.Gateway, "Airwallex").SetProperty(p => p.ExternalReference, "int_live")
      .SetProperty(p => p.Status, "SUCCEEDED").SetProperty(p => p.CapturedAmount, 50m));
    (await repo.Load(user)).Get()!.Payments.Should().ContainKey(sibling);
    await db.Payments.Where(p => p.Id == sibling).ExecuteUpdateAsync(s => s.SetProperty(p => p.ExternalReference, "int_other"));
    (await repo.Load(user)).Get()!.Payments.Should().NotContainKey(sibling);
    db.ChangeTracker.Clear();

    // inside a caller's transaction (Z6 create) the snapshot is reused, no nested transaction
    await using (var caller = await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead))
    {
      (await repo.Load(user)).Get()!.Lots.Should().HaveCount(3);
      await caller.RollbackAsync();
    }

    // a lot pointing at ANOTHER wallet's payment never borrows its card or room
    var stranger = await NewWallet();
    await Fund(stranger, 5, LotSource.Card);
    var foreign = await db.WalletLots.Where(l => l.WalletId == stranger).Select(l => l.PaymentId!.Value).SingleAsync();
    await db.WalletLots.Where(l => l.WalletId == wallet && l.PaymentId == cardPayment)
      .ExecuteUpdateAsync(s => s.SetProperty(l => l.PaymentId, foreign));
    (await repo.Load(user)).Get()!.Payments.Should().NotContainKey(foreign);
    await db.WalletLots.Where(l => l.WalletId == wallet && l.PaymentId == foreign)
      .ExecuteUpdateAsync(s => s.SetProperty(l => l.PaymentId, cardPayment));

    // pieces that do not add up to the wallet are never offered
    await db.WalletLots.Where(l => l.WalletId == wallet && l.Source == (short)LotSource.PayNow)
      .ExecuteUpdateAsync(s => s.SetProperty(l => l.Usable, 6m));
    var mismatch = await repo.Load(user);
    mismatch.IsFailure().Should().BeTrue();
    ((Domain.Exceptions.WithdrawalPiecesException)mismatch.FailureOrDefault()!).Code.Should().Be("pieces_unavailable");
    await db.WalletLots.Where(l => l.WalletId == wallet && l.Source == (short)LotSource.PayNow)
      .ExecuteUpdateAsync(s => s.SetProperty(l => l.Usable, 7m));
    (await repo.Load(user)).IsSuccess().Should().BeTrue();

    await db.Wallets.Where(w => w.Id == wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.PiecesBroken, true));
    var broken = await repo.Load(user);
    ((Domain.Exceptions.WithdrawalPiecesException)broken.FailureOrDefault()!).Status.Should().Be(409);
    payNow.Should().NotBeNull();
    card.Should().NotBeNull();
  }

  private sealed class LiveSnapshot(WithdrawalOption value) : IOptionsSnapshot<WithdrawalOption>
  {
    public WithdrawalOption Value => value;
    public WithdrawalOption Get(string? name) => value;
  }

  private sealed class LiveSync(GatewayIntentFact fact) : Domain.Withdrawal.Pieces.IWithdrawalPiecesSync
  {
    public Task<Domain.Withdrawal.Pieces.PiecesSyncResult> Sync(Guid walletId, string userId,
      IReadOnlyCollection<string> intentIds, bool fresh, CancellationToken ct = default, bool exhaustive = false) =>
      Task.FromResult(new Domain.Withdrawal.Pieces.PiecesSyncResult
      {
        SyncedAt = DateTime.UtcNow, Verified = true,
        Facts = new Dictionary<string, GatewayIntentFact> { [fact.IntentId] = fact },
      });
  }

  private async Task<Guid> NewWallet()
  {
    await using var db = postgres.Context();
    var wallet = Guid.NewGuid();
    var user = $"live-{wallet:N}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData { Id = wallet, UserId = user });
    await db.SaveChangesAsync();
    return wallet;
  }

  private async Task<Guid> NewBooking(Guid wallet)
  {
    await using var db = postgres.Context();
    var user = await db.Wallets.Where(w => w.Id == wallet).Select(w => w.UserId).SingleAsync();
    var anchor = Guid.NewGuid();
    // Zero-value anchor satisfies the booking -> ledger FK before exercising
    // BookStart with an existing booking identity; it changes no balances.
    db.Transactions.Add(new TransactionData
    {
      Id = anchor, WalletId = wallet, CreatedAt = DateTime.UtcNow,
      Name = "Synthetic booking anchor", Description = "Synthetic booking anchor",
      TransactionType = (short)TransactionType.Transfer,
      From = Accounts.BunnyBooker.DisplayName, To = Accounts.Usable.DisplayName,
    });
    var id = Guid.NewGuid();
    db.Bookings.Add(new BookingData
    {
      Id = id, UserId = user, TransactionId = anchor, CreatedAt = DateTime.UtcNow,
      Date = new(2026, 1, 1), Time = new(5, 0),
      Passenger = new() { FullName = "Synthetic", PassportNumber = "synthetic", Gender = 0, PassportExpiry = new(2030, 1, 1) },
    });
    await db.SaveChangesAsync();
    return id;
  }

  private async Task<WalletLotData[]> Lots(Guid wallet)
  {
    await using var db = postgres.Context();
    return await db.WalletLots.AsNoTracking().Where(l => l.WalletId == wallet)
      .OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).ToArrayAsync();
  }

  private async Task AssertInvariant(Guid wallet)
  {
    await using var db = postgres.Context();
    var row = await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == wallet);
    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == wallet).ToArrayAsync();
    row.PiecesBroken.Should().BeFalse();
    lots.Sum(l => l.Usable).Should().Be(row.Usable);
    lots.Sum(l => l.BookingReserve).Should().Be(row.BookingReserve);
    lots.Sum(l => l.WithdrawReserve).Should().Be(row.WithdrawReserve);
    lots.Select(l => l.Id).Should().OnlyHaveUniqueItems();
    lots.Should().OnlyContain(l => l.Original >= 0 && l.Usable >= 0 && l.BookingReserve >= 0 && l.WithdrawReserve >= 0);
  }

  private async Task AssertMovementLots(Guid transaction, Guid[] expected)
  {
    await using var db = postgres.Context();
    var ids = await db.LotMovements.Where(m => m.TransactionId == transaction).Select(m => m.LotId).ToArrayAsync();
    ids.Should().BeEquivalentTo(expected);
  }

  private async Task AssertLedgerLinks(TransactionRecord ledger, Guid booking, Guid reverses)
  {
    await using var db = postgres.Context();
    var row = await db.Transactions.SingleAsync(t => t.Id == ledger.Id);
    row.BookingId.Should().Be(booking);
    row.ReversesTransactionId.Should().Be(reverses);
  }

  private static bool IsSerializationFailure(Exception error) =>
    error is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure }
    || error.InnerException != null && IsSerializationFailure(error.InnerException);

  private async Task SeedHistory(IEnumerable<LedgerReplayTests.Ledger> histories)
  {
    await using var db = postgres.Context();
    foreach (var ledger in histories)
    {
      var user = $"synthetic-live-{ledger.WalletId:N}";
      db.Users.Add(new UserData { Id = user, Username = user });
      db.Wallets.Add(new WalletData
      {
        Id = ledger.WalletId, UserId = user, Usable = ledger.Balance.Usable,
        BookingReserve = ledger.Balance.BookingReserve, WithdrawReserve = ledger.Balance.WithdrawReserve,
      });
      foreach (var payment in ledger.Payments)
        db.Payments.Add(Payment(ledger.WalletId, payment.Key, payment.Value.Source, ledger.Rows[0].CreatedAt));
      foreach (var row in ledger.Rows)
        db.Transactions.Add(new TransactionData
        {
          Id = row.Id, WalletId = ledger.WalletId, CreatedAt = row.CreatedAt,
          Amount = row.Amount, Name = $"Synthetic {row.Type}", Description = row.Description,
          TransactionType = (short)row.Type, From = row.From, To = row.To, PaymentId = row.PaymentId,
          ReversesTransactionId = row.ReversesTransactionId, WithdrawalId = row.WithdrawalId,
        });
    }
    await db.SaveChangesAsync();
  }

  private static PaymentData Payment(Guid wallet, Guid id, LotSource source, DateTime at) => new()
  {
    Id = id, WalletId = wallet, CreatedAt = at, LastUpdated = at,
    ExternalReference = $"synthetic-{id:N}", Gateway = "synthetic", Currency = "SGD",
    Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0,
    Method = source == LotSource.Card ? "googlepay" : source == LotSource.PayNow ? "pay_now" : "unknown",
    AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
  };

  private static LedgerReplayTests.Ledger SyntheticHistory(int seed, Random random)
  {
    // Reuse Z3's deterministic ledger generator and production-shaped history:
    // exhausted older deposits, 83/15/2% one/two/three current deposits,
    // mixed funding, fees, promo, bookings and withdrawal outcomes.
    var f = new LedgerReplayTests.Ledger(seed);
    for (var old = 0; old < random.Next(0, 5); old++)
    {
      f.Deposit(5, old % 2 == 0 ? "googlepay" : "pay_now");
      f.Add(TransactionType.BookingRequest, 5, $"old-{old}");
      f.Add(TransactionType.BookingComplete, 5, $"old-{old}");
    }
    var distribution = random.Next(100);
    var deposits = distribution < 83 ? 1 : distribution < 98 ? 2 : 3;
    string[] methods = ["card", "pay_now", "googlepay", "airi", "unknown"];
    for (var d = 0; d < deposits; d++) f.Deposit(random.Next(10, 31), methods[random.Next(methods.Length)]);
    f.Add(TransactionType.DepositFee, 0.2m);
    if (seed % 4 == 0) f.Add(TransactionType.Promotional, 0.7m);
    if (seed % 3 == 0) f.Add(TransactionType.Transfer, 1, inflow: true);
    if (seed % 5 == 0) f.Add(TransactionType.Transfer, 0.5m);
    f.Add(TransactionType.PriorityFee, 0.4m, "active");
    f.Add(TransactionType.BookingRequest, 3, "active");
    var outcome = seed % 5;
    f.Add(outcome switch
    {
      0 => TransactionType.BookingRefund, 1 => TransactionType.BookingCancel,
      2 => TransactionType.BookingDuplicate, _ => TransactionType.BookingComplete,
    }, 3, "active");
    if (outcome < 3) f.Add(TransactionType.PriorityFee, 0.4m, "active", inflow: true);
    if (outcome == 4) f.Add(TransactionType.BookingTerminated, 1.8m, "active");
    f.Add(TransactionType.WithdrawRequest, 2);
    switch (seed % 4)
    {
      case 0: f.Add(TransactionType.WithdrawComplete, 1.92m); f.Add(TransactionType.WithdrawFee, 0.08m); break;
      case 1: f.Add(TransactionType.WithdrawRejected, 2); break;
      case 2: f.Add(TransactionType.WithdrawCancelled, 2); break;
    }
    if (seed % 7 == 0) f.Add(TransactionType.BookingRequest, 0.5m, "pending");
    return f;
  }
}

public sealed class WalletPiecesLivePostgres : IAsyncLifetime
{
  private readonly string? bin = Environment.GetEnvironmentVariable("ZINC_TEST_POSTGRES_BIN");
  private readonly string root = Path.Combine(Path.GetTempPath(), $"zinc-live-{Guid.NewGuid():N}");
  private bool started;
  // pg_ctl start was attempted: even a failed or timed-out start may have left its own postmaster running
  private bool startAttempted;

  public MainDbContext Context() => Context(NullLoggerFactory.Instance);

  public MainDbContext Context(Microsoft.Extensions.Logging.ILoggerFactory loggerFactory) =>
    new(new LocalOptions(root), loggerFactory);

  public async Task InitializeAsync()
  {
    if (bin == null) return;
    Directory.CreateDirectory(root);
    try
    {
      await Run("initdb", "-D", Path.Combine(root, "data"), "-U", "live_test", "-A", "trust", "--no-locale", "--encoding=UTF8");
      startAttempted = true;
      await Run("pg_ctl", "-D", Path.Combine(root, "data"), "-l", Path.Combine(root, "postgres.log"),
        "-o", $"-h '' -k {root}", "-w", "start");
      started = true;
      await using var db = Context();
      await db.Database.MigrateAsync();
    }
    catch
    {
      await DisposeAsync();
      throw;
    }
  }

  public async Task DisposeAsync()
  {
    NpgsqlConnection.ClearAllPools();
    if (started)
    {
      await Run("pg_ctl", "-D", Path.Combine(root, "data"), "-m", "immediate", "-w", "stop");
      started = false;
    }
    else if (startAttempted)
    {
      // a start that failed or timed out: stop whatever postmaster it left on OUR data dir (by its own data dir, never by name)
      // before the directory is deleted; "no server running" is the normal answer here, so the result is not checked
      try
      {
        await RunTool("pg_ctl", false, ["-D", Path.Combine(root, "data"), "-m", "immediate", "-w", "stop"]);
      }
      catch (Exception) { }
    }
    startAttempted = false;
    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
  }

  private Task Run(string command, params string[] args) => RunTool(command, true, args);

  private async Task RunTool(string command, bool expectSuccess, string[] args)
  {
    var start = new ProcessStartInfo(Path.Combine(bin!, command))
    {
      RedirectStandardOutput = true, RedirectStandardError = true,
    };
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    // a bound only against a hung postgres tool: initdb / pg_ctl take a minute on a loaded runner, so it is NOT a speed check
    try
    {
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
    }
    catch (TimeoutException)
    {
      // the tool hung: stop the process tree THIS fixture started (by its own handle, never by name), wait for it to go and
      // drain its streams, then report
      try
      {
        process.Kill(entireProcessTree: true);
      }
      catch (InvalidOperationException) { } // it exited meanwhile
      await process.WaitForExitAsync();
      throw new TimeoutException($"{command} hung for 5 minutes and was stopped. {await output}{await error}");
    }
    if (expectSuccess)
      process.ExitCode.Should().Be(0, await output + await error);
    else
      await Task.WhenAll(output, error);
  }

  private sealed class LocalOptions(string socket) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue { get; } = new()
    {
      [MainDbContext.Key] = new() { Host = socket, Port = 5432, Database = "postgres", User = "live_test" },
    };
    public Dictionary<string, DatabaseOption> Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }
}
