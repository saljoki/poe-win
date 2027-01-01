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
export function newStore() {
  return { rooms: new Map(), receipts: new Map(), generation: 0, accounts: null, holds: [], releases: [], releaseReceipts: new Map() };
}

// #199 account holds. A native seat account is keyed by SeatHoldKey.Id (provider + Windows SID). Accounts, holds, releases
// and release receipts live in the store, so a restart keeps them, as the host's SQLite store and A02 records do. Of the A02
// record an account also keeps what only the host sees: limit, when it noted a usage limit; launch, the run of this service that
// began a launch without an end (seat.usageHold unended); running, whether that launch's client still runs.
export const SIDS = { one: 'S-1-5-21-100-200-300-1001', two: 'S-1-5-21-100-200-300-1002' };
export const nativeCatalog = () => syntheticCatalog().map(a => ({ ...a, mode: 'native', modelId: 'native-model' }));
export function seatAccount(provider, sid, agentIds, seat = {}) {
  return { accountKey: provider + '-' + sid, provider, agentIds, legacy: false, limit: null, launch: null, running: false,
    seat: { availability: 'ready', code: null, usageHold: 'clear', ...seat } };
}
const HOLD_KEY = /^(claude|codex|antigravity|grok)-S-1-5-21-(?:[1-9][0-9]{0,9}-){3}[1-9][0-9]{0,9}$/;
const HELD_AT = new Set(['peer.usageLimited', 'peer.authRequired', 'peer.turnUnknown', 'engine.recoveredUnknown', 'peer.turnFailed', 'peer.timedOut',
  'provider.failure', 'engine.invalidOutcome', 'engine.policyDenied', 'peer.dispatchDenied']);
