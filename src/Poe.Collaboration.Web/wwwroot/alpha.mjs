// A04 alpha room client: envelope client, strict validators, idempotency tracking and fixed operator labels.
// Pure module (no DOM): every field the dashboard renders passes a validator here first. Anything unexpected is
// refused as invalidResponse, and the caller withholds what it holds rather than show partial or stale content.
import { ApiError, prefix, validId } from './api.mjs';

export const alphaPrefix = prefix + '/alpha';
export const PAGE = 50;

const STATES = new Set(['draft', 'running', 'waitingApproval', 'paused', 'completed', 'failed', 'cancelled']);
const HEALTH = new Set(['ready', 'authRequired', 'usageLimited', 'denied', 'unavailable', 'unknown']);
const ENROLLMENT = new Set(['enrolled', 'eligible', 'disabled']);
const RUNTIMES = new Set(['native', 'synthetic']);
const ROOM_RUNTIMES = new Set(['native', 'synthetic', 'mixed']);
const PROVIDERS = new Set(['claudeCode', 'codex', 'antigravity', 'synthetic']);
const USAGE = new Set(['unknown', 'partial', 'measured']);
const TURN = new Set(['success', 'authRequired', 'usageLimited', 'timedOut', 'cancelled', 'denied', 'failed', 'unknown']);
const ACTIONS = ['editBrief', 'start', 'pause', 'resume', 'cancel', 'steer'];
const SENDERS = new Set(['agent', 'operator', 'system']);
const KINDS = new Set(['proposal', 'question', 'challenge', 'evidence', 'review', 'synthesis', 'system']);
const PHASES = new Set(['brief', 'assessment', 'discussion', 'steer', 'synthesis', 'system']);
const EVENTS = new Set(['roomCreated', 'stateChanged', 'messagePosted', 'turnClaimed', 'turnCompleted', 'actionDecided']);
const ERROR_CODES = new Set(['invalidInput', 'unsupportedVersion', 'tooLarge', 'unauthorized', 'denied', 'notFound', 'staleVersion',
  'conflict', 'unavailable', 'invalidState', 'hostBusy']);
export const SYSTEM_SENDER = '7a1e4d2c-0b9f-4c6e-9d3a-5e8f1b2c3d4e';

const isObject = v => Boolean(v) && typeof v === 'object' && !Array.isArray(v);
const bytes = s => new TextEncoder().encode(s).length;
const text = (v, max, empty = false) => typeof v === 'string' && (empty || v.trim().length > 0) && bytes(v) <= max;
const code = v => typeof v === 'string' && /^[a-z][a-zA-Z0-9._-]{0,63}$/.test(v);
const optCode = v => v === null || code(v);
const int = (v, min, max) => Number.isSafeInteger(v) && v >= min && v <= max;
const optCount = v => v === null || int(v, 0, Number.MAX_SAFE_INTEGER);
const utc = v => typeof v === 'string' && v.length <= 40 && Number.isFinite(Date.parse(v));
const ids = (v, max) => Array.isArray(v) && v.length <= max && v.every(validId) && new Set(v.map(x => x.toLowerCase())).size === v.length;
function need(ok) { if (!ok) throw new ApiError('invalidResponse'); }

function checkLimits(l) {
  need(isObject(l) && int(l.maxRounds, 1, 6) && int(l.maxTurns, 2, 49) && int(l.turnTimeoutSeconds, 1, 720) &&
    int(l.roomTimeoutSeconds, 1, 7200) && int(l.contextBytes, 32768, 262144) && l.turnTimeoutSeconds <= l.roomTimeoutSeconds);
  return l;
}
function checkUsage(u) {
  need(isObject(u) && USAGE.has(u.state) && optCount(u.inputTokens) && optCount(u.outputTokens));
  return u;
}
function checkMode(m) { need(isObject(m) && code(m.code) && int(m.version, 1, 1000)); return m; }

