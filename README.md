# Concurrent Seat Reservation API

A .NET 10 and ASP.NET Core Web API for travel seat holds, confirmation, cancellation, and rebooking. PostgreSQL 17 coordinates concurrent bookings and enforces one active reservation per seat. Redis 7 caches trip searches.

## Start locally

Install Docker with Docker Compose v2. The container workflow includes the .NET runtime. Building and testing on the host also requires the .NET 10 SDK.

```bash
cp .env.example .env
docker compose up --build -d --wait
curl -fsS http://localhost:8080/health
```

In PowerShell, use `Copy-Item .env.example .env` and `curl.exe`. Open [Swagger UI](http://localhost:8080/swagger/index.html) or the [OpenAPI document](http://localhost:8080/swagger/v1/swagger.json).

Compose waits for PostgreSQL, runs the `migrate` service once, then starts the API after the migration succeeds. PostgreSQL data persists across `docker compose down`. The first seed creates four trips departing in two or three days, with 30 seats per trip. Repeat runs retain those trips and their original departures. Use a fresh database for a new set of future departures.

To apply migrations and seed explicitly, run the following while the API is stopped. Run one migration process per database.

```bash
docker compose stop api
docker compose up -d --wait postgres redis
docker compose run --build --rm migrate
docker compose up -d --wait api
```

The one-shot container runs the same command available on the host. Set `ConnectionStrings__Postgres` to your PostgreSQL connection string first. The demo service is exposed on local port `55432` and Redis is exposed on `6379`.

```bash
dotnet run --project src/SeatReservation.Api -- --migrate-and-seed
```

## API

| Method | Route | Success |
| --- | --- | --- |
| `GET` | `/health` | `200` if the API is running |
| `GET` | `/trips?origin=&destination=&date=` | `200` with matching trips |
| `GET` | `/trips/{tripId}/seats` | `200` with current seat availability |
| `POST` | `/reservations` | `201` with a new hold and `Location`, or `200` for a replay |
| `GET` | `/reservations/{id}` | `200` with the reservation and its effective status |
| `POST` | `/reservations/{id}/confirm` | `200` with the confirmed reservation, including repeat confirmations |
| `DELETE` | `/reservations/{id}` | `204` for cancellation, repeat cancellation, or an expired hold |

Cities are matched exactly after trimming and ignoring case. Dates use the UTC calendar and accept `yyyy-MM-dd`. Departed trips list every seat as unavailable. Holds last five minutes by default and expire at departure if it comes sooner. Timestamps are serialized in UTC.

Errors use Problem Details. Invalid requests return `400` and unknown or mismatched resources return `404`. `409` responses include a `code` such as `seat_unavailable`, `idempotency_conflict`, `trip_departed`, `hold_expired`, or `invalid_reservation_state`.

```bash
base=http://localhost:8080
trip=10000000-0000-4000-8000-000000000001
curl -fsS "$base/trips?origin=mumbai&destination=pune"
curl -fsS "$base/trips/$trip/seats"

seat='<available seat ID from the previous response>'
curl -i -X POST "$base/reservations" \
  -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: demo-hold-001' \
  --data "{\"tripId\":\"$trip\",\"seatId\":\"$seat\"}"

reservation='<reservation ID from the Location header or JSON response>'
curl -fsS "$base/reservations/$reservation"
curl -fsS -X POST "$base/reservations/$reservation/confirm"
curl -i -X DELETE "$base/reservations/$reservation"
```

Reuse `demo-hold-001` with the same payload to see an idempotent replay. Use a fresh key to book again after cancellation. Keys are globally unique in this anonymous demo and have a maximum length of 128 characters.

## Design

Controllers validate requests and translate service results into HTTP responses. Services use scoped EF Core contexts for persistence. Each write uses a PostgreSQL `READ COMMITTED` transaction and locks the owning seat row with parameterized `SELECT … FOR UPDATE`. Hold creation, confirmation, cancellation, and background expiration all acquire that lock before evaluating reservation state. The partial unique index provides a database backstop for `Held` and `Confirmed` rows.

Hold creation cleans up a stale hold before inserting the replacement. The reservation and its idempotency record commit together. An idempotency key maps to a hash of the validated trip and seat IDs. If requests on different seats race for the same key, the losing transaction rolls back and checks the winning record through a fresh database context. Same-payload replays use the original expiry and report the reservation’s current effective status.

The worker checks up to 100 candidates every 15 seconds by default, with a fresh scope per batch and a short transaction per candidate. `Reservations__HoldTtlSeconds`, `Expiration__IntervalSeconds`, `Expiration__BatchSize`, and `Expiration__Enabled` configure behavior. New holds reclaim expired reservations synchronously, including when the worker is disabled.

Trip searches use cache-aside with normalized filter keys and a 60-second TTL. `ConnectionStrings__Redis` enables Redis. Cache timeouts or errors fall back to PostgreSQL. Seat availability and reservation state always come from PostgreSQL.

This is a seeded, single-service demo with anonymous requests and simulated payment confirmation. Availability can change between reading the seat list and requesting a hold. The hold response is authoritative.

## Tests

Docker must be running. Testcontainers starts PostgreSQL 17 and Redis 7, and the integration fixture creates an isolated database per test.

```bash
dotnet restore SeatReservation.sln
dotnet build SeatReservation.sln --configuration Release --no-restore -warnaserror
dotnet test SeatReservation.sln --configuration Release --no-build
```

The suite covers lifecycle and validation, the database uniqueness backstop, 50 concurrent holds on one seat, independent seats, concurrent idempotent retries and cross-seat rollback, expiry and lifecycle races, Redis cache behavior and fallback, and repeated worker cleanup. GitHub Actions runs the same build and test commands on Linux.

The local Release build completed with zero warnings and all 14 tests passed against PostgreSQL and Redis containers.

## Benchmark

Run the following from the repository root in Bash. It uses a fresh Compose database on separate local ports and runs k6 through Docker. Each virtual user sends one hold request. The contention workload expects one `201` and 49 `seat_unavailable` conflicts. The independent workload expects 30 holds on distinct seats. k6 reports hold throughput and latency, and PostgreSQL checks the resulting rows and idempotency records immediately after each burst.

```bash
export API_PORT=18080 POSTGRES_PORT=55433 REDIS_PORT=16379
project="seat-booking-bench-$(date +%s)"
docker compose -p "$project" up --build -d --wait

run_benchmark() {
  local workload="$1" vus="$2" expected="$3" trip="$4" run_id="$1-$(date +%s)"
  docker run --rm -i --network "${project}_default" \
    -e BASE_URL=http://api:8080 -e "WORKLOAD=$workload" -e "VUS=$vus" \
    -e "TRIP_ID=$trip" -e "RUN_ID=$run_id" \
    grafana/k6:1.5.0 run --no-usage-report - < benchmarks/hold.js || return

  docker compose -p "$project" exec -T postgres psql -U seat_reservation -d seat_reservation \
    -v "trip_id=$trip" -v "run_id=$run_id" -v "expected_holds=$expected" < benchmarks/verify.sql
}

run_benchmark contention 50 1 10000000-0000-4000-8000-000000000001
run_benchmark independent 30 30 10000000-0000-4000-8000-000000000002

# Remove this benchmark project's containers and disposable database volume.
docker compose -p "$project" down -v
```

Measured on December 22, 2026 with k6 1.5.0 and the API on the same Docker Desktop WSL2 engine. The host used an AMD Ryzen 7 5800HS with 8 cores and 16 threads. Docker reported 16 vCPUs and 7.46 GiB of memory. The contention burst ran first after startup. The independent burst followed on a different fresh trip.

| Workload | VUs | Holds | Conflicts | Hold requests/s | p50 | p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| One seat | 50 | 1 | 49 | 76.80 | 426.10 ms | 514.61 ms |
| Independent seats | 30 | 30 | 0 | 459.60 | 45.85 ms | 48.96 ms |

Both bursts recorded zero failed HTTP requests under the configured expectations. PostgreSQL verified the active reservation counts, matching idempotency records, and the one-active-reservation-per-seat invariant after each run. The measurements describe single bursts on this local setup.

The [extended performance suite](benchmarks/performance.md) adds sustained and mixed traffic, a 10–200-client scaling series, higher contention and idempotency bursts, and a 10,000-request Redis comparison.