const HOLD_OF = { 'peer.usageLimited': 'usageLimited', 'peer.authRequired': 'authRequired', 'peer.turnUnknown': 'unknown' };
const NO_ROOM = '00000000-0000-0000-0000-000000000000';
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
  // options.clock (ms) lets a test move the host's clock; options.heldBefore records a hold that long before now.
  const clock = options.clock ?? (() => Date.now());
  const now = () => new Date(clock()).toISOString();
  store.generation++;
  if (store.accounts === null) store.accounts = (options.accounts ?? []).map(a => structuredClone(a));
  if (store.faults === undefined) store.faults = options.releaseFaults ?? 0;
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
  // The room's plan, as the host sends it: the running turn is the one after those already written.
  function turnsOf(r) {
    const stopped = r.state === 'paused' && HELD_AT.has(r.reason);
    return r.plan.map(([kind, i, j], at) => ({ number: at + 1, kind, agentId: r.participants[i].agentId, toAgentId: j === undefined ? null : r.participants[j].agentId,
      state: at < r.at ? 'done' : at > r.at ? 'waiting' : r.state === 'running' ? 'running' : stopped ? 'stopped' : 'waiting',
      startedUtc: at < r.at || (at === r.at && (r.state === 'running' || stopped)) ? r.started[at] ?? r.updatedAtUtc : null }));
  }
  function view(r) {
    return { id: r.id, title: r.title, mode: 'roundtable', execution: r.execution, state: r.state, reason: r.reason, refusal: r.refusal ?? null, failure: r.failure ?? null,
      allowedActions: allowed(r), brief: r.brief,
      deadlineUtc: r.deadlineUtc, revision: r.revision, participants: r.participants.map(p => ({ ...p })), synthesis: r.synthesis,
      disagreements: r.disagreements.map(d => ({ ...d })), turns: turnsOf(r), updatedAtUtc: r.updatedAtUtc };
  }
  function post(r, kind, agentId, toAgentId, text) {
    r.revision++; r.updatedAtUtc = now();
    r.messages.push({ sequence: r.revision, kind, agentId, toAgentId, text, atUtc: r.updatedAtUtc });
  }
  // The host writes the question that opens a reply when it queues that turn, so it has no author seat.
  function queue(r) {
    r.started[r.at] = now();
    const [kind, i, j] = r.plan[r.at] ?? [];
    if (kind === 'peerReply') post(r, 'peerRequest', null, r.participants[i].agentId, 'Respond to the assessment of ' + r.participants[j].role + '.');
  }
  // One turn per room read while running, in the host's order: every first view, every reply, then the answer.
  function step(r) {
    if (r.state !== 'running' || r.at >= r.plan.length) return;
    const [kind, i, j] = r.plan[r.at];
    const seat = r.participants[i];
    const a = catalogue(seat.agentId);
    if (options.holdAt === r.at && a) {
      const reason = options.holdReason ?? 'peer.usageLimited';
      // agentStaysAvailable mirrors the #184 defect: the catalog keeps the seat available and resume stays listed.
      if (!options.agentStaysAvailable) Object.assign(a, { quota: reason === 'peer.authRequired' ? 'unverified' : 'held', selectable: false, eligibility: 'blocked',
        authorization: 'unverified', reason: reason === 'peer.authRequired' ? 'authRequired' : reason === 'peer.turnUnknown' ? 'peer.turnUnknown' : 'usageHeld' });
      if (reason === 'peer.dispatchDenied') r.refusal = options.refusal;
      if (['peer.turnFailed', 'peer.timedOut'].includes(reason)) r.failure = options.failure;
      pause(r, reason);
      // The settlement holds the seat's account in the same transaction (#176), and the A02 seat record follows.
      const account = store.accounts.find(x => x.agentIds.includes(seat.agentId));
      if (account && HOLD_OF[reason]) {
        store.holds.push({ accountKey: account.accountKey, roomId: r.id, sequence: r.revision, reason: HOLD_OF[reason], agentId: seat.agentId,
          heldUtc: new Date(clock() - (options.heldBefore ?? 0)).toISOString() });
        Object.assign(account.seat, reason === 'peer.usageLimited' ? { availability: 'usageHeld', code: 'seat.usage_hold', usageHold: 'held' }
          : reason === 'peer.authRequired' ? { availability: 'authRequired', code: 'seat.auth_required' } : { availability: 'unknown', code: null, usageHold: 'unended' });
        if (reason === 'peer.usageLimited') account.limit = store.holds.at(-1).heldUtc;
        if (reason === 'peer.turnUnknown') account.launch = store.generation;
      }
      return;
    }
    r.at++;
    const said = options.script?.(kind, i);
    if (kind === 'assessment') post(r, 'assessment', seat.agentId, null, said ?? seat.role + ' independent assessment of the brief.');
    if (kind === 'peerReply') post(r, 'peerReply', seat.agentId, r.participants[j].agentId, said ?? seat.role + ' replies with evidence.');
    if (kind !== 'synthesis') queue(r);
    else {
      post(r, 'synthesis', seat.agentId, null, said ?? 'Synthesis: ' + r.participants.map(p => p.role).join(', ') + ' agree to record decisions with evidence.');
      r.synthesis = r.messages.at(-1).text;
      r.disagreements = (options.open ?? [[1, 'Whether superseded sources are kept <b>in full</b>.']]).map(([n, text]) => ({ agentId: r.participants[n].agentId, text }));
      r.state = 'completed'; r.reason = 'peer.quiescent'; r.revision++;
    }
  }

  const reply = (status, data) => Response.json({ schemaVersion: 1, data }, { status });
  const fail = (status, code) => reply(status, { code, message: code });

  // Account holds, after AlphaHoldRecovery (src/PoeWin/AlphaHoldRecovery.cs): the same blocked reasons for the list and the
  // route, the same order of refusals, and the seat's record written before the release is recorded.
  const isReleased = h => store.releases.some(r => r.roomId === h.roomId && r.holdSequence === h.sequence);
  const outstanding = account => store.holds.filter(h => h.accountKey === account.accountKey && !isReleased(h));
  // A launch of this run is never confirmed as ended: this service could still be starting its client.
  const left = account => account.seat.usageHold === 'unended' && account.launch !== null && account.launch < store.generation;
  function seatBlocked(hold, account) {
    const { seat } = account, unknown = seat.availability === 'unknown';
    if (seat.usageHold === 'unreadable') return ['seat.usage_hold_unreadable', 503, 'unavailable'];
    if (seat.usageHold === 'unended' && !(left(account) && !account.running)) return ['seat.client_unconfirmed', 409, 'invalidState'];
    if (hold.reason === 'unknown') return null;
    if (seat.code === 'seat.unavailable') return ['seat.unavailable', 503, 'unavailable'];
    // A seat reports Unknown for as long as its record has the launch that the release ends first.
    if (unknown && seat.usageHold !== 'unended') return ['seat.unknown', 409, 'invalidState'];
    if (hold.reason === 'usageLimited') return null;
    if (!unknown && seat.availability !== 'ready') return ['seat.not_ready', 409, 'invalidState'];
    return Date.parse(hold.heldUtc) > clock() ? ['hold.clock_behind', 409, 'invalidState'] : null;
  }
  // What the seat's record holds without a hold in the store that its release would clear.
  function seatOnly(account, stored) {
    const reason = account.limit ? !stored.some(h => h.reason === 'usageLimited') && 'usageLimited' : left(account) && !stored.length && 'unknown';
    return reason ? { roomId: NO_ROOM, sequence: 0, reason } : null;
  }
  function holdsOf(account) {
    const stored = outstanding(account), only = seatOnly(account, stored);
    const kept = stored.some(h => h.reason === 'unknown' && (h.sequence === 0 || stored.length !== 1)) ? 'hold.unknown'
      : account.legacy ? 'hold.legacy' : stored.length !== 1 ? 'hold.multiple' : null;
    return [...stored.map(h => [h, kept ?? seatBlocked(h, account)?.[0] ?? null]),
      ...(only ? [[only, account.legacy ? 'hold.legacy' : seatBlocked(only, account)?.[0] ?? null]] : [])];
  }
  function accountView(account) {
    return { accountKey: account.accountKey, provider: account.provider, agentIds: [...account.agentIds], seat: { ...account.seat },
      holds: holdsOf(account).map(([h, b]) => ({ roomId: h.roomId, sequence: h.sequence, reason: h.reason, agentId: h.sequence === 0 ? null : h.agentId,
        heldUtc: h.sequence === 0 ? null : h.heldUtc, releasable: b === null, blockedReason: b })),
      releases: store.releases.filter(r => r.accountKey === account.accountKey).map(r => { const { accountKey, ...view } = r; void accountKey; return { ...view }; }) };
  }
  function readmit(account) {
    if (holdsOf(account).length) return;
    for (const id of account.agentIds) {
      const a = catalogue(id);
      if (a) Object.assign(a, { quota: 'available', selectable: a.enrollment === 'enrolled', eligibility: 'eligible', authorization: 'permitted', reason: null });
    }
  }
  function release(data, fingerprint) {
    const receipt = store.releaseReceipts.get(data.idempotencyKey);
    const account = store.accounts.find(a => a.accountKey === data.accountKey);
    if (receipt) return receipt.fingerprint === fingerprint ? reply(200, { release: receipt.release, account: accountView(account) }) : fail(409, 'conflict');
    if (!account) return fail(404, 'notFound');
    const current = outstanding(account), inSeat = data.sequence === 0;
    const hold = inSeat ? seatOnly(account, current) : store.holds.find(h => h.roomId === data.roomId && h.sequence === data.sequence);
    if (!hold) return inSeat ? fail(409, 'staleVersion') : fail(404, 'notFound');
    if (!inSeat && hold.accountKey !== account.accountKey || hold.reason !== data.reason) return fail(403, 'denied');
    if (inSeat && hold.reason === 'usageLimited' && !data.limitResetObservedUtc) return fail(400, 'invalidInput');
    if (!inSeat) {
      if (isReleased(hold)) return fail(409, 'staleVersion');
      if (current.some(h => h !== hold && h.reason === 'unknown')) return fail(403, 'denied');
      if (current.length !== 1) return fail(409, 'staleVersion');
    }
    const reset = Date.parse(data.limitResetObservedUtc);
    if (hold.reason === 'usageLimited' && !(reset > Date.parse(hold.heldUtc ?? account.limit) && reset <= clock())) return fail(403, 'denied');
    if (hold.reason === 'authRequired' && data.signInConfirmed !== true) return fail(403, 'denied');
    if (account.legacy) return fail(403, 'denied');
    const seatRefusal = seatBlocked(hold, account);
    if (seatRefusal) return fail(seatRefusal[1], seatRefusal[2]);
    // The leftover launch ends first. A limit that the record has beside it stays, unless it is what is released.
    if (hold.reason === 'usageLimited') account.limit = null;
    if (hold.reason === 'usageLimited' || account.seat.usageHold === 'unended') {
      Object.assign(account.seat, account.limit ? { availability: 'usageHeld', code: 'seat.usage_hold', usageHold: 'held' } : { availability: 'ready', code: null, usageHold: 'clear' });
      account.launch = null;
    }
    // The store has nothing to record for what only the seat's record held.
    if (inSeat) { readmit(account); return reply(200, { release: null, account: accountView(account) }); }
    // A fault after the seat-side write: the account stays held in the store until a retry records the release.
    if (store.faults > 0) { store.faults--; return fail(503, 'unavailable'); }
    const evidence = { limitResetObservedUtc: hold.reason === 'usageLimited' ? new Date(reset).toISOString() : null, seatHoldClearedUtc: hold.reason === 'usageLimited' ? now() : null,
      signInConfirmed: hold.reason === 'authRequired', readyObservedUtc: hold.reason === 'authRequired' ? now() : null, clientEndedUtc: hold.reason === 'unknown' ? now() : null };
    const sequence = (store.releases.at(-1)?.sequence ?? 0) + 1;
    const record = { accountKey: account.accountKey, sequence, roomId: hold.roomId, holdSequence: hold.sequence, reason: hold.reason, agentId: hold.agentId,
      heldUtc: hold.heldUtc, releasedUtc: now(), ...evidence };
    store.releases.push(record);
    readmit(account);
    const summary = { sequence, roomId: hold.roomId, holdSequence: hold.sequence, reason: hold.reason, agentId: hold.agentId, heldUtc: hold.heldUtc,
      releasedUtc: record.releasedUtc };
    store.releaseReceipts.set(data.idempotencyKey, { fingerprint, release: summary });
    return reply(200, { release: summary, account: accountView(account) });
  }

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
      if (path === '/account-holds') return options.holdRoutes === false ? new Response('', { status: 404 }) : reply(200, { accounts: store.accounts.map(accountView) });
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
    if (path === '/account-holds/release') {
      if (options.holdRoutes === false) return new Response('', { status: 404 });
      // Each reason takes its own attestation only, and an Unknown takes none. Sequence 0 and no room name what only the seat's record holds.
      const { limitResetObservedUtc: reset = null, signInConfirmed: signedIn = null, ...named } = data;
      if (!Object.values(HOLD_OF).includes(data.reason) || !exact(named, ['idempotencyKey', 'accountKey', 'roomId', 'sequence', 'reason']) ||
        typeof data.accountKey !== 'string' || !HOLD_KEY.test(data.accountKey) || !Number.isSafeInteger(data.sequence) || data.sequence < 0 ||
        !(data.sequence === 0 ? data.roomId === NO_ROOM : uuid(data.roomId)) ||
        reset !== null && (data.reason !== 'usageLimited' || typeof reset !== 'string' || !reset.endsWith('Z') || !Number.isFinite(Date.parse(reset))) ||
        signedIn !== null && (data.reason !== 'authRequired' || typeof signedIn !== 'boolean')) return fail(400, 'invalidInput');
      return release(data, JSON.stringify(data));
    }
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
      target = { id, execution, title: data.title, brief: data.brief, participants: data.participants.map(p => ({ agentId: p.agentId, role: p.role })),
        deadlineMinutes: data.deadlineMinutes, deadlineUtc: null, state: 'draft', reason: null, revision: 1, updatedAtUtc: now(), messages: [],
        synthesis: null, disagreements: [], at: 0, started: [],
        plan: [...data.participants.map((_, i) => ['assessment', i]),
          ...data.participants.map((_, i) => ['peerReply', i, (i + data.participants.length - 1) % data.participants.length]), ['synthesis', 0]] };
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
      if (action === 'start') { record.state = 'running'; record.reason = null; record.deadlineUtc = new Date(clock() + record.deadlineMinutes * 60000).toISOString(); record.revision++; record.started[0] = now(); }
      if (action === 'resume') { record.state = 'running'; record.reason = null; record.revision++; record.started[record.at] = now(); }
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
