namespace Domain.Exceptions;

// A generic API delete of financial evidence (ledger transaction, credited
// payment, withdrawal) was refused: that evidence is append-only. Corrections
// are made with new, compensating entries — never by erasing history. Maps to
// 409 at the edge.
public class FinancialEvidenceProtectedException(string entity, string message) : Exception(message)
{
  // the kind of evidence that was protected: "Transaction", "Payment", "Withdrawal"
  public string Entity { get; init; } = entity;
}
