// A04 alpha room client for the A01 host contract (docs/collaboration/alpha-host.md, base /api/v2/collaboration):
// envelope client, strict validators, idempotency tracking and fixed operator labels. Pure module (no DOM). Every
// field the dashboard renders passes a validator here first; anything unexpected is refused as invalidResponse and
// the caller withholds what it holds rather than show partial or stale content.
import { ApiError, validId } from './api.mjs';

export const alphaPrefix = '/api/v2/collaboration';
export const PAGE = 100;
// Host limits published in alpha-host.md.
export const LIMITS = { seatsMin: 2, seatsMax: 3, titleBytes: 256, briefBytes: 4096, roleBytes: 128, deadlineMin: 1, deadlineMax: 60 };

const STATES = new Set(['draft', 'running', 'paused', 'completed', 'cancelled', 'failed']);
const RUNTIMES = new Set(['native', 'synthetic']);
const HOST_RUNTIMES = new Set(['native', 'synthetic', 'mixed']);
const ENROLLMENT = new Set(['enrolled', 'eligible', 'disabled']);
const ELIGIBILITY = new Set(['eligible', 'blocked']);
const AUTHORIZATION = new Set(['permitted', 'denied', 'unverified']);
const QUOTA = new Set(['available', 'held', 'unverified']);
export const ACTIONS = ['editBrief', 'start', 'steer', 'pause', 'resume', 'cancel'];
const KINDS = new Set(['assessment', 'peerRequest', 'peerReply', 'synthesis', 'steer']);
const ERROR_CODES = new Set(['invalidInput', 'unsupportedVersion', 'tooLarge', 'unauthorized', 'denied', 'notFound', 'staleVersion',
  'conflict', 'unavailable', 'invalidState', 'hostBusy']);
export const CLOSED = ['completed', 'cancelled', 'failed'];

const isObject = v => Boolean(v) && typeof v === 'object' && !Array.isArray(v);
const bytes = s => new TextEncoder().encode(s).length;
const text = (v, max, empty = false) => typeof v === 'string' && (empty || v.trim().length > 0) && bytes(v) <= max;
const code = v => typeof v === 'string' && /^[a-z][a-zA-Z0-9._-]{0,63}$/.test(v);
const optCode = v => v === null || code(v);
const int = (v, min, max) => Number.isSafeInteger(v) && v >= min && v <= max;
const utc = v => typeof v === 'string' && v.length <= 40 && Number.isFinite(Date.parse(v));
const key = id => id.toLowerCase();
function need(ok) { if (!ok) throw new ApiError('invalidResponse'); }

// GET /availability + GET /agents → one status object.
export function parseStatus(availability, agents) {
  need(isObject(availability) && HOST_RUNTIMES.has(availability.mode) && isObject(availability.native) && code(availability.native.state) &&
    optCode(availability.native.reason ?? null) && Array.isArray(availability.modes) && availability.modes.length >= 1 &&
    availability.modes.length <= 8 && availability.modes.every(code) && new Set(availability.modes).size === availability.modes.length);
  need(Array.isArray(agents) && agents.length <= 100);
  const seen = new Set();
  for (const a of agents) {
    need(isObject(a) && validId(a.id) && !seen.has(key(a.id)) && validId(a.providerId) && text(a.displayName, 128) && text(a.modelId, 128) &&
      RUNTIMES.has(a.mode) && ENROLLMENT.has(a.enrollment) && ELIGIBILITY.has(a.eligibility) && AUTHORIZATION.has(a.authorization) &&
      QUOTA.has(a.quota) && optCode(a.reason) && typeof a.selectable === 'boolean');
    // A synthetic host never lists a native agent, and a native host never lists a synthetic one.
    need(availability.mode === 'mixed' || a.mode === availability.mode);
    seen.add(key(a.id));
  }
  return { runtime: availability.mode, nativeState: availability.native.state, nativeReason: availability.native.reason ?? null,
    modes: availability.modes, agents };
}

// The UI's own gate, applied on top of the server's: a seat is offered only when every signal agrees, and any
// reason code (authRequired, usageHeld, …) blocks it even if the other fields claim it is available.
export function canSelect(agent) {
  return agent.selectable === true && agent.enrollment === 'enrolled' && agent.eligibility === 'eligible' &&
    agent.authorization === 'permitted' && agent.quota === 'available' && agent.reason === null;
}

// A room paused by a non-success turn settlement cannot advance: the host may still list resume (or steer), but the
// next claim is refused. Only cancel is offered for it, whatever allowedActions says.
export const STUCK_REASONS = new Set(['peer.turnUnknown', 'engine.recoveredUnknown', 'peer.usageLimited', 'peer.authRequired',
  'peer.turnFailed', 'peer.timedOut', 'provider.failure', 'engine.invalidOutcome', 'engine.policyDenied', 'peer.dispatchDenied']);
