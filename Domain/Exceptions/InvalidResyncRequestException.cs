namespace Domain.Exceptions;

// a payment resync request is malformed (bad cursor, page size out of range) — maps to 400 at the edge
public class InvalidResyncRequestException(string? message) : Exception(message);
