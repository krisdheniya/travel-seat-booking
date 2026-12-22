using Microsoft.EntityFrameworkCore;
using SeatReservation.Api.Contracts;
using SeatReservation.Api.Data;
using SeatReservation.Api.Domain;
using SeatReservation.Api.Infrastructure;

namespace SeatReservation.Api.Services;

public sealed class TripService(ReservationDbContext db, TimeProvider clock, TripCache cache)
{
    internal Task<TripResponse[]> SearchAsync(TripSearch search, CancellationToken cancellationToken) =>
        cache.GetOrLoadAsync(search, token => QueryTripsAsync(search, token), cancellationToken);

    private async Task<TripResponse[]> QueryTripsAsync(TripSearch search, CancellationToken cancellationToken)
    {
        var trips = db.Trips.AsNoTracking();
        if (search.Origin is not null)
        {
            trips = trips.Where(t => t.Origin.ToUpper() == search.Origin);
        }

        if (search.Destination is not null)
        {
            trips = trips.Where(t => t.Destination.ToUpper() == search.Destination);
        }

        if (search.Date is { } date)
        {
            var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            trips = trips.Where(t => t.DepartureAt >= start);
            if (date < DateOnly.MaxValue)
            {
                var end = start.AddDays(1);
                trips = trips.Where(t => t.DepartureAt < end);
            }
        }

        return await trips.OrderBy(t => t.DepartureAt).ThenBy(t => t.Id)
            .Select(t => new TripResponse(t.Id, t.Origin, t.Destination, t.DepartureAt))
            .ToArrayAsync(cancellationToken);
    }

    internal async Task<SeatResponse[]?> GetSeatsAsync(Guid tripId, CancellationToken cancellationToken)
    {
        if (!await db.Trips.AnyAsync(t => t.Id == tripId, cancellationToken))
        {
            return null;
        }

        var now = clock.GetUtcNow();
        return await db.Seats.AsNoTracking().Where(s => s.TripId == tripId).OrderBy(s => s.SeatNumber)
            .Select(s => new SeatResponse(s.Id, s.SeatNumber, s.Trip.DepartureAt > now &&
                !db.Reservations.Any(r => r.SeatId == s.Id && (r.Status == ReservationStatus.Confirmed ||
                    (r.Status == ReservationStatus.Held && r.ExpiresAt > now)))))
            .ToArrayAsync(cancellationToken);
    }
}
