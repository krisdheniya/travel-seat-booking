namespace SeatReservation.Api.Services;

public sealed class ReservationOptions
{
    public int HoldTtlSeconds { get; init; } = 300;
}
