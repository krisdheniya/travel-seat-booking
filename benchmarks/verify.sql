\set ON_ERROR_STOP on

SELECT set_config('benchmark.trip_id', :'trip_id', false),
       set_config('benchmark.run_id', :'run_id', false),
       set_config('benchmark.expected_holds', :'expected_holds', false);

DO $$
DECLARE
    trip uuid := current_setting('benchmark.trip_id')::uuid;
    prefix text := 'k6-' || current_setting('benchmark.run_id') || '-';
    expected integer := current_setting('benchmark.expected_holds')::integer;
    reservations_on_trip bigint;
    active_on_trip bigint;
    booked_with_run_keys bigint;
BEGIN
    SELECT count(*), count(*) FILTER (WHERE r."Status" IN ('Held', 'Confirmed'))
      INTO reservations_on_trip, active_on_trip
      FROM reservations r JOIN seats s ON s."Id" = r."SeatId"
      WHERE s."TripId" = trip;

    SELECT count(DISTINCT r."Id") INTO booked_with_run_keys
      FROM idempotency_records i
      JOIN reservations r ON r."Id" = i."ReservationId"
      JOIN seats s ON s."Id" = r."SeatId"
      WHERE s."TripId" = trip AND left(i."Key", length(prefix)) = prefix;

    IF reservations_on_trip <> expected OR active_on_trip <> expected OR booked_with_run_keys <> expected THEN
        RAISE EXCEPTION 'Expected % holds. Found % reservations, % active and % with run keys.',
            expected, reservations_on_trip, active_on_trip, booked_with_run_keys;
    END IF;

    IF EXISTS (
        SELECT 1 FROM reservations WHERE "Status" IN ('Held', 'Confirmed')
        GROUP BY "SeatId" HAVING count(*) > 1
    ) THEN
        RAISE EXCEPTION 'Multiple active reservations were found for a seat.';
    END IF;

    RAISE NOTICE 'Verified % active reservations, matching idempotency records, and one active reservation per seat.', expected;
END $$;
