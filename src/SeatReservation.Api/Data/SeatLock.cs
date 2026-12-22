using Microsoft.EntityFrameworkCore;
using SeatReservation.Api.Domain;

namespace SeatReservation.Api.Data;

internal static class SeatLock
{
    // The caller must hold an open transaction until all reservation changes are committed.
    public static Task<Seat?> AcquireAsync(ReservationDbContext db, Guid seatId, CancellationToken cancellationToken) =>
        db.Seats.FromSql($"""SELECT * FROM seats WHERE "Id" = {seatId} FOR UPDATE""")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
}
