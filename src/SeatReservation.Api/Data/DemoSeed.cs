using Microsoft.EntityFrameworkCore;

namespace SeatReservation.Api.Data;

internal static class DemoSeed
{
    public static async Task RunAsync(
        ReservationDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        (Guid Id, string Origin, string Destination, DateTimeOffset Departure)[] trips =
        [
            (Guid.Parse("10000000-0000-4000-8000-000000000001"), "Mumbai", "Pune", now.AddDays(2)),
            (Guid.Parse("10000000-0000-4000-8000-000000000002"), "Mumbai", "Pune", now.AddDays(3)),
            (Guid.Parse("10000000-0000-4000-8000-000000000003"), "Pune", "Mumbai", now.AddDays(2)),
            (Guid.Parse("10000000-0000-4000-8000-000000000004"), "Bengaluru", "Mysuru", now.AddDays(3))
        ];

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        foreach (var trip in trips)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO trips ("Id", "Origin", "Destination", "DepartureAt")
                VALUES ({trip.Id}, {trip.Origin}, {trip.Destination}, {trip.Departure})
                ON CONFLICT ("Id") DO NOTHING
                """, cancellationToken);

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO seats ("Id", "TripId", "SeatNumber")
                SELECT gen_random_uuid(), {trip.Id}, seat_number
                FROM generate_series(1, 30) AS seat_number
                ON CONFLICT ("TripId", "SeatNumber") DO NOTHING
                """, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
