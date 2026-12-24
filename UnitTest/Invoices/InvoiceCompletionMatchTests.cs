using Domain.Invoice;
using FluentAssertions;

namespace UnitTest.Invoices;

public class InvoiceCompletionMatchTests
{
  private static readonly Guid Wallet = Guid.NewGuid();
  private static readonly DateTime Noon = new(2026, 11, 20, 4, 0, 0, DateTimeKind.Utc);
  private static readonly DateTime Midnight = InvoiceCutOver.StartUtc(InvoiceCutOver.FirstMonth);

  private static InvoiceUnlinkedTicket Ended(DateTime? bought, DateTime? ended = null) => new()
  {
    Id = Guid.NewGuid(), WalletId = Wallet, Paid = 12m, Held = false, BoughtAt = bought, CompletedAt = ended ?? Midnight.AddDays(9),
  };

  private static InvoiceUnlinkedTicket Held(DateTime completed) =>
    Ended(completed.AddMinutes(-1), completed) with { Held = true };

  private static InvoiceUnlinkedCompletion Row(DateTime at) => new() { WalletId = Wallet, Amount = 12m, At = at };

  private static DateTime?[] Match(InvoiceUnlinkedTicket[] tickets, params DateTime[] rows)
  {
    var found = InvoiceCompletionMatch.Match(tickets, rows.Select(Row));
    // the order the database gives them in must not matter
    InvoiceCompletionMatch.Match(tickets.Reverse(), rows.Reverse().Select(Row)).Should().BeEquivalentTo(found);
    return tickets.Select(t => found.TryGetValue(t.Id, out var at) ? at : (DateTime?)null).ToArray();
  }

  [Fact]
  public void Two_tickets_of_one_day_and_price_get_a_row_each()
  {
    InvoiceUnlinkedTicket[] two = [Ended(Noon), Ended(Noon.AddMinutes(1))];
    Match(two, Noon.AddMinutes(2), Noon.AddMinutes(5)).Should().BeEquivalentTo(new[] { Noon.AddMinutes(2), Noon.AddMinutes(5) });
    Match(two, Noon.AddMinutes(2)).Count(at => at is null).Should().Be(1, "one row cannot complete two tickets");
  }

  [Fact]
  public void The_ticket_that_can_use_only_one_of_the_rows_gets_it()
  {
    // the second one's day is over before the later row
    InvoiceUnlinkedTicket[] two = [Ended(Noon.AddMinutes(-1)), Ended(Noon.AddHours(-20))];
    Match(two, Noon, Noon.AddHours(5)).Should().Equal(Noon.AddHours(5), Noon);
    // whichever id sorts first
    InvoiceUnlinkedTicket[] swapped = [two[0] with { Id = two[1].Id }, two[1] with { Id = two[0].Id }];
    Match(swapped, Noon, Noon.AddHours(5)).Should().Equal(Noon.AddHours(5), Noon);
  }

  [Fact]
  public void A_row_of_a_ticket_that_is_still_held_is_not_taken()
  {
    Match([Ended(Noon), Held(Noon.AddMinutes(2))], Noon.AddMinutes(2)).Should().Equal(new DateTime?[] { null, null });
    Match([Ended(Noon), Held(Noon.AddMinutes(2))], Noon.AddMinutes(2), Noon.AddMinutes(5)).Should().Equal(Noon.AddMinutes(5), null);
    // two held at almost the same moment own two rows, not the same one twice
    Match([Ended(Noon), Held(Noon.AddMinutes(2)), Held(Noon.AddMinutes(2).AddSeconds(1))],
      Noon.AddMinutes(2), Noon.AddMinutes(2).AddSeconds(1)).Should().Equal(new DateTime?[] { null, null, null });
  }

  [Fact]
  public void Rows_in_two_months_make_it_unknown_unless_a_held_ticket_owns_one()
  {
    var (nov, dec) = (Midnight.AddMinutes(-2), Midnight.AddMinutes(3));
    InvoiceUnlinkedTicket[] two = [Ended(nov.AddMinutes(-1)), Ended(nov.AddMinutes(-2))];
    Match(two, nov, dec).Should().Equal(new DateTime?[] { null, null });
    Match([two[0], Held(nov)], nov, dec).Should().Equal(dec, null);
    Match([two[0], Held(dec)], nov, dec).Should().Equal(nov, null);
  }

  [Fact]
  public void Only_a_row_of_the_same_wallet_and_price_in_the_day_after_it_was_bought_counts()
  {
    Match([Ended(Noon)], Noon.AddTicks(-1), Noon.AddDays(1)).Should().Equal((DateTime?)null);
    Match([Ended(Noon)], Noon).Should().Equal(Noon);
    Match([Ended(Noon, Noon.AddHours(1))], Noon.AddHours(1)).Should().Equal([null], "it had ended by then");
    Match([Ended(null)], Noon).Should().Equal((DateTime?)null);
    InvoiceCompletionMatch.Match([Ended(Noon)], [Row(Noon) with { Amount = 11m }, Row(Noon) with { WalletId = Guid.NewGuid() }])
      .Should().BeEmpty();
  }
}
