using System.ComponentModel.DataAnnotations;

namespace App.Modules.Payments.Data;

// One signed gateway webhook event, keyed by its unique event id. A row is
// claimed (Processing) before the event is handled and flipped to Processed
// once it succeeded, so an exact replay of a handled event is dropped
// idempotently while an event whose handling failed is still redelivered.
// Additive: nothing else references this table.
public class WebhookEventData
{
  // the gateway's event id (or "sha256:<hash of timestamp+body>" when an event has none)
  [MaxLength(256)]
  public string EventId { get; set; } = string.Empty;

  [MaxLength(128)]
  public string Name { get; set; } = string.Empty;

  // first time this event id was seen
  public DateTime ReceivedAt { get; set; }

  // last state change (claim, failure, success)
  public DateTime UpdatedAt { get; set; }

  // 0 Processing, 1 Processed, 2 Failed (retryable)
  public short State { get; set; }
}
