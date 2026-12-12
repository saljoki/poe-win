// A04 alpha client guards: strict validation, envelope handling, feed atomicity, idempotency and the seat gate.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiError } from '../../src/Poe.Collaboration.Web/wwwroot/api.mjs';
import {
  AlphaAttempts, AlphaFeed, SETUP_TEXT, alphaRequest, alphaRoomPath, canSelect, fixed, parseEvent, parseMessage, parseRoom, parseStatus
} from '../../src/Poe.Collaboration.Web/wwwroot/alpha.mjs';
import { AGENTS, alphaService, nativeAgents } from './alpha-fake.mjs';

const ROOM = '62000000-0000-4000-8000-000000000001';
const SYSTEM = '7a1e4d2c-0b9f-4c6e-9d3a-5e8f1b2c3d4e';
const clone = v => structuredClone(v);
const invalid = fn => assert.throws(fn, e => e instanceof ApiError && e.code === 'invalidResponse');
const limits = { maxRounds: 2, maxTurns: 5, turnTimeoutSeconds: 60, roomTimeoutSeconds: 600, contextBytes: 65536 };
function status() {
  return { enabled: true, runtime: 'native', activeRoomId: null, maxActiveRooms: 1, seats: { min: 2, max: 3 }, briefMaxBytes: 8192, titleMaxBytes: 256,
    roleMaxBytes: 128, limits: { defaults: { ...limits }, max: { ...limits } }, modes: [{ code: 'roundtable', version: 1, label: 'Roundtable', available: true, reason: null }],
    agents: nativeAgents() };
}
function room() {
  return { roomId: ROOM, title: 'T', mode: { code: 'roundtable', version: 1 }, runtime: 'native', state: 'running', version: 4,
    createdUtc: '2026-12-12T10:00:00Z', updatedUtc: '2026-12-12T10:01:00Z', seatCount: 2, brief: 'B', limits: { ...limits },
    seats: [{ agentId: AGENTS.claude, role: 'A', displayName: 'Claude', provider: 'claudeCode', runtime: 'native', health: 'ready', turnStatus: null },
      { agentId: AGENTS.codex, role: 'B', displayName: 'Codex', provider: 'codex', runtime: 'native', health: 'ready', turnStatus: 'success' }],
    progress: { completedRounds: 1, completedTurns: 2 }, usage: { state: 'partial', inputTokens: 1, outputTokens: null }, hold: null, error: null,
    outcome: { synthesis: null, disagreements: [{ text: 'x', agentIds: [AGENTS.codex] }] }, allowedActions: ['pause', 'cancel', 'steer'] };
}
function message(sequence, extra = {}) {
  return { messageId: '72000000-0000-4000-8000-' + String(sequence).padStart(12, '0'), roomId: ROOM, sequence, senderKind: 'agent', senderId: AGENTS.claude,
    recipientIds: [], kind: 'proposal', replyTo: null, turnId: null, createdUtc: '2026-12-12T10:00:00Z', content: 'hi', artifacts: [], provenance: 'fixture',
    visibility: 'room', round: 1, phase: 'assessment', ...extra };
}

test('status: valid shape passes and every protected field is checked', () => {
  parseStatus(status());
  const breaks = [
    s => { s.enabled = false; }, s => { s.runtime = 'cloud'; }, s => { s.activeRoomId = 'x'; }, s => { s.seats.max = 1; },
    s => { s.limits.max.turnTimeoutSeconds = 900; }, s => { s.modes = []; }, s => { s.modes[0].available = 'yes'; },
    s => { s.agents[0].displayName = ''; }, s => { s.agents[0].provider = 'openai'; }, s => { s.agents[0].enrollment = 'pending'; },
    s => { s.agents[0].health = 'fine'; }, s => { s.agents[0].selectable = 1; }, s => { s.agents[0].setup = 'Bad Code'; },
    s => { s.agents[1].agentId = s.agents[0].agentId; }, s => { s.agents[0].runtime = 'synthetic'; },
    s => { s.agents[0].usage.state = 'exact'; }, s => { s.agents[0].usage.hold = { code: 'x', untilUtc: 'never' }; }, s => { s.agents.length = 65; s.agents.fill(s.agents[0]); },
    s => { delete s.agents[0].usage; }, s => { s.agents[0].blockedReason = '<script>'; }
  ];
  for (const change of breaks) { const s = status(); change(s); invalid(() => parseStatus(s)); }
});

