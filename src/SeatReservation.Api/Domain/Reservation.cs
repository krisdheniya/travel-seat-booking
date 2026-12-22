namespace SeatReservation.Api.Domain;

public sealed class Reservation
{
    public Guid Id { get; init; }
    public Guid SeatId { get; init; }
    public ReservationStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }

    public ReservationStatus EffectiveStatus(DateTimeOffset now) =>
        Status == ReservationStatus.Held && ExpiresAt <= now ? ReservationStatus.Expired : Status;
}
