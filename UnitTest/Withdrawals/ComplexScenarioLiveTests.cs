using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The owner's "complex test" (2026-12-20), end to end on real Postgres through the real
// repositories and services, with the fee read from a real "Fees" row (4%, the live staging
// withdrawal fee) and only the Airwallex gateway faked. Opt-in with ZINC_TEST_POSTGRES_BIN.
//
//   1. top up S$5 by plain card A        5. withdraw S$5    (PayNow: the only source that holds 5)
//   2. top up S$5 by Google Pay (card B) 6. cancel the booking (its S$8 goes back to the SAME pieces)
//   3. top up S$5 by PayNow              7. withdraw S$8    (Back to card: A 5.00 + B 3.00)
//   4. book a S$8 trip (oldest first)    8. withdraw S$2    (Back to card: the rest of B)
//
// Every step asserts what the customer sees: Usable / Held (withdraw reserve) / In bookings
// (booking reserve), the "Back to card" and PayNow amounts, each leg (which payment, gross, fee,
// net), and every gateway call (which intent is refunded how much, what PayNow pays out).
public class ComplexScenarioLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private const string BackToCard = WithdrawalSources.AllCardsKey;
  private const string PayNow = WithdrawalSource.PayNowKey;
  private const string CardA = "card:fp_card_a";
  private const string GPayVisa = "wallet:googlepay:visa";

  private async Task<Rig> FourPercentRig()
  {
    await using (var db = pg.Context())
    {
      var added = await new FeeRepository(db, NullLogger<FeeRepository>.Instance)
        .Add(FeeType.Withdrawal, 4m, 0m, null, DateTime.UtcNow.AddMinutes(-1));
      added.IsSuccess().Should().BeTrue(added.FailureOrDefault()?.ToString());
    }
    var rig = await NewRig();
    rig.FeesFactory = db => new FeeRepository(db, NullLogger<FeeRepository>.Instance);
    return rig;
  }

  // Usable / Held / In bookings, then the pieces equal the wallet
  private async Task Balance(Rig rig, decimal usable, decimal held, decimal inBookings, string step)
  {
    var w = (await kit.Books(rig.Wallet)).Wallet;
    (w.Usable, w.WithdrawReserve, w.BookingReserve).Should().Be((usable, held, inBookings), step);
    await kit.AssertInvariant(rig.Wallet);
  }

  // what the two withdraw choices offer, and the per-card boxes under them
  private static async Task Choices(Rig rig, decimal backToCard, decimal payNow, (string Key, decimal Available)[] cards, string step)
  {
    var view = await rig.Sources();
    view.FeeSpec.Should().Be(new FeeSpec { Percentage = 4m, FlatAmount = 0m, Cap = null }, step);
    view.AllCards!.Available.Should().Be(backToCard, step);
    view.Sources.Single(s => s.Key == PayNow).Available.Should().Be(payNow, step);
    view.Sources.Where(s => s.Kind == WithdrawalSourceKind.Card).Select(s => (s.Key, s.Available)).Should().Equal(cards, step);
  }

  // the booking flow's own wallet calls (BookingService.Create / Cancel): BookStart takes the
  // money oldest piece first; the cancel reverses that exact request (ReversesTransactionId)
  private async Task<TransactionRecord> Book(Rig rig, decimal cost)
  {
    var ledger = new TransactionRecord
    {
      Name = "Purchased Booking Service", Description = "Synthetic complex scenario booking", Type = TransactionType.BookingRequest,
      Amount = cost, From = Accounts.Usable.DisplayName, To = Accounts.BookingReserve.DisplayName,
    };
    await Move(rig, ledger, (repo, mutation) => repo.BookStart(rig.Wallet, cost, mutation));
    return ledger;
  }

  private async Task CancelBooking(Rig rig, TransactionRecord request)
  {
    var ledger = new TransactionRecord
    {
      Name = "Ticket Booking Cancelled", Description = "Synthetic complex scenario cancel", Type = TransactionType.BookingCancel,
      Amount = request.Amount, From = Accounts.BookingReserve.DisplayName, To = Accounts.Usable.DisplayName,
      ReversesTransactionId = request.Id,
    };
    await Move(rig, ledger, (repo, mutation) => repo.BookEnd(rig.Wallet, request.Amount, 0, mutation));
  }

  private async Task Move(Rig rig, TransactionRecord ledger,
    Func<App.Modules.Wallets.Data.WalletRepository, WalletMutation, Task<Result<WalletPrincipal?>>> op)
  {
    await using var db = pg.Context();
    var done = await kit.Manager.Start<TransactionPrincipal>(async () =>
    {
      var moved = await op(kit.Wallets(db), new WalletMutation(ledger));
      if (moved.IsFailure()) return moved.FailureOrDefault()!;
      return await kit.Txs(db).Create(rig.Wallet, ledger);
    });
    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
  }

  private static async Task<WithdrawalQuote> Quote(Rig rig, string source, decimal amount)
  {
    var (_, pieces, db) = rig.Build();
    await using var _ = db;
    var q = await pieces.QuoteSource(rig.User, source, amount, true);
    q.IsSuccess().Should().BeTrue(q.FailureOrDefault()?.ToString());
    return q.Get();
  }

  [LocalPostgresFact]
  public async Task Card_A_Google_Pay_and_PayNow_book_8_withdraw_5_cancel_withdraw_8_then_2_pays_back_14_40_for_0_60_fees()
  {
    var rig = await FourPercentRig();

    // ---- 1-3. three S$5 top-ups, in this order (oldest first matters below)
    var a = await rig.Card(5m, method: "card", brand: "visa", last4: "4242", fingerprint: "fp_card_a");
    await Balance(rig, 5m, 0m, 0m, "1. after card A");
    var b = await rig.Card(5m, method: "googlepay", brand: "visa", last4: "2267", fingerprint: "tok_gpay_1");
    await Balance(rig, 10m, 0m, 0m, "2. after Google Pay");
    var p = await rig.PayNow(5m);
    await Balance(rig, 15m, 0m, 0m, "3. after PayNow");
    await Choices(rig, backToCard: 10m, payNow: 5m, [(CardA, 5m), (GPayVisa, 5m)], "3. choices");

    // ---- 4. book S$8: oldest money first = all of card A, then S$3 of Google Pay; PayNow untouched
    var booking = await Book(rig, 8m);
    await Balance(rig, 7m, 0m, 8m, "4. after booking");
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[a.Lot].BookingReserve).Should().Be((0m, 5m));
    (lots[b.Lot].Usable, lots[b.Lot].BookingReserve).Should().Be((2m, 3m));
    (lots[p.Lot].Usable, lots[p.Lot].BookingReserve).Should().Be((5m, 0m));
    await Choices(rig, backToCard: 2m, payNow: 5m, [(GPayVisa, 2m)], "4. choices");

    // ---- 5. withdraw S$5: "Back to card" holds only S$2, so the owner picks PayNow (all of it)
    var tooMuch = await rig.TryCreateSource(BackToCard, 5m);
    ((WithdrawalPiecesException)tooMuch.FailureOrDefault()!).Code.Should().Be(PiecesProblem.AmountExceedsAvailable);
    var q5 = await Quote(rig, PayNow, 5m);
    q5.CardLegs.Should().BeEmpty();
    (q5.PayNowLeg!.Gross, q5.PayNowLeg.Fee, q5.PayNowLeg.Net).Should().Be((5m, 0.20m, 4.80m));
    q5.PayNowLeg.Parts.Select(x => (x.LotId, x.Amount, x.Reason)).Should().Equal((p.Lot, 5m, PieceReason.PayNowDeposit));
    (q5.TotalGross, q5.TotalFee, q5.TotalNet).Should().Be((5m, 0.20m, 4.80m));
    var w5 = await rig.CreateSource(PayNow, 5m);
    await Balance(rig, 2m, 5m, 8m, "5. withdraw 5 created (Held until paid)");
    await rig.ApproveOk(w5.Id);
    rig.Gateway.PayoutCalls.Should().ContainSingle().Which.Amount.Should().Be(4.80m, "PayNow pays out the net");
    rig.Gateway.RefundCalls.Should().BeEmpty();
    await Balance(rig, 2m, 5m, 8m, "5. approved, payout in flight: still Held");
    await rig.Settle(w5.Id, 1);
    (await rig.Read(w5.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 2m, 0m, 8m, "5. PayNow paid");
    await Choices(rig, backToCard: 2m, payNow: 0m, [(GPayVisa, 2m)], "5. choices");

    // ---- 6. cancel the booking: the S$8 goes back to the SAME pieces it came from, still card money
    await CancelBooking(rig, booking);
    await Balance(rig, 10m, 0m, 0m, "6. after cancel");
    lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[b.Lot].Usable, lots[p.Lot].Usable).Should().Be((5m, 5m, 0m));
    await Choices(rig, backToCard: 10m, payNow: 0m, [(CardA, 5m), (GPayVisa, 5m)], "6. choices");

    // ---- 7. withdraw S$8 "Back to card": card A first (oldest) 5.00, then Google Pay 3.00; the
    // 4% fee (0.32) comes off the newest leg (Google Pay), so card A gets its full 5.00 back
    var q8 = await Quote(rig, BackToCard, 8m);
    q8.PayNowLeg.Should().BeNull();
    q8.CardLegs.Select(l => (l.PaymentId, l.Via, l.Gross, l.Fee, l.Net)).Should().Equal(
      (a.Payment, (string?)null, 5m, 0m, 5m), (b.Payment, "googlepay", 3m, 0.32m, 2.68m));
    (q8.TotalGross, q8.TotalFee, q8.TotalNet).Should().Be((8m, 0.32m, 7.68m));
    var w8 = await rig.CreateSource(BackToCard, 8m);
    await Balance(rig, 2m, 8m, 0m, "7. withdraw 8 created");
    await rig.ApproveOk(w8.Id);
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal(
      [(a.Intent!, 5m), (b.Intent!, 2.68m)], "each card leg refunds its OWN payment");
    await Balance(rig, 2m, 8m, 0m, "7. approved, refunds in flight: still Held");
    await rig.Settle(w8.Id, 1);
    await Balance(rig, 2m, 8m, 0m, "7. one refund settled: Held until both are");
    await rig.Settle(w8.Id, 2);
    (await rig.Read(w8.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 2m, 0m, 0m, "7. both refunds settled");
    // Google Pay's intent took 5.00 and refunded 2.68: 2.32 room is left for its last S$2
    await Choices(rig, backToCard: 2m, payNow: 0m, [(GPayVisa, 2m)], "7. choices");

    // ---- 8. withdraw S$2 "Back to card": the whole rest (S$2 is above the S$1 minimum anyway)
    var q2 = await Quote(rig, BackToCard, 2m);
    q2.CardLegs.Select(l => (l.PaymentId, l.Gross, l.Fee, l.Net)).Should().Equal((b.Payment, 2m, 0.08m, 1.92m));
    var w2 = await rig.CreateSource(BackToCard, 2m);
    await Balance(rig, 0m, 2m, 0m, "8. withdraw 2 created");
    await rig.ApproveOk(w2.Id);
    rig.Gateway.RefundCalls.Skip(2).Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal((b.Intent!, 1.92m));
    await rig.Settle(w2.Id, 1);
    await Balance(rig, 0m, 0m, 0m, "8. done: wallet empty");

    // ---- totals: S$15 in; S$14.40 back to the customer, S$0.60 withdrawal fees kept
    rig.Gateway.PayoutCalls.Sum(x => x.Amount).Should().Be(4.80m);
    rig.Gateway.RefundCalls.Where(r => r.PaymentIntentId == a.Intent).Sum(r => r.Amount).Should().Be(5.00m);
    rig.Gateway.RefundCalls.Where(r => r.PaymentIntentId == b.Intent).Sum(r => r.Amount).Should().Be(4.60m);
    var (net, fee, completes, fees) = await Ledger(rig.Wallet);
    (net, fee, completes, fees).Should().Be((14.40m, 0.60m, 3, 3));
    (await kit.Lots(rig.Wallet)).Should().OnlyContain(l => l.Usable == 0 && l.WithdrawReserve == 0 && l.BookingReserve == 0);
  }


  // The same complex test at the CHEAP staging amounts (Payment:MinDepositAmount 1.00 on
  // pichu/pikachu, so live tests cost cents). Same shape and same lessons, every withdrawal
  // >= the S$1 minimum:
  //
  //   1. top up S$1 by plain card A        5. withdraw S$2    (PayNow: "Back to card" holds only S$1)
  //   2. top up S$2 by Google Pay (card B) 6. cancel the booking (its S$2 goes back to the SAME pieces)
  //   3. top up S$2 by PayNow              7. withdraw S$2    (Back to card: A 1.00 + B 1.00)
  //   4. book a S$2 trip (oldest first)    8. withdraw S$1    (Back to card: the rest of B)
  [LocalPostgresFact]
  public async Task Cheap_staging_card_A_1_Google_Pay_2_PayNow_2_book_2_withdraw_2_cancel_withdraw_2_then_1_pays_back_4_80_for_0_20_fees()
  {
    var rig = await FourPercentRig();

    // ---- 1-3. top-ups S$1 / S$2 / S$2, in this order (oldest first matters below)
    var a = await rig.Card(1m, method: "card", brand: "visa", last4: "4242", fingerprint: "fp_card_a");
    await Balance(rig, 1m, 0m, 0m, "1. after card A");
    var b = await rig.Card(2m, method: "googlepay", brand: "visa", last4: "2267", fingerprint: "tok_gpay_1");
    await Balance(rig, 3m, 0m, 0m, "2. after Google Pay");
    var p = await rig.PayNow(2m);
    await Balance(rig, 5m, 0m, 0m, "3. after PayNow");
    await Choices(rig, backToCard: 3m, payNow: 2m, [(CardA, 1m), (GPayVisa, 2m)], "3. choices");

    // ---- 4. book S$2: oldest money first = all of card A, then S$1 of Google Pay; PayNow untouched
    var booking = await Book(rig, 2m);
    await Balance(rig, 3m, 0m, 2m, "4. after booking");
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[a.Lot].BookingReserve).Should().Be((0m, 1m));
    (lots[b.Lot].Usable, lots[b.Lot].BookingReserve).Should().Be((1m, 1m));
    (lots[p.Lot].Usable, lots[p.Lot].BookingReserve).Should().Be((2m, 0m));
    await Choices(rig, backToCard: 1m, payNow: 2m, [(GPayVisa, 1m)], "4. choices");

    // ---- 5. withdraw S$2: "Back to card" holds only S$1, so the owner picks PayNow (all of it)
    var tooMuch = await rig.TryCreateSource(BackToCard, 2m);
    ((WithdrawalPiecesException)tooMuch.FailureOrDefault()!).Code.Should().Be(PiecesProblem.AmountExceedsAvailable);
    var q5 = await Quote(rig, PayNow, 2m);
    q5.CardLegs.Should().BeEmpty();
    (q5.PayNowLeg!.Gross, q5.PayNowLeg.Fee, q5.PayNowLeg.Net).Should().Be((2m, 0.08m, 1.92m));
    q5.PayNowLeg.Parts.Select(x => (x.LotId, x.Amount, x.Reason)).Should().Equal((p.Lot, 2m, PieceReason.PayNowDeposit));
    (q5.TotalGross, q5.TotalFee, q5.TotalNet).Should().Be((2m, 0.08m, 1.92m));
    var w5 = await rig.CreateSource(PayNow, 2m);
    await Balance(rig, 1m, 2m, 2m, "5. withdraw 2 created (Held until paid)");
    await rig.ApproveOk(w5.Id);
    rig.Gateway.PayoutCalls.Should().ContainSingle().Which.Amount.Should().Be(1.92m, "PayNow pays out the net");
    rig.Gateway.RefundCalls.Should().BeEmpty();
    await Balance(rig, 1m, 2m, 2m, "5. approved, payout in flight: still Held");
    await rig.Settle(w5.Id, 1);
    (await rig.Read(w5.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 1m, 0m, 2m, "5. PayNow paid");
    await Choices(rig, backToCard: 1m, payNow: 0m, [(GPayVisa, 1m)], "5. choices");

    // ---- 6. cancel the booking: the S$2 goes back to the SAME pieces it came from, still card money
    await CancelBooking(rig, booking);
    await Balance(rig, 3m, 0m, 0m, "6. after cancel");
    lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[b.Lot].Usable, lots[p.Lot].Usable).Should().Be((1m, 2m, 0m));
    await Choices(rig, backToCard: 3m, payNow: 0m, [(CardA, 1m), (GPayVisa, 2m)], "6. choices");

    // ---- 7. withdraw S$2 "Back to card": card A first (oldest) 1.00, then Google Pay 1.00; the
    // 4% fee (0.08) comes off the newest leg (Google Pay), so card A gets its full 1.00 back
    var q2a = await Quote(rig, BackToCard, 2m);
    q2a.PayNowLeg.Should().BeNull();
    q2a.CardLegs.Select(l => (l.PaymentId, l.Via, l.Gross, l.Fee, l.Net)).Should().Equal(
      (a.Payment, (string?)null, 1m, 0m, 1m), (b.Payment, "googlepay", 1m, 0.08m, 0.92m));
    (q2a.TotalGross, q2a.TotalFee, q2a.TotalNet).Should().Be((2m, 0.08m, 1.92m));
    var w2a = await rig.CreateSource(BackToCard, 2m);
    await Balance(rig, 1m, 2m, 0m, "7. withdraw 2 created");
    await rig.ApproveOk(w2a.Id);
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal(
      [(a.Intent!, 1m), (b.Intent!, 0.92m)], "each card leg refunds its OWN payment");
    await Balance(rig, 1m, 2m, 0m, "7. approved, refunds in flight: still Held");
    await rig.Settle(w2a.Id, 1);
    await Balance(rig, 1m, 2m, 0m, "7. one refund settled: Held until both are");
    await rig.Settle(w2a.Id, 2);
    (await rig.Read(w2a.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 1m, 0m, 0m, "7. both refunds settled");
    // Google Pay's intent took 2.00 and refunded 0.92: 1.08 room is left for its last S$1
    await Choices(rig, backToCard: 1m, payNow: 0m, [(GPayVisa, 1m)], "7. choices");

    // ---- 8. withdraw S$1 "Back to card": the whole rest, exactly the S$1 minimum
    var q1 = await Quote(rig, BackToCard, 1m);
    q1.CardLegs.Select(l => (l.PaymentId, l.Gross, l.Fee, l.Net)).Should().Equal((b.Payment, 1m, 0.04m, 0.96m));
    var w1 = await rig.CreateSource(BackToCard, 1m);
    await Balance(rig, 0m, 1m, 0m, "8. withdraw 1 created");
    await rig.ApproveOk(w1.Id);
    rig.Gateway.RefundCalls.Skip(2).Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal((b.Intent!, 0.96m));
    await rig.Settle(w1.Id, 1);
    await Balance(rig, 0m, 0m, 0m, "8. done: wallet empty");

    // ---- totals: S$5 in; S$4.80 back to the customer, S$0.20 withdrawal fees kept
    rig.Gateway.PayoutCalls.Sum(x => x.Amount).Should().Be(1.92m);
    rig.Gateway.RefundCalls.Where(r => r.PaymentIntentId == a.Intent).Sum(r => r.Amount).Should().Be(1.00m);
    rig.Gateway.RefundCalls.Where(r => r.PaymentIntentId == b.Intent).Sum(r => r.Amount).Should().Be(1.88m);
    rig.Gateway.RefundCalls.Should().HaveCount(3, "three card refunds: each costs a fixed gateway fee on live Airwallex");
    var (net, fee, completes, fees) = await Ledger(rig.Wallet);
    (net, fee, completes, fees).Should().Be((4.80m, 0.20m, 3, 3));
    (await kit.Lots(rig.Wallet)).Should().OnlyContain(l => l.Usable == 0 && l.WithdrawReserve == 0 && l.BookingReserve == 0);
  }
  [LocalPostgresFact]
  public async Task Held_does_not_block_the_next_steps_while_card_refunds_are_still_in_flight()
  {
    // on staging an Airwallex card refund can stay ACCEPTED for hours: the owner can carry on
    var rig = await FourPercentRig();
    await rig.Card(5m, method: "card", fingerprint: "fp_card_a");
    await rig.Card(5m, method: "googlepay", last4: "2267", fingerprint: "tok_gpay_1");
    await rig.PayNow(5m);
    var booking = await Book(rig, 8m);

    var w5 = await rig.CreateSource(PayNow, 5m);
    await rig.ApproveOk(w5.Id); // payout not settled yet
    await CancelBooking(rig, booking);
    await Balance(rig, 10m, 5m, 0m, "cancel while the PayNow payout is in flight");

    var w8 = await rig.CreateSource(BackToCard, 8m);
    await rig.ApproveOk(w8.Id); // refunds not settled yet
    await Balance(rig, 2m, 13m, 0m, "two withdrawals in flight");

    // the in-flight 2.68 refund already counts against Google Pay's intent: 2.32 room >= the S$2 left
    await Choices(rig, backToCard: 2m, payNow: 0m, [(GPayVisa, 2m)], "last S$2 while refunds are in flight");
    var w2 = await rig.CreateSource(BackToCard, 2m);
    await rig.ApproveOk(w2.Id);
    await Balance(rig, 0m, 15m, 0m, "everything in flight");

    await rig.Settle(w5.Id, 1);
    await rig.Settle(w8.Id, 1);
    await rig.Settle(w8.Id, 2);
    await rig.Settle(w2.Id, 1);
    await Balance(rig, 0m, 0m, 0m, "all settled");
    var (net, fee, _, _) = await Ledger(rig.Wallet);
    (net, fee).Should().Be((14.40m, 0.60m));
  }

  [LocalPostgresFact]
  public async Task A_partial_withdrawal_under_S1_is_refused_but_a_whole_remainder_under_S1_is_allowed()
  {
    var rig = await FourPercentRig();
    await rig.Card(5m, method: "googlepay", last4: "2267", fingerprint: "tok_gpay_1");
    await rig.CreateSource(BackToCard, 4.50m);

    var partial = await rig.TryCreateSource(BackToCard, 0.40m);
    ((WithdrawalPiecesException)partial.FailureOrDefault()!).Code.Should().Be(PiecesProblem.AmountBelowMinimum);

    var q = await Quote(rig, BackToCard, 0.50m);
    (q.TotalGross, q.TotalFee, q.TotalNet).Should().Be((0.50m, 0.02m, 0.48m));
    await rig.CreateSource(BackToCard, 0.50m);
    await Balance(rig, 0m, 5m, 0m, "both withdrawals held");
  }
}
