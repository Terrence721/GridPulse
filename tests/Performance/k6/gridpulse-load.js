// GridPulse k6 load harness — drives the gateway HTTP surface and the
// dashboard's live anomaly-feed connection.
//
// Plain JS on purpose: k6 runs scripts in its own (goja) JavaScript sandbox and
// has NO TypeScript compiler, so a .ts file with type annotations would fail to
// parse. Keep this file JS.
//
// TARGETS
//   GATEWAY_URL / IDENTITY_URL are the host-mapped endpoints of the Aspire graph.
//   DCP assigns those .NET services RANDOM host ports per session, so they are
//   discovered at run time and injected as env vars (by .github/workflows/k6-load.yml
//   on CI, or by a local launcher that reads the Aspire dashboard's resource list).
//   CONSOLE_URL is the fixed Vite port. A run with no gateway/identity URL throws in
//   setup() rather than silently 404ing.
//
//   k6 run tests/Performance/k6/gridpulse-load.js
//   ... after exporting GATEWAY_URL, IDENTITY_URL (and optionally CONSOLE_URL,
//   SMOKE_TEST_CLIENT_SECRET, K6_VUS, K6_DURATION, K6_FEED_VUS).
//
// AUTH
//   A single client-credentials (grid-ops-console-smoke-test) token is minted once in
//   setup() and shared across every VU. It carries client_id but NO role claim, so the
//   role-gated routes answer 403, not 200 — that is correct and expected for an M2M
//   token. For a LOAD test either a 200 or a 403 proves the gateway ran its full
//   auth + proxy pipeline and answered quickly; a hang or 5xx is the real failure.
import http from 'k6/http';
import WebSocket from 'k6/ws';
import { check, sleep } from 'k6';
import { Counter } from 'k6/metrics';

// ── Targets (injected) ─────────────────────────────────────────────────────
const GATEWAY_URL = (__ENV.GATEWAY_URL || '').replace(/\/+$/, '');
const IDENTITY_URL = (__ENV.IDENTITY_URL || '').replace(/\/+$/, '');
const CONSOLE_URL = (__ENV.CONSOLE_URL || 'http://localhost:5107').replace(/\/+$/, '');
const SMOKE_TEST_CLIENT_SECRET = __ENV.SMOKE_TEST_CLIENT_SECRET || 'smoke-test-client-secret';

// The anomaly-feed WebSocket is the same gateway host, on the ws/wss scheme.
const GATEWAY_WS_BASE = GATEWAY_URL.replace(/^http/, 'ws').replace(/\/+$/, '');

const K6_DURATION = __ENV.K6_DURATION || '30s';
const feedConnectionsHeld = new Counter('anomaly-feed-connections-held');

function durationSeconds(raw) {
  const s = (raw || '30s').trim();
  let m = /^(\d+)s$/.exec(s);
  if (m) return Number(m[1]);
  m = /^(\d+)m$/.exec(s);
  if (m) return Number(m[1]) * 60;
  return 25;
}

// ── Test options ────────────────────────────────────────────────────────────
export let options = {
  scenarios: {
    // The console's per-poll load: each VU cycles the RTK-Query API mix.
    api: { exec: 'apiPhase', vus: Number(__ENV.K6_VUS || 10), duration: K6_DURATION },
    // The dashboard's signature load: a handful of held SignalR live-feed
    // connections (anomaly feed) that stay open for the whole run.
    feed: { exec: 'feedPhase', vus: Number(__ENV.K6_FEED_VUS || 5), duration: K6_DURATION },
  },
};

// ── Token minting (client-credentials against Identity) ─────────────────────
function mintClientCredentialsToken() {
  const payload = new URLSearchParams();
  payload.append('grant_type', 'client_credentials');
  payload.append('client_id', 'grid-ops-console-smoke-test');
  payload.append('client_secret', SMOKE_TEST_CLIENT_SECRET);
  payload.append('scope', 'grid-ops-api');

  const tokenResp = http.post(
    `${IDENTITY_URL}/connect/token`,
    payload.toString(),
    { headers: { 'Content-Type': 'application/x-www-form-urlencoded' } },
  );
  if (tokenResp.status !== 200) {
    throw new Error(`Failed to mint client-credentials token: ${tokenResp.status} ${tokenResp.body}`);
  }
  const tokenData = JSON.parse(tokenResp.body);
  if (!tokenData.access_token) {
    throw new Error('No access_token in token response');
  }
  return tokenData.access_token;
}

