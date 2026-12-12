// A04 alpha client guards against the A01 contract: strict validation, envelope handling, feed atomicity,
// idempotency and the seat gate.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiError } from '../../src/Poe.Collaboration.Web/wwwroot/api.mjs';
import {
  AlphaAttempts, AlphaFeed, REASON_TEXT, actionsOf, alphaPrefix, alphaRequest, alphaRoomPath, canSelect, commandPath, fixed, parseMessage, parseRoom,
  parseRoomList, parseStatus
} from '../../src/Poe.Collaboration.Web/wwwroot/alpha.mjs';
import { AGENTS, alphaPath, alphaService, syntheticCatalog } from './alpha-fake.mjs';

const ROOM = '62000000-0000-4000-8000-000000000001';
const clone = v => structuredClone(v);
const invalid = fn => assert.throws(fn, e => e instanceof ApiError && e.code === 'invalidResponse');
const availability = () => ({ mode: 'synthetic', native: { state: 'disabled', reason: 'runtimeNotEnabled' }, modes: ['roundtable'] });
function room() {
  return { id: ROOM, title: 'T', mode: 'roundtable', execution: 'synthetic', state: 'running', reason: null, allowedActions: ['steer', 'pause', 'cancel'],
    brief: 'B', deadlineUtc: '2026-12-12T11:00:00Z', revision: 4, participants: [{ agentId: AGENTS.a, role: 'A' }, { agentId: AGENTS.b, role: 'B' }],
    synthesis: null, disagreements: [{ agentId: AGENTS.b, text: 'x' }], updatedAtUtc: '2026-12-12T10:01:00Z' };
}
const message = (sequence, extra = {}) => ({ sequence, kind: 'assessment', agentId: AGENTS.a, toAgentId: null, text: 'hi', atUtc: '2026-12-12T10:00:00Z', ...extra });

test('the client and fixture use the A01 base path and discovery route', () => {
  assert.equal(alphaPrefix, '/api/v2/collaboration');
  assert.equal(alphaPath, alphaPrefix);
  assert.equal(commandPath(ROOM, 'editBrief'), '/rooms/' + ROOM + '/edit-brief');
  assert.throws(() => commandPath(ROOM, 'delete'), e => e.code === 'invalidInput');
  assert.throws(() => alphaRoomPath('../agents'), e => e.code === 'invalidInput');
});

test('status: availability and catalog are checked field by field', () => {
  parseStatus(availability(), syntheticCatalog());
  const breaks = [
    [s => { s.mode = 'cloud'; }], [s => { s.native = null; }], [s => { s.native.state = 'Off Now'; }], [s => { s.modes = []; }], [s => { s.modes = ['roundtable', 'roundtable']; }],
    [null, a => { a[0].id = 'x'; }], [null, a => { a[1].id = a[0].id; }], [null, a => { a[0].displayName = ''; }], [null, a => { a[0].mode = 'cloud'; }],
    [null, a => { a[0].enrollment = 'pending'; }], [null, a => { a[0].eligibility = 'maybe'; }], [null, a => { a[0].authorization = 'yes'; }],
    [null, a => { a[0].quota = 'plenty'; }], [null, a => { a[0].reason = '<script>'; }], [null, a => { a[0].selectable = 1; }],
    [null, a => { a[0].mode = 'native'; }], [null, a => { a.length = 101; a.fill(a[0]); }], [null, a => { delete a[0].quota; }]
  ];
  for (const [changeAvailability, changeAgents] of breaks) {
    const s = availability(), a = clone(syntheticCatalog());
    changeAvailability?.(s); changeAgents?.(a);
    invalid(() => parseStatus(s, a));
  }
  const mixed = availability(); mixed.mode = 'mixed'; const agents = clone(syntheticCatalog()); agents[0].mode = 'native'; parseStatus(mixed, agents);
});