export function parseStatus(data) {
  need(isObject(data) && data.enabled === true && ROOM_RUNTIMES.has(data.runtime) && (data.activeRoomId === null || validId(data.activeRoomId)) &&
    int(data.maxActiveRooms, 1, 8) && isObject(data.seats) && int(data.seats.min, 2, 8) && int(data.seats.max, data.seats.min, 8) &&
    int(data.briefMaxBytes, 1, 65536) && int(data.titleMaxBytes, 1, 256) && int(data.roleMaxBytes, 1, 128) && isObject(data.limits));
  checkLimits(data.limits.defaults); checkLimits(data.limits.max);
  need(Array.isArray(data.modes) && data.modes.length >= 1 && data.modes.length <= 8 && Array.isArray(data.agents) && data.agents.length <= 64);
  for (const m of data.modes) { checkMode(m); need(text(m.label, 64) && typeof m.available === 'boolean' && optCode(m.reason)); }
  const seen = new Set();
  for (const a of data.agents) {
    need(isObject(a) && validId(a.agentId) && !seen.has(a.agentId.toLowerCase()) && text(a.displayName, 128) && PROVIDERS.has(a.provider) &&
      RUNTIMES.has(a.runtime) && ENROLLMENT.has(a.enrollment) && int(a.enrollmentRevision, 0, Number.MAX_SAFE_INTEGER) && HEALTH.has(a.health) &&
      Array.isArray(a.modes) && a.modes.length <= 8 && a.modes.every(code) && typeof a.selectable === 'boolean' && optCode(a.blockedReason) && optCode(a.setup));
    // A synthetic fixture is never presented as a native provider, and the reverse.
    need((a.provider === 'synthetic') === (a.runtime === 'synthetic'));
    checkUsage(a.usage);
    need(a.usage.hold === null || (isObject(a.usage.hold) && code(a.usage.hold.code) && (a.usage.hold.untilUtc === null || utc(a.usage.hold.untilUtc))));
    seen.add(a.agentId.toLowerCase());
  }
  return data;
}

// The UI's own gate, applied on top of the server's: a seat is offered only when every signal agrees.
export function canSelect(agent, mode) {
  return agent.selectable === true && agent.enrollment === 'enrolled' && agent.health === 'ready' && agent.usage.hold === null &&
    (!mode || agent.modes.includes(mode));
}

export function parseSummary(r) {
  need(isObject(r) && validId(r.roomId) && text(r.title, 256)); checkMode(r.mode);
  need(ROOM_RUNTIMES.has(r.runtime) && STATES.has(r.state) && int(r.version, 1, Number.MAX_SAFE_INTEGER) && utc(r.createdUtc) && utc(r.updatedUtc) &&
    int(r.seatCount, 2, 8));
  return r;
}

export function parseRoomList(data) {
  need(isObject(data) && Array.isArray(data.items) && data.items.length <= PAGE);
  data.items.forEach(parseSummary);
  return data;
}

export function parseRoom(r, expectedId = null) {
  parseSummary(r);
  if (expectedId !== null) need(r.roomId.toLowerCase() === expectedId.toLowerCase());
  need(text(r.brief, 65536, true)); checkLimits(r.limits);
  need(Array.isArray(r.seats) && r.seats.length === r.seatCount);
  const seats = new Set();
  for (const s of r.seats) {
    need(isObject(s) && validId(s.agentId) && !seats.has(s.agentId.toLowerCase()) && text(s.role, 128) && text(s.displayName, 128) &&
      PROVIDERS.has(s.provider) && RUNTIMES.has(s.runtime) && (s.provider === 'synthetic') === (s.runtime === 'synthetic') &&
      HEALTH.has(s.health) && (s.turnStatus === null || TURN.has(s.turnStatus)));
    seats.add(s.agentId.toLowerCase());
  }
  // The room runtime must agree with its seats, so a native room cannot hide a synthetic seat or the reverse.
  const kinds = new Set(r.seats.map(s => s.runtime));
  need(r.runtime === (kinds.size > 1 ? 'mixed' : [...kinds][0]));
  need(isObject(r.progress) && int(r.progress.completedRounds, 0, r.limits.maxRounds) && int(r.progress.completedTurns, 0, r.limits.maxTurns));
  checkUsage(r.usage);
  need(r.hold === null || (isObject(r.hold) && code(r.hold.code) && (r.hold.agentId === null || (validId(r.hold.agentId) && seats.has(r.hold.agentId.toLowerCase())))));
  need(r.error === null || (isObject(r.error) && code(r.error.code)));
  if (r.outcome !== null) {
    const o = r.outcome;
    need(isObject(o) && (o.synthesis === null || (isObject(o.synthesis) && validId(o.synthesis.messageId) && text(o.synthesis.content, 65536))));
    need(Array.isArray(o.disagreements) && o.disagreements.length <= 16);
    for (const d of o.disagreements) need(isObject(d) && text(d.text, 1024) && ids(d.agentIds, 8) && d.agentIds.every(id => seats.has(id.toLowerCase())));
  }
  need(Array.isArray(r.allowedActions) && r.allowedActions.length <= ACTIONS.length && r.allowedActions.every(a => ACTIONS.includes(a)) &&
    new Set(r.allowedActions).size === r.allowedActions.length);
  // A closed room offers no controls whatever the server says.
  if (['completed', 'failed', 'cancelled'].includes(r.state)) need(r.allowedActions.length === 0);
  return r;
}

