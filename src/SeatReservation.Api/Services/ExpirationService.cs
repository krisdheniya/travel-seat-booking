using System.Data;
using Microsoft.EntityFrameworkCore;
using SeatReservation.Api.Data;
using SeatReservation.Api.Domain;

namespace SeatReservation.Api.Services;

internal sealed class ExpirationService(ReservationDbContext db, TimeProvider clock)
{
    public async Task<int> ExpireBatchAsync(int batchSize, CancellationToken cancellationToken)
    {
        var cutoff = clock.GetUtcNow();
        var candidates = await db.Reservations
            .Where(r => r.Status == ReservationStatus.Held && r.ExpiresAt <= cutoff)
            .OrderBy(r => r.ExpiresAt).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.SeatId }).Take(batchSize).ToArrayAsync(cancellationToken);

        var expired = 0;
        foreach (var candidate in candidates)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await SeatLock.AcquireAsync(db, candidate.SeatId, cancellationToken);
            var now = clock.GetUtcNow();
            expired += await db.Reservations.Where(r => r.Id == candidate.Id &&
                    r.Status == ReservationStatus.Held && r.ExpiresAt <= now)
                .ExecuteUpdateAsync(update => update.SetProperty(r => r.Status, ReservationStatus.Expired), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return expired;
    }
}
