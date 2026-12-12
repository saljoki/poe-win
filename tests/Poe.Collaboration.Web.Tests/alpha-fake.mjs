// In-memory mock of the A01 host routes as published in #184 docs/collaboration/alpha-host.md and implemented in
// src/PoeWin/AlphaRoomsEndpoints.cs at 586907458ffd: /api/v2/collaboration, {schemaVersion:1,data} envelopes, room views
// with id/revision/participants/allowedActions, one /messages feed with nextAfter, commands with expectedRevision.
// Synthetic and deterministic; no model or network calls. A store object can outlive one service to model a restart.
import { randomUUID } from 'node:crypto';

export const alphaPath = '/api/v2/collaboration';
export const AGENTS = {
  a: '52000000-0000-4000-8000-00000000000a', b: '52000000-0000-4000-8000-00000000000b', c: '52000000-0000-4000-8000-00000000000c',
  held: '52000000-0000-4000-8000-0000000000d1', disabled: '52000000-0000-4000-8000-0000000000d2', auth: '52000000-0000-4000-8000-0000000000d3'
};
const agent = (id, displayName, mode, enrollment, eligibility, authorization, quota, reason) => ({
  id, providerId: id.replace(/^52/, '53'), displayName, modelId: mode === 'synthetic' ? 'fixture-' + displayName.split(' ')[0].toLowerCase() : 'native-model',
  mode, enrollment, eligibility, authorization, quota, reason, selectable: eligibility === 'eligible' && quota === 'available' && enrollment === 'enrolled' });
export function syntheticCatalog({ blocked = true } = {}) {
  return [
    agent(AGENTS.a, 'Planner fixture', 'synthetic', 'enrolled', 'eligible', 'permitted', 'available', null),
    agent(AGENTS.b, 'Reviewer fixture', 'synthetic', 'enrolled', 'eligible', 'permitted', 'available', null),
    agent(AGENTS.c, 'Observer fixture', 'synthetic', 'enrolled', 'eligible', 'permitted', 'available', null),
    ...(blocked ? [
      agent(AGENTS.disabled, 'Spare fixture', 'synthetic', 'disabled', 'blocked', 'denied', 'unverified', 'disabled'),
      agent(AGENTS.auth, 'Signed-out fixture', 'synthetic', 'enrolled', 'blocked', 'unverified', 'unverified', 'authRequired'),
      agent(AGENTS.held, 'Held fixture', 'synthetic', 'enrolled', 'blocked', 'unverified', 'held', 'usageHeld')] : [])
  ];
}
export function newStore() { return { rooms: new Map(), receipts: new Map(), generation: 0 }; }
void randomUUID;

const exact = (o, keys) => o && typeof o === 'object' && !Array.isArray(o) && Object.keys(o).length === keys.length && keys.every(k => Object.hasOwn(o, k));
const uuid = v => typeof v === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(v) && v !== '00000000-0000-0000-0000-000000000000';
const bounded = (s, n, empty = false) => typeof s === 'string' && (empty || s.trim().length > 0) && Buffer.byteLength(s) <= n;
const secretish = s => /\b(sk-[A-Za-z0-9]{8,}|ghp_[A-Za-z0-9]{8,}|password\s*[:=])/i.test(s);

