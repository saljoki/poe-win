// Mock of the A01 alpha routes requested on #174/#177. Synthetic, in-memory, deterministic; no model or network calls.
// The store object can outlive one service instance to model a host restart (running rooms come back paused).
import { randomUUID } from 'node:crypto';

export const alphaPath = '/api/v1/collaboration/alpha';
const SYSTEM = '7a1e4d2c-0b9f-4c6e-9d3a-5e8f1b2c3d4e';
const OPERATOR = '42000000-0000-4000-8000-000000000001';
const defaults = { maxRounds: 2, maxTurns: 7, turnTimeoutSeconds: 120, roomTimeoutSeconds: 1800, contextBytes: 65536 };
const max = { maxRounds: 3, maxTurns: 10, turnTimeoutSeconds: 720, roomTimeoutSeconds: 3600, contextBytes: 65536 };
const usage = (state = 'unknown', i = null, o = null, hold = null) => ({ state, inputTokens: i, outputTokens: o, hold });

export const AGENTS = {
  claude: '52000000-0000-4000-8000-000000000001', codex: '52000000-0000-4000-8000-000000000002', antigravity: '52000000-0000-4000-8000-000000000003',
  synthA: '52000000-0000-4000-8000-00000000000a', synthB: '52000000-0000-4000-8000-00000000000b', synthC: '52000000-0000-4000-8000-00000000000c',
  disabled: '52000000-0000-4000-8000-0000000000dd'
};
export function nativeAgents() {
  return [
    { agentId: AGENTS.claude, displayName: 'Claude Code seat', provider: 'claudeCode', runtime: 'native', enrollment: 'enrolled', enrollmentRevision: 3,
      health: 'ready', usage: usage('measured', 1200, 340), modes: ['roundtable'], selectable: true, blockedReason: null, setup: null },
    { agentId: AGENTS.codex, displayName: 'Codex seat', provider: 'codex', runtime: 'native', enrollment: 'enrolled', enrollmentRevision: 2,
      health: 'ready', usage: usage('partial', 800, null), modes: ['roundtable'], selectable: true, blockedReason: null, setup: null },
    { agentId: AGENTS.antigravity, displayName: 'Antigravity seat', provider: 'antigravity', runtime: 'native', enrollment: 'eligible', enrollmentRevision: 0,
      health: 'authRequired', usage: usage(), modes: ['roundtable'], selectable: false, blockedReason: 'enrollmentRequired', setup: 'signInRequired' },
    { agentId: AGENTS.disabled, displayName: 'Codex spare seat', provider: 'codex', runtime: 'native', enrollment: 'disabled', enrollmentRevision: 1,
      health: 'ready', usage: usage(), modes: ['roundtable'], selectable: false, blockedReason: 'ownerDisabled', setup: 'ownerDisabled' }
  ];
}
export function syntheticAgents() {
  return [['synthA', 'Planner fixture'], ['synthB', 'Reviewer fixture'], ['synthC', 'Observer fixture']].map(([k, name]) => ({
    agentId: AGENTS[k], displayName: name, provider: 'synthetic', runtime: 'synthetic', enrollment: 'enrolled', enrollmentRevision: 1, health: 'ready',
    usage: usage('measured', 0, 0), modes: ['roundtable'], selectable: true, blockedReason: null, setup: null }));
}
export function newStore() { return { rooms: new Map(), receipts: new Map(), generation: 0 }; }

const exact = (o, keys) => o && typeof o === 'object' && !Array.isArray(o) && Object.keys(o).length === keys.length && keys.every(k => Object.hasOwn(o, k));
const uuid = v => typeof v === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(v);
const bounded = (s, n) => typeof s === 'string' && s.trim().length > 0 && Buffer.byteLength(s) <= n;
const secretish = s => /\b(sk-[A-Za-z0-9]{8,}|ghp_[A-Za-z0-9]{8,}|password\s*[:=])/i.test(s);

