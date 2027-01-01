// A04 alpha client guards against the A01 contract: strict validation, envelope handling, feed atomicity,
// idempotency and the seat gate.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiError } from '../../src/Poe.Collaboration.Web/wwwroot/api.mjs';
import {
  AlphaAttempts, AlphaFeed, BLOCKED_TEXT, HOLDS_PATH, PROVIDER_TEXT, REASON_TEXT, RELEASE_ERROR_TEXT, RELEASE_PATH, SEAT_HOLD_REASONS, actionsOf, alphaPrefix, alphaRequest, alphaRoomPath,
  canSelect, commandPath, fixed, inSeat, parseAccount, parseAccountHolds, parseMessage, parseReleaseReceipt, parseRoom, parseRoomList, parseStatus, releaseRequest,
  releasedRooms, stateText, titleFrom, unlistedHold, waitsForAgent
} from '../../src/Poe.Collaboration.Web/wwwroot/alpha.mjs';
import { AGENTS, SIDS, alphaPath, alphaService, nativeCatalog, newStore, seatAccount, syntheticCatalog } from './alpha-fake.mjs';
import { readFileSync } from 'node:fs';

const ROOM = '62000000-0000-4000-8000-000000000001';
const clone = v => structuredClone(v);
const invalid = fn => assert.throws(fn, e => e instanceof ApiError && e.code === 'invalidResponse');
const availability = () => ({ mode: 'synthetic', native: { state: 'disabled', reason: 'runtimeNotEnabled' }, modes: ['roundtable'] });
function room() {
  return { id: ROOM, title: 'T', mode: 'roundtable', execution: 'synthetic', state: 'running', reason: null, allowedActions: ['steer', 'pause', 'cancel'],
    brief: 'B', deadlineUtc: '2026-12-12T11:00:00Z', revision: 4, participants: [{ agentId: AGENTS.a, role: 'A' }, { agentId: AGENTS.b, role: 'B' }],
    synthesis: null, disagreements: [{ agentId: AGENTS.b, text: 'x' }], updatedAtUtc: '2026-12-12T10:01:00Z',
    turns: [turn(1, 'assessment', AGENTS.a, null, 'done'), turn(2, 'assessment', AGENTS.b, null, 'running'), turn(3, 'peerReply', AGENTS.a, AGENTS.b),
      turn(4, 'peerReply', AGENTS.b, AGENTS.a), turn(5, 'synthesis', AGENTS.a)] };
}
function turn(number, kind, agentId, toAgentId = null, state = 'waiting') {
  return { number, kind, agentId, toAgentId, state, startedUtc: state === 'waiting' ? null : '2026-12-12T10:00:00Z' };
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
    r => { delete r.updatedAtUtc; }, r => { r.mode = 'Round Table'; }, r => { r.refusal = 'The note says no.'; }
  ];
  for (const change of breaks) { const r = room(); change(r); invalid(() => parseRoom(r, ROOM, syntheticCatalog())); }
  // The plan: numbered in order, one turn of a kind to a seat, at most one running, and a reply names another seat.
  for (const change of [t => { t[1].number = 3; }, t => { t[0].kind = 'peerRequest'; }, t => { t[0].agentId = AGENTS.c; }, t => { t[0].state = 'writing'; },
    t => { t[1].startedUtc = null; }, t => { t[1].startedUtc = 'soon'; }, t => { t[0].state = 'running'; }, t => { t[2].toAgentId = null; }, t => { t[2].toAgentId = AGENTS.a; },
    t => { t[2].toAgentId = AGENTS.c; }, t => { t[0].toAgentId = AGENTS.b; }, t => { t[3].agentId = AGENTS.a; t[3].toAgentId = AGENTS.b; }, t => { t[0] = null; }]) {
    const r = room(); change(r.turns); invalid(() => parseRoom(r, ROOM));
  }
  for (const turns of [undefined, null, {}, Array.from({ length: 17 }, (_, i) => turn(i + 1, 'assessment', AGENTS.a))]) { const r = room(); r.turns = turns; invalid(() => parseRoom(r, ROOM)); }
  const unplanned = room(); unplanned.turns = []; parseRoom(unplanned, ROOM);
  const refused = room(); refused.refusal = 'policy.budget_exhausted'; parseRoom(refused, ROOM);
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
  assert.deepEqual(transcript.rows.map(m => m.kind), ['assessment', 'assessment', 'peerRequest', 'peerReply', 'peerRequest', 'peerReply', 'synthesis']);
  assert.equal((await handle(new Request(origin + alphaPath + '/availability'), false)).status, 401);
});

test('a room without a name takes the first sentence of its brief, cut at a word', () => {
  for (const [brief, title] of [
    ['Release on Friday? We are on call.', 'Release on Friday?'], ['Compare both options. Then choose.', 'Compare both options'], ['  Two lines\r\nof brief', 'Two lines'],
    ['Move to Hibernate 6.6 now', 'Move to Hibernate 6.6 now'], ['word '.repeat(40), 'word '.repeat(15) + 'word…'], ['x'.repeat(200), 'x'.repeat(80) + '…'],
    ['x'.repeat(79) + '😀'.repeat(5), 'x'.repeat(79) + '…'],
    ['1. Compare Postgres and SQLite\n2. Choose one', 'Compare Postgres and SQLite'], ['- Compare both. Then choose.', 'Compare both'],
    ['Dr. Smith asks for a plan. Write it.', 'Dr. Smith asks for a plan'], ['Approve e.g. option A or B', 'Approve e.g. option A or B'], ['We compared... what now', 'We compared... what now'],
    ['Compare Postgres vs. MySQL for the audit log. Then choose.', 'Compare Postgres vs. MySQL for the audit log'], ['Approve change request No. 5 before Friday?', 'Approve change request No. 5 before Friday?'],
    ['We have approx. 140 queries. Move them?', 'We have approx. 140 queries']]) assert.equal(titleFrom(brief), title);
  assert.ok(new TextEncoder().encode(titleFrom('漢'.repeat(500))).length <= 256);
});

test('a room that cannot go on is stopped, not paused', () => {
  const r = room(); r.state = 'paused'; r.allowedActions = ['steer', 'cancel', 'resume'];
  r.reason = 'peer.usageLimited'; assert.equal(stateText(r), 'Stopped');
  r.reason = 'peer.operator'; assert.equal(stateText(r), 'Paused');
  // The pause reached a turn too late: the host keeps its reason and offers nothing but to cancel.
  r.allowedActions = ['cancel']; assert.equal(stateText(r), 'Stopped'); assert.deepEqual(actionsOf(r), ['cancel']);
  // Past its time limit a paused room takes notes that no turn will read. Before it, only a seat is missing.
  r.allowedActions = ['steer', 'cancel']; assert.equal(stateText(r), 'Stopped'); assert.deepEqual(actionsOf(r), ['cancel']);
  r.deadlineUtc = '2126-12-12T11:00:00Z'; assert.equal(stateText(r), 'Paused'); assert.deepEqual(actionsOf(r), ['steer', 'cancel']);
  r.state = 'completed'; assert.equal(stateText(r), 'Finished');
});

