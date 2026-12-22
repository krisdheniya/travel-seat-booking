\set ON_ERROR_STOP on

SELECT set_config('benchmark.run_id', :'run_id', false),
       set_config('benchmark.expected_holds', :'expected_holds', false),
       set_config('benchmark.expected_confirmed', :'expected_confirmed', false),
       set_config('benchmark.expected_cancelled', :'expected_cancelled', false);

DO $$
DECLARE
    prefix text := 'perf-' || current_setting('benchmark.run_id') || '-';
    expected integer := current_setting('benchmark.expected_holds')::integer;
    expected_confirmed integer := current_setting('benchmark.expected_confirmed')::integer;
    expected_cancelled integer := current_setting('benchmark.expected_cancelled')::integer;
    records bigint;
    reservations_for_keys bigint;
    confirmed bigint;
    cancelled bigint;
BEGIN
    SELECT count(*), count(DISTINCT r."Id"), count(*) FILTER (WHERE r."Status" = 'Confirmed'),
           count(*) FILTER (WHERE r."Status" = 'Cancelled')
    INTO records, reservations_for_keys, confirmed, cancelled
    FROM idempotency_records i JOIN reservations r ON r."Id" = i."ReservationId"
    WHERE starts_with(i."Key", prefix);

    IF records <> expected OR reservations_for_keys <> expected OR confirmed <> expected_confirmed
        OR cancelled <> expected_cancelled THEN
        RAISE EXCEPTION 'Expected % holds, % confirmed and % cancelled. Found % records, % unique reservations, % confirmed and % cancelled.',
            expected, expected_confirmed, expected_cancelled, records, reservations_for_keys, confirmed, cancelled;
    END IF;

    IF EXISTS (
        SELECT 1 FROM reservations WHERE "Status" IN ('Held', 'Confirmed')
        GROUP BY "SeatId" HAVING count(*) > 1
    ) THEN
        RAISE EXCEPTION 'Multiple active reservations were found for a seat.';
    END IF;

    IF EXISTS (
        SELECT 1 FROM reservations r LEFT JOIN idempotency_records i ON i."ReservationId" = r."Id"
        WHERE i."Id" IS NULL
    ) THEN
        RAISE EXCEPTION 'A reservation was found without an idempotency record.';
    END IF;

    RAISE NOTICE 'Verified % reservations with idempotency records, % confirmed, % cancelled, and no double bookings.',
        reservations_for_keys, confirmed, cancelled;
END $$;