// Settlements that say something about the seats themselves: the seats stay unselectable in this session even if
// the catalog still reports them available.
export const SEAT_HOLD_REASONS = new Set(['peer.usageLimited', 'peer.authRequired']);
// An open room with an agent that cannot be chosen now. A hold on the agent's account can be the reason, so the page then also reads
// the list on which the owner releases holds.
export const waitsForAgent = (room, agents) => !CLOSED.includes(room.state) &&
  room.participants.some(p => agents.some(a => key(a.id) === key(p.agentId) && !canSelect(a)));
// Why an account stays held although the host lists no hold for it, or null. The record also has a launch without an end while a turn
// is running, but then the seat does not report Unknown.
export const unlistedHold = ({ holds, seat }) => holds.length ? null
  : seat.usageHold === 'unreadable' ? 'The host cannot read the seat record, so this account stays held. See the room recovery guide.'
  : seat.usageHold === 'unended' && seat.availability === 'unknown'
    ? 'Poe could not record how the last turn ended. Stop the host with Ctrl+C in its window, start it again, then look here.' : null;
// A paused room whose time ran out. The host takes a note for it, but no turn can follow.
export const isExpired = room => room.state === 'paused' && !room.allowedActions.includes('resume') && room.deadlineUtc !== null &&
  Date.parse(room.deadlineUtc) <= Date.now();
// A paused room that can only be cancelled. The host offers nothing else once a turn ended without an answer.
export const isStopped = room => room.state === 'paused' &&
  (STUCK_REASONS.has(room.reason) || room.allowedActions.every(a => a === 'cancel') || isExpired(room));
export const actionsOf = room => isStopped(room) ? room.allowedActions.filter(a => a === 'cancel') : room.allowedActions;

// The room's whole plan in order, written or not. A seat takes one turn of each kind at most, so kind and seat name a turn.
const TURN_KINDS = new Set(['assessment', 'peerReply', 'synthesis']);
const TURN_STATES = new Set(['waiting', 'running', 'done', 'stopped']);
export const turnKey = t => t.kind + ':' + key(t.agentId);
function parseTurns(turns, seats) {
  need(Array.isArray(turns) && turns.length <= 16);
  const seen = new Set();
  turns.forEach((t, i) => {
    need(isObject(t) && t.number === i + 1 && TURN_KINDS.has(t.kind) && TURN_STATES.has(t.state) && validId(t.agentId) && seats.has(key(t.agentId)) &&
      (t.startedUtc === null || utc(t.startedUtc)) && !seen.has(turnKey(t)));
    need(t.kind === 'peerReply' ? validId(t.toAgentId) && seats.has(key(t.toAgentId)) && key(t.toAgentId) !== key(t.agentId) : t.toAgentId === null);
    need(t.state !== 'running' || t.startedUtc !== null);
    seen.add(turnKey(t));
  });
  need(turns.filter(t => t.state === 'running').length <= 1);
}

export function parseRoom(r, expectedId = null, agents = []) {
  need(isObject(r) && validId(r.id) && text(r.title, LIMITS.titleBytes) && code(r.mode) && HOST_RUNTIMES.has(r.execution) && STATES.has(r.state) &&
    optCode(r.reason ?? null) && optCode(r.refusal ?? null) && optCode(r.failure ?? null) && text(r.brief, LIMITS.briefBytes, true) && (r.deadlineUtc === null || utc(r.deadlineUtc)) &&
    int(r.revision, 1, Number.MAX_SAFE_INTEGER) && utc(r.updatedAtUtc));
  if (expectedId !== null) need(key(r.id) === key(expectedId));
  need(Array.isArray(r.participants) && r.participants.length >= LIMITS.seatsMin && r.participants.length <= LIMITS.seatsMax);
  const seats = new Set();
  for (const p of r.participants) {
    need(isObject(p) && validId(p.agentId) && !seats.has(key(p.agentId)) && text(p.role, LIMITS.roleBytes));
    seats.add(key(p.agentId));
    // A seat the catalog knows must run the way the room says it runs.
    const agent = agents.find(a => key(a.id) === key(p.agentId));
    if (agent) need(r.execution === 'mixed' || agent.mode === r.execution);
  }
  parseTurns(r.turns, seats);
  need(Array.isArray(r.allowedActions) && r.allowedActions.every(a => ACTIONS.includes(a)) && new Set(r.allowedActions).size === r.allowedActions.length);
  // A closed room offers no controls whatever the server says.
  if (CLOSED.includes(r.state)) need(r.allowedActions.length === 0);
  need(r.synthesis === null || text(r.synthesis, 65536));
  need(Array.isArray(r.disagreements) && r.disagreements.length <= 64);
  for (const d of r.disagreements) need(isObject(d) && validId(d.agentId) && seats.has(key(d.agentId)) && text(d.text, 4096));
  return r;
}

