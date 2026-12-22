namespace SeatReservation.Api.Services;

public sealed class ExpirationOptions
{
    public bool Enabled { get; init; } = true;
    public int IntervalSeconds { get; init; } = 15;
    public int BatchSize { get; init; } = 100;
}
