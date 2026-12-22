namespace SeatReservation.Api.Contracts;

public sealed record CreateReservationRequest(Guid TripId, Guid SeatId);

public sealed record ReservationResponse(
    Guid Id,
    Guid SeatId,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConfirmedAt,
    DateTimeOffset? CancelledAt);
