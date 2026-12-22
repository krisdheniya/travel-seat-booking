using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using SeatReservation.Api.Contracts;
using SeatReservation.Api.Services;

namespace SeatReservation.Api.Controllers;

[ApiController]
[Route("reservations")]
public sealed class ReservationsController(ReservationService reservations) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<ReservationResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ReservationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create(
        CreateReservationRequest request,
        [FromHeader(Name = "Idempotency-Key"), Required, StringLength(128)] string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (request.TripId == Guid.Empty)
        {
            ModelState.AddModelError("tripId", "Provide a non-empty trip ID.");
        }

        if (request.SeatId == Guid.Empty)
        {
            ModelState.AddModelError("seatId", "Provide a non-empty seat ID.");
        }

        if (Request.Headers["Idempotency-Key"].Count != 1)
        {
            ModelState.AddModelError("Idempotency-Key", "Provide exactly one idempotency key.");
        }

        if (!ModelState.IsValid)
        {
            return ValidationProblem(ModelState);
        }

        var result = await reservations.CreateAsync(request, idempotencyKey, cancellationToken);
        return result.Outcome switch
        {
            ReservationOutcome.Created => CreatedAtAction(nameof(Get), new { id = result.Reservation!.Id }, result.Reservation),
            ReservationOutcome.Found => Ok(result.Reservation),
            ReservationOutcome.NotFound => Problem(statusCode: 404, title: "The trip or seat was not found."),
            _ => Failure(result.Outcome)
        };
    }

    [HttpGet("{id}")]
    [ProducesResponseType<ReservationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var reservation = await reservations.GetAsync(id, cancellationToken);
        return reservation is null ? Failure(ReservationOutcome.NotFound) : Ok(reservation);
    }

    [HttpPost("{id}/confirm")]
    [ProducesResponseType<ReservationResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Confirm(Guid id, CancellationToken cancellationToken)
    {
        var result = await reservations.ConfirmAsync(id, cancellationToken);
        return result.Outcome == ReservationOutcome.Found ? Ok(result.Reservation) : Failure(result.Outcome);
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken cancellationToken)
    {
        var result = await reservations.CancelAsync(id, cancellationToken);
        return result.Outcome == ReservationOutcome.Cancelled ? NoContent() : Failure(result.Outcome);
    }

    private ObjectResult Failure(ReservationOutcome outcome) => outcome switch
    {
        ReservationOutcome.NotFound => Problem(statusCode: 404, title: "The reservation was not found."),
        ReservationOutcome.IdempotencyConflict => Conflict("idempotency_conflict", "This idempotency key was used for a different request."),
        ReservationOutcome.SeatUnavailable => Conflict("seat_unavailable", "The seat already has an active reservation."),
        ReservationOutcome.TripDeparted => Conflict("trip_departed", "The trip has already departed."),
        ReservationOutcome.HoldExpired => Conflict("hold_expired", "The hold has expired."),
        ReservationOutcome.InvalidState => Conflict("invalid_reservation_state", "A cancelled reservation cannot be confirmed."),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
    };

    private ObjectResult Conflict(string code, string title) =>
        Problem(statusCode: 409, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