export function parseRoomList(list, agents = []) {
  need(Array.isArray(list) && list.length <= 500);
  const seen = new Set();
  for (const r of list) { parseRoom(r, null, agents); need(!seen.has(key(r.id))); seen.add(key(r.id)); }
  return list;
}

export function parseMessage(m, room) {
  const seats = new Set(room.participants.map(p => key(p.agentId)));
  const seat = v => v === null || (validId(v) && seats.has(key(v)));
  need(isObject(m) && int(m.sequence, 1, Number.MAX_SAFE_INTEGER) && KINDS.has(m.kind) && seat(m.agentId ?? null) && seat(m.toAgentId ?? null) &&
    text(m.text, 65536) && utc(m.atUtc));
  // Only the operator steers; every answer has an author seat.
  if (m.kind === 'steer') need(m.agentId === null);
  if (['assessment', 'peerReply', 'synthesis'].includes(m.kind)) need(m.agentId !== null);
  return m;
}

// Cursor-paged transcript. One read follows nextAfter until it is null; every page is validated before any row is
// returned, so a cycle yields all new rows or none, and the cursor never moves backwards.
export class AlphaFeed {
  constructor() { this.after = 0; }
  async read(path, room, read, maxPages = 20) {
    const rows = [];
    let after = this.after;
    for (let i = 0; ; i++) {
      need(i < maxPages);
      const page = await read(path + '?after=' + after + '&limit=' + PAGE);
      need(isObject(page) && Array.isArray(page.items) && page.items.length <= PAGE && (page.nextAfter === null || int(page.nextAfter, after + 1, Number.MAX_SAFE_INTEGER)));
      let previous = after;
      for (const row of page.items) { parseMessage(row, room); need(row.sequence > previous); previous = row.sequence; }
      if (page.nextAfter !== null) need(page.items.length === PAGE && page.nextAfter === previous);
      rows.push(...page.items);
      after = previous;
      if (page.nextAfter === null) break;
    }
    return { rows, after };
  }
}

// GET or POST one alpha route. Returns the envelope data, or null for a GET of a feature route the host does not map.
export async function alphaRequest(path, body, fetcher = fetch) {
  const options = { credentials: 'same-origin', cache: 'no-store', redirect: 'error', headers: { Accept: 'application/json' } };
  if (body !== undefined) {
    options.method = 'POST';
    options.headers['Content-Type'] = 'application/json';
    options.headers['X-Poe-Operator'] = '1';
    options.body = JSON.stringify({ schemaVersion: 1, data: body });
  }
  const response = await fetcher(alphaPrefix + path, options);
  // A missing route means the feature is absent: the whole alpha API for /availability, hold recovery (#199) for /account-holds.
  if (body === undefined && response.status === 404 && (path === '/availability' || path === HOLDS_PATH)) return null;
  let envelope;
  try { envelope = await response.json(); } catch { throw new ApiError(response.status === 401 ? 'unauthorized' : 'invalidResponse'); }
  if (!isObject(envelope) || envelope.schemaVersion !== 1 || !('data' in envelope) || envelope.data === null) throw new ApiError('invalidResponse');
  if (!response.ok) {
    const failure = isObject(envelope.data) && ERROR_CODES.has(envelope.data.code) ? envelope.data.code : 'invalidResponse';
    throw new ApiError(failure, body !== undefined && (path === '/rooms' || /\/(edit-brief|steer)$/.test(path)));
  }
  return envelope.data;
}

export function alphaRoomPath(id) {
  if (!validId(id)) throw new ApiError('invalidInput');
  return '/rooms/' + key(id);
}
export const commandPath = (id, action) => {
  if (!ACTIONS.includes(action)) throw new ApiError('invalidInput');
  return alphaRoomPath(id) + '/' + (action === 'editBrief' ? 'edit-brief' : action);
};

// One idempotency key per unresolved (path, fields, revision) attempt. The key survives only an ambiguous outcome
// (transport loss, unavailable, malformed reply), so a retry repeats the same operation instead of creating another.
export class AlphaAttempts {
  constructor(newKey = () => crypto.randomUUID()) { this.map = new Map(); this.newKey = newKey; }
  body(path, fields, expectedRevision) {
    const signature = JSON.stringify([path, fields, expectedRevision ?? null]);
    let entry = this.map.get(signature);
    if (!entry) {
      entry = { idempotencyKey: this.newKey(), ...(expectedRevision !== undefined ? { expectedRevision } : {}), ...fields };
      this.map.set(signature, entry);
    }
    return { signature, body: entry };
  }
  settle(signature, error) {
    if (!error || (error instanceof ApiError && !['invalidResponse', 'unavailable'].includes(error.code))) this.map.delete(signature);
  }
}

