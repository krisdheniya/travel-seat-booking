using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SeatReservation.Api.Contracts;
using SeatReservation.Api.Data;
using SeatReservation.Api.Domain;
using Xunit;

namespace SeatReservation.Tests;

[Collection(BookingIntegrationCollection.Name)]
public sealed class ReservationConcurrencyTests(BookingFixture fixture)
{
    [Fact]
    public async Task FiftyConcurrentHoldsForOneSeatCreateOneActiveRow()
    {
        await using var host = await fixture.CreateHostAsync();
        var attempts = await BookingRequests.RunConcurrentlyAsync(50, i => host.PostHoldAsync(key: $"contention-{i}"));
        var winner = Assert.Single(attempts, attempt => attempt.Status == HttpStatusCode.Created);
        var conflicts = attempts.Where(attempt => attempt.Status == HttpStatusCode.Conflict).ToArray();
        Assert.Equal(49, conflicts.Length);
        Assert.All(conflicts, attempt => Assert.Equal("seat_unavailable", attempt.Code));

        await using var db = host.OpenDatabase();
        var active = Assert.Single(await db.Reservations.AsNoTracking().ToArrayAsync());
        Assert.Equal(winner.Reservation?.Id, active.Id);
        Assert.Equal(ReservationStatus.Held, active.Status);
        Assert.Single(await db.IdempotencyRecords.ToArrayAsync());

        // Verify the database backstop independently of the seat-lock protocol.
        db.Reservations.Add(new Reservation
        {
            Id = Guid.NewGuid(), SeatId = active.SeatId, Status = ReservationStatus.Confirmed,
            CreatedAt = active.CreatedAt, ExpiresAt = active.ExpiresAt, ConfirmedAt = active.CreatedAt
        });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var postgres = Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(ReservationDbContext.ActiveSeatIndex, postgres.ConstraintName);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
    }

    [Fact]
    public async Task ConcurrentHoldsOnDifferentSeatsSucceed()
    {
        await using var host = await fixture.CreateHostAsync();
        var attempts = await BookingRequests.RunConcurrentlyAsync(20, i => host.PostHoldAsync(i, $"independent-{i}"));
        Assert.All(attempts, attempt => Assert.Equal(HttpStatusCode.Created, attempt.Status));

        await using var db = host.OpenDatabase();
        var held = await db.Reservations.Where(r => r.Status == ReservationStatus.Held).Select(r => r.SeatId).ToArrayAsync();
        Assert.Equal(20, held.Length);
        Assert.Equal(20, held.Distinct().Count());
    }

    [Fact]
    public async Task ConcurrentRetriesOnOneSeatReturnOneReservation()
    {
        await using var host = await fixture.CreateHostAsync();
        var attempts = await BookingRequests.RunConcurrentlyAsync(12, _ => host.PostHoldAsync(key: "same-key"));
        var created = Assert.Single(attempts, attempt => attempt.Status == HttpStatusCode.Created);
        Assert.Equal(11, attempts.Count(attempt => attempt.Status == HttpStatusCode.OK));
        Assert.All(attempts, attempt => Assert.Equal(created.Reservation, attempt.Reservation));

        await using var db = host.OpenDatabase();
        Assert.Single(await db.Reservations.ToArrayAsync());
        Assert.Single(await db.IdempotencyRecords.ToArrayAsync());
    }