test('seat gate: only enrolled, eligible, authorized, quota-available, selectable agents', () => {
  const catalog = syntheticCatalog();
  assert.deepEqual(catalog.filter(canSelect).map(a => a.id), [AGENTS.a, AGENTS.b, AGENTS.c]);
  for (const change of [a => { a.selectable = false; }, a => { a.enrollment = 'eligible'; }, a => { a.eligibility = 'blocked'; },
    a => { a.authorization = 'unverified'; }, a => { a.quota = 'held'; }, a => { a.reason = 'authRequired'; }, a => { a.reason = 'usageHeld'; }]) {
    const a = clone(catalog[0]); change(a); assert.equal(canSelect(a), false);
  }
});

test('room: invariants that stop a mislabelled, misattributed or impossible room', () => {
  parseRoom(room(), ROOM, syntheticCatalog());
  invalid(() => parseRoom(room(), '62000000-0000-4000-8000-000000000002'));
  const breaks = [
    r => { r.execution = 'native'; }, r => { r.participants.push(r.participants[0]); }, r => { r.participants.length = 1; },
    r => { r.state = 'completed'; }, r => { r.allowedActions = ['launch']; }, r => { r.allowedActions = ['pause', 'pause']; },
    r => { r.disagreements[0].agentId = AGENTS.c; }, r => { r.revision = 0; }, r => { r.brief = 'x'.repeat(4097); }, r => { r.title = ''; },
    r => { r.reason = 'Paused By Host'; }, r => { r.deadlineUtc = 'soon'; }, r => { r.synthesis = 5; }, r => { r.participants[0].role = ''; },
    r => { delete r.updatedAtUtc; }, r => { r.mode = 'Round Table'; }
  ];
  for (const change of breaks) { const r = room(); change(r); invalid(() => parseRoom(r, ROOM, syntheticCatalog())); }
  const done = room(); done.state = 'completed'; done.allowedActions = []; parseRoom(done, ROOM);
  const draft = room(); draft.state = 'draft'; draft.deadlineUtc = null; draft.brief = ''; parseRoom(draft, ROOM);
  invalid(() => parseRoomList([room(), room()]));
  invalid(() => parseRoomList({ items: [] }));
});

test('messages: seat binding, operator-only steering and authored answers', () => {
  const r = room();
  parseMessage(message(1), r);
  parseMessage(message(2, { kind: 'steer', agentId: null }), r);
  parseMessage(message(3, { kind: 'peerRequest', agentId: null, toAgentId: AGENTS.b }), r);
  for (const extra of [{ agentId: AGENTS.c }, { toAgentId: AGENTS.c }, { kind: 'steer' }, { kind: 'synthesis', agentId: null }, { kind: 'chat' },
    { text: '' }, { atUtc: 'yesterday' }, { sequence: 0 }])
    invalid(() => parseMessage(message(1, extra), r));
});

test('feed: follows nextAfter, applies all pages or none, never moves back', async () => {
  const r = room();
  const pages = data => { let i = 0; return async () => data[i++]; };
  const full = Array.from({ length: 100 }, (_, i) => message(i + 1));
  const feed = new AlphaFeed();
  const result = await feed.read('/m', r, pages([{ items: full, nextAfter: 100 }, { items: [message(105)], nextAfter: null }]));
  assert.equal(result.rows.length, 101); assert.equal(result.after, 105); assert.equal(feed.after, 0);
  feed.after = result.after;
  for (const bad of [
    [{ items: [message(106), message(106)], nextAfter: null }], [{ items: [message(104)], nextAfter: null }],
    [{ items: [message(106)], nextAfter: 106 }], [{ items: full.map(m => ({ ...m, sequence: m.sequence + 105 })), nextAfter: 999 }],
    [{ items: full.map(m => ({ ...m, sequence: m.sequence + 105 })), nextAfter: 205 }, { items: [{ ...message(300), agentId: AGENTS.c }], nextAfter: null }],
    [{ items: 'x', nextAfter: null }], [{ items: [], nextAfter: 105 }]]) {
    await assert.rejects(feed.read('/m', r, pages(bad)), e => e.code === 'invalidResponse');
    assert.equal(feed.after, 105);
  }
  const shifted = n => full.map(m => ({ ...m, sequence: m.sequence + n }));
  // A short page that claims more, or a cursor that is not the last row, is refused even when the next page is valid.
  for (const bad of [[{ items: [message(106)], nextAfter: 106 }, { items: [message(107)], nextAfter: null }],
    [{ items: shifted(105), nextAfter: 210 }, { items: [], nextAfter: null }]]) {
    await assert.rejects(feed.read('/m', r, pages(bad)), e => e.code === 'invalidResponse');
    assert.equal(feed.after, 105);
  }
  // A cycle reads a bounded number of pages.
  const three = [{ items: shifted(105), nextAfter: 205 }, { items: shifted(205), nextAfter: 305 }, { items: [message(306)], nextAfter: null }];
  await assert.rejects(feed.read('/m', r, pages(three), 2), e => e.code === 'invalidResponse');
  assert.equal((await feed.read('/m', r, pages(three), 3)).after, 306);
});