// #177 / #199: account holds on the operator route (GET /account-holds, POST /account-holds/release). The host decides
// what is releasable and checks every guard again on release; these validators only refuse data the dashboard must not
// show or act on. Field sets are exact, so a shape change on either side fails alpha.test.mjs and the integration
// contract sample instead of rendering partial data.
export const HOLDS_PATH = '/account-holds';
export const RELEASE_PATH = '/account-holds/release';
const ZERO_ID = '00000000-0000-0000-0000-000000000000';
// The page's one list of the runtime's native seat providers, and their names. An account of any other is refused.
export const PROVIDER_TEXT = { claude: 'Claude Code', codex: 'Codex', antigravity: 'Antigravity', grok: 'Grok Build' };
const PROVIDERS = new Set(Object.keys(PROVIDER_TEXT));
const SEAT_AVAILABILITY = new Set(['ready', 'authRequired', 'usageHeld', 'denied', 'unavailable', 'unknown']);
const USAGE_HOLD = new Set(['held', 'clear', 'unended', 'unreadable']);
const HOLD_REASONS = new Set(['usageLimited', 'authRequired', 'unknown']);
// SeatHoldKey.Id (A02, #175): the provider, then the local account SID. Mirrors AlphaAccounts.IsHoldKey.
const HOLD_KEY = new RegExp('^(?:' + [...PROVIDERS].join('|') + ')-S-1-5-21-(?:[1-9][0-9]{0,9}-){3}[1-9][0-9]{0,9}$');
const exactly = (o, names) => isObject(o) && Object.keys(o).length === names.length && names.every(n => Object.hasOwn(o, n));
// An instant as .NET writes a DateTimeOffset (up to seven fractional digits, then Z or an offset), as 100 ns ticks since the
// Unix epoch, so instants written with different offsets compare equal and none loses precision (Date.parse keeps only
// milliseconds). null for anything else. Codex review of #205, finding 2.
const INSTANT = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(?:Z|([+-])(\d{2}):(\d{2}))$/;
function instant(v) {
  const m = typeof v === 'string' ? INSTANT.exec(v) : null;
  if (!m) return null;
  const [year, month, day, hour, minute, second] = m.slice(1, 7).map(Number);
  const ms = Date.UTC(year, month - 1, day, hour, minute, second), d = new Date(ms);
  if (hour > 23 || minute > 59 || second > 59 || d.getUTCFullYear() !== year || d.getUTCMonth() !== month - 1 || d.getUTCDate() !== day) return null;
  if (Number(m[9] ?? 0) > 14 || Number(m[10] ?? 0) > 59) return null;
  const offset = m[8] ? (m[8] === '-' ? -1 : 1) * (Number(m[9]) * 60 + Number(m[10])) : 0;
  return (BigInt(ms) - BigInt(offset) * 60000n) * 10000n + BigInt((m[7] ?? '').padEnd(7, '0'));
}
const holdId = (roomId, sequence) => key(roomId) + '#' + sequence;
// A hold with sequence 0 has no room, seat or time. Only the seat's own record has it: a usage limit noted for a turn that was
// stopped, or a launch from an earlier run whose end was not saved. The one other row with sequence 0 is an index row that no
// retained settlement explains. Nothing can release that one, and its blocked reason tells the two apart.
export const inSeat = h => h.sequence === 0 && h.blockedReason !== 'hold.unknown';

function parseHold(h) {
  need(exactly(h, ['roomId', 'sequence', 'reason', 'agentId', 'heldUtc', 'releasable', 'blockedReason']) && int(h.sequence, 0, Number.MAX_SAFE_INTEGER) &&
    HOLD_REASONS.has(h.reason) && typeof h.releasable === 'boolean' && optCode(h.blockedReason) && h.releasable === (h.blockedReason === null));
  if (h.sequence === 0) need(h.roomId === ZERO_ID && h.agentId === null && h.heldUtc === null && (h.reason === 'unknown' || h.reason === 'usageLimited' && inSeat(h)));
  else need(validId(h.roomId) && validId(h.agentId) && instant(h.heldUtc) !== null);
  return h;
}

// Codex review of #205, finding 3: what a releasable row implies about the seat the host reports with it. The host decides
// both from one observation (AlphaHoldRecovery.SeatBlocked) and shows the most limiting seat: Unknown, then a status it could
// not read ('seat.unavailable', its own code), then any other that is not Ready. Every release needs a readable seat record, and
// an Unknown needs no more than that here. A usage hold needs no Unknown seat, and a sign-in hold needs every seat Ready. But a
// seat also reports Unknown while its record has a launch without an end, and the release ends that launch first.
function seatAllows(reason, seat) {
  if (seat.usageHold === 'unreadable') return false;
  if (reason === 'unknown') return true;
  if (seat.availability === 'unavailable' && seat.code === 'seat.unavailable') return false;
  return seat.availability === 'unknown' ? seat.usageHold === 'unended' : reason === 'usageLimited' || seat.availability === 'ready';
}