test('a room paused by a non-success settlement offers only cancel, whatever the host lists', () => {
  const r = room(); r.state = 'paused'; r.allowedActions = ['steer', 'cancel', 'resume'];
  for (const reason of ['peer.turnUnknown', 'engine.recoveredUnknown', 'peer.usageLimited', 'peer.authRequired', 'peer.turnFailed', 'peer.timedOut',
    'provider.failure', 'engine.invalidOutcome', 'engine.policyDenied', 'peer.dispatchDenied']) { r.reason = reason; assert.deepEqual(actionsOf(r), ['cancel']); }
  for (const reason of ['peer.operator', 'peer.hostStopped', null]) { r.reason = reason; assert.deepEqual(actionsOf(r), ['steer', 'cancel', 'resume']); }
  const running = room(); running.reason = 'peer.usageLimited'; assert.deepEqual(actionsOf(running), running.allowedActions);
});

// #177 / #199: account holds on the operator route.
const HELD = '2026-12-18T10:00:00.1234567+00:00';
const KEY = 'codex-' + SIDS.one;
function account(extra = {}) {
  return { accountKey: KEY, provider: 'codex', agentIds: [AGENTS.b], seat: { availability: 'usageHeld', code: 'seat.usage_hold', usageHold: 'held' },
    holds: [{ roomId: ROOM, sequence: 7, reason: 'usageLimited', agentId: AGENTS.b, heldUtc: HELD, releasable: true, blockedReason: null }],
    releases: [], ...extra };
}
const usageRelease = (sequence, roomId, holdSequence) => ({ sequence, roomId, holdSequence, reason: 'usageLimited', agentId: AGENTS.b,
  heldUtc: '2026-12-17T10:00:00Z', releasedUtc: '2026-12-17T12:00:00Z', limitResetObservedUtc: '2026-12-17T11:00:00Z',
  seatHoldClearedUtc: '2026-12-17T12:00:00Z', signInConfirmed: false, readyObservedUtc: null, clientEndedUtc: null });
const signInRelease = (sequence, roomId, holdSequence) => ({ ...usageRelease(sequence, roomId, holdSequence), reason: 'authRequired',
  limitResetObservedUtc: null, seatHoldClearedUtc: null, signInConfirmed: true, readyObservedUtc: '2026-12-17T11:59:30Z' });
const unknownRelease = (sequence, roomId, holdSequence) => ({ ...usageRelease(sequence, roomId, holdSequence), reason: 'unknown',
  limitResetObservedUtc: null, seatHoldClearedUtc: null, clientEndedUtc: '2026-12-17T12:00:00Z' });
// What only the seat's own record holds: no room, seat or time.
const NO_ROOM = '00000000-0000-0000-0000-000000000000';
const seatHold = (reason, blockedReason = null) => ({ roomId: NO_ROOM, sequence: 0, reason, agentId: null, heldUtc: null, releasable: blockedReason === null, blockedReason });
const nativeStatus = () => parseStatus({ ...availability(), mode: 'native' }, nativeCatalog());