    [Fact]
    public async Task CrossSeatIdempotencyCollisionRollsBackTheLosingTransaction()
    {
        const string key = "cross-seat";
        var gate = new IdempotencyInsertGate(key);
        await using var host = await fixture.CreateHostAsync(interceptor: gate);
        var oldFirst = await host.HoldAsync(0);
        var oldSecond = await host.HoldAsync(1);
        host.Clock.Advance(TimeSpan.FromMinutes(5));

        var attempts = await BookingRequests.RunConcurrentlyAsync(2, index => host.PostHoldAsync(index, key));
        var winner = Assert.Single(attempts, attempt => attempt.Status == HttpStatusCode.Created);
        var loser = Assert.Single(attempts, attempt => attempt.Status == HttpStatusCode.Conflict);
        Assert.Equal("idempotency_conflict", loser.Code);
        Assert.Equal(2, gate.Arrivals);
        var winningSeat = Assert.IsType<ReservationResponse>(winner.Reservation).SeatId;

        await using var db = host.OpenDatabase();
        var rows = await db.Reservations.AsNoTracking().ToArrayAsync();
        Assert.Equal(3, rows.Length);
        var fresh = Assert.Single(rows, r => r.Id != oldFirst.Id && r.Id != oldSecond.Id);
        Assert.Equal(winner.Reservation?.Id, fresh.Id);
        Assert.Equal(3, await db.IdempotencyRecords.CountAsync());
        Assert.Equal(fresh.Id, await db.IdempotencyRecords.Where(r => r.Key == key).Select(r => r.ReservationId).SingleAsync());
        Assert.Equal(ReservationStatus.Expired, Assert.Single(rows, r => r.SeatId == winningSeat && r.Id != fresh.Id).Status);
        Assert.Equal(ReservationStatus.Held, Assert.Single(rows, r => r.SeatId != winningSeat).Status);
    }

    [Fact]
    public async Task ConfirmAndCancelRaceLeavesTheReservationCancelled()
    {
        var gate = new SeatLockGate();
        await using var host = await fixture.CreateHostAsync(interceptor: gate);
        var hold = await host.HoldAsync();
        gate.Armed = true;

        var confirmTask = host.Client.PostAsync($"/reservations/{hold.Id}/confirm", null);
        var cancelTask = host.Client.DeleteAsync($"/reservations/{hold.Id}");
        await Task.WhenAll(confirmTask, cancelTask);
        using var confirmed = await confirmTask;
        using var cancelled = await cancelTask;
        Assert.Equal(2, gate.Arrivals);
        Assert.Contains(confirmed.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);

        await using var db = host.OpenDatabase();
        var final = Assert.Single(await db.Reservations.ToArrayAsync());
        Assert.Equal(ReservationStatus.Cancelled, final.Status);
        Assert.Equal(confirmed.StatusCode == HttpStatusCode.OK, final.ConfirmedAt.HasValue);
    }

    [Fact]
    public async Task ConfirmAndExpirationRaceCannotReviveAnExpiredHold()
    {
        var gate = new SeatLockGate();
        await using var host = await fixture.CreateHostAsync(workerEnabled: true, interceptor: gate);
        var hold = await host.HoldAsync();
        gate.Armed = true;
        host.Clock.Advance(TimeSpan.FromMinutes(5));

        using var confirmed = await host.Client.PostAsync($"/reservations/{hold.Id}/confirm", null);
        Assert.Equal(2, gate.Arrivals);
        Assert.Equal(HttpStatusCode.Conflict, confirmed.StatusCode);
        Assert.Equal("hold_expired", await BookingRequests.ReadErrorCodeAsync(confirmed));

        var replacement = await host.HoldAsync();
        await using var db = host.OpenDatabase();
        var rows = await db.Reservations.ToArrayAsync();
        Assert.Equal(ReservationStatus.Expired, Assert.Single(rows, r => r.Id == hold.Id).Status);
        Assert.Equal(replacement.Id, Assert.Single(rows, r => r.Status == ReservationStatus.Held).Id);
    }

    private sealed class TwoWayGate
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public int Arrivals => Volatile.Read(ref arrivals);

        public async Task ArriveAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref arrivals) == 2)
            {
                ready.SetResult();
            }

            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    private sealed class IdempotencyInsertGate(string key) : SaveChangesInterceptor
    {
        private readonly TwoWayGate gate = new();

        public int Arrivals => gate.Arrivals;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<IdempotencyRecord>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.Key == key) == true)
            {
                await gate.ArriveAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class SeatLockGate : DbCommandInterceptor
    {
        private readonly TwoWayGate gate = new();

        public volatile bool Armed;
        public int Arrivals => gate.Arrivals;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
            {
                await gate.ArriveAsync(cancellationToken);
            }

            return result;
        }
    }
}