function parseRelease(r, previous) {
  need(exactly(r, ['sequence', 'roomId', 'holdSequence', 'reason', 'agentId', 'heldUtc', 'releasedUtc', 'limitResetObservedUtc',
    'seatHoldClearedUtc', 'signInConfirmed', 'readyObservedUtc', 'clientEndedUtc']) && int(r.sequence, previous + 1, Number.MAX_SAFE_INTEGER) && validId(r.roomId) &&
    int(r.holdSequence, 1, Number.MAX_SAFE_INTEGER) && HOLD_REASONS.has(r.reason) && validId(r.agentId) && typeof r.signInConfirmed === 'boolean');
  const held = instant(r.heldUtc), released = instant(r.releasedUtc);
  need(held !== null && released !== null);
  // Each release carries exactly the attestation and evidence of its reason (alpha-room-recovery.md), in the order the store
  // writes them (AlphaHoldPersistence, Codex review of #205, finding 2). Usage: the hold, then the attested reset, then the
  // seat hold cleared, then the release. Sign-in: Ready seen between the hold and the release. Unknown: the client confirmed as
  // ended, then the release; the hold may have a later time, because the host's clock may have been ahead when it began.
  if (r.reason === 'usageLimited') {
    const reset = instant(r.limitResetObservedUtc), cleared = instant(r.seatHoldClearedUtc);
    need(!r.signInConfirmed && r.readyObservedUtc === null && r.clientEndedUtc === null && reset !== null && cleared !== null && held < reset && reset <= cleared && cleared <= released);
  } else if (r.reason === 'unknown') {
    const ended = instant(r.clientEndedUtc);
    need(r.limitResetObservedUtc === null && r.seatHoldClearedUtc === null && !r.signInConfirmed && r.readyObservedUtc === null && ended !== null && ended <= released);
  } else {
    const ready = instant(r.readyObservedUtc);
    need(r.limitResetObservedUtc === null && r.seatHoldClearedUtc === null && r.signInConfirmed && r.clientEndedUtc === null && ready !== null && held <= ready && ready <= released);
  }
  return r;
}

export function parseAccount(a, status = null) {
  need(exactly(a, ['accountKey', 'provider', 'agentIds', 'seat', 'holds', 'releases']) && typeof a.accountKey === 'string' && HOLD_KEY.test(a.accountKey) &&
    PROVIDERS.has(a.provider) && a.accountKey.startsWith(a.provider + '-'));
  need(Array.isArray(a.agentIds) && a.agentIds.length >= 1 && a.agentIds.length <= 16 && a.agentIds.every(validId) &&
    new Set(a.agentIds.map(key)).size === a.agentIds.length);
  // Only native seats have accounts: a catalog entry for one of them must say so.
  for (const id of a.agentIds) { const agent = status?.agents.find(x => key(x.id) === key(id)); if (agent) need(agent.mode === 'native'); }
  need(exactly(a.seat, ['availability', 'code', 'usageHold']) && SEAT_AVAILABILITY.has(a.seat.availability) && optCode(a.seat.code) && USAGE_HOLD.has(a.seat.usageHold));
  need(Array.isArray(a.holds) && a.holds.length <= 64 && Array.isArray(a.releases) && a.releases.length <= 1024);
  const current = new Set();
  for (const h of a.holds) { parseHold(h); if (h.sequence > 0) { need(!current.has(holdId(h.roomId, h.sequence))); current.add(holdId(h.roomId, h.sequence)); } }
  // The seat's record adds one hold at most, which its state must show: a limit beside holds of another kind, or an Unknown alone.
  const own = a.holds.filter(inSeat), others = a.holds.filter(h => !inSeat(h));
  need(own.length <= 1 && own.every(h => h.reason === 'usageLimited' ? ['held', 'unended'].includes(a.seat.usageHold) && others.every(o => o.reason !== h.reason)
    : a.seat.usageHold === 'unended' && !others.length));
  // The host offers a release for that one, and for any other hold only if the account has no second one.
  for (const h of a.holds) if (h.releasable) need((inSeat(h) || others.length === 1) && seatAllows(h.reason, a.seat));
  let previous = 0;
  for (const r of a.releases) {
    parseRelease(r, previous); previous = r.sequence;
    // A released hold is never current again: a later limit is a new hold with its own settlement.
    need(!current.has(holdId(r.roomId, r.holdSequence)));
  }
  return a;
}

