using App.Modules.Costs.Data;
using App.Modules.Discounts.Data;
using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain;
using Domain.Audit;
using Domain.Cost;
using Domain.Discount;
using Domain.Exceptions;
using Domain.Timings;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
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

  // Reconstruct the owner's staging pricing in the isolated DB. Percentage discounts all
  // apply to the S$10 subtotal, rather than to the result of the previous discount.
  // Target every row to this synthetic user so other scenarios cannot inherit it.
  private async Task<(Guid Discount, decimal Price)> DiscountedTrip(Rig rig, bool includeFriendDiscounts = true)
  {
    await using var db = pg.Context();
    var costs = new CostRepository(db, NullLogger<CostRepository>.Instance);
    (await costs.Create(new CostRecord { Cost = 10m })).IsSuccess().Should().BeTrue();
    var discounts = new DiscountRepository(db, NullLogger<DiscountRepository>.Instance);
    var target = new DiscountTarget
    {
      MatchMode = DiscountMatchMode.All,
      Matches = [new DiscountMatch { Type = DiscountMatchType.UserId, Value = rig.User }],
    };
    var testDiscount = Guid.Empty;
    var records = new[]
    {
      ("Old Friend", DiscountType.Flat, 1m), ("New Friend", DiscountType.Flat, 0.50m),
      ("Premium", DiscountType.Percentage, 0.01m), ("Test2", DiscountType.Percentage, 0.64m),
    }.Where(d => includeFriendDiscounts || d.Item2 == DiscountType.Percentage).ToArray();
    foreach (var (name, type, amount) in records)
    {
      var added = await discounts.Create(new DiscountRecord { Name = name, Description = "test", Type = type, Amount = amount }, target);
      added.IsSuccess().Should().BeTrue();
      if (name == "Test2") testDiscount = added.Get().Id;
    }
    var service = new CostService(costs, new CostPolicyRepository(db, NullLogger<CostPolicyRepository>.Instance),
      discounts, new DiscountMatcher(NullLogger<DiscountMatcher>.Instance), new DiscountCalculator(), NullLogger<CostService>.Instance);
    var price = await service.Materialize(rig.User, [], new BookingCostSpec
    {
      // A future midday slot keeps this regression useful after the manual trip's date.
      Date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)), Time = new TimeOnly(12, 30), Direction = TrainDirection.WToJ,
    });
    price.IsSuccess().Should().BeTrue();
    var cost = price.Get();
    (cost.Cost, cost.Subtotal, cost.Final).Should().Be((10m, 10m, includeFriendDiscounts ? 2m : 3.50m));
    cost.Discounts.Select(d => (d.Name, d.Type, d.Amount)).Should().BeEquivalentTo(records);
    return (testDiscount, cost.Final);
  }

  private static void Totals(WithdrawalQuote quote, decimal gross, decimal fee, decimal net)
  {
    (quote.TotalGross, quote.TotalFee, quote.TotalNet).Should().Be((gross, fee, net));
    quote.CardLegs.Should().OnlyContain(l => l.Net >= 1m, "every card refund in the revised scripts is at least S$1");
  }

  [LocalPostgresFact]
  public async Task Owner_continue_from_9_card_5_Google_Pay_2_PayNow_2_book_3_50_cancel_returns_8_64_with_old_25_still_held()
  {
    var rig = await FourPercentRig();
    // Historical money is already on its way out, unrelated to the owner's current S$9.
    // Leave it in flight throughout, proving it never becomes spendable or joins a new quote.
    await rig.PayNow(25m);
    var old = await rig.CreateSource(PayNow, 25m);
    await rig.ApproveOk(old.Id);
    rig.Gateway.PayoutCalls.Should().HaveCount(1);

    // The three payments already succeeded before the continuation script starts.
    var a = await rig.Card(5m, fingerprint: "fp_card_a");
    var b = await rig.Card(2m, method: "googlepay", last4: "2267", fingerprint: "tok_gpay_1");
    var p = await rig.PayNow(2m);
    await Balance(rig, 9m, 25m, 0m, "tab 1: current Balance excludes the old S$25");
    await Choices(rig, 7m, 2m, [(CardA, 5m), (GPayVisa, 2m)], "tab 1: current funding only");

    // The owner's live quote only applies Premium and Test2, not Old/New Friend.
    var (discount, price) = await DiscountedTrip(rig, includeFriendDiscounts: false);
    price.Should().Be(3.50m, "tab 2: S$10 minus 1% Premium minus 64% Test2");
    await Balance(rig, 9m, 25m, 0m, "tab 2: creating the discount changes no wallet money");
    var booking = await Book(rig, price);
    await Balance(rig, 5.50m, 25m, 3.50m, "tab 3: book S$3.50 from the oldest usable card lot");
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[a.Lot].BookingReserve).Should().Be((1.50m, 3.50m));
    (lots[b.Lot].Usable, lots[b.Lot].BookingReserve).Should().Be((2m, 0m));
    (lots[p.Lot].Usable, lots[p.Lot].BookingReserve).Should().Be((2m, 0m));
    await Choices(rig, 3.50m, 2m, [(CardA, 1.50m), (GPayVisa, 2m)], "tab 4: PayNow offers exactly S$2");

    var payQuote = await Quote(rig, PayNow, 2m);
    Totals(payQuote, 2m, 0.08m, 1.92m);
    payQuote.CardLegs.Should().BeEmpty();
    (payQuote.PayNowLeg!.Gross, payQuote.PayNowLeg.Fee, payQuote.PayNowLeg.Net).Should().Be((2m, 0.08m, 1.92m));
    payQuote.PayNowLeg.Parts.Select(x => (x.LotId, x.Amount)).Should().Equal((p.Lot, 2m));
    var pay = await rig.CreateSource(PayNow, 2m);
    await Balance(rig, 3.50m, 27m, 3.50m, "tab 4: PayNow requested");
    await rig.ApproveOk(pay.Id);
    rig.Gateway.PayoutCalls.Skip(1).Should().ContainSingle().Which.Amount.Should().Be(1.92m, "tab 5: only the new PayNow payout");
    rig.Gateway.RefundCalls.Should().BeEmpty();
    await Balance(rig, 3.50m, 27m, 3.50m, "tab 5: new payout in flight");
    await rig.Settle(pay.Id, 1);
    (await rig.Read(pay.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 3.50m, 25m, 3.50m, "tab 5: new PayNow paid, historical withdrawal still held");

    await CancelBooking(rig, booking);
    await Balance(rig, 7m, 25m, 0m, "tab 6: booking money restored to card A");
    lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[b.Lot].Usable, lots[p.Lot].Usable).Should().Be((5m, 2m, 0m));
    await Choices(rig, 7m, 0m, [(CardA, 5m), (GPayVisa, 2m)], "tab 7: withdraw the whole current card balance");
    var cardQuote = await Quote(rig, BackToCard, 7m);
    Totals(cardQuote, 7m, 0.28m, 6.72m);
    cardQuote.PayNowLeg.Should().BeNull();
    cardQuote.CardLegs.Select(l => (l.PaymentId, l.Via, l.Gross, l.Fee, l.Net)).Should().Equal(
      (a.Payment, (string?)null, 5m, 0m, 5m), (b.Payment, "googlepay", 2m, 0.28m, 1.72m));
    var cards = await rig.CreateSource(BackToCard, 7m);
    await Balance(rig, 0m, 32m, 0m, "tab 7: current Balance is zero");
    await rig.ApproveOk(cards.Id);
    var read = await rig.Read(cards.Id);
    read.Legs.Select(l => l.Net).Should().Equal([5m, 1.72m], "tab 8: two customer card refunds");
    read.Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Processing);
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal((a.Intent!, 5m), (b.Intent!, 1.72m));
    await Balance(rig, 0m, 32m, 0m, "tab 8: new card refunds can stay in flight");

    await using (var db = pg.Context())
    {
      var repo = new DiscountRepository(db, NullLogger<DiscountRepository>.Instance);
      (await repo.Delete(discount)).Get().Should().NotBeNull();
      (await repo.Get(discount)).Get().Should().BeNull("tab 9: Test2 is gone");
    }
    await Balance(rig, 0m, 32m, 0m, "tab 9: end of the continuation script");
    await rig.Settle(cards.Id, 1);
    await rig.Settle(cards.Id, 2);
    await Balance(rig, 0m, 25m, 0m, "eventually only the unrelated old withdrawal remains held");
    (await rig.Read(old.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
    (await Ledger(rig.Wallet)).Should().Be((8.64m, 0.36m, 2, 2), "newly settled money only");
    (rig.Gateway.RefundCalls.Sum(x => x.Amount) + rig.Gateway.PayoutCalls.Skip(1).Sum(x => x.Amount)).Should().Be(8.64m);
  }

  [LocalPostgresFact]
  public async Task Owner_complex_tab_card_5_Google_Pay_5_PayNow_1_discounted_book_2_cancel_returns_10_56_for_0_44_fees()
  {
    var rig = await FourPercentRig();
    await Balance(rig, 0m, 0m, 0m, "tab 1: empty wallet");
    var (discount, price) = await DiscountedTrip(rig);
    var a = await rig.Card(5m, fingerprint: "fp_card_a");
    await Balance(rig, 5m, 0m, 0m, "tab 3: card A");
    var b = await rig.Card(5m, method: "googlepay", last4: "2267", fingerprint: "tok_gpay_1");
    await Balance(rig, 10m, 0m, 0m, "tab 4: Google Pay");
    var p = await rig.PayNow(1m);
    await Balance(rig, 11m, 0m, 0m, "tab 5: PayNow");
    await Choices(rig, 10m, 1m, [(CardA, 5m), (GPayVisa, 5m)], "tab 5: choices");

    var booking = await Book(rig, price);
    await Balance(rig, 9m, 0m, 2m, "tab 6: discounted booking");
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[a.Lot].BookingReserve).Should().Be((3m, 2m));
    (lots[b.Lot].Usable, lots[b.Lot].BookingReserve).Should().Be((5m, 0m));
    (lots[p.Lot].Usable, lots[p.Lot].BookingReserve).Should().Be((1m, 0m));
    await Choices(rig, 8m, 1m, [(CardA, 3m), (GPayVisa, 5m)], "tab 7: PayNow choice is still just S$1");
    var payQuote = await Quote(rig, PayNow, 1m);
    Totals(payQuote, 1m, 0.04m, 0.96m);
    payQuote.CardLegs.Should().BeEmpty();
    (payQuote.PayNowLeg!.Gross, payQuote.PayNowLeg.Fee, payQuote.PayNowLeg.Net).Should().Be((1m, 0.04m, 0.96m));
    payQuote.PayNowLeg.Parts.Select(x => (x.LotId, x.Amount)).Should().Equal((p.Lot, 1m));
    var pay = await rig.CreateSource(PayNow, 1m);
    await Balance(rig, 8m, 1m, 2m, "tab 7: PayNow requested");
    await rig.ApproveOk(pay.Id);
    await Balance(rig, 8m, 1m, 2m, "tab 8: approved, in flight");
    rig.Gateway.PayoutCalls.Should().ContainSingle().Which.Amount.Should().Be(0.96m);
    await rig.Settle(pay.Id, 1);
    (await rig.Read(pay.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 8m, 0m, 2m, "tab 8: paid");

    await CancelBooking(rig, booking);
    await Balance(rig, 10m, 0m, 0m, "tab 9: cancellation restores the original card lot");
    lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[b.Lot].Usable, lots[p.Lot].Usable).Should().Be((5m, 5m, 0m));
    await Choices(rig, 10m, 0m, [(CardA, 5m), (GPayVisa, 5m)], "tab 10: withdraw the whole card balance");
    var cardQuote = await Quote(rig, BackToCard, 10m);
    Totals(cardQuote, 10m, 0.40m, 9.60m);
    cardQuote.PayNowLeg.Should().BeNull();
    cardQuote.CardLegs.Select(l => (l.PaymentId, l.Via, l.Gross, l.Fee, l.Net)).Should().Equal(
      (a.Payment, (string?)null, 5m, 0m, 5m), (b.Payment, "googlepay", 5m, 0.40m, 4.60m));
    var cards = await rig.CreateSource(BackToCard, 10m);
    await Balance(rig, 0m, 10m, 0m, "tab 10: wallet Balance is zero");
    await rig.ApproveOk(cards.Id);
    var read = await rig.Read(cards.Id);
    read.Legs.Select(l => l.Net).Should().Equal([5m, 4.60m], "tab 11: two customer card refund lines");
    read.Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Processing);
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal((a.Intent!, 5m), (b.Intent!, 4.60m));
    await Balance(rig, 0m, 10m, 0m, "tab 11: refunds remain in flight");

    await using (var db = pg.Context())
    {
      var repo = new DiscountRepository(db, NullLogger<DiscountRepository>.Instance);
      (await repo.Delete(discount)).Get().Should().NotBeNull();
      (await repo.Get(discount)).Get().Should().BeNull("tab 12: Test2 is gone");
    }
    await rig.Settle(cards.Id, 1);
    await rig.Settle(cards.Id, 2);
    await Balance(rig, 0m, 0m, 0m, "eventually all refunds settle");
    (await Ledger(rig.Wallet)).Should().Be((10.56m, 0.44m, 2, 2));
    (rig.Gateway.RefundCalls.Sum(x => x.Amount) + rig.Gateway.PayoutCalls.Sum(x => x.Amount)).Should().Be(10.56m);
  }

  [LocalPostgresFact]
  public async Task Owner_step_by_step_tab_card_5_Google_Pay_5_split_8_cancel_reject_PayNow_1_final_2_returns_10_56()
  {
    var rig = await FourPercentRig();
    await Balance(rig, 0m, 0m, 0m, "tab 1: empty wallet");
    var a = await rig.Card(5m, fingerprint: "fp_card_a");
    await Balance(rig, 5m, 0m, 0m, "tab 2: card A");
    var b = await rig.Card(5m, method: "googlepay", last4: "2267", fingerprint: "tok_gpay_1");
    await Balance(rig, 10m, 0m, 0m, "tab 3: Google Pay");
    await Choices(rig, 10m, 0m, [(CardA, 5m), (GPayVisa, 5m)], "tab 4: two choices, PayNow zero");
    var splitQuote = await Quote(rig, BackToCard, 8m);
    Totals(splitQuote, 8m, 0.32m, 7.68m);
    splitQuote.PayNowLeg.Should().BeNull();
    splitQuote.CardLegs.Select(l => (l.PaymentId, l.Via, l.Gross, l.Fee, l.Net)).Should().Equal(
      (a.Payment, (string?)null, 5m, 0m, 5m), (b.Payment, "googlepay", 3m, 0.32m, 2.68m));
    var split = await rig.CreateSource(BackToCard, 8m);
    await Balance(rig, 2m, 8m, 0m, "tab 4: split requested");
    await rig.ApproveOk(split.Id);
    var read = await rig.Read(split.Id);
    read.Legs.Select(l => l.Net).Should().Equal([5m, 2.68m], "tab 5: two customer card refund lines");
    read.Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Processing);
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal((a.Intent!, 5m), (b.Intent!, 2.68m));
    await Balance(rig, 2m, 8m, 0m, "tab 5: carry on while the refunds are in flight");

    // Do NOT settle the first withdrawal: this is what the owner really sees on staging.
    await Choices(rig, 2m, 0m, [(GPayVisa, 2m)], "tab 6: remainder can still be withdrawn");
    var remainderQuote = await Quote(rig, BackToCard, 2m);
    Totals(remainderQuote, 2m, 0.08m, 1.92m);
    remainderQuote.PayNowLeg.Should().BeNull();
    remainderQuote.CardLegs.Select(l => (l.PaymentId, l.Via, l.Gross, l.Fee, l.Net)).Should().Equal((b.Payment, "googlepay", 2m, 0.08m, 1.92m));
    var cancel = await rig.CreateSource(BackToCard, 2m);
    await Balance(rig, 0m, 10m, 0m, "tab 6: request reserves the S$2");
    (await rig.Do(s => s.Cancel(cancel.Id, rig.User, "test"))).Status.Status.Should().Be(WithdrawStatus.Cancel);
    await Balance(rig, 2m, 8m, 0m, "tab 6: cancellation returns S$2 without a fee");
    await Choices(rig, 2m, 0m, [(GPayVisa, 2m)], "tab 7: same remainder restored");
    Totals(await Quote(rig, BackToCard, 2m), 2m, 0.08m, 1.92m);
    var reject = await rig.CreateSource(BackToCard, 2m);
    await Balance(rig, 0m, 10m, 0m, "tab 7: request reserves the S$2 again");
    (await rig.Do(s => s.Reject(reject.Id, rig.User, "test"))).Status.Status.Should().Be(WithdrawStatus.Rejected);
    await Balance(rig, 2m, 8m, 0m, "tab 7: rejection returns S$2 without a fee");
    rig.Gateway.RefundCalls.Should().HaveCount(2, "cancel and reject send no refund");
    (await Ledger(rig.Wallet)).Should().Be((0m, 0m, 0, 0), "no fees are booked until settlement");

    var p = await rig.PayNow(1m);
    await Balance(rig, 3m, 8m, 0m, "tab 8: PayNow top-up");
    await Choices(rig, 2m, 1m, [(GPayVisa, 2m)], "tab 9: PayNow choice is exactly S$1");
    var payQuote = await Quote(rig, PayNow, 1m);
    Totals(payQuote, 1m, 0.04m, 0.96m);
    payQuote.CardLegs.Should().BeEmpty();
    (payQuote.PayNowLeg!.Gross, payQuote.PayNowLeg.Fee, payQuote.PayNowLeg.Net).Should().Be((1m, 0.04m, 0.96m));
    payQuote.PayNowLeg.Parts.Select(x => (x.LotId, x.Amount)).Should().Equal((p.Lot, 1m));
    var pay = await rig.CreateSource(PayNow, 1m);
    await Balance(rig, 2m, 9m, 0m, "tab 9: PayNow requested");
    await rig.ApproveOk(pay.Id);
    rig.Gateway.PayoutCalls.Should().ContainSingle().Which.Amount.Should().Be(0.96m);
    await rig.Settle(pay.Id, 1);
    (await rig.Read(pay.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 2m, 8m, 0m, "tab 10: PayNow paid");

    await Choices(rig, 2m, 0m, [(GPayVisa, 2m)], "tab 11: last S$2 remains Google Pay money");
    var lastQuote = await Quote(rig, BackToCard, 2m);
    Totals(lastQuote, 2m, 0.08m, 1.92m);
    lastQuote.CardLegs.Select(l => (l.PaymentId, l.Via, l.Gross, l.Fee, l.Net)).Should().Equal((b.Payment, "googlepay", 2m, 0.08m, 1.92m));
    var last = await rig.CreateSource(BackToCard, 2m);
    await Balance(rig, 0m, 10m, 0m, "tab 11: wallet Balance is zero");
    await rig.ApproveOk(last.Id);
    read = await rig.Read(last.Id);
    read.Legs.Should().ContainSingle().Which.Net.Should().Be(1.92m, "tab 12: one customer card refund line");
    read.Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Processing);
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal((a.Intent!, 5m), (b.Intent!, 2.68m), (b.Intent!, 1.92m));
    await Balance(rig, 0m, 10m, 0m, "tab 12: card refunds still in flight");
    await using (var db = pg.Context())
    {
      var audit = await db.AdminAuditEvents.Where(e => e.WalletId == rig.Wallet).ToListAsync();
      audit.Where(e => e.Type == AdminAuditTypes.WithdrawalApprove).Should().HaveCount(3, "tab 13: three approvals");
      audit.Where(e => e.Type == AdminAuditTypes.WithdrawalReject).Should().ContainSingle();
      audit.Should().OnlyContain(e => e.OccurredAt != default, "each audit event has a time");
    }
    await rig.Settle(split.Id, 1);
    await rig.Settle(split.Id, 2);
    await rig.Settle(last.Id, 1);
    await Balance(rig, 0m, 0m, 0m, "eventually all refunds settle");
    (await Ledger(rig.Wallet)).Should().Be((10.56m, 0.44m, 3, 3));
    (rig.Gateway.RefundCalls.Sum(x => x.Amount) + rig.Gateway.PayoutCalls.Sum(x => x.Amount)).Should().Be(10.56m);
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
  // pichu/pikachu). Same lessons, every withdrawal >= the S$1 minimum, and only TWO card refunds
  // (each costs a fixed S$0.50 on live Airwallex, so fewer refunds is what makes it cheaper):
  //
  //   1. top up S$1 by plain card A        5. withdraw S$1    (PayNow: "Back to card" holds nothing)
  //   2. top up S$1 by Google Pay (card B) 6. cancel the booking (its S$2 goes back to the SAME pieces)
  //   3. top up S$1 by PayNow              7. withdraw S$2    (Back to card: A 1.00 + B 1.00, the whole rest)
  //   4. book a S$2 trip (oldest first)
  [LocalPostgresFact]
  public async Task Cheap_staging_card_A_1_Google_Pay_1_PayNow_1_book_2_withdraw_1_cancel_withdraw_2_pays_back_2_88_for_0_12_fees()
  {
    var rig = await FourPercentRig();

    // ---- 1-3. three S$1 top-ups, in this order (oldest first matters below)
    var a = await rig.Card(1m, method: "card", brand: "visa", last4: "4242", fingerprint: "fp_card_a");
    await Balance(rig, 1m, 0m, 0m, "1. after card A");
    var b = await rig.Card(1m, method: "googlepay", brand: "visa", last4: "2267", fingerprint: "tok_gpay_1");
    await Balance(rig, 2m, 0m, 0m, "2. after Google Pay");
    var p = await rig.PayNow(1m);
    await Balance(rig, 3m, 0m, 0m, "3. after PayNow");
    await Choices(rig, backToCard: 2m, payNow: 1m, [(CardA, 1m), (GPayVisa, 1m)], "3. choices");

    // ---- 4. book S$2: oldest money first = all of card A, then all of Google Pay; PayNow untouched
    var booking = await Book(rig, 2m);
    await Balance(rig, 1m, 0m, 2m, "4. after booking");
    var lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[a.Lot].BookingReserve).Should().Be((0m, 1m));
    (lots[b.Lot].Usable, lots[b.Lot].BookingReserve).Should().Be((0m, 1m));
    (lots[p.Lot].Usable, lots[p.Lot].BookingReserve).Should().Be((1m, 0m));
    await Choices(rig, backToCard: 0m, payNow: 1m, [], "4. choices: all card money sits in the booking");

    // ---- 5. withdraw S$1: "Back to card" holds nothing, so the owner picks PayNow (all of it)
    var tooMuch = await rig.TryCreateSource(BackToCard, 1m);
    ((WithdrawalPiecesException)tooMuch.FailureOrDefault()!).Code.Should().Be(PiecesProblem.SourceNotFound, "no card money is free, so there is no card source to pick");
    var q5 = await Quote(rig, PayNow, 1m);
    q5.CardLegs.Should().BeEmpty();
    (q5.PayNowLeg!.Gross, q5.PayNowLeg.Fee, q5.PayNowLeg.Net).Should().Be((1m, 0.04m, 0.96m));
    q5.PayNowLeg.Parts.Select(x => (x.LotId, x.Amount, x.Reason)).Should().Equal((p.Lot, 1m, PieceReason.PayNowDeposit));
    (q5.TotalGross, q5.TotalFee, q5.TotalNet).Should().Be((1m, 0.04m, 0.96m));
    var w5 = await rig.CreateSource(PayNow, 1m);
    await Balance(rig, 0m, 1m, 2m, "5. withdraw 1 created (Held until paid)");
    await rig.ApproveOk(w5.Id);
    rig.Gateway.PayoutCalls.Should().ContainSingle().Which.Amount.Should().Be(0.96m, "PayNow pays out the net");
    rig.Gateway.RefundCalls.Should().BeEmpty();
    await Balance(rig, 0m, 1m, 2m, "5. approved, payout in flight: still Held");
    await rig.Settle(w5.Id, 1);
    (await rig.Read(w5.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 0m, 0m, 2m, "5. PayNow paid");

    // ---- 6. cancel the booking: the S$2 goes back to the SAME pieces it came from, still card money
    await CancelBooking(rig, booking);
    await Balance(rig, 2m, 0m, 0m, "6. after cancel");
    lots = (await kit.Lots(rig.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].Usable, lots[b.Lot].Usable, lots[p.Lot].Usable).Should().Be((1m, 1m, 0m));
    await Choices(rig, backToCard: 2m, payNow: 0m, [(CardA, 1m), (GPayVisa, 1m)], "6. choices");

    // ---- 7. withdraw S$2 "Back to card" (the whole rest): card A first (oldest) 1.00, then Google
    // Pay 1.00; the 4% fee (0.08) comes off the newest leg (Google Pay), so card A gets its full 1.00
    var q2 = await Quote(rig, BackToCard, 2m);
    q2.PayNowLeg.Should().BeNull();
    q2.CardLegs.Select(l => (l.PaymentId, l.Via, l.Gross, l.Fee, l.Net)).Should().Equal(
      (a.Payment, (string?)null, 1m, 0m, 1m), (b.Payment, "googlepay", 1m, 0.08m, 0.92m));
    (q2.TotalGross, q2.TotalFee, q2.TotalNet).Should().Be((2m, 0.08m, 1.92m));
    var w2 = await rig.CreateSource(BackToCard, 2m);
    await Balance(rig, 0m, 2m, 0m, "7. withdraw 2 created");
    await rig.ApproveOk(w2.Id);
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal(
      [(a.Intent!, 1m), (b.Intent!, 0.92m)], "each card leg refunds its OWN payment");
    await Balance(rig, 0m, 2m, 0m, "7. approved, refunds in flight: still Held");
    await rig.Settle(w2.Id, 1);
    await Balance(rig, 0m, 2m, 0m, "7. one refund settled: Held until both are");
    await rig.Settle(w2.Id, 2);
    (await rig.Read(w2.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await Balance(rig, 0m, 0m, 0m, "7. done: wallet empty");

    // ---- totals: S$3 in; S$2.88 back to the customer, S$0.12 withdrawal fees kept; 2 card refunds
    rig.Gateway.PayoutCalls.Sum(x => x.Amount).Should().Be(0.96m);
    rig.Gateway.RefundCalls.Should().HaveCount(2, "two card refunds: each costs a fixed gateway fee on live Airwallex");
    rig.Gateway.RefundCalls.Where(r => r.PaymentIntentId == a.Intent).Sum(r => r.Amount).Should().Be(1.00m);
    rig.Gateway.RefundCalls.Where(r => r.PaymentIntentId == b.Intent).Sum(r => r.Amount).Should().Be(0.92m);
    var (net, fee, completes, fees) = await Ledger(rig.Wallet);
    (net, fee, completes, fees).Should().Be((2.88m, 0.12m, 2, 2));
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
