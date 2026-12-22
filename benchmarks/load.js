import execution from 'k6/execution';
import http from 'k6/http';
import { Counter, Trend } from 'k6/metrics';

const baseUrl = __ENV.BASE_URL || 'http://localhost:8080';
const runId = __ENV.RUN_ID;
const workload = __ENV.WORKLOAD;
const vus = Number(__ENV.VUS || 50);
const duration = __ENV.DURATION || '30s';
const iterations = Number(__ENV.ITERATIONS || 10000);
const tripsPerVu = 40;
const seatsPerTrip = 30;
const seatsPerVu = tripsPerVu * seatsPerTrip;

const filters = [
  'origin=mumbai&destination=pune',
  'origin=pune&destination=mumbai',
  'origin=bengaluru&destination=mysuru',
  'origin=mumbai',
];

const cycle = [
  'search', 'search', 'availability', 'search', 'holdToConfirm',
  'search', 'availability', 'search', 'confirm', 'search',
  'holdToCancel', 'search', 'availability', 'search', 'cancel',
  'search', 'search', 'availability', 'search', 'search',
];

const metrics = {};
for (const operation of ['search', 'availability', 'hold', 'confirm', 'cancel']) {
  metrics[operation] = {
    count: new Counter(`${operation}_requests`),
    duration: new Trend(`${operation}_latency`, true),
  };
}
const errors = new Counter('unexpected_responses');
const skipped = new Counter('skipped_followups');
const conflicts = new Counter('conflicts');
const serverErrors = new Counter('server_errors');

if (!runId || !/^[A-Za-z0-9-]{1,40}$/.test(runId) || !Number.isInteger(vus) || vus < 1 || vus > 200) {
  throw new Error('Supply a fresh RUN_ID and a VUS count from 1 to 200.');
}
if (!['mixed', 'search'].includes(workload) || !Number.isInteger(iterations) || iterations < 1) {
  throw new Error('Supply WORKLOAD=mixed or search and a positive ITERATIONS count.');
}

export const options = {
  discardResponseBodies: true,
  systemTags: ['method', 'name', 'status', 'scenario', 'expected_response', 'error_code'],
  scenarios: {
    load: workload === 'mixed'
      ? { executor: 'constant-vus', vus, duration, gracefulStop: '15s' }
      : { executor: 'shared-iterations', vus, iterations, maxDuration: '2m' },
  },
  summaryTrendStats: ['med', 'p(95)', 'p(99)'],
};

function send(operation, method, path, expectedStatus, body, key) {
  const parameters = { timeout: '15s', tags: { operation, name: operation } };
  if (operation === 'hold') {
    parameters.headers = { 'Content-Type': 'application/json', 'Idempotency-Key': key };
    parameters.responseType = 'text';
  }

  const response = http.request(method, `${baseUrl}${path}`, body, parameters);
  metrics[operation].count.add(1);
  metrics[operation].duration.add(response.timings.duration);
  errors.add(response.status !== expectedStatus ? 1 : 0);
  conflicts.add(response.status === 409 ? 1 : 0);
  serverErrors.add(response.status >= 500 ? 1 : 0);
  return response;
}

function search(index) {
  send('search', 'GET', `/trips?${filters[index % filters.length]}`, 200);
}

function fixtureId(prefix, number) {
  return `${prefix}-0000-4000-8000-${number.toString(16).padStart(12, '0')}`;
}

function runMixed() {
  const vu = execution.vu.idInTest - 1;
  const iteration = execution.vu.iterationInScenario;
  if (iteration >= seatsPerVu - 1) {
    execution.test.abort('A virtual user reached the end of its seat inventory. Increase the fixture before retrying.');
  }
  const baseTrip = vu * tripsPerVu;
  const baseSeat = vu * seatsPerVu;
  const availabilityTrip = fixtureId('20000000', baseTrip + 1);
  let searchIndex = 12 * iteration + vu;
  let toConfirm;
  let toCancel;

  function hold(seatIndex, purpose) {
    const tripId = fixtureId('20000000', baseTrip + Math.floor(seatIndex / seatsPerTrip) + 1);
    const seatId = fixtureId('30000000', baseSeat + seatIndex + 1);
    const key = `perf-${runId}-${vu}-${iteration}-${purpose}`;
    const response = send('hold', 'POST', '/reservations', 201, JSON.stringify({ tripId, seatId }), key);
    return response.status === 201 ? response.json('id') : null;
  }

  function followUp(id, operation, method, suffix, status) {
    if (id) {
      send(operation, method, `/reservations/${id}${suffix}`, status);
    } else {
      skipped.add(1);
    }
  }

  const actions = {
    search: () => search(searchIndex++),
    availability: () => send('availability', 'GET', `/trips/${availabilityTrip}/seats`, 200),
    holdToConfirm: () => { toConfirm = hold(iteration + 1, 'confirm'); },
    holdToCancel: () => { toCancel = hold(0, 'cancel'); },
    confirm: () => followUp(toConfirm, 'confirm', 'POST', '/confirm', 200),
    cancel: () => followUp(toCancel, 'cancel', 'DELETE', '', 204),
  };

  for (const action of cycle) {
    actions[action]();
  }
}

export default function () {
  if (workload === 'search') {
    search(execution.scenario.iterationInTest);
  } else {
    runMixed();
  }
}

export function handleSummary(data) {
  const values = (name) => data.metrics[name]?.values || {};
  const requests = values('http_reqs').count || 0;
  const failed = values('unexpected_responses').count || 0;
  const latency = (name) => ({
    p50_ms: values(name).med,
    p95_ms: values(name)['p(95)'],
    p99_ms: values(name)['p(99)'],
  });
  const operations = {};
  for (const operation of Object.keys(metrics)) {
    if (values(`${operation}_requests`).count) {
      operations[operation] = {
        count: values(`${operation}_requests`).count,
        ...latency(`${operation}_latency`),
      };
    }
  }

  const result = {
    runId, workload, vus, requests,
    requests_per_second: values('http_reqs').rate,
    ...latency('http_req_duration'),
    errors: failed,
    error_percent: requests > 0 ? 100 * failed / requests : null,
    conflicts: values('conflicts').count || 0,
    server_errors: values('server_errors').count || 0,
    skipped_followups: values('skipped_followups').count || 0,
    operations,
  };
  return { stdout: `RESULT ${JSON.stringify(result)}\n` };
}
