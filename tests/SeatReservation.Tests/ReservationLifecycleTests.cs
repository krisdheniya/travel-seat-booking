using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using SeatReservation.Api.Contracts;
using SeatReservation.Api.Domain;
using Xunit;

namespace SeatReservation.Tests;

[Collection(BookingIntegrationCollection.Name)]
public sealed class ReservationLifecycleTests(BookingFixture fixture)
{
    [Fact]
    public async Task SearchHoldReplayConfirmCancelAndRebook()
    {
        await using var host = await fixture.CreateHostAsync();
        var date = host.Trip.DepartureAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var origin = Uri.EscapeDataString($" {host.Trip.Origin.ToUpperInvariant()} ");
        var matches = await host.Client.GetFromJsonAsync<TripResponse[]>($"/trips?origin={origin}&destination=south&date={date}");
        Assert.Equal(host.Trip.Id, Assert.Single(Assert.IsType<TripResponse[]>(matches)).Id);
        Assert.Empty(Assert.IsType<TripResponse[]>(await host.Client.GetFromJsonAsync<TripResponse[]>("/trips?origin=north")));
        Assert.True((await ReadFirstSeatAsync(host)).Available);

        var created = await host.PostHoldAsync(key: "original");
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var hold = Assert.IsType<ReservationResponse>(created.Reservation);
        Assert.Equal("Held", hold.Status);
        Assert.Equal(TimeSpan.FromMinutes(5), hold.ExpiresAt - hold.CreatedAt);
        Assert.Equal($"/reservations/{hold.Id}", Assert.IsType<Uri>(created.Location).AbsolutePath);
        Assert.Equal(hold, await host.Client.GetFromJsonAsync<ReservationResponse>(created.Location));
        Assert.False((await ReadFirstSeatAsync(host)).Available);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var replay = await host.PostHoldAsync(key: "original");
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal(hold, replay.Reservation);

        using var confirmed = await host.Client.PostAsync($"/reservations/{hold.Id}/confirm", null);
        using var confirmedAgain = await host.Client.PostAsync($"/reservations/{hold.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, confirmedAgain.StatusCode);
        var confirmation = await BookingRequests.ReadAsync<ReservationResponse>(confirmed);
        Assert.Equal("Confirmed", confirmation.Status);
        Assert.Equal(host.Clock.GetUtcNow(), confirmation.ConfirmedAt);
        Assert.Equal(confirmation, await BookingRequests.ReadAsync<ReservationResponse>(confirmedAgain));
        Assert.Equal(confirmation, (await host.PostHoldAsync(key: "original")).Reservation);

        using var cancelled = await host.Client.DeleteAsync($"/reservations/{hold.Id}");
        using var cancelledAgain = await host.Client.DeleteAsync($"/reservations/{hold.Id}");
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, cancelledAgain.StatusCode);
        Assert.True((await ReadFirstSeatAsync(host)).Available);

        var cancelledReplay = await host.PostHoldAsync(key: "original");
        Assert.Equal(HttpStatusCode.OK, cancelledReplay.Status);
        Assert.Equal(hold.Id, cancelledReplay.Reservation?.Id);
        Assert.Equal("Cancelled", cancelledReplay.Reservation?.Status);

        var rebooked = await host.HoldAsync();
        Assert.NotEqual(hold.Id, rebooked.Id);
        using var invalidConfirmation = await host.Client.PostAsync($"/reservations/{hold.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.Conflict, invalidConfirmation.StatusCode);
        Assert.Equal("invalid_reservation_state", await BookingRequests.ReadErrorCodeAsync(invalidConfirmation));
        Assert.False((await ReadFirstSeatAsync(host)).Available);
    }

    [Fact]
    public async Task ValidationAndUnknownResourcesUseProblemDetails()
    {
        await using var host = await fixture.CreateHostAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PostHoldAsync()).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PostHoldAsync(key: new string('x', 129))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PostHoldAsync(key: "empty", tripId: Guid.Empty)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.PostHoldAsync(key: "unknown", seatId: Guid.NewGuid())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.PostHoldAsync(key: "mismatch", tripId: host.OtherTrip.Id)).Status);

        var unknown = Guid.NewGuid();
        using var get = await host.Client.GetAsync($"/reservations/{unknown}");
        using var confirm = await host.Client.PostAsync($"/reservations/{unknown}/confirm", null);
        using var cancel = await host.Client.DeleteAsync($"/reservations/{unknown}");
        using var seats = await host.Client.GetAsync($"/trips/{unknown}/seats");
        foreach (var response in new[] { get, confirm, cancel, seats })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            await BookingRequests.ReadErrorCodeAsync(response);
        }

        using var badDate = await host.Client.GetAsync("/trips?date=01-08-2030");
        Assert.Equal(HttpStatusCode.BadRequest, badDate.StatusCode);
        await BookingRequests.ReadErrorCodeAsync(badDate);
        using var badId = await host.Client.GetAsync("/reservations/not-a-uuid");
        Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);
        await BookingRequests.ReadErrorCodeAsync(badId);
    }

    [Fact]
    public async Task ExpiredHoldsCannotConfirmAndCanBeReclaimedWithoutWorker()
    {
        await using var host = await fixture.CreateHostAsync();
        var created = await host.PostHoldAsync(key: "expire-confirm");
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var hold = Assert.IsType<ReservationResponse>(created.Reservation);
        var reclaimable = await host.HoldAsync(1);
        host.Clock.Advance(TimeSpan.FromMinutes(5));

        await using var db = host.OpenDatabase();
        Assert.Equal(2, await db.Reservations.CountAsync(r => r.Status == ReservationStatus.Held));
        Assert.True((await ReadFirstSeatAsync(host)).Available);
        var replay = await host.PostHoldAsync(key: "expire-confirm");
        Assert.Equal(HttpStatusCode.OK, replay.Status);
        Assert.Equal(hold with { Status = "Expired" }, replay.Reservation);

        using var confirm = await host.Client.PostAsync($"/reservations/{hold.Id}/confirm", null);
        Assert.Equal(HttpStatusCode.Conflict, confirm.StatusCode);
        Assert.Equal("hold_expired", await BookingRequests.ReadErrorCodeAsync(confirm));
        Assert.Equal(ReservationStatus.Expired, await db.Reservations.Where(r => r.Id == hold.Id).Select(r => r.Status).SingleAsync());
        using var cancel = await host.Client.DeleteAsync($"/reservations/{hold.Id}");
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);

        var newHold = await host.HoldAsync(1);
        Assert.NotEqual(reclaimable.Id, newHold.Id);
        using var oldCancel = await host.Client.DeleteAsync($"/reservations/{reclaimable.Id}");
        Assert.Equal(HttpStatusCode.NoContent, oldCancel.StatusCode);
        Assert.Equal(ReservationStatus.Expired, await db.Reservations.Where(r => r.Id == reclaimable.Id).Select(r => r.Status).SingleAsync());
        Assert.Equal(ReservationStatus.Held, await db.Reservations.Where(r => r.Id == newHold.Id).Select(r => r.Status).SingleAsync());
    }

    [Fact]
    public async Task DepartureCapsExpiryAndDisablesSeatAvailability()
    {
        await using var host = await fixture.CreateHostAsync(departureIn: TimeSpan.FromMinutes(1));
        var hold = await host.HoldAsync();
        Assert.Equal(host.Trip.DepartureAt, hold.ExpiresAt);
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        var seats = await host.Client.GetFromJsonAsync<SeatResponse[]>($"/trips/{host.Trip.Id}/seats");
        Assert.Equal(30, Assert.IsType<SeatResponse[]>(seats).Length);
        Assert.All(seats!, seat => Assert.False(seat.Available));
        var attempt = await host.PostHoldAsync(seatIndex: 1, key: "departed");
        Assert.Equal(HttpStatusCode.Conflict, attempt.Status);
        Assert.Equal("trip_departed", attempt.Code);
    }

    private static async Task<SeatResponse> ReadFirstSeatAsync(BookingHost host)
    {
        var seats = await host.Client.GetFromJsonAsync<SeatResponse[]>($"/trips/{host.Trip.Id}/seats");
        return Assert.IsType<SeatResponse[]>(seats)[0];
    }
}