export function alphaService(options = {}) {
  const store = options.store ?? newStore();
  const agents = options.agents ?? syntheticCatalog();
  const execution = options.execution ?? 'synthetic';
  const calls = [];
  const now = () => new Date().toISOString();
  store.generation++;
  // A restart: no turn survives the host, so every running room comes back paused with the host-stopped reason.
  if (store.generation > 1) for (const r of store.rooms.values()) if (r.state === 'running') pause(r, 'peer.hostStopped');

  function pause(r, reason) { r.state = 'paused'; r.reason = reason; r.revision++; r.updatedAtUtc = now(); }
  function catalogue(id) { return agents.find(a => a.id === id); }
  function active(except) { return [...store.rooms.values()].some(o => o !== except && ['running', 'paused'].includes(o.state)); }
  function allowed(r) {
    if (r.state === 'running') return ['steer', 'pause', 'cancel'];
    if (!['draft', 'paused'].includes(r.state)) return [];
    const controls = r.state === 'draft' ? ['editBrief', 'cancel'] : ['steer', 'cancel'];
    if (!r.brief.trim() || r.participants.some(p => !catalogue(p.agentId)?.selectable)) return controls;
    if (r.state === 'draft' && active(r)) return controls;
    return [...controls, r.state === 'draft' ? 'start' : 'resume'];
  }
  function view(r) {
    return { id: r.id, title: r.title, mode: 'roundtable', execution, state: r.state, reason: r.reason, allowedActions: allowed(r), brief: r.brief,
      deadlineUtc: r.deadlineUtc, revision: r.revision, participants: r.participants.map(p => ({ ...p })), synthesis: r.synthesis,
      disagreements: r.disagreements.map(d => ({ ...d })), updatedAtUtc: r.updatedAtUtc };
  }
  function post(r, kind, agentId, toAgentId, text) {
    r.revision++; r.updatedAtUtc = now();
    r.messages.push({ sequence: r.revision, kind, agentId, toAgentId, text, atUtc: r.updatedAtUtc });
  }
  // One engine step per room read while running: assessments, a peer exchange, then synthesis.
  function step(r) {
    if (r.state !== 'running' || r.at >= r.plan.length) return;
    const [kind, i, j] = r.plan[r.at];
    const seat = r.participants[i];
    const a = catalogue(seat.agentId);
    if (options.holdAt === r.at && a) {
      // agentStaysAvailable mirrors the #184 defect: the catalog keeps the seat available and resume stays listed.
      if (!options.agentStaysAvailable) Object.assign(a, { quota: 'held', selectable: false, eligibility: 'blocked', authorization: 'unverified', reason: 'usageHeld' });
      pause(r, options.holdReason ?? 'peer.usageLimited'); return;
    }
    r.at++;
    if (kind === 'assessment') post(r, 'assessment', seat.agentId, null, seat.role + ' independent assessment of the brief.');
    if (kind === 'peerRequest') post(r, 'peerRequest', seat.agentId, r.participants[j].agentId, seat.role + ' asks ' + r.participants[j].role + ' to justify the plan.');
    if (kind === 'peerReply') post(r, 'peerReply', seat.agentId, r.participants[j].agentId, seat.role + ' replies with evidence.');
    if (kind === 'synthesis') {
      post(r, 'synthesis', seat.agentId, null, 'Synthesis: ' + r.participants.map(p => p.role).join(', ') + ' agree to record decisions with evidence.');
      r.synthesis = r.messages.at(-1).text;
      r.disagreements = [{ agentId: r.participants[1].agentId, text: 'Whether superseded sources are kept <b>in full</b>.' }];
      r.state = 'completed'; r.reason = 'peer.quiescent'; r.revision++;
    }
  }

  const reply = (status, data) => Response.json({ schemaVersion: 1, data }, { status });
  const fail = (status, code) => reply(status, { code, message: code });

  const handle = async function (req, authorized) {
    const url = new URL(req.url);
    const path = url.pathname.slice(alphaPath.length), parts = path.split('/').filter(Boolean);
    calls.push(req.method + ' ' + path);
    if (!authorized) return fail(401, 'unauthorized');
    const record = parts[0] === 'rooms' && parts[1] ? store.rooms.get(parts[1]) : null;
    if (parts[0] === 'rooms' && parts[1] && !uuid(parts[1])) return fail(400, 'invalidInput');
    if (parts[0] === 'rooms' && parts[1] && !record) return fail(404, 'notFound');
    if (req.method === 'GET') {
      if (path === '/availability') return reply(200, { mode: execution, native: { state: 'disabled', reason: 'runtimeNotEnabled' }, modes: ['roundtable'] });
      if (path === '/agents') return reply(200, agents.map(a => ({ ...a })));
      if (path === '/rooms') return reply(200, [...store.rooms.values()].map(view));
      if (record && parts.length === 2) { step(record); return reply(200, view(record)); }
      if (record && parts.length === 3 && parts[2] === 'messages') {
        const after = Number(url.searchParams.get('after') ?? '0'), limit = Number(url.searchParams.get('limit') ?? '100');
        if (!Number.isSafeInteger(after) || after < 0 || !Number.isSafeInteger(limit) || limit < 1 || limit > 100) return fail(400, 'invalidInput');
        const page = record.messages.filter(m => m.sequence > after).slice(0, limit + 1);
        const nextAfter = page.length > limit ? page[limit - 1].sequence : null;
        return reply(200, { items: page.slice(0, limit), nextAfter });
      }
      return new Response('', { status: 404 });
    }
    if (req.method !== 'POST') return new Response('', { status: 405 });
    if (req.headers.get('Origin') !== url.origin || req.headers.get('X-Poe-Operator') !== '1') return fail(403, 'denied');
    if ((req.headers.get('Content-Type') ?? '').split(';')[0] !== 'application/json') return fail(400, 'invalidInput');
    let body; try { body = await req.json(); } catch { return fail(400, 'invalidInput'); }
    if (!exact(body, ['schemaVersion', 'data'])) return fail(400, 'invalidInput');
    if (body.schemaVersion !== 1) return fail(400, 'unsupportedVersion');
    const data = body.data;
    if (!uuid(data?.idempotencyKey)) return fail(400, 'invalidInput');
    const fingerprint = JSON.stringify([path, data]), receipt = store.receipts.get(data.idempotencyKey);
    if (receipt) return receipt.fingerprint === fingerprint ? reply(receipt.status, view(store.rooms.get(receipt.roomId))) : fail(409, 'conflict');
    let target, code = 200;
    if (path === '/rooms') {
      if (!exact(data, ['idempotencyKey', 'title', 'brief', 'mode', 'participants', 'deadlineMinutes']) || data.mode !== 'roundtable' ||
        !bounded(data.title, 256) || typeof data.brief !== 'string' || !Number.isInteger(data.deadlineMinutes) || data.deadlineMinutes < 1 || data.deadlineMinutes > 60 ||
        !Array.isArray(data.participants) || data.participants.length < 2 || data.participants.length > 3 ||
        new Set(data.participants.map(p => p?.agentId)).size !== data.participants.length ||
        !data.participants.every(p => exact(p, ['agentId', 'role']) && uuid(p.agentId) && bounded(p.role, 128))) return fail(400, 'invalidInput');
      if (Buffer.byteLength(data.brief) > 4096) return fail(413, 'tooLarge');
      if (secretish(data.brief) || secretish(data.title)) return fail(403, 'denied');
      // Disabled, unknown or held seats are refused before any provider is contacted.
      if (data.participants.some(p => { const a = catalogue(p.agentId); return !a || a.enrollment !== 'enrolled' || a.quota === 'held'; })) return fail(403, 'denied');
      const id = data.idempotencyKey;
      target = { id, title: data.title, brief: data.brief, participants: data.participants.map(p => ({ agentId: p.agentId, role: p.role })),
        deadlineMinutes: data.deadlineMinutes, deadlineUtc: null, state: 'draft', reason: null, revision: 1, updatedAtUtc: now(), messages: [],
        synthesis: null, disagreements: [], at: 0,
        plan: [...data.participants.map((_, i) => ['assessment', i]), ['peerRequest', 1, 0], ['peerReply', 0, 1], ['synthesis', 0]] };
      store.rooms.set(id, target); code = 201;
    } else {
      const action = parts[2];
      if (!record || parts.length !== 3 || !['edit-brief', 'start', 'steer', 'pause', 'resume', 'cancel'].includes(action)) return new Response('', { status: 404 });
      const text = action === 'edit-brief' || action === 'steer';
      if (!exact(data, text ? ['idempotencyKey', 'expectedRevision', 'text'] : ['idempotencyKey', 'expectedRevision']) ||
        !Number.isSafeInteger(data.expectedRevision) || data.expectedRevision < 1 || (text && !bounded(data.text, 1 << 20))) return fail(400, 'invalidInput');
      if (text && Buffer.byteLength(data.text) > 4096) return fail(413, 'tooLarge');
      if (text && secretish(data.text)) return fail(403, 'denied');
      if (data.expectedRevision !== record.revision) return fail(409, 'staleVersion');
      const name = action === 'edit-brief' ? 'editBrief' : action;
      if (!allowed(record).includes(name)) return fail(409, active(record) && name === 'start' ? 'hostBusy' : 'invalidState');
      if (action === 'edit-brief') { record.brief = data.text; record.revision++; }
      if (action === 'steer') post(record, 'steer', null, null, data.text);
      if (action === 'start') { record.state = 'running'; record.reason = null; record.deadlineUtc = new Date(Date.now() + record.deadlineMinutes * 60000).toISOString(); record.revision++; }
      if (action === 'resume') { record.state = 'running'; record.reason = null; record.revision++; }
      if (action === 'pause') pause(record, 'peer.operator');
      if (action === 'cancel') { record.state = 'cancelled'; record.reason = 'peer.operator'; record.revision++; }
      record.updatedAtUtc = now();
      target = record;
    }
    store.receipts.set(data.idempotencyKey, { fingerprint, roomId: target.id, status: code });
    return reply(code, view(target));
  };
  handle.calls = calls;
  handle.store = store;
  handle.agents = agents;
  return handle;
}
