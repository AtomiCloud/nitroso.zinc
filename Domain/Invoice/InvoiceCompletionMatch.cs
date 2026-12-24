namespace Domain.Invoice;

// A ticket no BookingComplete ledger row names.
public record InvoiceUnlinkedTicket
{
  public required Guid Id { get; init; }

  public required Guid WalletId { get; init; }

  public required decimal Paid { get; init; }

  // still Completed, so nobody else can have its row
  public required bool Held { get; init; }

  // Bookings.CompletedAt: the completion of a held ticket, the end of a terminated one
  public required DateTime CompletedAt { get; init; }

  // when it was last being bought; a termination leaves this alone
  public required DateTime? BoughtAt { get; init; }
}

// A BookingComplete ledger row that names no booking.
public record InvoiceUnlinkedCompletion
{
  public required Guid WalletId { get; init; }

  public required decimal Amount { get; init; }

  public required DateTime At { get; init; }
}

// When a terminated ticket was completed, for the older ledger rows that carry no booking id.
//
// A completion follows the moment the ticket was last being bought, so the row is one for the same wallet and
// price in the day after it. Each row belongs to one ticket: a ticket still held takes its own first. Only the
// month is used, so which of two tickets gets which row of the same month does not matter. When the rows left
// for a ticket fall in more than one month, it does, and nothing says which is right: that ticket is unknown.
public static class InvoiceCompletionMatch
{
  private static readonly TimeSpan Window = TimeSpan.FromDays(1);

  // a completion writes the row and the booking together
  private static readonly TimeSpan SameMoment = TimeSpan.FromSeconds(5);

  // completion time by ticket id; a ticket that is not in it is unknown
  public static IReadOnlyDictionary<Guid, DateTime> Match(
    IEnumerable<InvoiceUnlinkedTicket> tickets,
    IEnumerable<InvoiceUnlinkedCompletion> completions
  )
  {
    var found = new Dictionary<Guid, DateTime>();
    var rows = completions.ToLookup(c => (c.WalletId, c.Amount), c => c.At);

    foreach (var group in tickets.GroupBy(t => (t.WalletId, t.Paid)))
    {
      var free = rows[group.Key].Order().ToList();
      foreach (var held in group.Where(t => t.Held).OrderBy(t => t.CompletedAt))
      {
        var own = free.Where(at => (at - held.CompletedAt).Duration() <= SameMoment).ToArray();
        if (own.Length > 0)
          free.Remove(own.MinBy(at => (at - held.CompletedAt).Duration()));
      }

      var waiting = group
        .Where(t => !t.Held && free.Where(at => Fits(t, at)).Select(InvoiceCutOver.MonthOf).Distinct().Count() == 1)
        .OrderBy(t => t.Id)
        .ToList();
      // rows in time order, each to the ticket that can wait the least: as many tickets as possible get one
      foreach (var at in free)
      {
        if (waiting.Where(t => Fits(t, at)).MinBy(Deadline) is not { } ticket)
          continue;
        found[ticket.Id] = at;
        waiting.Remove(ticket);
      }
    }

    return found;
  }

  private static bool Fits(InvoiceUnlinkedTicket t, DateTime at) => t.BoughtAt <= at && at < Deadline(t);

  private static DateTime Deadline(InvoiceUnlinkedTicket t)
  {
    var end = (t.BoughtAt ?? DateTime.MinValue) + Window;
    return end < t.CompletedAt ? end : t.CompletedAt;
  }
}
