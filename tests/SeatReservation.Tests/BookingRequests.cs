using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SeatReservation.Api.Contracts;
using Xunit;

namespace SeatReservation.Tests;

internal static class BookingRequests
{
    public static async Task<HoldAttempt> PostHoldAsync(
        this BookingHost host, int seatIndex = 0, string? key = null, Guid? tripId = null, Guid? seatId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/reservations")
        {
            Content = JsonContent.Create(new CreateReservationRequest(tripId ?? host.Trip.Id, seatId ?? host.Seats[seatIndex].Id))
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        using var response = await host.Client.SendAsync(request);
        return response.IsSuccessStatusCode
            ? new(response.StatusCode, await ReadAsync<ReservationResponse>(response), response.Headers.Location)
            : new(response.StatusCode, Code: await ReadErrorCodeAsync(response));
    }

    public static async Task<ReservationResponse> HoldAsync(this BookingHost host, int seatIndex = 0)
    {
        var attempt = await host.PostHoldAsync(seatIndex, Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Created, attempt.Status);
        return Assert.IsType<ReservationResponse>(attempt.Reservation);
    }

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response) where T : class =>
        Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>());

    public static async Task<string?> ReadErrorCodeAsync(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((int)response.StatusCode, json.RootElement.GetProperty("status").GetInt32());
        return json.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    public static Task<T[]> RunConcurrentlyAsync<T>(int count, Func<int, Task<T>> action)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, count).Select(async index =>
        {
            await start.Task;
            return await action(index);
        }).ToArray();
        start.SetResult();
        return Task.WhenAll(tasks);
    }
}

internal sealed record HoldAttempt(
    HttpStatusCode Status, ReservationResponse? Reservation = null, Uri? Location = null, string? Code = null);