test('account holds: every field is checked, and only a hold that a release can name may be releasable (#177)', () => {
  parseAccountHolds({ accounts: [account()] }, nativeStatus());
  parseAccountHolds({ accounts: [] }, parseStatus(availability(), syntheticCatalog()));
  // A legacy index row: Unknown, no seat, no time, the empty room ID allowed.
  parseAccount(account({ holds: [seatHold('unknown', 'hold.unknown')] }));
  parseAccount(account({ releases: [usageRelease(3, '62000000-0000-4000-8000-000000000009', 2), { ...usageRelease(5, '62000000-0000-4000-8000-00000000000a', 4),
    reason: 'authRequired', limitResetObservedUtc: null, seatHoldClearedUtc: null, signInConfirmed: true, readyObservedUtc: '2026-12-17T12:00:00Z' }] }));
  const breaks = [
    d => { d.extra = 1; }, d => { d.accounts[0].extra = 1; }, d => { d.accounts[0].accountKey = 'codex-S-1-5-21-1-2-3'; },
    d => { d.accounts[0].accountKey = 'claude-' + SIDS.one; }, d => { d.accounts[0].provider = 'grok'; }, d => { d.accounts[0].agentIds = []; },
    d => { d.accounts[0].provider = ['codex']; }, d => { Object.assign(d.accounts[0], { provider: 'gemini', accountKey: 'gemini-' + SIDS.one }); },
    d => { d.accounts[0].agentIds = [AGENTS.b, AGENTS.b.toUpperCase()]; }, d => { d.accounts[0].agentIds = [AGENTS.a]; d.accounts.push({ ...account(), accountKey: 'claude-' + SIDS.one, provider: 'claude', agentIds: [AGENTS.a] }); },
    d => { d.accounts.push(account({ agentIds: [AGENTS.c] })); }, d => { d.accounts[0].seat.availability = 'fine'; }, d => { d.accounts[0].seat.code = '<b>'; },
    d => { d.accounts[0].seat.usageHold = 'maybe'; }, d => { delete d.accounts[0].seat.code; },
    d => { d.accounts[0].holds[0].releasable = 'yes'; }, d => { d.accounts[0].holds[0].blockedReason = 'seat.not_ready'; },
    d => { d.accounts[0].holds[0].reason = 'failed'; }, d => { d.accounts[0].holds[0].sequence = 0; }, d => { d.accounts[0].holds[0].agentId = null; },
    d => { d.accounts[0].holds[0].heldUtc = 'yesterday'; }, d => { d.accounts[0].holds[0].roomId = '00000000-0000-0000-0000-000000000000'; },
    d => { d.accounts[0].holds.push({ ...d.accounts[0].holds[0], sequence: 8, releasable: false, blockedReason: 'hold.multiple' }); },
    d => { d.accounts[0].holds.push({ ...d.accounts[0].holds[0] }); },
    d => { d.accounts[0].releases = [usageRelease(2, ROOM, 7)]; },
    d => { d.accounts[0].releases = [usageRelease(2, ROOM, 1), usageRelease(2, ROOM, 2)]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), signInConfirmed: true }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), seatHoldClearedUtc: null }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), limitResetObservedUtc: '2026-12-17T09:00:00Z' }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), reason: 'authRequired' }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), reason: 'unknown' }]; },
    // Each release has the evidence of its own reason only. A host from before the release of an Unknown turn has no clientEndedUtc at all.
    d => { const { clientEndedUtc, ...old } = usageRelease(1, ROOM, 1); void clientEndedUtc; d.accounts[0].releases = [old]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), clientEndedUtc: '2026-12-17T12:00:00Z' }]; },
    d => { d.accounts[0].releases = [{ ...signInRelease(1, ROOM, 1), clientEndedUtc: '2026-12-17T12:00:00Z' }]; },
    d => { d.accounts[0].releases = [{ ...unknownRelease(1, ROOM, 1), clientEndedUtc: null }]; },
    d => { d.accounts[0].releases = [{ ...unknownRelease(1, ROOM, 1), clientEndedUtc: '2026-12-17T12:00:00.0000001Z' }]; },
    d => { d.accounts[0].releases = [{ ...unknownRelease(1, ROOM, 1), signInConfirmed: true }]; },
    d => { d.accounts[0].releases = [{ ...unknownRelease(1, ROOM, 1), readyObservedUtc: '2026-12-17T12:00:00Z' }]; },
    d => { d.accounts[0].releases = [{ ...unknownRelease(1, ROOM, 1), seatHoldClearedUtc: '2026-12-17T12:00:00Z' }]; },
    d => { d.accounts[0].releases = [{ ...unknownRelease(1, ROOM, 1), limitResetObservedUtc: '2026-12-17T11:00:00Z' }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), releasedUtc: '2026-12-17T09:00:00Z' }]; },
    // Codex review of #205, finding 2: the store's order of events (AlphaHoldPersistence), to .NET's seven fractional digits.
    // Usage: held < reset <= cleared <= released. Sign-in: held <= ready <= released.
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), limitResetObservedUtc: '2026-12-17T10:00:00Z' }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), limitResetObservedUtc: '2026-12-17T12:00:00.0000001Z' }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), seatHoldClearedUtc: '2026-12-17T10:59:59.9999999Z' }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), seatHoldClearedUtc: '2026-12-17T12:00:00.0000001+00:00' }]; },
    d => { d.accounts[0].releases = [{ ...signInRelease(1, ROOM, 1), readyObservedUtc: '2026-12-17T09:59:59.9999999Z' }]; },
    d => { d.accounts[0].releases = [{ ...signInRelease(1, ROOM, 1), readyObservedUtc: '2026-12-17T12:00:00.0000001Z' }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), heldUtc: 'December 17, 2026 10:00 UTC' }]; },
    d => { d.accounts[0].releases = [{ ...usageRelease(1, ROOM, 1), heldUtc: '2026-12-17T10:00:00.12345678Z' }]; },
    d => { d.accounts[0].holds[0].heldUtc = '2026-12-18T10:00:00.1234567'; },
    // Finding 3: a releasable row must agree with the seat the host observed (AlphaHoldRecovery.SeatBlocked).
    d => { d.accounts[0].seat.usageHold = 'unreadable'; }, d => { Object.assign(d.accounts[0].seat, { availability: 'unknown', usageHold: 'unreadable' }); },
    d => { d.accounts[0].seat.availability = 'unknown'; },
    d => { Object.assign(d.accounts[0].seat, { availability: 'unavailable', code: 'seat.unavailable' }); },
    d => { Object.assign(d.accounts[0].seat, { availability: 'unavailable', code: 'seat.unavailable', usageHold: 'unended' }); }
  ];
  for (const change of breaks) { const d = { accounts: [account()] }; change(d); invalid(() => parseAccountHolds(d, nativeStatus())); }
  // The same instants in another offset, and a usage hold that stays releasable after a fault between the seat clearance and the
  // store write (seat record clear), or while the seat reports anything but Unknown.
  parseAccount(account({ releases: [{ ...usageRelease(1, ROOM, 1), limitResetObservedUtc: '2026-12-17T12:00:00+01:00',
    seatHoldClearedUtc: '2026-12-17T11:00:00.0000001+00:00', releasedUtc: '2026-12-17T07:00:00-05:00' }, signInRelease(2, ROOM, 2), unknownRelease(3, ROOM, 3),
    // The store sets no order between an Unknown hold and its release: a clock that was ahead when the turn was lost may be right by now.
    { ...unknownRelease(4, ROOM, 4), heldUtc: '2026-12-17T13:00:00Z', clientEndedUtc: '2026-12-17T11:59:59.9999999Z' }] }));
  // The last two: a launch of an earlier run that the host has confirmed as ended, which the release ends first. Until then the seat reports Unknown.
  for (const seat of [{ availability: 'ready', code: null, usageHold: 'clear' }, { availability: 'unavailable', code: 'provider.down' },
    { availability: 'authRequired', code: 'seat.auth_required' }, { usageHold: 'unended' }, { availability: 'unknown', code: null, usageHold: 'unended' }])
    parseAccountHolds({ accounts: [account({ seat: { ...account().seat, ...seat } })] }, nativeStatus());
  // A sign-in hold is releasable only while every seat reports Ready, or Unknown for a launch that the release ends first, and its
  // record can be read.
  const signIn = (availability, releasable, usageHold = 'clear') => account({ seat: { availability, code: availability === 'ready' ? null : 'seat.x', usageHold },
    holds: [{ ...account().holds[0], reason: 'authRequired', releasable, blockedReason: releasable ? null : 'seat.not_ready' }] });
  parseAccountHolds({ accounts: [signIn('ready', true)] }, nativeStatus());
  for (const availability of ['authRequired', 'usageHeld', 'denied', 'unavailable', 'unknown']) {
    parseAccountHolds({ accounts: [signIn(availability, false)] }, nativeStatus());
    invalid(() => parseAccountHolds({ accounts: [signIn(availability, true)] }, nativeStatus()));
    if (availability !== 'unknown') invalid(() => parseAccountHolds({ accounts: [signIn(availability, true, 'unended')] }, nativeStatus()));
  }
  for (const availability of ['ready', 'unknown']) parseAccountHolds({ accounts: [signIn(availability, true, 'unended')] }, nativeStatus());
  invalid(() => parseAccountHolds({ accounts: [signIn('ready', true, 'unreadable')] }, nativeStatus()));
  // A synthetic host composes no native seat, and a catalog entry for an account's seat must be native.
  invalid(() => parseAccountHolds({ accounts: [account()] }, parseStatus(availability(), syntheticCatalog())));
  // A synthetic host lists no account at all, even one whose seat is not in its catalog.
  const unlisted = '72000000-0000-4000-8000-0000000000ff';
  parseAccountHolds({ accounts: [account({ agentIds: [unlisted], holds: [], releases: [] })] }, nativeStatus());
  invalid(() => parseAccountHolds({ accounts: [account({ agentIds: [unlisted], holds: [], releases: [] })] }, parseStatus(availability(), syntheticCatalog())));
  const mixed = parseStatus({ ...availability(), mode: 'mixed' }, syntheticCatalog());
  invalid(() => parseAccountHolds({ accounts: [account()] }, mixed));
});

