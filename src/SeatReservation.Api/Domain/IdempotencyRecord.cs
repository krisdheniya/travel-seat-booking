namespace SeatReservation.Api.Domain;

public sealed class IdempotencyRecord
{
    public Guid Id { get; init; }
    public required string Key { get; init; }
    public required byte[] RequestHash { get; init; }
    public Guid ReservationId { get; init; }
    public Reservation Reservation { get; init; } = null!;
    public DateTimeOffset CreatedAt { get; init; }
}
