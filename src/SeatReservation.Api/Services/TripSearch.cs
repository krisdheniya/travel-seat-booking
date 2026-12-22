namespace SeatReservation.Api.Services;

internal sealed record TripSearch(string? Origin, string? Destination, DateOnly? Date)
{
    public static TripSearch Normalize(string? origin, string? destination, DateOnly? date) =>
        new(NormalizeLocation(origin), NormalizeLocation(destination), date);

    private static string? NormalizeLocation(string? location) =>
        string.IsNullOrWhiteSpace(location) ? null : location.Trim().ToUpperInvariant();
}