test('account holds: an Unknown hold, and what only the seat\'s own record holds (1 January 2027)', () => {
  const unknown = (extra = {}) => ({ ...account().holds[0], reason: 'unknown', ...extra });
  const leftover = { availability: 'unknown', code: null, usageHold: 'unended' }, limited = { availability: 'usageHeld', code: 'seat.usage_hold', usageHold: 'held' };
  const list = (seat, ...holds) => parseAccountHolds({ accounts: [account({ seat, holds })] }, nativeStatus());
  const blocked = (reason, h = unknown()) => ({ ...h, releasable: false, blockedReason: reason });
  // An Unknown needs the host's confirmation only, so no status of its seat contradicts the offer. Its record must be readable.
  for (const seat of [leftover, { ...leftover, usageHold: 'clear' }, { availability: 'ready', code: null, usageHold: 'clear' }, { availability: 'unavailable', code: 'seat.unavailable', usageHold: 'unended' }])
    list(seat, unknown());
  invalid(() => list({ ...leftover, usageHold: 'unreadable' }, unknown()));
  list(leftover, blocked('seat.client_unconfirmed'));
  // Beside another hold that a room recorded, none of them can be released.
  const second = unknown({ sequence: 8 });
  list(leftover, blocked('hold.unknown'), blocked('hold.unknown', second));
  invalid(() => list(leftover, unknown(), blocked('hold.unknown', second)));

  // The seat's record adds a limit beside any hold of another kind, or an Unknown alone, and each is released by itself.
  list(limited, seatHold('usageLimited'));
  list({ ...leftover }, seatHold('unknown'));
  list({ ...leftover }, seatHold('unknown', 'seat.client_unconfirmed'));
  list({ ...leftover }, unknown(), seatHold('usageLimited'));
  list({ ...leftover }, blocked('seat.client_unconfirmed'), seatHold('usageLimited', 'seat.client_unconfirmed'));
  list(limited, blocked('hold.unknown'), blocked('hold.unknown', second), seatHold('usageLimited'));
  list(limited, seatHold('unknown', 'hold.unknown'), seatHold('usageLimited'));
  // Two index rows that no settlement explains: one under the account's key, one under an earlier build's.
  list(limited, seatHold('unknown', 'hold.unknown'), seatHold('unknown', 'hold.unknown'));
  for (const [seat, ...holds] of [
    [limited, seatHold('authRequired')], [limited, seatHold('usageLimited', 'hold.unknown')], [limited, { ...seatHold('usageLimited'), roomId: ROOM }],
    [limited, { ...seatHold('usageLimited'), agentId: AGENTS.b }], [limited, { ...seatHold('usageLimited'), heldUtc: HELD }], [limited, seatHold('usageLimited'), seatHold('usageLimited')],
    [limited, account().holds[0], seatHold('usageLimited')], [{ ...limited, usageHold: 'clear' }, seatHold('usageLimited')], [{ ...leftover, usageHold: 'held' }, seatHold('usageLimited')],
    [limited, seatHold('unknown')], [{ ...leftover, usageHold: 'clear' }, seatHold('unknown', 'seat.client_unconfirmed')], [leftover, seatHold('unknown'), seatHold('usageLimited')],
    [leftover, seatHold('unknown'), blocked('hold.multiple', account().holds[0])], [leftover, seatHold('unknown'), seatHold('unknown', 'hold.unknown')],
    [leftover, { ...seatHold('unknown', 'hold.unknown'), releasable: true }]]) invalid(() => list(seat, ...holds));
  assert.deepEqual([seatHold('unknown'), seatHold('unknown', 'seat.client_unconfirmed'), seatHold('usageLimited'), seatHold('unknown', 'hold.unknown'), unknown()].map(inSeat),
    [true, true, true, false, false]);
  // An Unknown stop marks no other seat of its room.
  assert.deepEqual([...SEAT_HOLD_REASONS], ['peer.usageLimited', 'peer.authRequired']);
});

test('a room waits for an agent that cannot be chosen now, whatever the reason, until the room is over', () => {
  const ok = { selectable: true, enrollment: 'enrolled', eligibility: 'eligible', authorization: 'permitted', quota: 'available', reason: null };
  const agents = b => [{ id: AGENTS.a, ...ok }, { id: AGENTS.b.toUpperCase(), ...ok, ...b }];
  const room = (state, ...seats) => ({ state, participants: seats.map(agentId => ({ agentId })) });
  for (const b of [{ quota: 'held', reason: 'usageHeld', selectable: false }, { quota: 'unverified', reason: 'authRequired', selectable: false }]) {
    for (const state of ['draft', 'running', 'paused']) {
      assert.ok(waitsForAgent(room(state, AGENTS.a, AGENTS.b), agents(b)), state + ' ' + b.reason);
      assert.ok(!waitsForAgent(room(state, AGENTS.a), agents(b)), 'another agent is not ready');
      assert.ok(!waitsForAgent(room(state, AGENTS.a, AGENTS.b), agents()), state);
    }
    for (const closed of ['completed', 'cancelled', 'failed']) assert.ok(!waitsForAgent(room(closed, AGENTS.b), agents(b)), closed);
  }
});

test('an account that is held without a listed hold says why, and a running turn is not such a hold', () => {
  const why = (usageHold, availability, holds = []) => unlistedHold({ holds, seat: { usageHold, availability } });
  assert.match(why('unreadable', 'usageHeld'), /^The host cannot read the seat record/);
  assert.match(why('unended', 'unknown'), /Stop the host with Ctrl\+C in its window, start it again/);
  for (const [usageHold, availability] of [['unended', 'ready'], ['clear', 'unknown'], ['clear', 'ready'], ['held', 'usageHeld']])
    assert.equal(why(usageHold, availability), null, usageHold + ' ' + availability);
  assert.equal(why('unreadable', 'usageHeld', [{}]), null);
});

test('release request: the operator attests a reset after the hold and not in the future, or a fresh sign-in', () => {
  const a = account(), hold = a.holds[0], now = Date.parse('2026-12-18T12:00:00Z');
  const local = new Date(2026, 11, 18, 11, 30);   // the operator's local wall clock, whatever this machine's zone is
  const at = d => d.getFullYear() + '-' + String(d.getMonth() + 1).padStart(2, '0') + '-' + String(d.getDate()).padStart(2, '0') + 'T' +
    String(d.getHours()).padStart(2, '0') + ':' + String(d.getMinutes()).padStart(2, '0');
  const ok = releaseRequest(a, hold, { resetLocal: at(local), confirmed: true }, local.valueOf() + 1);
  assert.deepEqual(ok, { fields: { accountKey: KEY, roomId: ROOM, sequence: 7, reason: 'usageLimited', limitResetObservedUtc: local.toISOString() } });
  assert.match(ok.fields.limitResetObservedUtc, /Z$/);
  const early = new Date(Date.parse(HELD) - 60000);
  for (const [input, message] of [
    [{ resetLocal: '', confirmed: true }, /Enter the time/], [{ resetLocal: 'soon', confirmed: true }, /Enter the time/],
    [{ resetLocal: at(early), confirmed: true }, /later than the time the hold began/],
    [{ resetLocal: at(local), confirmed: false }, /Confirm that you checked/]]) assert.match(releaseRequest(a, hold, input, now).error, message);
  assert.match(releaseRequest(a, hold, { resetLocal: at(local), confirmed: true }, local.valueOf() - 1).error, /cannot be in the future/);
  const signIn = { ...hold, reason: 'authRequired' };
  assert.deepEqual(releaseRequest(a, signIn, { confirmed: true }), { fields: { accountKey: KEY, roomId: ROOM, sequence: 7, reason: 'authRequired', signInConfirmed: true } });
  assert.match(releaseRequest(a, signIn, { confirmed: false }).error, /signed in again/);
  // An Unknown takes the operator's agreement and sends neither a time nor a sign-in.
  const unknown = { ...hold, reason: 'unknown' };
  assert.deepEqual(releaseRequest(a, unknown, { confirmed: true }), { fields: { accountKey: KEY, roomId: ROOM, sequence: 7, reason: 'unknown' } });
  assert.match(releaseRequest(a, unknown, { confirmed: false }).error, /accept an unknown result/);
  // What only the seat's record holds is named without a room. It lists no time, so the host alone checks a reset against it.
  assert.deepEqual(releaseRequest(a, seatHold('unknown'), { confirmed: true }), { fields: { accountKey: KEY, roomId: NO_ROOM, sequence: 0, reason: 'unknown' } });
  assert.deepEqual(releaseRequest(a, seatHold('usageLimited'), { resetLocal: at(early), confirmed: true }, now),
    { fields: { accountKey: KEY, roomId: NO_ROOM, sequence: 0, reason: 'usageLimited', limitResetObservedUtc: new Date(at(early)).toISOString() } });
  assert.match(releaseRequest(a, seatHold('usageLimited'), { resetLocal: at(local), confirmed: true }, local.valueOf() - 1).error, /cannot be in the future/);
  for (const blocked of [{ ...hold, releasable: false, blockedReason: 'hold.unknown' }, { ...unknown, releasable: false, blockedReason: 'seat.client_unconfirmed' },
    seatHold('unknown', 'hold.unknown')])
    assert.match(releaseRequest(a, blocked, { resetLocal: at(local), confirmed: true }, now).error, /cannot be released/);
});