// GET /account-holds → accounts. A synthetic host composes no native seat, so it lists none.
export function parseAccountHolds(data, status = null) {
  need(exactly(data, ['accounts']) && Array.isArray(data.accounts) && data.accounts.length <= 64);
  if (status) need(status.runtime !== 'synthetic' || data.accounts.length === 0);
  const accounts = new Set(), agents = new Set();
  for (const a of data.accounts) {
    parseAccount(a, status);
    need(!accounts.has(a.accountKey)); accounts.add(a.accountKey);
    for (const id of a.agentIds) { need(!agents.has(key(id))); agents.add(key(id)); }
  }
  return data.accounts;
}

// POST /account-holds/release → {release, account}. The receipt must answer the request that was sent, for the hold the
// operator acted on: the same account, room, turn, reason, seat and hold time; the same record in the account's history, with
// the attestation that was sent; and the hold no longer current (Codex review of #205, finding 2). For a hold that only the
// seat's record had there is no record of the release: it is null, and the hold is gone from the list.
export function parseReleaseReceipt(data, request, hold, status = null) {
  need(exactly(data, ['release', 'account']));
  const r = data.release;
  if (request.sequence === 0) {
    need(r === null && isObject(hold) && inSeat(hold) && hold.reason === request.reason);
    need(parseAccount(data.account, status).accountKey === request.accountKey && !data.account.holds.some(h => inSeat(h) && h.reason === request.reason));
    return data;
  }
  need(exactly(r, ['sequence', 'roomId', 'holdSequence', 'reason', 'agentId', 'heldUtc', 'releasedUtc']));
  need(int(r.sequence, 1, Number.MAX_SAFE_INTEGER) && validId(r.roomId) && int(r.holdSequence, 1, Number.MAX_SAFE_INTEGER) && HOLD_REASONS.has(r.reason) &&
    validId(r.agentId) && instant(r.heldUtc) !== null && instant(r.releasedUtc) !== null);
  need(key(r.roomId) === key(request.roomId) && r.holdSequence === request.sequence && r.reason === request.reason);
  need(isObject(hold) && validId(hold.agentId) && key(hold.roomId) === key(r.roomId) && hold.sequence === r.holdSequence && hold.reason === r.reason &&
    key(hold.agentId) === key(r.agentId) && instant(hold.heldUtc) === instant(r.heldUtc));
  const account = parseAccount(data.account, status);
  need(account.accountKey === request.accountKey);
  const x = account.releases.find(x => x.sequence === r.sequence);
  need(x !== undefined && key(x.roomId) === key(r.roomId) && x.holdSequence === r.holdSequence && x.reason === r.reason && key(x.agentId) === key(r.agentId) &&
    instant(x.heldUtc) === instant(r.heldUtc) && instant(x.releasedUtc) === instant(r.releasedUtc));
  if (r.reason === 'usageLimited') need(instant(x.limitResetObservedUtc) === instant(request.limitResetObservedUtc));
  else need(r.reason === 'unknown' || request.signInConfirmed === true);
  return data;
}

// Rooms whose hold the host lists as released and that no current hold names. Seats this page marked held because of
// such a room (a paused room on peer.usageLimited or peer.authRequired) are offered again; any other stays held.
export function releasedRooms(accounts) {
  const current = new Set(accounts.flatMap(a => a.holds.map(h => key(h.roomId))));
  return new Set(accounts.flatMap(a => a.releases.map(r => key(r.roomId))).filter(id => !current.has(id)));
}

// The operator's attestation for one releasable hold, checked before anything is sent. The reset time is the operator's
// local time from a datetime-local input; it must be after the hold and not in the future, and is sent as UTC. A limit that only
// the seat's record has shows no time, so there the host alone checks that the reset came after it. An Unknown is released on
// the host's own confirmation, so the operator's is asked for and not sent.
export function releaseRequest(account, hold, { resetLocal = '', confirmed = false } = {}, now = Date.now()) {
  if (!hold.releasable || !HOLD_REASONS.has(hold.reason)) return { error: 'This hold cannot be released from the dashboard.' };
  const fields = { accountKey: account.accountKey, roomId: key(hold.roomId), sequence: hold.sequence, reason: hold.reason };
  if (hold.reason === 'usageLimited') {
    const reset = typeof resetLocal === 'string' && /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,3})?)?$/.test(resetLocal) ? new Date(resetLocal) : null;
    if (!reset || !Number.isFinite(reset.valueOf())) return { error: 'Enter the time you saw the limit reset on the provider\'s plan page.' };
    if (hold.heldUtc !== null && BigInt(reset.valueOf()) * 10000n <= instant(hold.heldUtc)) return { error: 'The reset must be later than the time the hold began.' };
    if (reset.valueOf() > now) return { error: 'The reset time cannot be in the future.' };
    if (!confirmed) return { error: 'Confirm that you checked the provider\'s plan page.' };
    fields.limitResetObservedUtc = reset.toISOString();
  } else if (hold.reason === 'unknown') {
    if (!confirmed) return { error: inSeat(hold) ? 'Confirm that you want to release the account.' : 'Confirm that you accept an unknown result for this turn.' };
  } else {
    if (!confirmed) return { error: 'Confirm that the seat account signed in again and the host was restarted.' };
    fields.signInConfirmed = true;
  }
  return { fields };
}