test('request: discovery 404, envelopes, error codes and operator headers', async () => {
  let last;
  const respond = (status, body) => async (url, options) => { last = { url, options }; return new Response(body === undefined ? '' : JSON.stringify(body), { status }); };
  assert.equal(await alphaRequest('/availability', undefined, respond(404)), null);
  assert.equal(last.url, '/api/v2/collaboration/availability');
  await assert.rejects(alphaRequest('/rooms', undefined, respond(404)), e => e.code === 'invalidResponse');
  await assert.rejects(alphaRequest('/availability', undefined, respond(401)), e => e.code === 'unauthorized');
  await assert.rejects(alphaRequest('/availability', undefined, respond(200, { schemaVersion: 2, data: {} })), e => e.code === 'invalidResponse');
  await assert.rejects(alphaRequest('/agents', undefined, respond(200, { schemaVersion: 1, data: null })), e => e.code === 'invalidResponse');
  assert.deepEqual(await alphaRequest('/agents', undefined, respond(200, { schemaVersion: 1, data: [] })), []);
  await assert.rejects(alphaRequest('/availability', undefined, respond(500, { schemaVersion: 1, data: { code: 'toString' } })), e => e.code === 'invalidResponse');
  await assert.rejects(alphaRequest('/rooms', {}, respond(403, { schemaVersion: 1, data: { code: 'denied', message: 'Denied' } })),
    e => e.code === 'denied' && /key or token/.test(e.message));
  await alphaRequest('/rooms/x/start', { a: 1 }, respond(200, { schemaVersion: 1, data: { ok: 1 } }));
  assert.equal(last.options.headers['X-Poe-Operator'], '1');
  assert.equal(last.options.redirect, 'error');
  assert.deepEqual(JSON.parse(last.options.body), { schemaVersion: 1, data: { a: 1 } });
});

test('attempts: one key per unresolved attempt; kept only across ambiguous outcomes', () => {
  let n = 0; const attempts = new AlphaAttempts(() => 'k' + (++n));
  const a = attempts.body('/p', { text: 'x' }, 3);
  assert.deepEqual(a.body, { idempotencyKey: 'k1', expectedRevision: 3, text: 'x' });
  assert.equal(attempts.body('/p', { text: 'x' }, 3).body.idempotencyKey, 'k1');
  assert.equal(attempts.body('/p', { text: 'x' }, 4).body.idempotencyKey, 'k2');
  assert.deepEqual(Object.keys(attempts.body('/rooms', { title: 't' }).body), ['idempotencyKey', 'title']);
  attempts.settle(a.signature, new ApiError('unavailable'));
  assert.equal(attempts.body('/p', { text: 'x' }, 3).body.idempotencyKey, 'k1');
  attempts.settle(a.signature, new TypeError('network'));
  assert.equal(attempts.body('/p', { text: 'x' }, 3).body.idempotencyKey, 'k1');
  attempts.settle(a.signature, new ApiError('invalidResponse'));
  assert.equal(attempts.body('/p', { text: 'x' }, 3).body.idempotencyKey, 'k1');
  attempts.settle(a.signature, new ApiError('conflict'));
  assert.equal(attempts.body('/p', { text: 'x' }, 3).body.idempotencyKey, 'k4');
  attempts.settle(a.signature);
  assert.equal(attempts.body('/p', { text: 'x' }, 3).body.idempotencyKey, 'k5');
});

