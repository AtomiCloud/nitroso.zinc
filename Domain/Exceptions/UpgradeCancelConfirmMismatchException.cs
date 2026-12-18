namespace Domain.Exceptions;

// an apply-mode upgrade cancel was refused: its confirm token does not match a
// fresh dry run of the same withdrawal ids (state changed, token stale or
// missing) — maps to 409 at the edge
public class UpgradeCancelConfirmMismatchException(string? message) : Exception(message);
