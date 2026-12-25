using App.StartUp.Options;
using Domain.ServiceSwitch;

namespace App.Modules.ServiceSwitches;

// The ONE place the effective switch value is worked out: config flag AND the database switch.
// Config off is a hard floor (the database is not even read). Otherwise ONE fresh primary-key read, no
// cache; a failed read is logged by the store and counts as open.
// Only the start of a top-up, a customer's purchase and the reads that tell the client about them call this:
// a webhook, sync, reconcile, withdrawal, cancel, tin or admin route must never look at a switch.
public static class ServiceGate
{
  public static async Task<bool> DepositsOpen(this IServiceSwitchStore store, PaymentOption config) =>
    config.DepositsEnabled && await store.IsOpen(ServiceSwitchKeys.Deposits);

  public static async Task<bool> NewBookingsOpen(this IServiceSwitchStore store, BookingOption config) =>
    config.NewBookingsEnabled && await store.IsOpen(ServiceSwitchKeys.NewBookings);
}