test('release receipt: must answer the request sent, list the release and drop the hold', () => {
  const request = { idempotencyKey: '82000000-0000-4000-8000-000000000001', accountKey: KEY, roomId: ROOM, sequence: 7, reason: 'usageLimited',
    limitResetObservedUtc: '2026-12-18T11:00:00.000Z' };
  const after = () => ({ release: { sequence: 4, roomId: ROOM, holdSequence: 7, reason: 'usageLimited', agentId: AGENTS.b, heldUtc: HELD, releasedUtc: '2026-12-18T12:00:00Z' },
    account: account({ seat: { availability: 'ready', code: null, usageHold: 'clear' }, holds: [],
      releases: [{ ...usageRelease(4, ROOM, 7), heldUtc: HELD, limitResetObservedUtc: '2026-12-18T11:00:00Z', seatHoldClearedUtc: '2026-12-18T12:00:00Z',
        releasedUtc: '2026-12-18T12:00:00Z' }] }) });
  const hold = account().holds[0];
  parseReleaseReceipt(after(), request, hold, nativeStatus());
  // The same instants written with another offset or precision are the same receipt.
  const equivalent = after();
  equivalent.release.heldUtc = '2026-12-18T10:00:00.1234567Z';
  equivalent.release.releasedUtc = equivalent.account.releases[0].releasedUtc = '2026-12-18T12:00:00.0000000+00:00';
  equivalent.account.releases[0].limitResetObservedUtc = '2026-12-18T12:00:00+01:00';
  parseReleaseReceipt(equivalent, request, hold, nativeStatus());
  for (const change of [d => { d.extra = 1; }, d => { d.release.extra = 1; }, d => { d.release.roomId = '62000000-0000-4000-8000-000000000002'; },
    d => { d.release.holdSequence = 6; }, d => { d.release.reason = 'authRequired'; }, d => { d.account.accountKey = 'codex-' + SIDS.two; },
    d => { d.account.releases = []; }, d => { d.account.releases[0].sequence = 5; },
    d => { d.account.holds = [{ roomId: ROOM, sequence: 7, reason: 'usageLimited', agentId: AGENTS.b, heldUtc: HELD, releasable: true, blockedReason: null }]; },
    d => { d.release.sequence = 0; }, d => { d.account = null; },
    // A receipt for another hold, even one the history lists consistently, is not the answer to this request.
    d => { d.release.holdSequence = 6; d.account.releases[0].holdSequence = 6; },
    d => { d.release.roomId = d.account.releases[0].roomId = '62000000-0000-4000-8000-000000000002'; },
    d => { d.release.reason = 'authRequired'; Object.assign(d.account.releases[0], { reason: 'authRequired', limitResetObservedUtc: null, seatHoldClearedUtc: null,
      signInConfirmed: true, readyObservedUtc: '2026-12-18T12:00:00Z' }); },
    // Codex review of #205, finding 2: every field the receipt shares with its history entry, with the hold the operator acted
    // on and with the attestation sent. Each edit alone.
    d => { d.release.agentId = AGENTS.a; }, d => { d.account.releases[0].agentId = AGENTS.a; },
    d => { d.release.agentId = d.account.releases[0].agentId = AGENTS.a; },
    d => { d.release.heldUtc = '2021-01-01T00:00:00Z'; }, d => { d.release.heldUtc = '2026-12-18T10:00:00.1234568+00:00'; },
    d => { d.account.releases[0].heldUtc = '2026-12-18T10:00:00.1234568+00:00'; },
    d => { d.release.heldUtc = d.account.releases[0].heldUtc = '2026-12-18T10:00:00.1234568+00:00'; },
    d => { d.release.releasedUtc = '2026-12-18T11:59:59.9999999Z'; }, d => { d.account.releases[0].releasedUtc = '2026-12-18T12:00:00.0000001Z'; },
    d => { d.account.releases[0].limitResetObservedUtc = '2090-01-01T00:00:00Z'; },
    d => { d.account.releases[0].limitResetObservedUtc = '2026-12-18T11:30:00Z'; },
    d => { d.account.releases[0].limitResetObservedUtc = '2026-12-18T11:00:00.0000001Z'; },
    d => { d.account.releases[0].seatHoldClearedUtc = '2020-01-01T00:00:00Z'; },
    // Finding 3: the account in the receipt is checked like a listed one: a later sign-in hold offered while its seat is not Ready.
    d => { d.account.seat.availability = 'authRequired'; d.account.holds = [{ roomId: '62000000-0000-4000-8000-000000000003', sequence: 9, reason: 'authRequired',
      agentId: AGENTS.b, heldUtc: '2026-12-18T12:30:00Z', releasable: true, blockedReason: null }]; }]) {
    const d = after(); change(d); invalid(() => parseReleaseReceipt(d, request, hold, nativeStatus()));
  }
  // A sign-in receipt: the operator's confirmation, and Ready seen between the hold and the release.
  const signIn = { ...request, reason: 'authRequired', limitResetObservedUtc: undefined, signInConfirmed: true };
  const signInHold = { ...hold, reason: 'authRequired' };
  const signedIn = (ready = '2026-12-18T11:59:30Z') => {
    const d = after(); d.release.reason = 'authRequired';
    Object.assign(d.account.releases[0], { reason: 'authRequired', limitResetObservedUtc: null, seatHoldClearedUtc: null, signInConfirmed: true, readyObservedUtc: ready });
    return d;
  };
  parseReleaseReceipt(signedIn(), signIn, signInHold, nativeStatus());
  parseReleaseReceipt(signedIn(HELD), signIn, signInHold, nativeStatus());
  for (const ready of ['2026-12-18T10:00:00.1234566+00:00', '2026-12-18T12:00:00.0000001Z'])
    invalid(() => parseReleaseReceipt(signedIn(ready), signIn, signInHold, nativeStatus()));
  invalid(() => parseReleaseReceipt(signedIn(), { ...signIn, signInConfirmed: false }, signInHold, nativeStatus()));
  invalid(() => parseReleaseReceipt(signedIn(), signIn, hold, nativeStatus()));
  // An Unknown receipt: the host's own confirmation, and nothing that the operator attests for another kind.
  const lost = { idempotencyKey: request.idempotencyKey, accountKey: KEY, roomId: ROOM, sequence: 7, reason: 'unknown' }, lostHold = { ...hold, reason: 'unknown' };
  const ended = (extra = {}) => {
    const d = after(); d.release.reason = 'unknown';
    Object.assign(d.account.releases[0], { reason: 'unknown', limitResetObservedUtc: null, seatHoldClearedUtc: null, clientEndedUtc: '2026-12-18T12:00:00Z', ...extra });
    return d;
  };
  parseReleaseReceipt(ended(), lost, lostHold, nativeStatus());
  for (const extra of [{ clientEndedUtc: null }, { clientEndedUtc: '2026-12-18T12:00:00.0000001Z' }, { signInConfirmed: true }])
    invalid(() => parseReleaseReceipt(ended(extra), lost, lostHold, nativeStatus()));
  invalid(() => parseReleaseReceipt(ended(), lost, hold, nativeStatus()));
  invalid(() => parseReleaseReceipt(ended(), request, hold, nativeStatus()));
  // What only the seat's record held leaves no record of its release: null, for such a request alone, and the hold is gone.
  for (const reason of ['unknown', 'usageLimited']) {
    const own = { ...request, roomId: NO_ROOM, sequence: 0, reason }, held = seatHold(reason);
    const done = (holds = []) => ({ release: null, account: account({ seat: { availability: 'ready', code: null, usageHold: 'clear' }, holds }) });
    parseReleaseReceipt(done(), own, held, nativeStatus());
    invalid(() => parseReleaseReceipt(done(), request, hold, nativeStatus()));
    invalid(() => parseReleaseReceipt({ ...done(), release: after().release }, own, held, nativeStatus()));
    invalid(() => parseReleaseReceipt(done(), { ...own, accountKey: 'codex-' + SIDS.two }, held, nativeStatus()));
    invalid(() => parseReleaseReceipt(done(), own, seatHold('unknown', 'hold.unknown'), nativeStatus()));
    const still = done([held]); still.account.seat = { availability: 'unknown', code: null, usageHold: 'unended' };
    invalid(() => parseReleaseReceipt(still, own, held, nativeStatus()));
  }
  // The hold beside the released one stays listed.
  const beside = { release: null, account: account({ seat: { availability: 'unknown', code: null, usageHold: 'unended' }, holds: [{ ...lostHold }] }) };
  parseReleaseReceipt(beside, { ...request, roomId: NO_ROOM, sequence: 0 }, seatHold('usageLimited'), nativeStatus());
  // The receipt answers the request, whatever hold the caller names: another room, turn, reason or account was not asked for.
  for (const other of [{ roomId: '62000000-0000-4000-8000-000000000002' }, { sequence: 6 }, { reason: 'authRequired' }, { accountKey: 'codex-' + SIDS.two }])
    invalid(() => parseReleaseReceipt(after(), { ...request, ...other }, hold, nativeStatus()));
});