export const SEAT_TEXT = { ready: 'Ready', authRequired: 'Needs sign-in', usageHeld: 'On a usage hold', denied: 'Refused by policy',
  unavailable: 'Status unavailable', unknown: 'Outcome unknown' };
export const USAGE_HOLD_TEXT = { held: 'seat record held', clear: 'seat record clear', unended: 'seat record shows a turn that started, with no end recorded yet',
  unreadable: 'seat record cannot be read' };
export const HOLD_REASON_TEXT = { usageLimited: 'Usage limit', authRequired: 'Sign-in failure', unknown: 'Unknown outcome' };
// The same as a name in a sentence: "Release the usage hold on …".
export const HOLD_TEXT = { usageLimited: 'usage hold', authRequired: 'sign-in hold', unknown: 'unknown-outcome hold' };
export const BLOCKED_TEXT = {
  'hold.unknown': 'An unknown outcome keeps this account held, and this version of Poe cannot release it: an earlier build recorded it, no room did, or there is another hold beside it. Other accounts are not affected. See the room recovery guide.',
  'hold.legacy': 'An earlier build recorded a hold for this account. This version of Poe cannot release it. Other accounts are not affected. See the room recovery guide.',
  'hold.multiple': 'This account has more than one current hold, and this version of Poe cannot release them. Other accounts are not affected. See the room recovery guide.',
  'seat.qualification_required': 'This version of Poe does not use real agents yet, so it does not release their accounts.',
  'hold.clock_behind': 'This computer\'s clock shows an earlier time than when the hold began. If the clock is wrong, correct it. If it is right, it was ahead when the hold began: wait until that time has passed. Then look here again.',
  'seat.client_unconfirmed': 'Poe has not confirmed yet that the agent\'s program has stopped, so the hold stays. Stop the host with Ctrl+C in its window, start it again, then look here. If that does not help, stop the host and restart Windows: choose Restart, because Shut down may not end every program. If this note is still here after a second restart of Windows, this version of Poe cannot release the hold.',
  'seat.usage_hold_unreadable': 'The host cannot read the seat record. The hold stays until it can.',
  'seat.unknown': 'A seat on this account reports an unknown outcome, so the hold stays. Stop the host with Ctrl+C in its window, start it again, then look here.',
  'seat.unavailable': 'The host cannot read the status of a seat on this account. The hold stays until it can.',
  'seat.not_ready': 'A seat on this account is not Ready. Sign the seat account in again and restart the host first.'
};
export const BLOCKED_GENERIC = 'This hold cannot be released from the dashboard.';
export const RELEASE_ERROR_TEXT = {
  denied: 'The host refused this release. A reset time must be after the hold and not in the future. A hold from an earlier build, or an unknown outcome beside another hold, is not released here.',
  staleVersion: 'The holds changed. Review the refreshed list before acting again.',
  conflict: 'The holds changed. Review the refreshed list before acting again.',
  invalidState: 'The holds changed. Review the refreshed list before acting again.',
  notFound: 'That hold is no longer listed. Review the refreshed list.',
  unavailable: 'The host could not complete or check the release, so the account stays held. Release again to repeat the same request.',
  invalidInput: 'Check the reset time and the confirmation, then try again.'
};