test('labels: unknown codes never select fixed guidance text', () => {
  assert.equal(fixed(REASON_TEXT, 'toString'), 'To string');
  assert.equal(fixed(REASON_TEXT, 'peer.hostStopped'), REASON_TEXT['peer.hostStopped']);
});

test('mock A01 routes: shapes parse, replay, conflict, stale revision, blocked seat, secret refusal, paging', async () => {
  const handle = alphaService({});
  const origin = 'http://127.0.0.1:1';
  const call = async (method, path, data) => (await handle(new Request(origin + alphaPath + path, { method,
    headers: { Origin: origin, 'X-Poe-Operator': '1', 'Content-Type': 'application/json' }, body: data && JSON.stringify({ schemaVersion: 1, data }) }), true));
  const json = async r => (await r.json()).data;
  const status = parseStatus(await json(await call('GET', '/availability')), await json(await call('GET', '/agents')));
  const key = '82000000-0000-4000-8000-000000000001';
  const create = { idempotencyKey: key, title: 'T', brief: 'B', mode: 'roundtable', deadlineMinutes: 5,
    participants: [{ agentId: AGENTS.a, role: 'A' }, { agentId: AGENTS.b, role: 'B' }] };
  const first = await call('POST', '/rooms', create);
  assert.equal(first.status, 201);
  const view = parseRoom(await json(first), key, status.agents);
  assert.deepEqual(parseRoom(await json(await call('POST', '/rooms', create)), key), view);
  assert.equal((await call('POST', '/rooms', { ...create, title: 'U' })).status, 409);
  assert.equal((await call('POST', '/rooms/' + key + '/start', { idempotencyKey: '82000000-0000-4000-8000-000000000002', expectedRevision: 99 })).status, 409);
  for (const [n, seat] of [[3, AGENTS.disabled], [4, AGENTS.held]])
    assert.equal((await call('POST', '/rooms', { ...create, idempotencyKey: '82000000-0000-4000-8000-00000000000' + n,
      participants: [create.participants[0], { agentId: seat, role: 'X' }] })).status, 403);
  assert.equal((await call('POST', '/rooms', { ...create, idempotencyKey: '82000000-0000-4000-8000-000000000005', brief: 'token sk-abcdefghij' })).status, 403);
  const started = parseRoom(await json(await call('POST', '/rooms/' + key + '/start', { idempotencyKey: '82000000-0000-4000-8000-000000000006', expectedRevision: view.revision })), key);
  assert.ok(started.revision > view.revision && started.deadlineUtc);
  for (let i = 0; i < 6; i++) parseRoom(await json(await call('GET', '/rooms/' + key)), key, status.agents);
  const feed = new AlphaFeed();
  const transcript = await feed.read('/rooms/' + key + '/messages', started, async path => json(await call('GET', path)));
  assert.deepEqual(transcript.rows.map(m => m.kind), ['assessment', 'assessment', 'peerRequest', 'peerReply', 'synthesis']);
  assert.equal((await handle(new Request(origin + alphaPath + '/availability'), false)).status, 401);
});

test('a room paused by a non-success settlement offers only cancel, whatever the host lists', () => {
  const r = room(); r.state = 'paused'; r.allowedActions = ['steer', 'cancel', 'resume'];
  for (const reason of ['peer.turnUnknown', 'engine.recoveredUnknown', 'peer.usageLimited', 'peer.authRequired', 'provider.failure',
    'engine.invalidOutcome', 'engine.policyDenied', 'peer.dispatchDenied']) { r.reason = reason; assert.deepEqual(actionsOf(r), ['cancel']); }
  for (const reason of ['peer.operator', 'peer.hostStopped', null]) { r.reason = reason; assert.deepEqual(actionsOf(r), ['steer', 'cancel', 'resume']); }
  const running = room(); running.reason = 'peer.usageLimited'; assert.deepEqual(actionsOf(running), running.allowedActions);
});