test('released rooms: only a room whose hold is released and that no current hold names', () => {
  const other = '62000000-0000-4000-8000-000000000002';
  const accounts = [account({ releases: [usageRelease(1, other, 3), usageRelease(2, ROOM.toUpperCase(), 5)] })];
  assert.deepEqual([...releasedRooms(accounts)], [other]);
  assert.deepEqual([...releasedRooms([account({ holds: [], releases: [usageRelease(1, ROOM, 5)] })])], [ROOM]);
});

test('hold routes: a host without #199 hides the section; errors and fixed text', async () => {
  const respond = (status, body) => async () => new Response(body === undefined ? '' : JSON.stringify(body), { status });
  assert.equal(HOLDS_PATH, '/account-holds');
  assert.equal(await alphaRequest(HOLDS_PATH, undefined, respond(404)), null);
  await assert.rejects(alphaRequest(HOLDS_PATH, undefined, respond(401)), e => e.code === 'unauthorized');
  await assert.rejects(alphaRequest(HOLDS_PATH, undefined, respond(503, { schemaVersion: 1, data: { code: 'unavailable', message: 'x' } })), e => e.code === 'unavailable');
  await assert.rejects(alphaRequest(RELEASE_PATH, {}, respond(404)), e => e.code === 'invalidResponse');
  await assert.rejects(alphaRequest(RELEASE_PATH, {}, respond(403, { schemaVersion: 1, data: { code: 'denied', message: 'x' } })),
    e => e.code === 'denied' && !/key or token/.test(e.message));
  for (const code of ['denied', 'staleVersion', 'conflict', 'invalidState', 'notFound', 'unavailable', 'invalidInput']) assert.ok(RELEASE_ERROR_TEXT[code]);
  for (const code of ['hold.unknown', 'hold.legacy', 'hold.multiple', 'hold.clock_behind', 'seat.qualification_required', 'seat.client_unconfirmed', 'seat.usage_hold_unreadable', 'seat.unknown', 'seat.unavailable', 'seat.not_ready'])
    assert.ok(BLOCKED_TEXT[code], code);
  assert.equal(Object.hasOwn(BLOCKED_TEXT, 'toString'), false);
});

// Drives the mock host the way the dashboard does and checks the #199 rules it mirrors.
async function holdHost(options = {}) {
  let clock = Date.parse('2026-12-18T12:00:00Z');
  const store = options.store ?? newStore();
  const accounts = [seatAccount('codex', SIDS.one, [AGENTS.b]), seatAccount('claude', SIDS.one, [AGENTS.c])];
  const agents = options.agents ?? nativeCatalog();
  const make = extra => alphaService({ store, agents, execution: 'native', accounts, clock: () => clock, heldBefore: 600000, ...options, ...extra });
  let handle = make();
  const origin = 'http://127.0.0.1:1';
  const call = async (method, path, data) => {
    const r = await handle(new Request(origin + alphaPath + path, { method, headers: { Origin: origin, 'X-Poe-Operator': '1', 'Content-Type': 'application/json' },
      body: data && JSON.stringify({ schemaVersion: 1, data }) }), true);
    return { status: r.status, data: r.status === 404 && !(r.headers.get('content-type') ?? '').includes('json') ? null : (await r.json()).data };
  };
  const status = async () => parseStatus((await call('GET', '/availability')).data, (await call('GET', '/agents')).data);
  const list = async () => parseAccountHolds((await call('GET', HOLDS_PATH)).data, await status());
  let n = 0;
  const id = () => '82000000-0000-4000-8000-' + String(++n).padStart(12, '0');
  async function stop(reason, seats = [AGENTS.a, AGENTS.b]) {
    const room = id();
    await call('POST', '/rooms', { idempotencyKey: room, title: 'Held ' + n, brief: 'B', mode: 'roundtable', deadlineMinutes: 5,
      participants: seats.map((agentId, i) => ({ agentId, role: 'R' + i })) });
    handle = make({ holdAt: 1, holdReason: reason });
    const draft = (await call('GET', '/rooms/' + room)).data;
    await call('POST', '/rooms/' + room + '/start', { idempotencyKey: id(), expectedRevision: draft.revision });
    for (let i = 0; i < 4; i++) await call('GET', '/rooms/' + room);
    handle = make();
    return room;
  }
  return { call, list, stop, id, store, agents, restart: () => { handle = make(); }, advance: ms => { clock += ms; }, now: () => clock, setHandle: extra => { handle = make(extra); } };
}

