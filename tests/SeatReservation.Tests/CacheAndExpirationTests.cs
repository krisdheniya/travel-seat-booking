using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using SeatReservation.Api.Contracts;
using SeatReservation.Api.Domain;
using Xunit;

namespace SeatReservation.Tests;

[Collection(BookingIntegrationCollection.Name)]
public sealed class CacheAndExpirationTests(BookingFixture fixture)
{
    [Fact]
    public async Task TripSearchMissFillsRedisAndNormalizedSearchHitsTheSameEntry()
    {
        await using var host = await fixture.CreateHostAsync(redisConnection: fixture.RedisConnection);
        var miss = await host.Client.GetFromJsonAsync<TripResponse[]>($"/trips?origin={host.Trip.Origin}");
        Assert.Equal(host.Trip.Id, Assert.Single(Assert.IsType<TripResponse[]>(miss)).Id);

        // Change PostgreSQL directly so the second response proves that it came from Redis.
        await using var db = host.OpenDatabase();
        await db.Trips.Where(t => t.Id == host.Trip.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(t => t.Destination, "Changed in PostgreSQL"));
        var normalized = Uri.EscapeDataString($" {host.Trip.Origin.ToUpperInvariant()} ");
        var hit = await host.Client.GetFromJsonAsync<TripResponse[]>($"/trips?origin={normalized}");
        Assert.Equal(miss, hit);

        var differentFilter = await host.Client.GetFromJsonAsync<TripResponse[]>(
            $"/trips?origin={normalized}&destination=changed%20in%20postgresql");
        Assert.Equal("Changed in PostgreSQL", Assert.Single(Assert.IsType<TripResponse[]>(differentFilter)).Destination);
    }

    [Fact]
    public async Task UnreachableRedisFallsBackToPostgresAndBookingStillWorks()
    {
        await using var host = await fixture.CreateHostAsync(redisConnection: "127.0.0.1:1");
        var trips = await host.Client.GetFromJsonAsync<TripResponse[]>($"/trips?origin={host.Trip.Origin}");
        Assert.Equal(host.Trip.Id, Assert.Single(Assert.IsType<TripResponse[]>(trips)).Id);

        var hold = await host.HoldAsync();
        Assert.Equal("Held", hold.Status);
        using var confirmed = await host.Client.PostAsync($"/reservations/{hold.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
    }

    [Fact]
    public async Task WorkerExpiresBoundedBatchesAndLeavesConfirmedReservationsAlone()
    {
        await using var host = await fixture.CreateHostAsync(workerEnabled: true, batchSize: 1);
        var first = await host.HoldAsync(0);
        var second = await host.HoldAsync(1);
        var confirmed = await host.HoldAsync(2);
        using var confirmation = await host.Client.PostAsync($"/reservations/{confirmed.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        host.Clock.Advance(TimeSpan.FromMinutes(5));

        await using var db = host.OpenDatabase();
        await WaitUntilAsync(() => db.Reservations.CountAsync(r => r.Status == ReservationStatus.Expired), 2);
        var replacement = await host.HoldAsync();
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        await WaitUntilAsync(() => db.Reservations.CountAsync(r => r.Status == ReservationStatus.Expired), 3);

        var states = await db.Reservations.ToDictionaryAsync(r => r.Id, r => r.Status);
        Assert.Equal(ReservationStatus.Expired, states[first.Id]);
        Assert.Equal(ReservationStatus.Expired, states[second.Id]);
        Assert.Equal(ReservationStatus.Expired, states[replacement.Id]);
        Assert.Equal(ReservationStatus.Confirmed, states[confirmed.Id]);
    }

    private static async Task WaitUntilAsync(Func<Task<int>> readCount, int expected)
    {
        var timer = Stopwatch.StartNew();
        var count = await readCount();
        while (count != expected && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
            count = await readCount();
        }

        Assert.Equal(expected, count);
    }
}
