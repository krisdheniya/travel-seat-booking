\set ON_ERROR_STOP on

-- Each of the 200 possible virtual users owns a block of 40 trips with 30 seats each.
INSERT INTO trips ("Id", "Origin", "Destination", "DepartureAt")
SELECT ('20000000-0000-4000-8000-' || lpad(to_hex(n), 12, '0'))::uuid,
       'Benchmark', 'Fixture', now() + interval '2 days'
FROM generate_series(1, 8000) AS trips(n)
ON CONFLICT ("Id") DO NOTHING;

INSERT INTO seats ("Id", "TripId", "SeatNumber")
SELECT ('30000000-0000-4000-8000-' || lpad(to_hex((trip_index - 1) * 30 + seat_number), 12, '0'))::uuid,
       ('20000000-0000-4000-8000-' || lpad(to_hex(trip_index), 12, '0'))::uuid,
       seat_number
FROM generate_series(1, 8000) AS fixture_trips(trip_index)
CROSS JOIN generate_series(1, 30) AS fixture_seats(seat_number)
ON CONFLICT ("Id") DO NOTHING;
