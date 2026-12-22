# Extended performance tests

Run the suite from the repository root with Docker Desktop running and ports `18445`, `55445`, and `16445` available.

```powershell
./benchmarks/run-perf.ps1
```

Use `-Suite Burst`, `-Suite Redis`, or `-Suite Load` to run a subset. The script creates a separate Compose project and PostgreSQL volume, prints the results and log directory, and removes the test stack at the end. Each timed sample starts with an empty reservation history in the benchmark database. The development database stays outside that Compose project.

The suite uses one API container, PostgreSQL 17, Redis 7, and k6 1.5.0 on the same Docker Desktop engine. The benchmark sets API logging to Warning and raises PostgreSQL's connection limit to 110 so the SQL verifier has headroom alongside the default API connection pool.

The 500-client contention test and the 100-client idempotency test each release one request per virtual user at a shared start time. A `409 seat_unavailable` counts as a successful business outcome in the contention test. PostgreSQL verifies the active row, associated idempotency record, and uniqueness invariant. The idempotency test also compares all returned reservation IDs against the stored ID.

The sustained, scaling, and mixed samples use the same repeating mix of 12 trip searches, 4 seat availability checks, 2 holds, 1 confirmation, and 1 cancellation. The load fixture creates 8,000 trips and 240,000 seats so each virtual user can own its seat inventory. The timed requests use real holds for both follow-up operations. The sustained run uses 50 clients for 60 seconds. Each scaling level and the separate mixed run last 30 seconds. The suite warms the API before testing, groups k6 metrics by endpoint, and verifies booking rows, state transitions, idempotency records, and per-seat uniqueness after every sample.

The Redis comparison sends 10,000 searches per mode with 50 clients across four repeating filters. Each mode receives 200 warm-up requests excluded from the measurements. Redis `INFO` counters measure hits and misses. PostgreSQL's `pg_stat_statements` counts trip queries during each measured run.

## Measured results

These measurements were taken on December 22, 2026 with Docker Desktop on WSL2. The Docker engine reported 16 vCPUs and 7.46 GiB of memory. Throughput is the k6 HTTP request rate. Latencies are HTTP request duration percentiles.

### Reservation bursts

| Test | Requests | New holds | Expected conflicts | Successful replays | Unexpected responses | p95 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| One seat, distinct keys | 500 | 1 | 499 | 0 | 0 | 1.96 s |
| One seat, identical key | 100 | 1 | 0 | 99 | 0 | 79.67 ms |

PostgreSQL verified one reservation and one idempotency record for each burst. All 100 idempotency responses returned the stored reservation ID. The database checks found zero duplicate active reservations.

### Redis comparison

| Cache | Searches | Requests/s | p50 | p95 | p99 | Redis hits/misses | PostgreSQL trip queries |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Disabled | 10,000 | 6,429.83 | 6.70 ms | 13.65 ms | 19.78 ms | 0 / 0 | 10,000 |
| Enabled and warm | 10,000 | 12,533.61 | 3.25 ms | 7.29 ms | 11.02 ms | 10,000 / 0 | 0 |

Both runs had zero unexpected responses. For these four repeatedly requested filters, Redis reached a 100% warm-cache hit rate, eliminated the measured trip queries, and reduced p95 latency by 46.57%. Measured throughput was 1.95× the uncached rate.

### Sustained and mixed workloads

| Workload | Clients | Duration | Requests | Requests/s | p50 | p95 | p99 | Error rate |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Sustained | 50 | 60 s | 280,940 | 4,676.27 | 7.32 ms | 28.84 ms | 39.76 ms | 0% |
| Mixed | 50 | 30 s | 136,260 | 4,520.70 | 7.19 ms | 30.81 ms | 41.05 ms | 0% |

The sustained run sent 168,564 trip searches, 56,188 availability checks, 28,094 holds, 14,047 confirmations, and 14,047 cancellations. PostgreSQL verified all 28,094 reservation and idempotency records, with zero double bookings.

| Mixed operation | Requests | Share | p95 |
| --- | ---: | ---: | ---: |
| Trip search | 81,756 | 60% | 10.55 ms |
| Seat availability | 27,252 | 20% | 17.18 ms |
| Hold | 13,626 | 10% | 44.08 ms |
| Confirm | 6,813 | 5% | 34.07 ms |
| Cancel | 6,813 | 5% | 33.85 ms |

PostgreSQL verified the 13,626 mixed-workload reservations and their idempotency records, with 6,813 confirmed, 6,813 cancelled, and zero double bookings.

### Scaling

Each level ran for 30 seconds with the same endpoint mix.

| Clients | Requests | Requests/s | p50 | p95 | p99 | Error rate |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 88,420 | 2,942.66 | 1.31 ms | 9.54 ms | 12.66 ms | 0% |
| 25 | 119,280 | 3,966.93 | 4.06 ms | 17.62 ms | 23.00 ms | 0% |
| 50 | 120,180 | 3,989.01 | 8.45 ms | 33.26 ms | 44.34 ms | 0% |
| 100 | 148,420 | 4,914.56 | 14.86 ms | 51.20 ms | 69.11 ms | 0% |
| 200 | 161,980 | 5,332.26 | 27.53 ms | 94.41 ms | 120.59 ms | 0% |

Throughput rose by 81.2% between 10 and 200 clients, while p95 rose from 9.54 ms to 94.41 ms. Across all seven timed samples, the API completed 1,055,480 requests with zero unexpected responses. PostgreSQL verified 105,548 reservations and their idempotency records, with zero double bookings across the samples.
