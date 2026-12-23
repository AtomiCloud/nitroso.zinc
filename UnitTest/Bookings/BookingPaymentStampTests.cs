using App.Modules.Bookings.Data;
using Domain.Booking;
using FluentAssertions;

namespace UnitTest.Bookings;

// The payment stamp's life, at the ONE place every booking status write passes
// through (BookingMapper.UpdateData): it belongs to one purchase attempt.
public class BookingPaymentStampTests
{
  private static readonly DateTime Paid = new(2026, 12, 23, 3, 0, 0, DateTimeKind.Utc);

  private static BookingData Row(BookStatus status, DateTime? paymentStartedAt = null) =>
    new() { Status = (byte)status, PaymentStartedAt = paymentStartedAt };

  private static BookingStatus To(BookStatus status, DateTime? paymentStartedAt = null) =>
    new() { Status = status, CompletedAt = null, PaymentStartedAt = paymentStartedAt };

  [Fact]
  public void The_first_stamp_of_an_attempt_stays()
  {
    var row = Row(BookStatus.Buying).UpdateData(To(BookStatus.Buying, Paid));
    row.PaymentStartedAt.Should().Be(Paid);

    // tin repeats the call when it did not hear back
    row.UpdateData(To(BookStatus.Buying, Paid.AddMinutes(1))).PaymentStartedAt.Should().Be(Paid);
  }

  [Theory]
  [InlineData(BookStatus.Recovering)]
  [InlineData(BookStatus.RequireManualIntervention)]
  [InlineData(BookStatus.Completed)]
  [InlineData(BookStatus.Cancelled)]
  [InlineData(BookStatus.Duplicate)]
  public void Leaving_buying_for_anything_but_pending_keeps_the_stamp(BookStatus next)
  {
    Row(BookStatus.Buying, Paid).UpdateData(To(next)).PaymentStartedAt.Should().Be(Paid);
  }

  [Theory]
  [InlineData(BookStatus.Buying)]
  [InlineData(BookStatus.Recovering)]
  [InlineData(BookStatus.RequireManualIntervention)]
  public void Going_back_on_sale_clears_the_stamp(BookStatus from)
  {
    Row(from, Paid).UpdateData(To(BookStatus.Pending)).PaymentStartedAt.Should().BeNull();
  }

  [Fact]
  public void A_new_attempt_starts_without_a_stamp()
  {
    Row(BookStatus.Pending, Paid).UpdateData(To(BookStatus.Buying)).PaymentStartedAt.Should().BeNull();
  }

  [Fact]
  public void An_unclear_payment_does_not_start_the_duplicate_passport_window()
  {
    Row(BookStatus.Buying, Paid).UpdateData(To(BookStatus.Recovering)).FirstRecoveringAt.Should().BeNull();
    Row(BookStatus.Buying).UpdateData(To(BookStatus.Recovering)).FirstRecoveringAt.Should().NotBeNull();
  }
}
