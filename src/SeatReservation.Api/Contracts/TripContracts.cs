namespace SeatReservation.Api.Contracts;

public sealed record TripResponse(Guid Id, string Origin, string Destination, DateTimeOffset DepartureAt);

public sealed record SeatResponse(Guid Id, int SeatNumber, bool Available);