export function parseMessage(m, roomId) {
  need(isObject(m) && validId(m.messageId) && m.roomId === roomId && int(m.sequence, 1, Number.MAX_SAFE_INTEGER) && SENDERS.has(m.senderKind) &&
    validId(m.senderId) && ids(m.recipientIds, 7) && KINDS.has(m.kind) && (m.replyTo === null || validId(m.replyTo)) &&
    (m.turnId === null || validId(m.turnId)) && utc(m.createdUtc) && text(m.content, 65536) && Array.isArray(m.artifacts) && m.artifacts.length <= 16 &&
    typeof m.provenance === 'string' && m.provenance.length <= 128 && typeof m.visibility === 'string' && m.visibility.length <= 32 &&
    (m.round === null || int(m.round, 1, 6)) && PHASES.has(m.phase));
  if (m.senderKind === 'system') need(m.senderId === SYSTEM_SENDER);
  return m;
}

export function parseEvent(e, roomId) {
  need(isObject(e) && e.roomId === roomId && int(e.sequence, 1, Number.MAX_SAFE_INTEGER) && EVENTS.has(e.kind) && utc(e.createdUtc) &&
    (e.state === null || STATES.has(e.state)) && optCode(e.reason));
  need(e.turn === null || (isObject(e.turn) && validId(e.turn.agentId) && int(e.turn.round, 1, 6) && (e.turn.status === null || TURN.has(e.turn.status)) &&
    optCode(e.turn.diagnosticCode)));
  return e;
}

// Cursor-paged feed with whole-page validation: either every row on a page is valid and applied, or none is.
export class AlphaFeed {
  constructor(parse) { this.after = 0; this.parse = parse; }
  async read(path, roomId, onRow, read) {
    const page = await read(path + '?after=' + this.after + '&limit=' + PAGE);
    need(isObject(page) && Array.isArray(page.items) && page.items.length <= PAGE && int(page.nextCursor, this.after, Number.MAX_SAFE_INTEGER));
    let previous = this.after;
    for (const row of page.items) {
      this.parse(row, roomId);
      need(row.sequence > previous && row.sequence <= page.nextCursor);
      previous = row.sequence;
    }
    for (const row of page.items) onRow(row);
    this.after = page.nextCursor;
    return page.items.length;
  }
}

// GET or POST one alpha route. Returns the envelope data. A 404 from GET /status means the feature is not mounted.
export async function alphaRequest(path, body, fetcher = fetch) {
  const options = { credentials: 'same-origin', cache: 'no-store', redirect: 'error', headers: { Accept: 'application/json' } };
  if (body !== undefined) {
    options.method = 'POST';
    options.headers['Content-Type'] = 'application/json';
    options.headers['X-Poe-Operator'] = '1';
    options.body = JSON.stringify({ schemaVersion: 1, data: body });
  }
  const response = await fetcher(alphaPrefix + path, options);
  if (path === '/status' && body === undefined && response.status === 404) return null;
  let envelope;
  try { envelope = await response.json(); } catch { throw new ApiError(response.status === 401 ? 'unauthorized' : 'invalidResponse'); }
  if (!isObject(envelope) || envelope.schemaVersion !== 1 || !isObject(envelope.data)) throw new ApiError('invalidResponse');
  if (!response.ok) {
    const failure = ERROR_CODES.has(envelope.data.code) ? envelope.data.code : 'invalidResponse';
    throw new ApiError(failure, body !== undefined && (path === '/rooms' || /\/(brief|steer)$/.test(path)));
  }
  return envelope.data;
}

export function alphaRoomPath(id) {
  if (!validId(id)) throw new ApiError('invalidInput');
  return '/rooms/' + id.toLowerCase();
}

