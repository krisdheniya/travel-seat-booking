using SeatReservation.Api.Contracts;

namespace SeatReservation.Api.Services;

internal enum ReservationOutcome
{
    Created,
    Found,
    Cancelled,
    NotFound,
    IdempotencyConflict,
    SeatUnavailable,
    TripDeparted,
    HoldExpired,
    InvalidState
}

internal sealed record ReservationResult(ReservationOutcome Outcome, ReservationResponse? Reservation = null);
