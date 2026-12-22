using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using SeatReservation.Api.Contracts;
using SeatReservation.Api.Data;
using SeatReservation.Api.Domain;

namespace SeatReservation.Api.Services;

public sealed class ReservationService(
    ReservationDbContext db,
    IDbContextFactory<ReservationDbContext> dbFactory,
    TimeProvider clock,
    IOptions<ReservationOptions> options,
    ILogger<ReservationService> logger)
{
    internal async Task<ReservationResult> CreateAsync(
        CreateReservationRequest request, string key, CancellationToken cancellationToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{request.TripId:D}:{request.SeatId:D}"));
        var record = await FindIdempotencyAsync(db, key, cancellationToken);
        if (record is not null)
        {
            return Replay(record, hash);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var seat = await SeatLock.AcquireAsync(db, request.SeatId, cancellationToken);

        record = await FindIdempotencyAsync(db, key, cancellationToken);
        if (record is not null)
        {
            return Replay(record, hash);
        }

        if (seat is null || seat.TripId != request.TripId)
        {
            return new(ReservationOutcome.NotFound);
        }

        var departureAt = await db.Trips.Where(t => t.Id == seat.TripId)
            .Select(t => t.DepartureAt).SingleAsync(cancellationToken);
        var active = await db.Reservations.SingleOrDefaultAsync(r => r.SeatId == seat.Id &&
            (r.Status == ReservationStatus.Held || r.Status == ReservationStatus.Confirmed), cancellationToken);
        var now = GetDatabaseTime();

        if (departureAt <= now)
        {
            return new(ReservationOutcome.TripDeparted);
        }

        if (active is not null)
        {
            if (active.EffectiveStatus(now) != ReservationStatus.Expired)
            {
                return new(ReservationOutcome.SeatUnavailable);
            }

            // Remove the old row from the partial unique index before trying to insert the new hold.
            active.Status = ReservationStatus.Expired;
            await db.SaveChangesAsync(cancellationToken);
        }

        var ttl = TimeSpan.FromSeconds(options.Value.HoldTtlSeconds);
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            SeatId = seat.Id,
            CreatedAt = now,
            ExpiresAt = departureAt - now <= ttl ? departureAt : now + ttl,
            Status = ReservationStatus.Held
        };

        db.Reservations.Add(reservation);
        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            Id = Guid.NewGuid(),
            Key = key,
            RequestHash = hash,
            ReservationId = reservation.Id,
            CreatedAt = now
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (IsUniqueViolation(error, ReservationDbContext.IdempotencyKeyIndex))
        {
            // Different seats can be locked concurrently. Roll back any earlier writes on the losing seat.
            await transaction.RollbackAsync(cancellationToken);
            await using var cleanDb = await dbFactory.CreateDbContextAsync(cancellationToken);
            var winner = await FindIdempotencyAsync(cleanDb, key, cancellationToken)
                ?? throw new InvalidOperationException("The winning idempotency record could not be read.", error);
            return Replay(winner, hash);
        }
        catch (DbUpdateException error) when (IsUniqueViolation(error, ReservationDbContext.ActiveSeatIndex))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new(ReservationOutcome.SeatUnavailable);
        }

        logger.LogInformation("Created reservation {ReservationId} for seat {SeatId}", reservation.Id, seat.Id);
        return new(ReservationOutcome.Created, ToResponse(reservation, now));
    }

    internal async Task<ReservationResponse?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var reservation = await db.Reservations.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        return reservation is null ? null : ToResponse(reservation, clock.GetUtcNow());
    }

    internal Task<ReservationResult> ConfirmAsync(Guid id, CancellationToken cancellationToken) =>
        ChangeStatusAsync(id, ReservationStatus.Confirmed, cancellationToken);

    internal Task<ReservationResult> CancelAsync(Guid id, CancellationToken cancellationToken) =>
        ChangeStatusAsync(id, ReservationStatus.Cancelled, cancellationToken);

    private async Task<ReservationResult> ChangeStatusAsync(
        Guid id, ReservationStatus target, CancellationToken cancellationToken)
    {
        var seatId = await db.Reservations.Where(r => r.Id == id).Select(r => (Guid?)r.SeatId)
            .SingleOrDefaultAsync(cancellationToken);
        if (seatId is null)
        {
            return new(ReservationOutcome.NotFound);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await SeatLock.AcquireAsync(db, seatId.Value, cancellationToken);
        var reservation = await db.Reservations.SingleAsync(r => r.Id == id, cancellationToken);
        var now = GetDatabaseTime();
        var originalStatus = reservation.Status;
        reservation.Status = reservation.EffectiveStatus(now);

        var result = target == ReservationStatus.Confirmed ? Confirm(reservation, now) : Cancel(reservation, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (reservation.Status != originalStatus)
        {
            logger.LogInformation("Reservation {ReservationId} changed from {PreviousStatus} to {Status}",
                reservation.Id, originalStatus, reservation.Status);
        }

        return result;
    }

    private static ReservationResult Confirm(Reservation reservation, DateTimeOffset now)
    {
        if (reservation.Status == ReservationStatus.Expired)
        {
            return new(ReservationOutcome.HoldExpired);
        }

        if (reservation.Status == ReservationStatus.Cancelled)
        {
            return new(ReservationOutcome.InvalidState);
        }

        if (reservation.Status == ReservationStatus.Held)
        {
            reservation.Status = ReservationStatus.Confirmed;
            reservation.ConfirmedAt = now;
        }

        return new(ReservationOutcome.Found, ToResponse(reservation, now));
    }

    private static ReservationResult Cancel(Reservation reservation, DateTimeOffset now)
    {
        if (reservation.Status is ReservationStatus.Held or ReservationStatus.Confirmed)
        {
            reservation.Status = ReservationStatus.Cancelled;
            reservation.CancelledAt = now;
        }

        return new(ReservationOutcome.Cancelled);
    }

    private static Task<IdempotencyRecord?> FindIdempotencyAsync(
        ReservationDbContext context, string key, CancellationToken cancellationToken) =>
        context.IdempotencyRecords.AsNoTracking().Include(r => r.Reservation)
            .SingleOrDefaultAsync(r => r.Key == key, cancellationToken);

    private ReservationResult Replay(IdempotencyRecord record, byte[] hash) =>
        record.RequestHash.AsSpan().SequenceEqual(hash)
            ? new(ReservationOutcome.Found, ToResponse(record.Reservation, clock.GetUtcNow()))
            : new(ReservationOutcome.IdempotencyConflict);

    private static bool IsUniqueViolation(DbUpdateException error, string index) =>
        error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres
        && postgres.ConstraintName == index;

    private DateTimeOffset GetDatabaseTime()
    {
        // Match PostgreSQL timestamp precision so replays return the same timestamps as the initial response.
        var now = clock.GetUtcNow();
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private static ReservationResponse ToResponse(Reservation reservation, DateTimeOffset now) => new(
        reservation.Id, reservation.SeatId, reservation.EffectiveStatus(now).ToString(), reservation.CreatedAt,
        reservation.ExpiresAt, reservation.ConfirmedAt, reservation.CancelledAt);
}
