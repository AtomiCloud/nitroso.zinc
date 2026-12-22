namespace App.StartUp.Options;

// BunnyBooker wind-down kill switch (Booking:NewBookingsEnabled). Default true: nothing changes
// until radon sets it to false. When false, POST Booking/{userId}/purchase answers 409
// bookings_disabled for customers. Existing bookings keep working: cancel, terminate, refund,
// prioritize, tin buying pending bookings, withdrawals and every admin route.
public class BookingOption
{
  public const string Key = "Booking";

  public bool NewBookingsEnabled { get; set; } = true;
}