export function alphaService(options = {}) {
  const store = options.store ?? newStore();
  const agents = options.agents ?? (options.runtime === 'synthetic' ? syntheticAgents() : options.runtime === 'mixed'
    ? [...nativeAgents().slice(0, 2), ...syntheticAgents().slice(0, 1)] : nativeAgents());
  const runtime = new Set(agents.map(a => a.runtime)).size > 1 ? 'mixed' : agents[0]?.runtime ?? 'synthetic';
  const holds = options.holds ?? new Map(); // agentId → hold code applied when that seat's turn comes
  const calls = [];
  store.generation++;
  // A restart: no turn survives the host, so every running room is paused and says why.
  if (store.generation > 1) for (const r of store.rooms.values()) if (r.room.state === 'running') {
    r.room.state = 'paused'; event(r, 'stateChanged', { state: 'paused', reason: 'hostStopped' }); actions(r);
  }

  function status() {
    const activeRoomId = [...store.rooms.values()].find(r => ['running', 'paused', 'waitingApproval'].includes(r.room.state))?.room.roomId ?? null;
    return { enabled: true, runtime, activeRoomId, maxActiveRooms: 1, seats: { min: 2, max: 3 }, briefMaxBytes: 8192, titleMaxBytes: 256, roleMaxBytes: 128,
      limits: { defaults, max },
      modes: [{ code: 'roundtable', version: 1, label: 'Roundtable', available: true, reason: null },
        { code: 'debate', version: 1, label: 'Debate', available: false, reason: 'gatePending' }],
      agents };
  }
  function summary(room) {
    const { roomId, title, mode, runtime: rt, state, version, createdUtc, updatedUtc, seatCount } = room;
    return { roomId, title, mode, runtime: rt, state, version, createdUtc, updatedUtc, seatCount };
  }
  function event(r, kind, fields = {}) {
    const sequence = ++r.cursor;
    r.events.push({ roomId: r.room.roomId, sequence, createdUtc: new Date().toISOString(), kind, message: null, state: null, turn: null, reason: null, ...fields });
    r.room.version++; r.room.updatedUtc = new Date().toISOString();
  }
  function post(r, senderId, kind, phase, round, content, recipientIds = []) {
    const sequence = r.cursor + 1;
    const message = { messageId: randomUUID(), roomId: r.room.roomId, sequence,
      senderKind: senderId === OPERATOR ? 'operator' : senderId === SYSTEM ? 'system' : 'agent', senderId, recipientIds, kind, replyTo: null, turnId: null,
      createdUtc: new Date().toISOString(), content, artifacts: [], provenance: senderId === OPERATOR ? 'operator' : 'fixture', visibility: 'room', round, phase };
    r.messages.push(message); event(r, 'messagePosted', { message });
    return message;
  }
  function actions(r) {
    const s = r.room.state, held = Boolean(r.room.hold);
    r.room.allowedActions = { draft: ['editBrief', 'start', 'cancel'], running: ['pause', 'cancel', 'steer'],
      paused: held ? ['cancel'] : ['resume', 'cancel', 'steer'], waitingApproval: ['pause', 'cancel'] }[s] ?? [];
  }
  // One engine step per room read while running: assessments, then discussion, then synthesis.
  function step(r) {
    if (r.room.state !== 'running') return;
    const seats = r.room.seats, plan = r.plan;
    if (r.at >= plan.length) return;
    const [round, phase, seatIndex] = plan[r.at];
    const seat = seats[seatIndex];
    const hold = holds.get(seat?.agentId);
    if (hold) {
      r.room.hold = { code: hold, agentId: seat.agentId }; r.room.state = 'paused'; seat.health = 'usageLimited'; seat.turnStatus = 'usageLimited';
      event(r, 'turnCompleted', { turn: { turnId: randomUUID(), agentId: seat.agentId, round, status: 'usageLimited', diagnosticCode: 'quotaExhausted', usage: null, disagreements: [] } });
      event(r, 'stateChanged', { state: 'paused', reason: 'usageHold' }); actions(r); return;
    }
    r.at++;
    if (phase === 'synthesis') {
      const m = post(r, seats[0].agentId, 'synthesis', 'synthesis', round, 'Synthesis: ' + seats.map(s => s.role).join(', ') + ' agree to record decisions with evidence.');
      r.room.outcome = { synthesis: { messageId: m.messageId, content: m.content },
        disagreements: [{ text: 'Whether superseded sources are kept <b>in full</b>.', agentIds: [seats[1].agentId] }] };
      r.room.state = 'completed'; event(r, 'stateChanged', { state: 'completed', reason: 'synthesisRecorded' }); actions(r); return;
    }
    const content = phase === 'assessment' ? seat.role + ' independent assessment of the brief.' : seat.role + ' responds to the other seats.';
    post(r, seat.agentId, phase === 'assessment' ? 'proposal' : 'challenge', phase, round, content);
    seat.turnStatus = 'success';
    r.room.progress.completedTurns++; r.room.progress.completedRounds = Math.max(r.room.progress.completedRounds, round);
    if (r.room.usage.state !== 'unknown') { r.room.usage.inputTokens += 100; r.room.usage.outputTokens += 40; }
    event(r, 'turnCompleted', { turn: { turnId: randomUUID(), agentId: seat.agentId, round, status: 'success', diagnosticCode: null, usage: null, disagreements: [] } });
  }

  const reply = (status, data) => Response.json({ schemaVersion: 1, data }, { status });
  const fail = (status, code) => reply(status, { code, detail: code });

  const handle = async function (req, authorized) {
    const url = new URL(req.url);
    const path = url.pathname.slice(alphaPath.length), parts = path.split('/').filter(Boolean);
    calls.push(req.method + ' ' + path);
    if (options.intercept) { const custom = await options.intercept(req, path); if (custom) return custom; }
    if (!authorized) return fail(401, 'unauthorized');
    const record = parts[0] === 'rooms' && parts[1] ? store.rooms.get(parts[1]) : null;
    if (parts[0] === 'rooms' && parts[1] && !record) return fail(404, 'notFound');
    if (req.method === 'GET') {
      if (path === '/status') return reply(200, status());
      if (path === '/rooms') {
        const after = url.searchParams.get('afterId');
        const items = [...store.rooms.values()].map(r => summary(r.room)).filter(r => !after || r.roomId > after).sort((a, b) => a.roomId.localeCompare(b.roomId)).slice(0, 50);
        return reply(200, { items });
      }
      if (record && parts.length === 2) { step(record); return reply(200, structuredClone(record.room)); }
      if (record && parts.length === 3 && ['messages', 'events'].includes(parts[2])) {
        const after = Number(url.searchParams.get('after') ?? '0'), limit = Number(url.searchParams.get('limit') ?? '50');
        const rows = record[parts[2]].filter(m => m.sequence > after).slice(0, limit);
        return reply(200, { items: rows, nextCursor: rows.length === limit ? rows.at(-1).sequence : Math.max(after, record.cursor) });
      }
      return fail(404, 'notFound');
    }
    if (req.method !== 'POST') return fail(404, 'notFound');
    if (req.headers.get('Origin') !== new URL(req.url).origin || req.headers.get('X-Poe-Operator') !== '1') return fail(403, 'denied');
    let body; try { body = await req.json(); } catch { return fail(400, 'invalidInput'); }
    if (!exact(body, ['schemaVersion', 'data']) || body.schemaVersion !== 1 || !uuid(body.data?.idempotencyKey)) return fail(400, 'invalidInput');
    const data = body.data, fingerprint = JSON.stringify([path, data]), receipt = store.receipts.get(data.idempotencyKey);
    if (receipt) return receipt.fingerprint === fingerprint ? reply(receipt.status, receipt.room) : fail(409, 'conflict');
    let updated, code = 200;
    if (path === '/rooms') {
      if (!exact(data, ['idempotencyKey', 'title', 'mode', 'seats', 'brief', 'limits', 'classification']) || !bounded(data.title, 256) ||
        !exact(data.mode, ['code', 'version']) || data.classification !== 'nonSensitive' || !bounded(data.brief, 8192) ||
        !Array.isArray(data.seats) || data.seats.length < 2 || data.seats.length > 3 || new Set(data.seats.map(s => s?.agentId)).size !== data.seats.length ||
        !data.seats.every(s => exact(s, ['agentId', 'role', 'expectedEnrollmentRevision']) && bounded(s.role, 128)) ||
        !exact(data.limits, Object.keys(max)) || !Object.entries(max).every(([k, v]) => Number.isInteger(data.limits[k]) && data.limits[k] >= 1 && data.limits[k] <= v))
        return fail(400, 'invalidInput');
      if (secretish(data.brief) || secretish(data.title)) return fail(403, 'denied');
      const mode = status().modes.find(m => m.code === data.mode.code && m.version === data.mode.version);
      if (!mode?.available) return fail(403, 'denied');
      const chosen = data.seats.map(s => [s, agents.find(a => a.agentId === s.agentId)]);
      // Ineligible, disabled, unready or re-enrolled seats are refused before any provider is contacted.
      if (chosen.some(([s, a]) => !a || !a.selectable || a.enrollment !== 'enrolled' || a.health !== 'ready' || a.enrollmentRevision !== s.expectedEnrollmentRevision))
        return fail(403, 'denied');
      const id = randomUUID(), now = new Date().toISOString();
      const seats = chosen.map(([s, a]) => ({ agentId: a.agentId, role: s.role, displayName: a.displayName, provider: a.provider, runtime: a.runtime, health: a.health, turnStatus: null }));
      const kinds = new Set(seats.map(s => s.runtime));
      const room = { roomId: id, title: data.title, mode: data.mode, runtime: kinds.size > 1 ? 'mixed' : [...kinds][0], state: 'draft', version: 0, createdUtc: now, updatedUtc: now,
        seatCount: seats.length, brief: data.brief, limits: data.limits, seats, progress: { completedRounds: 0, completedTurns: 0 },
        usage: kinds.has('native') ? usage('partial', 0, 0) : usage('measured', 0, 0), hold: null, error: null, outcome: null, allowedActions: [] };
      delete room.usage.hold;
      const plan = [...seats.map((_, i) => [1, 'assessment', i]), ...(data.limits.maxRounds > 1 ? seats.map((_, i) => [2, 'discussion', i]) : []), [data.limits.maxRounds > 1 ? 2 : 1, 'synthesis', 0]];
      const r = { room, messages: [], events: [], cursor: 0, plan, at: 0 };
      store.rooms.set(id, r); event(r, 'roomCreated', { state: 'draft', reason: 'created' }); actions(r);
      updated = r.room; code = 201;
    } else {
      if (!record || parts.length !== 3) return fail(404, 'notFound');
      const action = parts[2];
      const keys = { brief: ['idempotencyKey', 'expectedVersion', 'brief'], steer: ['idempotencyKey', 'expectedVersion', 'recipientIds', 'content'] }[action]
        ?? ['idempotencyKey', 'expectedVersion'];
      if (!['brief', 'steer', 'start', 'pause', 'resume', 'cancel'].includes(action)) return fail(404, 'notFound');
      if (!exact(data, keys)) return fail(400, 'invalidInput');
      if (data.expectedVersion !== record.room.version) return fail(409, 'staleVersion');
      const allowed = record.room.allowedActions.includes(action === 'brief' ? 'editBrief' : action);
      if (!allowed) return fail(409, 'invalidState');
      if (action === 'brief') {
        if (!bounded(data.brief, 8192)) return fail(400, 'invalidInput');
        if (secretish(data.brief)) return fail(403, 'denied');
        record.room.brief = data.brief; event(record, 'actionDecided', { reason: 'briefEdited' });
      } else if (action === 'steer') {
        if (!bounded(data.content, 16384)) return fail(data.content?.length > 16384 ? 413 : 400, data.content?.length > 16384 ? 'tooLarge' : 'invalidInput');
        if (!Array.isArray(data.recipientIds) || data.recipientIds.length > 1 || !data.recipientIds.every(id => record.room.seats.some(s => s.agentId === id))) return fail(400, 'invalidInput');
        if (secretish(data.content)) return fail(403, 'denied');
        post(record, OPERATOR, 'question', 'steer', null, data.content, data.recipientIds);
      } else {
        const next = { start: 'running', resume: 'running', pause: 'paused', cancel: 'cancelled' }[action];
        if (next === 'running' && [...store.rooms.values()].some(r => r !== record && ['running', 'paused', 'waitingApproval'].includes(r.room.state))) return fail(409, 'hostBusy');
        if (action === 'start' && agents.some(a => record.room.seats.some(s => s.agentId === a.agentId) && (!a.selectable || a.health !== 'ready'))) return fail(403, 'denied');
        record.room.state = next;
        event(record, 'stateChanged', { state: next, reason: { start: 'operatorStart', resume: 'operatorResume', pause: 'operatorPause', cancel: 'operatorCancel' }[action] });
      }
      actions(record); updated = record.room;
    }
    const copy = structuredClone(updated);
    store.receipts.set(data.idempotencyKey, { fingerprint, room: copy, status: code });
    return reply(code, copy);
  };
  handle.calls = calls;
  handle.store = store;
  return handle;
}