test('mock hold routes: list, verified release, replay, conflict, stale, restart and new hold (#199 rules)', async () => {
  const host = await holdHost();
  assert.deepEqual((await host.list()).map(a => [a.accountKey, a.holds.length]), [['codex-' + SIDS.one, 0], ['claude-' + SIDS.one, 0]]);
  const room = await host.stop('peer.usageLimited');
  let [codex] = await host.list();
  const hold = codex.holds[0];
  assert.deepEqual([hold.reason, hold.releasable, codex.seat.usageHold, host.agents.find(a => a.id === AGENTS.b).quota], ['usageLimited', true, 'held', 'held']);
  const reset = new Date(Date.parse(hold.heldUtc) + 60000).toISOString();
  const body = { idempotencyKey: host.id(), accountKey: codex.accountKey, roomId: room, sequence: hold.sequence, reason: 'usageLimited', limitResetObservedUtc: reset };
  for (const [change, code] of [[{ limitResetObservedUtc: hold.heldUtc }, 403], [{ limitResetObservedUtc: new Date(host.now() + 60000).toISOString() }, 403],
    [{ reason: 'authRequired', limitResetObservedUtc: undefined, signInConfirmed: true }, 403], [{ accountKey: 'codex-' + SIDS.two }, 404],
    [{ sequence: hold.sequence + 1 }, 404], [{ roomId: NO_ROOM, sequence: 0 }, 409], [{ sequence: 0 }, 400], [{ roomId: NO_ROOM }, 400], [{ limitResetObservedUtc: reset.replace('Z', '+01:00') }, 400], [{ signInConfirmed: true }, 400]]) {
    const r = await host.call('POST', RELEASE_PATH, { ...body, idempotencyKey: host.id(), ...change });
    assert.equal(r.status, code, JSON.stringify(change));
  }
  assert.equal((await host.list())[0].holds.length, 1, 'refusals leave the hold');
  const first = await host.call('POST', RELEASE_PATH, body);
  assert.equal(first.status, 200);
  parseReleaseReceipt(first.data, body, hold);
  const replay = await host.call('POST', RELEASE_PATH, body);
  assert.deepEqual(replay.data.release, first.data.release);
  assert.equal((await host.call('POST', RELEASE_PATH, { ...body, limitResetObservedUtc: hold.heldUtc.replace(/\.\d+Z$/, '.999Z') })).status, 409, 'changed retry conflicts');
  assert.equal((await host.call('POST', RELEASE_PATH, { ...body, idempotencyKey: host.id() })).status, 409, 'a released hold is stale');
  host.restart();
  [codex] = await host.list();
  assert.deepEqual([codex.holds.length, codex.releases.length, codex.releases[0].limitResetObservedUtc], [0, 1, reset], 'the release survives a restart');
  assert.deepEqual([...releasedRooms(await host.list())], [room]);
  host.advance(60000);
  // The stopped room keeps the host's one slot until it is cancelled; then a new room can hit a new limit.
  const stuck = (await host.call('GET', '/rooms/' + room)).data;
  assert.deepEqual(stuck.allowedActions.includes('cancel'), true);
  await host.call('POST', '/rooms/' + room + '/cancel', { idempotencyKey: host.id(), expectedRevision: stuck.revision });
  const again = await host.stop('peer.usageLimited');
  [codex] = await host.list();
  assert.equal(codex.holds[0].roomId, again, 'a new limit is a new hold');
  assert.equal((await host.call('POST', RELEASE_PATH, { ...body, idempotencyKey: host.id() })).status, 409, 'the old hold cannot be named');
});

test('mock hold routes: fault after the seat clearance, sign-in, legacy and seat refusals', async () => {
  const host = await holdHost({ releaseFaults: 1 });
  const room = await host.stop('peer.usageLimited');
  let [codex] = await host.list();
  const hold = codex.holds[0];
  const body = { idempotencyKey: host.id(), accountKey: codex.accountKey, roomId: room, sequence: hold.sequence, reason: 'usageLimited',
    limitResetObservedUtc: new Date(Date.parse(hold.heldUtc) + 60000).toISOString() };
  assert.equal((await host.call('POST', RELEASE_PATH, body)).status, 503);
  [codex] = await host.list();
  assert.deepEqual([codex.holds.length, codex.seat.usageHold, codex.releases.length], [1, 'clear', 0], 'the account stays held between the two writes');
  host.restart();
  assert.equal((await host.call('POST', RELEASE_PATH, body)).status, 200, 'the same request completes after a restart');
  assert.equal((await host.list())[0].releases.length, 1);

  const signIn = await holdHost();
  const signInRoom = await signIn.stop('peer.authRequired', [AGENTS.a, AGENTS.c]);
  let [, claude] = await signIn.list();
  assert.deepEqual([claude.holds[0].releasable, claude.holds[0].blockedReason], [false, 'seat.not_ready']);
  const request = { idempotencyKey: signIn.id(), accountKey: claude.accountKey, roomId: signInRoom, sequence: claude.holds[0].sequence, reason: 'authRequired', signInConfirmed: true };
  assert.equal((await signIn.call('POST', RELEASE_PATH, request)).status, 409);
  signIn.store.accounts[1].seat = { availability: 'ready', code: null, usageHold: 'clear' };
  [, claude] = await signIn.list();
  assert.equal(claude.holds[0].releasable, true);
  assert.equal((await signIn.call('POST', RELEASE_PATH, { ...request, idempotencyKey: signIn.id(), signInConfirmed: false })).status, 403);
  const done = await signIn.call('POST', RELEASE_PATH, request);
  assert.equal(done.status, 200);
  assert.equal(parseReleaseReceipt(done.data, request, claude.holds[0]).account.releases[0].signInConfirmed, true);

  for (const [seat, blocked, code] of [[{ usageHold: 'unended' }, 'seat.client_unconfirmed', 409], [{ usageHold: 'unreadable' }, 'seat.usage_hold_unreadable', 503],
    [{ availability: 'unknown' }, 'seat.unknown', 409], [{ code: 'seat.unavailable' }, 'seat.unavailable', 503], [{ legacy: true }, 'hold.legacy', 403]]) {
    const h = await holdHost();
    const r = await h.stop('peer.usageLimited');
    const target = h.store.accounts[0];
    if (seat.legacy) target.legacy = true; else Object.assign(target.seat, seat);
    const [view] = await h.list();
    assert.deepEqual([view.holds[0].releasable, view.holds[0].blockedReason], [false, blocked]);
    assert.equal((await h.call('POST', RELEASE_PATH, { idempotencyKey: h.id(), accountKey: view.accountKey, roomId: r, sequence: view.holds[0].sequence,
      reason: 'usageLimited', limitResetObservedUtc: new Date(Date.parse(view.holds[0].heldUtc) + 60000).toISOString() })).status, code, blocked);
  }
  // A clock that went back behind the hold.
  for (const reason of ['peer.authRequired', 'peer.usageLimited']) {
    const clock = await holdHost({ heldBefore: -600000 });
    await clock.stop(reason);
    if (reason === 'peer.authRequired') clock.store.accounts[0].seat = { availability: 'ready', code: null, usageHold: 'clear' };
    assert.equal((await clock.list())[0].holds[0].blockedReason, 'hold.clock_behind', reason);
  }
  const old = await holdHost({ holdRoutes: false });
  assert.deepEqual(await old.call('GET', HOLDS_PATH), { status: 404, data: null });
});