test('seat gate: only enrolled, ready, unheld, selectable, mode-capable agents', () => {
  const [ready, , eligible, disabled] = nativeAgents();
  assert.equal(canSelect(ready, 'roundtable'), true);
  assert.equal(canSelect(eligible, 'roundtable'), false);
  assert.equal(canSelect(disabled, 'roundtable'), false);
  for (const change of [a => { a.selectable = false; }, a => { a.enrollment = 'eligible'; }, a => { a.health = 'usageLimited'; },
    a => { a.usage.hold = { code: 'usageHold', untilUtc: null }; }, a => { a.modes = ['debate']; }]) {
    const a = clone(ready); change(a); assert.equal(canSelect(a, 'roundtable'), false);
  }
});

test('room: invariants that stop a mislabelled or impossible room', () => {
  parseRoom(room(), ROOM);
  invalid(() => parseRoom(room(), '62000000-0000-4000-8000-000000000002'));
  const breaks = [
    r => { r.runtime = 'synthetic'; }, r => { r.seats[0].runtime = 'synthetic'; }, r => { r.seats[0].provider = 'synthetic'; },
    r => { r.seatCount = 3; }, r => { r.seats[1].agentId = r.seats[0].agentId; }, r => { r.state = 'completed'; },
    r => { r.allowedActions = ['launch']; }, r => { r.allowedActions = ['pause', 'pause']; }, r => { r.hold = { code: 'usageHold', agentId: AGENTS.antigravity }; },
    r => { r.outcome.disagreements[0].agentIds = [AGENTS.antigravity]; }, r => { r.progress.completedTurns = 99; }, r => { r.brief = 5; },
    r => { r.usage.inputTokens = -1; }, r => { r.error = { code: 'Some Text' }; }, r => { r.version = 0; }, r => { r.seats[0].turnStatus = 'ok'; },
    r => { r.outcome.synthesis = { messageId: 'x', content: 'y' }; }, r => { r.limits.turnTimeoutSeconds = 700; }
  ];
  for (const change of breaks) { const r = room(); change(r); invalid(() => parseRoom(r, ROOM)); }
  const mixed = room(); mixed.seats[1].runtime = 'synthetic'; mixed.seats[1].provider = 'synthetic'; mixed.runtime = 'mixed'; parseRoom(mixed, ROOM);
  const done = room(); done.state = 'completed'; done.allowedActions = []; parseRoom(done, ROOM);
});

test('messages and events: room binding, sender and phase checks', () => {
  parseMessage(message(1), ROOM);
  for (const extra of [{ roomId: AGENTS.claude }, { senderKind: 'system' }, { phase: 'chat' }, { kind: 'shout' }, { content: '' }, { round: 9 },
    { recipientIds: [AGENTS.claude, AGENTS.claude] }, { createdUtc: 'yesterday' }])
    invalid(() => parseMessage(message(1, extra), ROOM));
  parseMessage(message(1, { senderKind: 'system', senderId: SYSTEM }), ROOM);
  parseEvent({ roomId: ROOM, sequence: 1, createdUtc: '2026-12-12T10:00:00Z', kind: 'stateChanged', state: 'paused', reason: 'hostStopped', turn: null, message: null }, ROOM);
  invalid(() => parseEvent({ roomId: ROOM, sequence: 1, createdUtc: '2026-12-12T10:00:00Z', kind: 'stateChanged', state: 'paused', reason: 'Host Stopped', turn: null }, ROOM));
});

test('feed: a page applies whole or not at all and the cursor never moves back', async () => {
  const feed = new AlphaFeed(parseMessage), rows = [];
  const page = data => async () => data;
  await feed.read('/m', ROOM, r => rows.push(r), page({ items: [message(1), message(2)], nextCursor: 3 }));
  assert.equal(rows.length, 2); assert.equal(feed.after, 3);
  for (const bad of [{ items: [message(4), message(4)], nextCursor: 5 }, { items: [message(4), { ...message(5), roomId: AGENTS.codex }], nextCursor: 5 },
    { items: [message(2)], nextCursor: 3 }, { items: [], nextCursor: 2 }, { items: [message(9)], nextCursor: 8 }, { items: 'x', nextCursor: 9 }]) {
    await assert.rejects(feed.read('/m', ROOM, r => rows.push(r), page(bad)), e => e.code === 'invalidResponse');
    assert.equal(rows.length, 2); assert.equal(feed.after, 3);
  }
});

