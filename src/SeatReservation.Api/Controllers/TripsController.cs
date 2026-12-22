using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using SeatReservation.Api.Contracts;
using SeatReservation.Api.Services;

namespace SeatReservation.Api.Controllers;

[ApiController]
[Route("trips")]
public sealed class TripsController(TripService trips) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType<TripResponse[]>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Get(
        [FromQuery] string? origin, [FromQuery] string? destination, [FromQuery] string? date,
        CancellationToken cancellationToken)
    {
        DateOnly? searchDate = null;
        if (date is not null)
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                ModelState.AddModelError(nameof(date), "Use a UTC calendar date in yyyy-MM-dd format.");
                return ValidationProblem(ModelState);
            }

            searchDate = parsed;
        }

        return Ok(await trips.SearchAsync(TripSearch.Normalize(origin, destination, searchDate), cancellationToken));
    }

    [HttpGet("{tripId}/seats")]
    [ProducesResponseType<SeatResponse[]>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSeats(Guid tripId, CancellationToken cancellationToken)
    {
        var seats = await trips.GetSeatsAsync(tripId, cancellationToken);
        return seats is null ? Problem(statusCode: 404, title: "The trip was not found.") : Ok(seats);
    }
}
