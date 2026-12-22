import { check, fail } from 'k6';
import execution from 'k6/execution';
import http from 'k6/http';
import { Counter, Trend } from 'k6/metrics';

const workload = __ENV.WORKLOAD;
const runId = __ENV.RUN_ID;
const tripId = __ENV.TRIP_ID;
const baseUrl = __ENV.BASE_URL || 'http://localhost:8080';
const contention = workload === 'contention';
const concurrency = Number(__ENV.VUS || (contention ? 50 : 30));

if (workload !== 'contention' && workload !== 'independent') {
  throw new Error('Set WORKLOAD to contention or independent.');
}
if (!runId || !/^[A-Za-z0-9-]{1,40}$/.test(runId) || !tripId) {
  throw new Error('Set a fresh RUN_ID using letters, digits or hyphens, and set TRIP_ID.');
}
if (!Number.isSafeInteger(concurrency) || concurrency < 1) {
  throw new Error('VUS must be a positive integer.');
}

const requests = new Counter('hold_requests');
const created = new Counter('holds_created');
const conflicts = new Counter('business_conflicts');
const durations = new Trend('hold_duration', true);
const holdStatuses = http.expectedStatuses(201, 409);

export const options = {
  scenarios: {
    hold: { executor: 'per-vu-iterations', vus: concurrency, iterations: 1, maxDuration: '30s' },
  },
  summaryTrendStats: ['med', 'p(95)'],
  thresholds: {
    hold_requests: [`count==${concurrency}`],
    holds_created: [`count==${contention ? 1 : concurrency}`],
    business_conflicts: [`count==${contention ? concurrency - 1 : 0}`],
    'http_req_failed{operation:hold}': ['rate==0'],
    checks: ['rate==1'],
  },
};

export function setup() {
  const response = http.get(`${baseUrl}/trips/${tripId}/seats`);
  if (response.status !== 200) {
    fail(`Seat discovery returned HTTP ${response.status} for trip ${tripId}.`);
  }
  const seats = response.json().filter((seat) => seat.available).map((seat) => seat.id);
  const required = contention ? 1 : concurrency;
  if (seats.length < required) {
    fail(`Expected at least ${required} available seats on a fresh trip, found ${seats.length}.`);
  }
  return seats.slice(0, required);
}

export default function (seats) {
  const iteration = execution.scenario.iterationInTest;
  const seatId = contention ? seats[0] : seats[iteration];
  const response = http.post(`${baseUrl}/reservations`, JSON.stringify({ tripId, seatId }), {
    headers: {
      'Content-Type': 'application/json',
      'Idempotency-Key': `k6-${runId}-${iteration}`,
    },
    responseCallback: holdStatuses,
    tags: { operation: 'hold' },
  });

  const held = response.status === 201;
  const seatConflict = response.status === 409 && response.json('code') === 'seat_unavailable';
  requests.add(1);
  created.add(held ? 1 : 0);
  conflicts.add(seatConflict ? 1 : 0);
  durations.add(response.timings.duration);
  check(response, { 'hold created or expected seat conflict': () => held || (contention && seatConflict) });
}