// Fixed operator text. Codes from the host select text here; an unknown code is shown only as a neutral label.
// The host's codes stay "synthetic" and "native"; people read "practice" and "real".
export const RUNTIME_TEXT = {
  synthetic: 'Practice agents: built into Poe for testing. No model is called and no subscription is used.',
  native: 'Real agents: signed in to your own subscriptions on this PC.',
  mixed: 'Some agents here are real and use your subscriptions. The others are practice agents. Every agent and room says which.'
};
export const RUNTIME_TAG = { synthetic: 'Practice', native: 'Real', mixed: 'Practice and real' };
export const NATIVE_TEXT = { disabled: 'Real agents are off on this host', enabled: 'Real agents are on' };
export const ENROLLMENT_TEXT = { enrolled: 'Enrolled', eligible: 'Eligible, not enrolled', disabled: 'Disabled' };
export const ELIGIBILITY_TEXT = { eligible: 'Eligible', blocked: 'Not eligible now' };
export const AUTHORIZATION_TEXT = { permitted: 'Authorized', denied: 'Not authorized', unverified: 'Authorization unverified' };
export const QUOTA_TEXT = { available: 'Quota available', held: 'Usage hold', unverified: 'Quota unverified' };
export const REASON_TEXT = {
  runtimeNotEnabled: 'they have not been switched on, so no provider is contacted.',
  authRequired: 'Sign in to this provider in its own app on this PC, then refresh. If Account holds lists its account, restart the host and release the hold there. Poe never asks for or shows credentials here.',
  usageHeld: 'On a usage hold until the owner confirms the provider quota has reset. Poe does not fall back to paid usage.',
  disabled: 'Disabled by the owner. Enrolment and enabling happen in the host setup steps, not in the browser.',
  unavailable: 'Unavailable: the host could not confirm this agent is ready.',
  enrollmentRequired: 'Not enrolled. The owner enrols agents with the alpha onboarding steps; never in the browser.',
  'peer.operator': 'by the operator', 'peer.hostStopped': 'the host stopped; check the transcript before resuming',
  'peer.turnUnknown': 'a turn outcome is unknown', 'engine.recoveredUnknown': 'a turn outcome is unknown',
  'peer.deadline': 'the room deadline was reached', 'peer.budget': 'the room budget is used up', 'budget.exhausted': 'the room budget is used up',
  'peer.quiescent': 'the discussion finished', 'engine.policyDenied': 'policy refused a turn', 'peer.turnFailed': 'a turn failed', 'peer.timedOut': 'a turn ran out of time',
  'peer.authRequired': 'a seat lost provider authorization', 'peer.usageLimited': 'a provider usage limit was reached; there is no paid fallback',
  'peer.dispatchDenied': 'the host refused to dispatch a turn',
  // Why a turn failed. A client's usage limit can look like any other error to the host, and an answer over the limit has the same code.
  'provider.failure': 'the provider gave an error, or no answer that the host can keep. That can mean a usage limit, or an answer that is too long',
  'provider.tool_call': 'it tried to use a tool, which this room does not allow',
  'provider.client_unverified': 'the host could not verify its client, its sign-in or its output',
  'reply.sensitive': 'its answer held what looks like a credential, so the host did not keep it',
  'engine.checkFailed': 'one of the host\'s own checks failed',
  'engine.invalidOutcome': 'its answer did not have a form that the host accepts',
  stuck: 'A turn did not settle successfully, so this room can only be cancelled.',
  unknownHeld: 'Held after a turn with an unknown outcome.',
  seatHeld: 'A recent room paused on this seat with a usage limit or sign-in problem. It is offered again once the host lists the owner\'s release of that hold.'
};
export const KIND_TEXT = { assessment: 'First view', peerRequest: 'Question', peerReply: 'Reply', synthesis: 'Answer', steer: 'Note' };
const STATE_TEXT = { draft: 'Draft', running: 'Running', paused: 'Paused', completed: 'Finished', cancelled: 'Cancelled', failed: 'Failed' };
export const stateText = room => isStopped(room) ? 'Stopped' : STATE_TEXT[room.state];
// A question with no author seat is the text the host sent an agent to open a reply. The page folds these away.
export const isPrompt = m => m.kind === 'peerRequest' && (m.agentId ?? null) === null;
export const ACTION_TEXT = { start: 'Start room', pause: 'Pause', resume: 'Resume', cancel: 'Cancel room', again: 'Same brief again' };

// A sentence ends before a capital, a figure or the end of the line, but not at an abbreviation such as "vs." or "No.".
export const FIRST_SENTENCE = /^.{11,139}?[.?!](?<!\b(?:vs|approx|ca|cf|incl|e\.g|i\.e|Dr|Mrs?|Ms|Prof|Fig|No|Nr|St)\.)(?=\s+[^\p{Ll}\s]|\s*$)/u;
// What opens an item of a list: "1. ", "2) ", "- ".
export const LIST_MARK = /^\s*(\d{1,2}[.)]|[-*•])\s+/;
// A room without a name of its own takes the first sentence of its brief, cut at a word to what a list can show.
export function titleFrom(brief, max = 80) {
  const line = brief.trim().split(/\r?\n/)[0].replace(LIST_MARK, '').trim();
  const sentence = (FIRST_SENTENCE.exec(line)?.[0] ?? line).replace(/(?<!\.)\.$/, '');
  if (sentence.length <= max) return sentence;
  const cut = sentence.slice(0, max), space = cut.lastIndexOf(' ');
  // Never half of a surrogate pair.
  return cut.slice(0, space > max / 2 ? space : max).replace(/[\uD800-\uDBFF]$/, '') + '…';
}

export const humanize = value => typeof value === 'string' && value
  ? value.replace(/([a-z0-9])([A-Z])/g, (_, a, b) => a + ' ' + b.toLowerCase()).replace(/[._-]+/g, ' ').replace(/^./, c => c.toUpperCase())
  : 'Unknown';
export const fixed = (table, k) => Object.hasOwn(table, k) ? table[k] : humanize(k);
export { bytes as utf8Bytes };
