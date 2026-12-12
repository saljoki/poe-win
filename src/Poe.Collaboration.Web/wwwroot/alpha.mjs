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
  'provider.failure', 'engine.invalidOutcome', 'engine.policyDenied', 'peer.dispatchDenied']);
// Settlements that say something about the seats themselves: the seats stay unselectable in this session even if
// the catalog still reports them available.
export const SEAT_HOLD_REASONS = new Set(['peer.usageLimited', 'peer.authRequired']);
export function actionsOf(room) {
  if (room.state === 'paused' && STUCK_REASONS.has(room.reason)) return room.allowedActions.filter(a => a === 'cancel');
  return room.allowedActions;
}

export function parseRoom(r, expectedId = null, agents = []) {
  need(isObject(r) && validId(r.id) && text(r.title, LIMITS.titleBytes) && code(r.mode) && HOST_RUNTIMES.has(r.execution) && STATES.has(r.state) &&
    optCode(r.reason ?? null) && text(r.brief, LIMITS.briefBytes, true) && (r.deadlineUtc === null || utc(r.deadlineUtc)) &&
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

// GET or POST one alpha route. Returns the envelope data. A 404 from GET /availability means the feature is absent.
export async function alphaRequest(path, body, fetcher = fetch) {
  const options = { credentials: 'same-origin', cache: 'no-store', redirect: 'error', headers: { Accept: 'application/json' } };
  if (body !== undefined) {
    options.method = 'POST';
    options.headers['Content-Type'] = 'application/json';
    options.headers['X-Poe-Operator'] = '1';
    options.body = JSON.stringify({ schemaVersion: 1, data: body });
  }
  const response = await fetcher(alphaPrefix + path, options);
  if (path === '/availability' && body === undefined && response.status === 404) return null;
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

// Fixed operator text. Codes from the host select text here; an unknown code is shown only as a neutral label.
export const RUNTIME_TEXT = {
  synthetic: 'Synthetic exercise: built-in fixture agents, no model calls and no subscription usage.',
  native: 'Native agents: real subscription-signed-in providers on this PC.',
  mixed: 'Mixed host: some agents are native providers and some are synthetic fixtures.'
};
export const RUNTIME_TAG = { synthetic: 'Synthetic', native: 'Native', mixed: 'Native + synthetic' };
export const NATIVE_TEXT = { disabled: 'Native providers are off on this host', enabled: 'Native providers are on' };
export const ENROLLMENT_TEXT = { enrolled: 'Enrolled', eligible: 'Eligible, not enrolled', disabled: 'Disabled' };
export const ELIGIBILITY_TEXT = { eligible: 'Eligible', blocked: 'Not eligible now' };
export const AUTHORIZATION_TEXT = { permitted: 'Authorized', denied: 'Not authorized', unverified: 'Authorization unverified' };
export const QUOTA_TEXT = { available: 'Quota available', held: 'Usage hold', unverified: 'Quota unverified' };
export const REASON_TEXT = {
  runtimeNotEnabled: 'the native runtime is not enabled; no provider is contacted.',
  authRequired: 'Sign in to this provider in its own app on this PC, then refresh. Poe never asks for or shows credentials here.',
  usageHeld: 'On a usage hold until the owner confirms the provider quota has reset. Poe does not fall back to paid usage.',
  disabled: 'Disabled by the owner. Enrolment and enabling happen in the host setup steps, not in the browser.',
  unavailable: 'Unavailable: the host could not confirm this agent is ready.',
  enrollmentRequired: 'Not enrolled. The owner enrols agents with the alpha onboarding steps; never in the browser.',
  'peer.operator': 'by the operator', 'peer.hostStopped': 'the host stopped; check the transcript before resuming',
  'peer.turnUnknown': 'a turn outcome is unknown; investigate before resuming', 'engine.recoveredUnknown': 'a turn outcome is unknown; investigate before resuming',
  'peer.deadline': 'the room deadline was reached', 'peer.budget': 'the room budget is used up', 'budget.exhausted': 'the room budget is used up',
  'peer.quiescent': 'the discussion finished', 'engine.policyDenied': 'policy refused a turn', 'provider.failure': 'a provider turn failed',
  'peer.authRequired': 'a seat needs its provider sign-in renewed on this PC', 'peer.usageLimited': 'a provider usage limit was reached; there is no paid fallback',
  'peer.dispatchDenied': 'the host refused to dispatch a turn',
  stuck: 'A turn did not settle successfully, so this room can only be cancelled.',
  seatHeld: 'A recent room paused on this seat with a usage limit or sign-in problem; it is not offered until the host is restarted after the owner clears it.'
};
export const KIND_TEXT = { assessment: 'Independent assessment', peerRequest: 'Peer question', peerReply: 'Peer reply', synthesis: 'Synthesis', steer: 'Steer' };
export const ACTION_TEXT = { start: 'Start', pause: 'Pause', resume: 'Resume', cancel: 'Cancel' };

export const humanize = value => typeof value === 'string' && value
  ? value.replace(/([a-z0-9])([A-Z])/g, (_, a, b) => a + ' ' + b.toLowerCase()).replace(/[._-]+/g, ' ').replace(/^./, c => c.toUpperCase())
  : 'Unknown';
export const fixed = (table, k) => Object.hasOwn(table, k) ? table[k] : humanize(k);
export { bytes as utf8Bytes };