// ── Setup: mint one token shared across all VUs ────────────────────────────
export function setup() {
  if (!GATEWAY_URL || !IDENTITY_URL) {
    throw new Error(
      'GATEWAY_URL / IDENTITY_URL must be set. Discover the host-mapped ports from the ' +
        'Aspire graph (the CI discovery step, or a local launcher reading the dashboard ' +
        'resource list) and export them before running k6.',
    );
  }
  return { token: mintClientCredentialsToken() };
}

// ── Phase 1: gateway HTTP surface (the console polling mix) ─────────────────
export function apiPhase(data) {
  const token = data.token;
  const headers = { Authorization: `Bearer ${token}` };

  const wo = http.get(`${GATEWAY_URL}/api/work-orders`, { headers, tags: { name: 'work-orders' } });
  check(wo, {
    'work-orders handled (200|403)': (r) => r.status === 200 || r.status === 403,
    'work-orders not 5xx': (r) => r.status < 500,
  });

  const outs = http.get(`${GATEWAY_URL}/api/outages`, { headers, tags: { name: 'outages' } });
  check(outs, {
    'outages handled (200|403)': (r) => r.status === 200 || r.status === 403,
    'outages not 5xx': (r) => r.status < 500,
  });

  const me = http.get(`${GATEWAY_URL}/api/me`, { headers, tags: { name: 'me' } });
  check(me, { 'me: 200': (r) => r.status === 200 });

  // Geocode relays to the external Census API — keep that external pressure modest
  // by exercising it on every 4th iteration rather than every poll.
  if (__ITER % 4 === 0) {
    const geo = http.get(
      `${GATEWAY_URL}/api/geocode?streetNumber=123&streetName=${encodeURIComponent('Michigan Ave')}`,
      { headers, tags: { name: 'geocode' } },
    );
    check(geo, { 'geocode: 200': (r) => r.status === 200 });
  }

  // The console SPA root (fixed Vite port): cheap, confirms the dashboard is serving.
  if (CONSOLE_URL) {
    const root = http.get(`${CONSOLE_URL}/`, { timeout: '10s', tags: { name: 'console-root' } });
    check(root, { 'console root: 200': (r) => r.status === 200 });
  }

  sleep(1);
}

// ── Phase 2: held SignalR live-feed connection (the dashboard anomaly feed) ──
export function feedPhase(data) {
  const token = data.token;

  // Negotiate a SignalR connection; the returned connectionId ties the WS to it.
  const neg = http.post(
    `${GATEWAY_URL}/hubs/anomaly-feed/negotiate?negotiateVersion=1`,
    { headers: { Authorization: `Bearer ${token}` }, tags: { name: 'anomaly-feed-negotiate' } },
  );
  check(neg, { 'anomaly-feed negotiate: 200': (r) => r.status === 200 });
  let connectionId = '';
  try {
    connectionId = JSON.parse(neg.body).connectionId || '';
  } catch (e) {
    /* tolerate: fall through to a WS without a pre-negotiated id */
  }

  const idParam = connectionId ? `id=${encodeURIComponent(connectionId)}&` : '';
  const wsUrl = `${GATEWAY_WS_BASE}/hubs/anomaly-feed?${idParam}access_token=${encodeURIComponent(
    token,
  )}&negotiateVersion=1`;

  // The gateway's JWT-bearer OnMessageReceived accepts ?access_token= on /hubs-scoped
  // requests, so the token rides in the WS query string rather than an Authorization
  // header (WebSockets can't set custom headers after the upgrade).
  const ws = new WebSocket(wsUrl);
  check(ws, { 'anomaly-feed socket open': (s) => s === 'open' });

  // Complete the SignalR JSON-protocol handshake so the hub registers us as a live
  // client; the hub then holds the socket open and pushes AnomalyDetected events.
  try {
    ws.send(JSON.stringify({ handshake: {}, version: 2 }));
  } catch (e) {
    /* tolerate */
  }
  feedConnectionsHeld.add(1);

  // Hold the live connection for the run — a dashboard tab does exactly this.
  // sleep() keeps the VU (and the socket) in flight for the period; k6 closes the
  // socket when the scenario VU ends. In a quiet window the hub may push nothing,
  // so the value here is the held-open socket, not a frame count.
  sleep(Math.max(2, durationSeconds(K6_DURATION) - 2));

  try {
    ws.close();
  } catch (e) {
    /* tolerate */
  }
}
