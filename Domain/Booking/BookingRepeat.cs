using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Booking;

// One standing booking per passenger per train and buyer. KTMB sells a passport
// only one ticket on a train, so a second purchase can never be fulfilled: it
// is a repeat of the first (a page that lost its confirmation, a lost answer,
// a second tab), and must not reserve the money again.
public static class BookingRepeat
{
  // these gave the seat (or the money) back: the passenger may be booked again
  public static bool Ended(BookStatus status) =>
    status is BookStatus.Cancelled or BookStatus.Refunded or BookStatus.Terminated or BookStatus.Duplicate;

  public static Result<BookingRecord> Validate(BookingRecord record, IEnumerable<BookingPrincipal> buyersBookings)
  {
    var standing = buyersBookings.FirstOrDefault(b =>
      !Ended(b.Status.Status)
      && b.Record.Date == record.Date
      && b.Record.Time == record.Time
      && b.Record.Direction == record.Direction
      && string.Equals(
        b.Record.Passenger.PassportNumber.Trim(),
        record.Passenger.PassportNumber.Trim(),
        StringComparison.OrdinalIgnoreCase
      )
    );
    if (standing == null) return record;

    return new InvalidBookingOperationException(
      "This passenger already has a booking on this train. You were not charged again.",
      standing.Status.Status,
      BookingOperations.Purchase
    );
  }
}
