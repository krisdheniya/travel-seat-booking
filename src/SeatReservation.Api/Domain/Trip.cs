namespace SeatReservation.Api.Domain;

public sealed class Trip
{
    public Guid Id { get; init; }
    public required string Origin { get; init; }
    public required string Destination { get; init; }
    public DateTimeOffset DepartureAt { get; init; }
}
