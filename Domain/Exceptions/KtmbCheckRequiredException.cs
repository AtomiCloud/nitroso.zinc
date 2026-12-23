using Domain.Booking;

namespace Domain.Exceptions;

// A booking in manual intervention may not be cancelled with a refund yet: KTMB
// may hold a paid ticket for it, and there is no fresh "KTMB has no ticket"
// answer. Nothing moved. The caller starts a KTMB check and tries again.
public class KtmbCheckRequiredException(Guid bookingId, KtmbCheckStatus? lastCheck)
  : Exception(
    "This booking is being checked with KTMB. It can only be cancelled once KTMB confirms it has no ticket for it."
  )
{
  public Guid BookingId { get; } = bookingId;

  // the newest check's answer (null = never checked); a NotFound here is too old to use
  public KtmbCheckStatus? LastCheck { get; } = lastCheck;
}