test('mock hold routes: an Unknown hold after a restart with its client gone, and what only the seat\'s record holds', async () => {
  const host = await holdHost();
  const room = await host.stop('peer.turnUnknown');
  const codex = host.store.accounts[0], shown = async () => (await host.list())[0].holds.map(h => [h.reason, h.sequence === 0, h.blockedReason]);
  const [listed] = await host.list();
  const body = { idempotencyKey: host.id(), accountKey: listed.accountKey, roomId: room, sequence: listed.holds[0].sequence, reason: 'unknown' };
  const send = (change = {}) => host.call('POST', RELEASE_PATH, { ...body, ...change });
  const reset = new Date(host.now()).toISOString();
  for (const [change, code] of [[{ reason: 'usageLimited', limitResetObservedUtc: reset }, 403], [{ reason: 'authRequired', signInConfirmed: true }, 403],
    [{ limitResetObservedUtc: reset }, 400], [{ signInConfirmed: false }, 400]]) assert.equal((await send({ idempotencyKey: host.id(), ...change })).status, code, JSON.stringify(change));
  // The launch stays unconfirmed in the run that began it, and after a restart for as long as its client runs.
  Object.assign(codex, { launch: host.store.generation, running: false });
  assert.deepEqual([await shown(), (await send()).status], [[['unknown', false, 'seat.client_unconfirmed']], 409]);
  codex.running = true;
  host.restart();
  assert.deepEqual([await shown(), (await send()).status], [[['unknown', false, 'seat.client_unconfirmed']], 409]);
  codex.running = false;
  // The lost turn had also met its limit. The seat's record alone has that, and each of the two is released by itself.
  codex.limit = new Date(host.now() - 60000).toISOString();
  assert.deepEqual(await shown(), [['unknown', false, null], ['usageLimited', true, null]]);
  const hold = (await host.list())[0].holds[0];
  const released = await send({ limitResetObservedUtc: null, signInConfirmed: null });
  assert.equal(parseReleaseReceipt(released.data, body, hold).account.releases[0].clientEndedUtc, released.data.release.releasedUtc);
  assert.deepEqual([await shown(), codex.seat.usageHold, host.agents.find(a => a.id === AGENTS.b).quota], [[['usageLimited', true, null]], 'held', 'held']);
  const limit = { idempotencyKey: host.id(), accountKey: body.accountKey, roomId: NO_ROOM, sequence: 0, reason: 'usageLimited', limitResetObservedUtc: reset };
  for (const [change, code] of [[{ reason: 'unknown', limitResetObservedUtc: null }, 403], [{ limitResetObservedUtc: null }, 400], [{ limitResetObservedUtc: codex.limit }, 403]])
    assert.equal((await host.call('POST', RELEASE_PATH, { ...limit, ...change })).status, code, JSON.stringify(change));
  const cleared = await host.call('POST', RELEASE_PATH, limit);
  parseReleaseReceipt(cleared.data, limit, seatHold('usageLimited'));
  assert.deepEqual([cleared.data.release, cleared.data.account.releases.length, await shown(), host.agents.find(a => a.id === AGENTS.b).quota], [null, 1, [], 'available']);
  // Nothing was stored, so the same request again finds nothing to release.
  assert.equal((await host.call('POST', RELEASE_PATH, limit)).status, 409);
  // A launch from an earlier run whose end was not saved, and an index row that no settlement explains, which nothing releases.
  Object.assign(codex, { launch: 0, seat: { availability: 'unknown', code: null, usageHold: 'unended' } });
  assert.deepEqual(await shown(), [['unknown', true, null]]);
  const own = { ...body, idempotencyKey: host.id(), roomId: NO_ROOM, sequence: 0 };
  parseReleaseReceipt((await host.call('POST', RELEASE_PATH, own)).data, own, seatHold('unknown'));
  host.store.holds.push({ accountKey: codex.accountKey, roomId: NO_ROOM, sequence: 0, reason: 'unknown' });
  assert.deepEqual([await shown(), (await host.call('POST', RELEASE_PATH, { ...own, idempotencyKey: host.id() })).status], [[['unknown', true, 'hold.unknown']], 409]);
});

// The real host's JSON, captured by tests/Poe.Collaboration.Integration.Tests (--alpha-holds) from the #199 route with
// fixture seats bound to real A02 records. The integration check fails if the route's shape drifts from this file, and
// this test fails if the dashboard's validators no longer accept it.
test('contract sample from the real hold route parses with the dashboard validators', () => {
  const sample = JSON.parse(readFileSync(new URL('./fixtures/account-holds.json', import.meta.url), 'utf8'));
  const native = { runtime: 'native', agents: [] };
  for (const name of ['usageHeld', 'usageReleased', 'signInNotReady', 'unknownHeld']) parseAccountHolds(sample[name].data, native);
  // The host lists a seat of every provider the runtime knows. The page must accept and name each one, and no other.
  assert.deepEqual(parseAccountHolds(sample.everyProvider.data, native).map(a => a.provider).sort(), Object.keys(PROVIDER_TEXT).sort());
  assert.equal(sample.usageHeld.data.accounts[0].holds[0].releasable, true);
  assert.equal(sample.signInNotReady.data.accounts[0].holds[0].blockedReason, 'seat.not_ready');
  const unknownHold = sample.unknownHeld.data.accounts.find(a => a.provider === 'codex').holds[0];
  assert.equal(unknownHold.blockedReason, 'seat.client_unconfirmed');
  const usageHold = sample.usageHeld.data.accounts[0].holds[0], signInHold = sample.signInNotReady.data.accounts[0].holds[0];
  parseReleaseReceipt(sample.usageRelease.data, sample.usageRelease.request, usageHold, native);
  parseReleaseReceipt(sample.signInRelease.data, sample.signInRelease.request, signInHold, native);
  // The list offers that Unknown hold after a restart, as it is but for the offer. A limit that only the seat's record had leaves no record.
  parseReleaseReceipt(sample.unknownRelease.data, sample.unknownRelease.request, { ...unknownHold, releasable: true, blockedReason: null }, native);
  const { accountKey } = sample.seatRelease.data.account;
  parseReleaseReceipt(sample.seatRelease.data, { accountKey, roomId: NO_ROOM, sequence: 0, reason: 'usageLimited' }, seatHold('usageLimited'), native);
  for (const change of [d => { d.account.releases[0].clientEndedUtc = null; }, d => { d.account.releases[0].clientEndedUtc = '2027-01-01T02:41:55.7538698+00:00'; }, d => { d.release = null; }]) {
    const d = structuredClone(sample.unknownRelease.data); change(d);
    invalid(() => parseReleaseReceipt(d, sample.unknownRelease.request, unknownHold, native));
  }
  // Codex review of #205, findings 2 and 3, on the real host's JSON: each edit alone is refused.
  for (const change of [d => { d.release.agentId = '5f187d9b-7efd-48b5-a2de-d9f6e96f71a2'; }, d => { d.release.heldUtc = '2021-01-01T00:00:00Z'; },
    d => { d.account.releases[0].limitResetObservedUtc = '2090-01-01T00:00:00Z'; }, d => { d.account.releases[0].limitResetObservedUtc = '2026-12-18T07:49:21Z'; },
    d => { d.account.releases[0].seatHoldClearedUtc = '2020-01-01T00:00:00Z'; }]) {
    const d = structuredClone(sample.usageRelease.data); change(d);
    invalid(() => parseReleaseReceipt(d, sample.usageRelease.request, usageHold, native));
  }
  for (const change of [a => { a.seat.availability = 'unknown'; }, a => { a.seat.usageHold = 'unreadable'; }]) {
    const d = structuredClone(sample.usageHeld.data); change(d.accounts[0]); invalid(() => parseAccountHolds(d, native));
  }
  const signedOut = structuredClone(sample.signInNotReady.data);
  Object.assign(signedOut.accounts[0].holds[0], { releasable: true, blockedReason: null });
  invalid(() => parseAccountHolds(signedOut, native));
  for (const name of ['staleRelease', 'earlyReset']) assert.ok(Object.hasOwn(RELEASE_ERROR_TEXT, sample[name].data.code), name);
});
