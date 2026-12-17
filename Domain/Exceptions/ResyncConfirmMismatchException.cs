namespace Domain.Exceptions;

// an apply-mode payment resync was refused: its confirm token does not match
// a fresh dry run of the same scope (the data changed since the dry run, or
// no dry run was reviewed) — maps to 409 at the edge
public class ResyncConfirmMismatchException(string? message) : Exception(message);