test('request: feature detection, envelopes, error codes and operator headers', async () => {
  const respond = (status, body) => async (url, options) => { respond.last = { url, options }; return new Response(body === undefined ? '' : JSON.stringify(body), { status }); };
  assert.equal(await alphaRequest('/status', undefined, respond(404)), null);
  await assert.rejects(alphaRequest('/rooms', undefined, respond(404)), e => e.code === 'invalidResponse');
  await assert.rejects(alphaRequest('/status', undefined, respond(401)), e => e.code === 'unauthorized');
  await assert.rejects(alphaRequest('/status', undefined, respond(200, { schemaVersion: 2, data: {} })), e => e.code === 'invalidResponse');
  await assert.rejects(alphaRequest('/status', undefined, respond(200, { schemaVersion: 1, data: [] })), e => e.code === 'invalidResponse');
  await assert.rejects(alphaRequest('/status', undefined, respond(500, { schemaVersion: 1, data: { code: 'toString' } })), e => e.code === 'invalidResponse');
  await assert.rejects(alphaRequest('/rooms', {}, respond(403, { schemaVersion: 1, data: { code: 'denied' } })), e => e.code === 'denied' && /key or token/.test(e.message));
  const fetcher = respond(200, { schemaVersion: 1, data: { ok: 1 } });
  await alphaRequest('/rooms/x/start', { a: 1 }, fetcher);
  assert.equal(respond.last.options.headers['X-Poe-Operator'], '1');
  assert.equal(respond.last.options.redirect, 'error');
  assert.deepEqual(JSON.parse(respond.last.options.body), { schemaVersion: 1, data: { a: 1 } });
  assert.throws(() => alphaRoomPath('../status'), e => e.code === 'invalidInput');
});

test('attempts: one key per unresolved attempt; kept only across ambiguous outcomes', () => {
  let n = 0; const attempts = new AlphaAttempts(() => 'k' + (++n));
  const a = attempts.body('/p', { x: 1 }, 3);
  assert.equal(attempts.body('/p', { x: 1 }, 3).body.idempotencyKey, 'k1');
  assert.equal(attempts.body('/p', { x: 1 }, 4).body.idempotencyKey, 'k2');
  attempts.settle(a.signature, new ApiError('unavailable'));
  assert.equal(attempts.body('/p', { x: 1 }, 3).body.idempotencyKey, 'k1');
  attempts.settle(a.signature, new TypeError('network'));
  assert.equal(attempts.body('/p', { x: 1 }, 3).body.idempotencyKey, 'k1');
  attempts.settle(a.signature, new ApiError('invalidResponse'));
  assert.equal(attempts.body('/p', { x: 1 }, 3).body.idempotencyKey, 'k1');
  attempts.settle(a.signature, new ApiError('conflict'));
  assert.equal(attempts.body('/p', { x: 1 }, 3).body.idempotencyKey, 'k3');
  attempts.settle(a.signature);
  assert.equal(attempts.body('/p', { x: 1 }, 3).body.idempotencyKey, 'k4');
});

test('labels: unknown codes never select fixed guidance text', () => {
  assert.equal(fixed(SETUP_TEXT, 'toString'), 'To string');
  assert.equal(fixed(SETUP_TEXT, 'signInRequired'), SETUP_TEXT.signInRequired);
});

test('mock A01 routes: replay, conflict, stale version, ineligible seat and secret refusal', async () => {
  const handle = alphaService({});
  const origin = 'http://127.0.0.1:1';
  const call = (method, path, data) => handle(new Request(origin + '/api/v1/collaboration/alpha' + path, { method,
    headers: { Origin: origin, 'X-Poe-Operator': '1', 'Content-Type': 'application/json' }, body: data && JSON.stringify({ schemaVersion: 1, data }) }), true);
  const key = '82000000-0000-4000-8000-000000000001';
  const create = { idempotencyKey: key, title: 'T', mode: { code: 'roundtable', version: 1 }, brief: 'B', limits, classification: 'nonSensitive',
    seats: [{ agentId: AGENTS.claude, role: 'A', expectedEnrollmentRevision: 3 }, { agentId: AGENTS.codex, role: 'B', expectedEnrollmentRevision: 2 }] };
  const first = await (await call('POST', '/rooms', create)).json();
  const again = await (await call('POST', '/rooms', create)).json();
  assert.deepEqual(first, again);
  assert.equal((await call('POST', '/rooms', { ...create, title: 'U' })).status, 409);
  parseRoom(first.data, first.data.roomId);
  const id = first.data.roomId;
  assert.equal((await call('POST', '/rooms/' + id + '/start', { idempotencyKey: '82000000-0000-4000-8000-000000000002', expectedVersion: 99 })).status, 409);
  for (const seat of [AGENTS.antigravity, AGENTS.disabled])
    assert.equal((await call('POST', '/rooms', { ...create, idempotencyKey: '82000000-0000-4000-8000-00000000000' + (seat === AGENTS.disabled ? '3' : '4'),
      seats: [create.seats[0], { agentId: seat, role: 'X', expectedEnrollmentRevision: seat === AGENTS.disabled ? 1 : 0 }] })).status, 403);
  assert.equal((await call('POST', '/rooms', { ...create, idempotencyKey: '82000000-0000-4000-8000-000000000005', brief: 'token sk-abcdefghij' })).status, 403);
  assert.equal((await handle(new Request(origin + '/api/v1/collaboration/alpha/status'), false)).status, 401);
});
