namespace SeatReservation.Api.Domain;

public sealed class Seat
{
    public Guid Id { get; init; }
    public Guid TripId { get; init; }
    public Trip Trip { get; init; } = null!;
    public int SeatNumber { get; init; }
}
