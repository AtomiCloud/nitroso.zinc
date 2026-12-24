namespace Domain.Exceptions;

// The refund gateway failed to create a card refund. Like every refund-create
// failure it is AMBIGUOUS for the withdrawal (sibling fragments may exist), so
// it changes nothing about the retry semantics. What it adds is Diagnostic: a
// short, controlled summary (HTTP status plus the gateway's error code, field
// path and request id, or a fixed text for transport faults) that is safe to persist on
// the fragment and show on the withdrawal. Message names the status, the error
// code and the request id.
public class RefundCreateFailedException(string? message, string diagnostic, Exception? inner = null)
  : Exception(message, inner)
{
  public string Diagnostic { get; } = diagnostic;
}