// One idempotency key per unresolved (path, fields, version) attempt. The key survives only an ambiguous outcome
// (transport loss, unavailable, malformed reply), so a retry repeats the same operation instead of creating another.
export class AlphaAttempts {
  constructor(newKey = () => crypto.randomUUID()) { this.map = new Map(); this.newKey = newKey; }
  body(path, fields, expectedVersion) {
    const signature = JSON.stringify([path, fields, expectedVersion ?? null]);
    let entry = this.map.get(signature);
    if (!entry) {
      entry = { ...fields, idempotencyKey: this.newKey() };
      if (expectedVersion !== undefined) entry.expectedVersion = expectedVersion;
      this.map.set(signature, entry);
    }
    return { signature, body: entry };
  }
  settle(signature, error) {
    if (!error || (error instanceof ApiError && !['invalidResponse', 'unavailable'].includes(error.code))) this.map.delete(signature);
  }
  clear() { this.map.clear(); }
}

// Fixed operator text. Codes from the host select text here; an unknown code is shown only as a neutral label.
export const RUNTIME_TEXT = {
  synthetic: 'Synthetic exercise: built-in fixture agents, no model calls and no subscription usage.',
  native: 'Native agents: real subscription-signed-in providers on this PC.',
  mixed: 'Mixed room: some seats are native providers and some are synthetic fixtures.'
};
export const RUNTIME_TAG = { synthetic: 'Synthetic', native: 'Native', mixed: 'Native + synthetic' };
export const ENROLLMENT_TEXT = { enrolled: 'Enrolled', eligible: 'Eligible, not enrolled', disabled: 'Disabled' };
export const HEALTH_TEXT = {
  ready: 'Ready', authRequired: 'Sign-in required', usageLimited: 'Usage limit reached', denied: 'Denied by policy',
  unavailable: 'Unavailable', unknown: 'Status unknown'
};
export const PROVIDER_TEXT = { claudeCode: 'Claude Code', codex: 'Codex', antigravity: 'Antigravity', synthetic: 'Synthetic fixture' };
export const TURN_TEXT = {
  success: 'Answered', authRequired: 'Sign-in required', usageLimited: 'Usage limit reached', timedOut: 'Timed out', cancelled: 'Cancelled',
  denied: 'Denied by policy', failed: 'Failed', unknown: 'Outcome unknown'
};
export const SETUP_TEXT = {
  signInRequired: 'Sign in to this provider in its own app on this PC, then refresh. Poe never asks for or shows credentials here.',
  enrollmentRequired: 'Not enrolled. The owner enrols this agent with the Poe setup steps in the alpha onboarding guide; enrolment is not done in the browser.',
  ownerDisabled: 'Disabled by the owner in the host configuration.',
  clientMissing: 'The provider client is not installed or does not match the pinned version.',
  approvalRequired: 'Owner approval is required before this agent can take a seat.',
  usageHold: 'On a usage hold until the provider quota resets. Poe does not fall back to paid usage.',
  isolationPending: 'Waiting for the seat isolation checks to pass.',
  modeUnsupported: 'This agent does not support the selected mode.'
};
export const HOLD_TEXT = {
  usageHold: 'Usage hold: a provider quota is exhausted. The room waits; there is no paid fallback.',
  quotaExhausted: 'Usage hold: a provider quota is exhausted. The room waits; there is no paid fallback.',
  authRequired: 'Hold: a seat needs its provider sign-in renewed on this PC.',
  approvalRequired: 'Hold: waiting for an owner decision.'
};
export const MODE_REASON_TEXT = {
  notEnabled: 'Not enabled in this alpha.',
  gatePending: 'Waiting for its integration and runtime gates.'
};
export const PHASE_TEXT = { brief: 'Brief', assessment: 'Independent assessment', discussion: 'Peer discussion', steer: 'Steer', synthesis: 'Synthesis', system: 'System' };
export const ACTION_TEXT = { start: 'Start', pause: 'Pause', resume: 'Resume', cancel: 'Cancel' };

export const humanize = value => typeof value === 'string' && value
  ? value.replace(/([a-z0-9])([A-Z])/g, (_, a, b) => a + ' ' + b.toLowerCase()).replace(/[._-]+/g, ' ').replace(/^./, c => c.toUpperCase())
  : 'Unknown';
export const fixed = (table, key) => Object.hasOwn(table, key) ? table[key] : humanize(key);
export { bytes as utf8Bytes };
