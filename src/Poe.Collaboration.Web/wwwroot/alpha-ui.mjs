// A04 alpha dashboard controller. Drives the existing Rooms layout (index.html) when the host mounts the A01 alpha
// routes (/api/v2/collaboration); when GET /availability is 404 it hands control back to the unchanged v1 controller.
// Text is only ever set with textContent. Any failed, unauthorized or malformed read withholds every room, brief,
// message and catalog entry held, in the page and in memory.
import { ApiError, validId } from './api.mjs';
import {
  ACTION_TEXT, AUTHORIZATION_TEXT, AlphaAttempts, AlphaFeed, BLOCKED_GENERIC, BLOCKED_TEXT, CLOSED, ELIGIBILITY_TEXT, ENROLLMENT_TEXT, HOLDS_PATH,
  HOLD_REASON_TEXT, KIND_TEXT, LIMITS, NATIVE_TEXT, PROVIDER_TEXT, QUOTA_TEXT, REASON_TEXT, RELEASE_ERROR_TEXT, RELEASE_PATH, RUNTIME_TAG, RUNTIME_TEXT,
  SEAT_HOLD_REASONS, SEAT_TEXT, STUCK_REASONS, USAGE_HOLD_TEXT, actionsOf, alphaRequest, alphaRoomPath, canSelect, commandPath, fixed, humanize,
  isPrompt, parseAccountHolds, parseReleaseReceipt, parseRoom, parseRoomList, parseStatus, releaseRequest, releasedRooms, utf8Bytes
} from './alpha.mjs';

const el = id => document.getElementById(id);
const node = (name, value, css) => {
  const n = document.createElement(name);
  n.textContent = value ?? '';
  if (css) n.className = css;
  return n;
};
const time = value => {
  const date = new Date(value);
  return Number.isFinite(date.valueOf()) ? date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : 'Unknown time';
};
// Audit times: date, time to the second and zone, in the operator's locale.
const when = value => {
  const date = new Date(value);
  return Number.isFinite(date.valueOf()) ? date.toLocaleString([], { year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit',
    minute: '2-digit', second: '2-digit', timeZoneName: 'short' }) : 'Unknown time';
};
// A datetime-local value (the operator's local time, to the minute) for a UTC instant.
const localMinute = ms => {
  const d = new Date(ms), pad = n => String(n).padStart(2, '0');
  return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + 'T' + pad(d.getHours()) + ':' + pad(d.getMinutes());
};
const same = (a, b) => typeof a === 'string' && typeof b === 'string' && a.toLowerCase() === b.toLowerCase();
const WITHHELD = {
  unauthorized: 'Operator authorization was lost. Rooms, briefs and messages are hidden until the host authenticates you again.',
  denied: 'The host refused this session. Rooms, briefs and messages are hidden until a fresh authorized response arrives.',
  invalidResponse: 'The host sent an unexpected response. Rooms, briefs and messages are hidden until a valid response arrives.',
  unavailable: 'The room service is unavailable. Rooms, briefs and messages are hidden until it responds again.',
  transport: 'Connection interrupted. Rooms, briefs and messages are hidden until the host responds again.'
};

export async function bootAlpha({ workspace, startV1, fetcher = fetch, interval = 3000 }) {
  let status = null, rooms = [], selected = null, pending = false, busy = false, active = false, handedOff = false, timer = null;
  // Codex review of #205, finding 1. A read cycle applies what it read only if nothing superseded it while it ran: a
  // withholding or a release receipt. A refresh asked for while a cycle runs is queued and runs when it ends, so it is
  // never dropped.
  let generation = 0, queued = false;
  // Account holds (#177/#199): the last validated list, or null when withheld, not read yet or not mapped by the host.
  let holds = null, holdsSupported = null, holdsShown = null;
  const holdForms = new Map();
  const attempts = new AlphaAttempts();
  const initialEmptyText = el('empty').textContent;
  const read = path => alphaRequest(path, undefined, fetcher);
  // Until the host answers, no v1 control may act: v1 handlers are parked and restored only if the feature is absent.
  const parked = [['new-room', 'onclick'], ['create', 'onsubmit'], ['compose', 'onsubmit'], ['more-rooms', 'onclick'], ['more-agents', 'onclick']]
    .map(([id, k]) => [el(id), k, el(id)[k]]);
  for (const [target, k] of parked) target[k] = event => { event?.preventDefault?.(); notice('Waiting for the room service to answer.'); };

  function notice(message) { el('notice').textContent = message; el('notice').hidden = !message; }
  function fresh(id) { return { id, room: null, feed: new AlphaFeed(), rows: [], count: 0, prompts: 0, placed: null }; }
  const phone = window.matchMedia('(max-width:46rem)');
  const agentOf = id => status?.agents.find(a => same(a.id, id)) ?? null;
  // Seats of any room seen paused on a usage limit or sign-in failure (agent id → those rooms), kept for this page
  // session (fail closed: a later cancel of that room does not clear it). Only the host's own release record for that
  // room, with no current hold naming it, lifts the mark (#177/#199).
  const heldSeats = new Map();
  let released = new Set();
  const isHeld = id => heldSeats.has(id.toLowerCase());
  const selectable = a => canSelect(a) && !isHeld(a.id);
  function markHeld(room) {
    if (room.state !== 'paused' || !SEAT_HOLD_REASONS.has(room.reason) || released.has(room.id.toLowerCase())) return;
    for (const p of room.participants) {
      const id = p.agentId.toLowerCase();
      if (!heldSeats.has(id)) heldSeats.set(id, new Set());
      heldSeats.get(id).add(room.id.toLowerCase());
    }
  }
  function applyReleases(accounts) {
    released = releasedRooms(accounts);
    for (const [agent, from] of heldSeats) {
      for (const room of from) if (released.has(room)) from.delete(room);
      if (!from.size) heldSeats.delete(agent);
    }
  }

  // Remove every piece of protected content from the page and from memory. Selection is kept only as an id, so a
  // later valid response reloads the room from the start of its transcript.
  function withhold(reason) {
    generation++;
    status = null; rooms = [];
    if (reason !== 'transport' && reason !== 'unavailable') el('prompt').value = '';
    el('create').reset(); el('ready-count').textContent = '';
    el('overview').disabled = true; el('new-room').disabled = true;
    if (selected) Object.assign(selected, fresh(selected.id), { placed: selected.placed });
    el('room-list').replaceChildren(); el('more-rooms').hidden = true;
    el('alpha-agents').replaceChildren(); el('alpha-roster').hidden = true; el('alpha-banner').hidden = true;
    holds = null; holdsShown = null; holdForms.clear();
    el('hold-accounts').replaceChildren(); el('alpha-holds').hidden = true; el('holds-count').textContent = '';
    el('alpha-banner').textContent = ''; delete el('alpha-banner').dataset.runtime;
    clearRoomView();
    el('room-title').textContent = selected ? 'Room withheld' : 'Your workspace';
    el('empty').hidden = false; el('empty').textContent = 'Nothing is shown until the host sends a valid, authorized response.';
    if (el('create-dialog').open) el('create-dialog').close();
    el('create-error').textContent = '';
    el('agent-options').replaceChildren(); el('create-runtime').textContent = ''; el('create-runtime').hidden = true;
    if (active) el('mode').replaceChildren();
    el('connection').textContent = reason === 'transport' ? 'Disconnected' : 'Withheld'; el('connection').dataset.online = 'false';
    notice(WITHHELD[reason] ?? WITHHELD.invalidResponse);
  }
  function clearRoomView() {
    el('room-content').hidden = true; el('actions').replaceChildren(); el('room-mode').textContent = ''; el('room-state').hidden = true;
    delete el('actions').dataset.roomId;
    el('room-state').textContent = ''; delete el('room-state').dataset.state; el('compose-state').textContent = '';
    el('room-agents').hidden = true; el('room-agents').textContent = ''; delete el('room-agents').dataset.runtime;
    el('prompts-field').hidden = true; el('prompts-label').textContent = ''; delete el('compose').dataset.closed;
    el('room-hold').hidden = true; el('room-hold').textContent = ''; el('room-recovery').hidden = true;
    for (const id of ['messages', 'participants', 'budget', 'events', 'disagreements']) el(id).replaceChildren();
    el('synthesis').textContent = ''; el('outcome').hidden = true; el('brief-text').textContent = ''; el('brief-edit').value = '';
    el('brief-form').hidden = true; el('edit-brief').hidden = true; el('count').textContent = ''; el('messages-note').textContent = '';
    el('message').value = '';
  }
  function failureReason(error) {
    if (!(error instanceof ApiError)) return 'transport';
    return ['unauthorized', 'denied', 'invalidResponse', 'unavailable'].includes(error.code) ? error.code : 'invalidResponse';
  }

  // The overview says what kind of agents the host has. An open room says it once, beside its title.
  const showBanner = () => { el('alpha-banner').hidden = !status || Boolean(selected); };
  function renderBanner() {
    const native = status.runtime === 'native' ? '' : ' ' + fixed(NATIVE_TEXT, status.nativeState) +
      (status.nativeReason ? ': ' + fixed(REASON_TEXT, status.nativeReason) : '.');
    el('alpha-banner').textContent = RUNTIME_TEXT[status.runtime] + native;
    el('alpha-banner').dataset.runtime = status.runtime; showBanner();
  }
  // Practice or real is named on the agent only where the host has both.
  const agentLine = a => [a.modelId, status.runtime === 'mixed' && RUNTIME_TAG[a.mode]].filter(Boolean).join(' · ');
  function guidance(a) {
    if (selectable(a)) return '';
    const codes = [isHeld(a.id) ? 'seatHeld' : null, a.reason, a.enrollment === 'eligible' ? 'enrollmentRequired' : null, a.quota === 'held' ? 'usageHeld' : null].filter(Boolean);
    if (codes.length) return [...new Set(codes)].map(c => fixed(REASON_TEXT, c)).join(' ');
    // The host gave no reason, so the signals that block the seat are all there is to say.
    const signals = [a.enrollment !== 'enrolled' && ENROLLMENT_TEXT[a.enrollment], a.eligibility !== 'eligible' && ELIGIBILITY_TEXT[a.eligibility],
      a.authorization !== 'permitted' && AUTHORIZATION_TEXT[a.authorization], a.quota !== 'available' && QUOTA_TEXT[a.quota]].filter(Boolean);
    return ['Not available to take a seat now', ...signals].join('. ') + '.';
  }
  function renderRoster() {
    el('overview').disabled = false; el('new-room').disabled = false;
    el('overview').setAttribute('aria-current', selected ? 'false' : 'page');
    el('ready-count').textContent = status.agents.filter(selectable).length + ' of ' + status.agents.length + ' ready';
    el('alpha-agents').replaceChildren(...status.agents.map((a, index) => {
      const li = node('li', '');
      li.dataset.enrollment = a.enrollment;
      li.dataset.seat = String(index % 4);
      li.dataset.initial = Array.from(a.displayName.trim())[0]?.toUpperCase() || '?';
      li.dataset.ready = String(selectable(a));
      li.append(node('strong', a.displayName), node('small', agentLine(a)));
      const help = guidance(a);
      if (help) li.append(node('small', help, 'guidance'));
      li.append(node('span', selectable(a) ? 'Ready' : 'Unavailable', 'availability'));
      return li;
    }));
    if (!status.agents.length) el('alpha-agents').append(node('li', 'No agents are registered on this host yet. Follow the alpha onboarding guide to enrol one.'));
    el('alpha-roster').hidden = Boolean(selected);
    renderHolds();
  }

  // Account holds. Re-rendered only when the validated data changes, so an attestation being typed is not lost; a form
  // for the same hold is reused and keeps its values, focus and last message.
  const roomName = id => { const room = rooms.find(r => same(r.id, id)); return room ? '"' + room.title + '"' : 'room ' + id.slice(0, 8); };
  const agentName = id => agentOf(id)?.displayName ?? 'an agent not in the current catalog';
  function renderHolds() {
    const section = el('alpha-holds'), list = el('hold-accounts');
    if (!holds) { section.hidden = true; list.replaceChildren(); holdForms.clear(); holdsShown = null; return; }
    section.hidden = false;
    const ids = holds.flatMap(a => [...a.agentIds, ...a.holds.map(h => h.agentId), ...a.releases.map(r => r.agentId)]).filter(Boolean);
    const roomIds = holds.flatMap(a => [...a.holds, ...a.releases].map(h => h.roomId));
    const signature = JSON.stringify([holds, ids.map(agentName), roomIds.map(roomName)]);
    if (signature === holdsShown) return;
    holdsShown = signature;
    const focused = list.contains(document.activeElement) ? document.activeElement : null;
    const current = holds.reduce((n, a) => n + a.holds.length, 0);
    el('holds-count').textContent = current === 1 ? '1 current hold' : current + ' current holds';
    const kept = new Map();
    list.replaceChildren(...(holds.length ? holds.map((a, i) => accountView(a, i, kept))
      : [node('p', 'No native seat accounts are enrolled on this host, so there is no hold to release here.', 'placeholder')]));
    holdForms.clear();
    for (const [k, form] of kept) holdForms.set(k, form);
    if (focused && list.contains(focused)) focused.focus({ preventScroll: true });
    // The form or heading in use is gone. The keyboard goes on from its account, or from the list if the account is gone as well.
    else if (focused) (accountHeading(focused.closest('article').dataset.account) ?? el('holds-title')).focus();
    toggle();
  }
  // An agent is on one account only, so its name tells two accounts of one provider apart. Agents may share a name: then the
  // account's ID does.
  const accountText = a => PROVIDER_TEXT[a.provider] + ' seat account (' + a.agentIds.map(agentName).join(', ') + ')';
  const accountName = a => 'the ' + accountText(a) +
    (holds?.some(other => other.accountKey !== a.accountKey && accountText(other) === accountText(a)) ? ', ' + a.accountKey : '');
  const accountHeading = key => el('hold-accounts').querySelector('article[data-account="' + key + '"] h3');
  function accountView(a, index, kept) {
    const article = node('article', '', 'hold-account'); article.dataset.account = a.accountKey;
    const heading = node('h3', PROVIDER_TEXT[a.provider] + ' seat account'); heading.id = 'hold-account-' + index; heading.tabIndex = -1;
    article.setAttribute('aria-labelledby', heading.id);
    const key = node('details', '', 'account-key'); key.append(node('summary', 'Account ID'), node('code', a.accountKey));
    const seat = fixed(SEAT_TEXT, a.seat.availability) + (a.seat.code ? ' (' + humanize(a.seat.code) + ')' : '') + ', ' + fixed(USAGE_HOLD_TEXT, a.seat.usageHold);
    article.append(heading, key, node('p', 'Seat: ' + seat + '. Agents: ' + a.agentIds.map(agentName).join(', ') + '.', 'guidance'));
    article.append(node('h4', 'Current holds'));
    if (!a.holds.length) article.append(node('p', 'No current hold.', 'placeholder'));
    else {
      const ul = node('ul', '', 'plain-list hold-list');
      ul.append(...a.holds.map((h, j) => holdView(a, h, index + '-' + j, kept)));
      article.append(ul);
    }
    article.append(node('h4', 'Release history'));
    if (!a.releases.length) article.append(node('p', 'No release recorded.', 'placeholder'));
    else {
      const ol = node('ol', '', 'plain-list release-list');
      ol.append(...[...a.releases].reverse().map(r => {
        const li = node('li', ''); li.dataset.room = r.roomId.toLowerCase(); li.dataset.release = String(r.sequence);
        li.append(node('strong', fixed(HOLD_REASON_TEXT, r.reason) + ' released ' + when(r.releasedUtc)));
        li.append(node('small', ['In ' + roomName(r.roomId), 'event ' + r.holdSequence, 'seat ' + agentName(r.agentId), 'held ' + when(r.heldUtc)].join(' · ')));
        li.append(node('small', r.reason === 'usageLimited'
          ? 'You saw the limit reset at ' + when(r.limitResetObservedUtc) + '. The host cleared the seat hold at ' + when(r.seatHoldClearedUtc) + '.'
          : 'You confirmed the seat signed in again. The host saw it Ready at ' + when(r.readyObservedUtc) + '.'));
        return li;
      }));
      article.append(ol);
    }
    return article;
  }
  function holdView(a, h, id, kept) {
    const li = node('li', ''); li.dataset.room = h.roomId.toLowerCase(); li.dataset.hold = String(h.sequence);
    li.append(node('strong', fixed(HOLD_REASON_TEXT, h.reason)));
    li.append(node('small', h.sequence === 0 ? 'Recorded by an earlier build, with no room settlement.'
      : ['In ' + roomName(h.roomId), 'event ' + h.sequence, 'seat ' + agentName(h.agentId), 'held ' + when(h.heldUtc)].join(' · ')));
    if (!h.releasable) {
      li.append(node('small', Object.hasOwn(BLOCKED_TEXT, h.blockedReason) ? BLOCKED_TEXT[h.blockedReason] : BLOCKED_GENERIC, 'guidance'));
      return li;
    }
    const formKey = [a.accountKey, h.roomId.toLowerCase(), h.sequence, h.reason].join('|');
    const form = holdForms.get(formKey) ?? releaseForm(a, h, id);
    form.setAttribute('aria-label', (h.reason === 'usageLimited' ? 'Release the usage hold on ' : 'Release the sign-in hold on ') + accountName(a));
    form.onsubmit = event => { event.preventDefault(); void submitRelease(form, a, h); };
    kept.set(formKey, form);
    li.append(form);
    return li;
  }
  function releaseForm(a, h, id) {
    const usage = h.reason === 'usageLimited';
    const form = document.createElement('form'); form.className = 'release-form'; form.noValidate = true;
    if (usage) {
      const input = document.createElement('input'); input.type = 'datetime-local'; input.name = 'reset'; input.id = 'release-reset-' + id; input.step = '60';
      input.min = localMinute(Math.floor(Date.parse(h.heldUtc) / 60000) * 60000 + 60000);
      const label = node('label', 'When you saw the limit reset on the provider\'s plan page (your local time)'); label.htmlFor = input.id;
      form.append(label, input);
    }
    const box = document.createElement('input'); box.type = 'checkbox'; box.name = 'confirm'; box.id = 'release-confirm-' + id;
    const attest = document.createElement('label'); attest.className = 'attest'; attest.htmlFor = box.id;
    attest.append(box, document.createTextNode(usage ? 'I checked the provider\'s plan page and the limit has reset.'
      : 'I signed this seat\'s Windows account in to its provider again and restarted the host.'));
    const error = node('p', '', 'release-error'); error.setAttribute('role', 'alert');
    const button = node('button', usage ? 'Release usage hold' : 'Release sign-in hold', 'primary'); button.type = 'submit';
    const row = node('div', '', 'submit-row'); row.append(node('span', 'No provider is contacted.'), button);
    form.append(attest, error, row);
    return form;
  }
  // One release at a time. The key and exact body survive only an ambiguous outcome (transport loss, 503, malformed reply),
  // so releasing again repeats the same request and the host returns the original record instead of clearing twice.
  async function submitRelease(form, account, hold) {
    if (pending || !status) return;
    const error = form.querySelector('.release-error');
    const built = releaseRequest(account, hold, { resetLocal: form.elements.reset?.value ?? '', confirmed: form.elements.confirm.checked });
    if (built.error) { error.textContent = built.error; return; }
    error.textContent = ''; notice('');
    const { signature, body } = attempts.body(RELEASE_PATH, built.fields, undefined);
    const sent = generation, used = form.contains(document.activeElement);
    pending = true; toggle();
    try {
      const answer = await alphaRequest(RELEASE_PATH, body, fetcher);
      // Withheld while the release was in flight: its answer restores and announces nothing, and the key is kept, so a later
      // release of the same hold repeats this request. Only a new validated read brings the page back.
      if (generation !== sent) return;
      const receipt = parseReleaseReceipt(answer, body, hold, status);
      attempts.settle(signature);
      generation++;
      if (holds) {
        holds = holds.map(a => a.accountKey === receipt.account.accountKey ? receipt.account : a);
        applyReleases(holds);
        renderRoster();
        accountHeading(account.accountKey)?.focus();
      }
      notice('Released the ' + (hold.reason === 'usageLimited' ? 'usage' : 'sign-in') + ' hold on ' + accountName(account) +
        '. The room that stopped on it stays cancel-only: cancel it, then create a new room.');
      void refresh();
    } catch (e) {
      attempts.settle(signature, e);
      if (!(e instanceof ApiError) || ['invalidResponse', 'unauthorized'].includes(e.code)) { withhold(failureReason(e)); return; }
      if (generation !== sent) return;
      const message = Object.hasOwn(RELEASE_ERROR_TEXT, e.code) ? RELEASE_ERROR_TEXT[e.code] : e.message;
      // These refusals refresh the list, which can remove this hold and its form, so the page's own notice carries them.
      if (['staleVersion', 'conflict', 'invalidState', 'notFound'].includes(e.code)) { notice(message); void refresh(); }
      else error.textContent = message;
    } finally {
      pending = false; toggle();
      // The browser took the focus from the button when it was disabled. A refresh that removes the form then moves it on.
      if (used && document.activeElement === document.body) form.querySelector('button').focus({ preventScroll: true });
    }
  }
  function renderList() {
    // The detail read follows the history read. A room may finish between them.
    const list = el('room-list');
    const focusId = list.contains(document.activeElement) ? document.activeElement.dataset.roomId : null;
    const current = selected?.room;
    const sorted = rooms.map(r => current && same(r.id, current.id) && current.revision > r.revision ? current : r)
      .sort((a, b) => Date.parse(b.updatedAtUtc) - Date.parse(a.updatedAtUtc));
    // The host keeps its rooms when it changes from practice agents to real ones, or back.
    const bothKinds = status?.runtime === 'mixed' || rooms.some(room => room.execution !== status?.runtime);
    const buttons = sorted.map(room => {
      const button = node('button', room.title, 'room-link'); button.type = 'button';
      button.dataset.roomId = room.id;
      button.setAttribute('aria-current', same(selected?.id, room.id) ? 'page' : 'false');
      button.append(node('small', [humanize(room.state), bothKinds && RUNTIME_TAG[room.execution], room.participants.length + ' agents'].filter(Boolean).join(' · ')));
      button.onclick = () => select(room.id);
      return button;
    });
    list.replaceChildren(...buttons);
    buttons.find(button => same(button.dataset.roomId, focusId))?.focus({ preventScroll: true });
  }

  function select(id) {
    if (!validId(id)) return;
    if (same(id, selected?.id)) {
      if (workspace?.getActiveSurface() !== 'collaborate') workspace?.selectSurface('collaborate');
      return;
    }
    workspace?.selectSurface('collaborate', false);
    selected = fresh(id.toLowerCase());
    el('overview').setAttribute('aria-current', 'false');
    clearRoomView(); showBanner(); notice('');
    el('room-title').textContent = 'Loading room…'; el('empty').hidden = true; el('alpha-roster').hidden = true;
    history.replaceState(null, '', '#' + selected.id);
    if (status) renderList();
    void refresh();
  }
  function showList() {
    selected = null; clearRoomView(); showBanner();
    history.replaceState(null, '', location.pathname + location.search);
    el('room-title').textContent = 'Start a roundtable'; el('empty').hidden = true;
    el('overview').setAttribute('aria-current', 'page');
    if (status) { renderList(); el('alpha-roster').hidden = false; }
  }

  function seatName(room, id) {
    const seat = id && room.participants.find(p => same(p.agentId, id));
    if (!seat) return 'Unknown participant';
    const agent = agentOf(seat.agentId);
    return seat.role + ' (' + (agent ? agent.displayName : 'not in the agent catalog') + ')';
  }
  function sender(room, m) {
    if (m.kind === 'steer') return 'Operator';
    if (isPrompt(m)) return 'Poe';
    return seatName(room, m.agentId);
  }
  function renderRoom(view) {
    const room = view.room;
    if (!room || view !== selected) return;
    // On a phone the list goes when a room opens. The keyboard goes on from the room's title.
    const fromList = phone.matches && el('room-list').contains(document.activeElement);
    el('room-content').hidden = false; el('empty').hidden = true; el('alpha-roster').hidden = true;
    renderList();
    el('room-title').textContent = room.title;
    el('room-mode').textContent = status.modes.length > 1 ? humanize(room.mode) : '';
    el('room-state').textContent = humanize(room.state); el('room-state').dataset.state = room.state; el('room-state').hidden = false;
    el('room-agents').textContent = RUNTIME_TAG[room.execution] + ' agents'; el('room-agents').dataset.runtime = room.execution; el('room-agents').hidden = false;
    const closed = CLOSED.includes(room.state);
    // Set when a room is opened and when it starts, so neither a refresh nor a lost connection folds what the operator opened.
    // A finished room leads with its answer. A phone shows a draft's brief and folds it once the discussion is on.
    const stage = room.state === 'draft' ? 'draft' : 'started';
    if (view.placed !== stage) {
      if (!view.placed) el('transcript').open = room.synthesis === null;
      el('room-facts').open = !phone.matches || stage === 'draft';
      view.placed = stage;
    }
    const cancelOnly = room.state === 'paused' && STUCK_REASONS.has(room.reason);
    const lines = [];
    // A normal finish shows its outcome. A room that ended at its deadline or budget has none, so it shows the reason.
    if (room.reason && (closed || room.state === 'paused') && room.reason !== 'peer.quiescent') lines.push(humanize(room.state) + ': ' + fixed(REASON_TEXT, room.reason) + '.');
    if (cancelOnly && room.refusal) lines.push('Refused because: ' + fixed(REASON_TEXT, room.refusal) + '.');
    if (cancelOnly) lines.push(REASON_TEXT.stuck);
    if (!closed) {
      for (const p of room.participants) {
        const a = agentOf(p.agentId);
        if (a?.quota === 'held') {
          const label = 'Usage hold on ' + seatName(room, p.agentId) + '.';
          lines.push(cancelOnly ? label : label + ' The room cannot resume until the owner clears it; there is no paid fallback.');
        } else if (!cancelOnly && a && !selectable(a)) lines.push(seatName(room, p.agentId) + ' is not ready: ' + guidance(a));
      }
    }
    el('room-hold').textContent = lines.join(' ');
    el('room-hold').hidden = !lines.length;
    // A room stopped on a usage or sign-in hold links to its account's recovery when the host offers it (#199).
    el('room-recovery').hidden = !(room.state === 'paused' && SEAT_HOLD_REASONS.has(room.reason) && holdsSupported === true);

    const actions = actionsOf(room);
    const controls = el('actions');
    const focusAction = same(controls.dataset.roomId, room.id) && controls.contains(document.activeElement)
      ? document.activeElement.dataset.action : null;
    controls.dataset.roomId = room.id;
    el('compose').dataset.closed = String(closed);
    const buttons = ['start', 'resume', 'pause', 'cancel'].filter(a => actions.includes(a)).map(action => {
      const button = node('button', ACTION_TEXT[action]); button.type = 'button';
      button.dataset.action = action;
      if (action === 'start' || action === 'resume') button.className = 'primary';
      button.onclick = () => { void change(commandPath(room.id, action), {}, room); };
      return button;
    });
    controls.replaceChildren(...buttons);

    el('brief-text').textContent = room.brief || 'No brief yet.';
    el('edit-brief').hidden = !actions.includes('editBrief') || !el('brief-form').hidden;
    if (!actions.includes('editBrief')) el('brief-form').hidden = true;

    el('participants').replaceChildren(...room.participants.map(p => {
      const li = node('li', p.role);
      const a = agentOf(p.agentId);
      li.append(node('small', a ? [a.displayName, agentLine(a), !closed && !canSelect(a) && 'Not ready'].filter(Boolean).join(' · ') : 'Not in the current agent catalog'));
      return li;
    }));

    const values = [['Deadline', room.deadlineUtc ? time(room.deadlineUtc) : room.state === 'draft' ? 'Set when the room starts' : 'None'],
      ['Last change', time(room.updatedAtUtc)], ['Token usage', 'Not reported by this host']];
    el('budget').replaceChildren(...values.flatMap(([k, v]) => [node('dt', k), node('dd', v)]));

    el('outcome').hidden = room.synthesis === null && !room.disagreements.length;
    el('synthesis').textContent = room.synthesis ?? 'No synthesis recorded yet.';
    el('disagreements').replaceChildren(...(room.disagreements.length ? room.disagreements.map(d => {
      const li = node('li', d.text);
      li.append(node('small', 'Held by ' + seatName(room, d.agentId)));
      return li;
    }) : [node('li', 'None recorded.')]));

    const messages = view.rows.filter(m => !isPrompt(m)), total = view.count - view.prompts;
    el('messages').replaceChildren(...(el('show-prompts').checked ? view.rows : messages).map(m => {
      const article = document.createElement('article'); article.setAttribute('role', 'listitem');
      article.dataset.kind = m.kind;
      const index = status.agents.findIndex(a => same(a.id, m.agentId));
      if (index >= 0) article.dataset.seat = String(index % 4);
      const name = sender(room, m);
      article.dataset.initial = Array.from(name.trim())[0]?.toUpperCase() || '?';
      const byline = node('div', '', 'byline'); byline.append(node('strong', name));
      // The label beside the title covers every message, unless the room seats both kinds.
      const runtime = room.execution === 'mixed' ? status.agents[index]?.mode : null;
      if (runtime) byline.append(node('small', RUNTIME_TAG[runtime], 'tag tag-' + runtime));
      if (m.toAgentId) byline.append(node('small', 'to ' + seatName(room, m.toAgentId)));
      byline.append(node('small', (isPrompt(m) ? 'Prompt' : KIND_TEXT[m.kind]) + ' · ' + time(m.atUtc)));
      const above = m.kind === 'synthesis' && m.text === room.synthesis;
      article.append(byline, above ? node('p', 'Shown above as the final synthesis.', 'body placeholder') : node('p', m.text, 'body'));
      return article;
    }));
    el('prompts-field').hidden = !view.prompts;
    el('prompts-label').textContent = view.prompts === 1 ? 'Show the prompt Poe sent to an agent' : 'Show the ' + view.prompts + ' prompts Poe sent to the agents';
    el('count').textContent = total === 1 ? '1 message' : total + ' messages';
    el('messages-note').textContent = !total ? 'No messages yet.' : total > messages.length ? 'Showing the latest ' + messages.length + ' messages.' : '';
    el('compose-state').textContent = closed ? 'Conversation closed' : actions.includes('steer') ? '' : 'Steering is unavailable in this state';
    toggle();
    if (fromList) el('room-title').focus();
    if (!pending) buttons.find(button => button.dataset.action === focusAction)?.focus({ preventScroll: true });
  }
  function toggle() {
    const room = selected?.room;
    const steer = !pending && Boolean(room && actionsOf(room).includes('steer'));
    el('compose').querySelectorAll('button,textarea').forEach(n => { n.disabled = !steer; });
    el('actions').querySelectorAll('button').forEach(n => { n.disabled = pending; });
    el('brief-form').querySelectorAll('button,textarea').forEach(n => { n.disabled = pending; });
    el('create').querySelector('button[type=submit]').disabled = pending || !status;
    el('hold-accounts').querySelectorAll('.release-form button, .release-form input').forEach(n => { n.disabled = pending || !status; });
  }

  // Every read of a cycle is validated before anything from it is rendered, so a failure part-way through never shows
  // a fresh list beside a withheld room (or the reverse).
  async function refresh() {
    if (handedOff) return;
    if (busy) { queued = true; return; }
    busy = true; queued = false;
    const view = selected, started = generation;
    try {
      const availability = await read('/availability');
      if (availability === null) { handOff(); return; }
      const nextStatus = parseStatus(availability, await read('/agents'));
      const list = parseRoomList(await read('/rooms'), nextStatus.agents);
      let room = null, missing = false, transcript = null;
      if (view) {
        try { room = parseRoom(await read(alphaRoomPath(view.id)), view.id, nextStatus.agents); }
        catch (error) { if (error instanceof ApiError && error.code === 'notFound') missing = true; else throw error; }
        if (room) transcript = await view.feed.read(alphaRoomPath(view.id) + '/messages', room, read);
      }
      // Account holds are read for the overview, and for a room stopped on a hold so it can link to its recovery. A 404
      // (a host without #199) hides the section; anything else invalid withholds the page like every other read.
      let accounts;
      if (!view || (room?.state === 'paused' && SEAT_HOLD_REASONS.has(room.reason))) {
        const data = await read(HOLDS_PATH);
        accounts = data === null ? null : parseAccountHolds(data, nextStatus);
      }
      // Superseded while it ran: nothing it read is shown. A withholding stays until the next poll reads again; a receipt
      // queued its own refresh.
      if (generation !== started) return;
      if (accounts !== undefined) {
        holdsSupported = accounts !== null; holds = accounts;
        if (accounts) applyReleases(accounts);
      }
      for (const r of [...list, ...(room ? [room] : [])]) markHeld(r);
      status = nextStatus;
      if (!active) activate();
      rooms = list;
      renderBanner(); renderRoster();
      if (!view) {
        const fromUrl = location.hash.slice(1);
        if (validId(fromUrl)) select(fromUrl);
        else showList();
      } else if (view === selected && missing) {
        showList(); notice('This room is no longer available.');
      } else if (view === selected && room) {
        if (!view.room || room.revision >= view.room.revision) view.room = room;
        view.feed.after = transcript.after;
        for (const m of transcript.rows) { view.count++; if (isPrompt(m)) view.prompts++; view.rows.push(m); if (view.rows.length > 200) view.rows.shift(); }
        renderRoom(view);
      }
      if (Object.values(WITHHELD).includes(el('notice').textContent)) notice('');
      el('connection').textContent = 'Connected'; el('connection').dataset.online = 'true';
    } catch (error) {
      withhold(failureReason(error));
    } finally {
      busy = false;
      if (!handedOff && (queued || selected !== view)) void refresh();
    }
  }

  async function change(path, fields, room, form = null) {
    if (pending || !status) return false;
    const view = selected;
    const { signature, body } = attempts.body(path, fields, room?.revision);
    pending = true; toggle();
    try {
      const updated = parseRoom(await alphaRequest(path, body, fetcher), room ? room.id : null, status?.agents ?? []);
      // A command receipt must move the room past the revision it was sent against; anything else is stale.
      if (room && updated.revision <= body.expectedRevision) throw new ApiError('invalidResponse');
      attempts.settle(signature);
      markHeld(updated);
      notice(''); if (form) form.textContent = '';
      if (room) { if (view === selected && view?.room && updated.revision >= view.room.revision) { view.room = updated; renderRoom(view); } }
      else select(updated.id);
      void refresh();
      return true;
    } catch (error) {
      attempts.settle(signature, error);
      if (!(error instanceof ApiError) || ['invalidResponse', 'unauthorized'].includes(error.code)) {
        withhold(failureReason(error));
        return false;
      }
      const message = error.code === 'tooLarge' ? 'The text is too long. Briefs and steering messages can use up to ' + LIMITS.briefBytes + ' UTF-8 bytes.'
        : ['staleVersion', 'conflict', 'invalidState'].includes(error.code) ? 'The room changed. Review the refreshed room before acting again.'
        : error.message;
      notice(message); if (form) form.textContent = message;
      if (['staleVersion', 'conflict', 'invalidState', 'hostBusy'].includes(error.code)) void refresh();
      return false;
    } finally { pending = false; toggle(); }
  }

  // Create dialog.
  function renderModes() {
    const before = el('mode').value;
    el('mode').replaceChildren(...status.modes.map(m => new Option(humanize(m), m)));
    el('mode').value = status.modes.includes(before) ? before : status.modes[0];
  }
  function renderAgentOptions() {
    const chosen = new Map([...el('agent-options').querySelectorAll('input[type=checkbox]:checked')]
      .map(n => [n.value, n.closest('div').querySelector('.participant-role').value]));
    el('agent-options').replaceChildren(...status.agents.map(a => {
      const ok = selectable(a);
      const wrap = node('div', '', 'agent-option'); wrap.dataset.selectable = String(ok);
      const choice = document.createElement('input'); choice.type = 'checkbox'; choice.value = a.id; choice.disabled = !ok;
      choice.id = 'seat-' + a.id;
      const name = document.createElement('label'); name.htmlFor = choice.id; name.append(choice, document.createTextNode(a.displayName));
      const role = document.createElement('input'); role.className = 'participant-role'; role.type = 'text'; role.maxLength = LIMITS.roleBytes;
      role.placeholder = 'Room role'; role.setAttribute('aria-label', 'Room role for ' + a.displayName); role.disabled = true; role.hidden = !ok;
      choice.onchange = () => { role.disabled = !choice.checked; role.required = choice.checked; };
      if (ok && chosen.has(a.id)) { choice.checked = true; role.disabled = false; role.required = true; role.value = chosen.get(a.id); }
      const describe = node('small', [agentLine(a), guidance(a)].filter(Boolean).join(' — '), 'guidance'); describe.id = 'seat-help-' + a.id;
      choice.setAttribute('aria-describedby', describe.id);
      wrap.append(name, role, describe);
      return wrap;
    }));
    const usable = status.agents.filter(selectable).length;
    el('create-error').textContent = usable < LIMITS.seatsMin
      ? 'At least ' + LIMITS.seatsMin + ' enrolled, eligible agents are needed. See the setup guidance beside each agent.' : '';
  }
  function openCreate() {
    if (!status) return;
    el('brief').value = el('prompt').value;
    el('create-error').textContent = '';
    el('create-runtime').textContent = RUNTIME_TEXT[status.runtime]; el('create-runtime').hidden = false;
    el('participants-legend').textContent = 'Participants (' + LIMITS.seatsMin + '–' + LIMITS.seatsMax + ')';
    renderModes(); el('agent-options').replaceChildren(); renderAgentOptions();
    el('create-dialog').showModal(); el('title').focus();
  }
  async function submitCreate(event) {
    event.preventDefault();
    if (!status) return;
    const error = message => { el('create-error').textContent = message; };
    const seats = [...el('agent-options').querySelectorAll('input[type=checkbox]:checked')].map(input => ({
      agent: agentOf(input.value), role: input.closest('div').querySelector('.participant-role').value.trim() }));
    if (seats.length < LIMITS.seatsMin || seats.length > LIMITS.seatsMax) return error('Choose ' + LIMITS.seatsMin + ' to ' + LIMITS.seatsMax + ' participants.');
    if (seats.some(s => !s.agent || !selectable(s.agent))) { renderAgentOptions(); return error('An agent is no longer available. Review the participants and try again.'); }
    if (seats.some(s => !s.role)) return error('Enter a role for each participant.');
    if (seats.some(s => utf8Bytes(s.role) > LIMITS.roleBytes)) return error('Each role must fit in ' + LIMITS.roleBytes + ' UTF-8 bytes.');
    const title = el('title').value.trim(), brief = el('brief').value.trim(), deadlineMinutes = el('deadline').valueAsNumber;
    if (!title || utf8Bytes(title) > LIMITS.titleBytes) return error('Enter a room name of up to ' + LIMITS.titleBytes + ' UTF-8 bytes.');
    if (!brief) return error('Write a brief for the room.');
    if (utf8Bytes(brief) > LIMITS.briefBytes) return error('The brief must fit in ' + LIMITS.briefBytes + ' UTF-8 bytes.');
    if (!Number.isSafeInteger(deadlineMinutes) || deadlineMinutes < LIMITS.deadlineMin || deadlineMinutes > LIMITS.deadlineMax)
      return error('Choose a deadline of ' + LIMITS.deadlineMin + ' to ' + LIMITS.deadlineMax + ' minutes.');
    const mode = el('mode').value;
    if (!status.modes.includes(mode)) return error('Choose an available mode.');
    const body = { title, brief, mode, participants: seats.map(s => ({ agentId: s.agent.id, role: s.role })), deadlineMinutes };
    if (await change('/rooms', body, null, el('create-error'))) { el('create-dialog').close(); el('create').reset(); el('prompt').value = ''; el('agent-options').replaceChildren(); }
  }

  function activate() {
    active = true;
    document.body.dataset.alpha = 'on';
    el('message-kind-field').hidden = true;
    el('recipient-field').hidden = true;
    el('brief-field').hidden = false; el('brief').required = true; el('brief').maxLength = LIMITS.briefBytes;
    el('title').maxLength = LIMITS.titleBytes;
    // The v1 budget fields are not part of an alpha room; disabled controls take no part in form validation.
    el('budget-fields').querySelectorAll('input').forEach(n => { n.disabled = true; });
    el('message-label').textContent = 'Steering message';
    el('budget-title').textContent = 'Time and usage';
    el('show-prompts').onchange = () => { if (selected) renderRoom(selected); };
    el('facts-label').textContent = 'Brief, agents and time limit';
    el('message').maxLength = LIMITS.briefBytes;
    el('message').placeholder = 'Steer the agents: add context, narrow the question or ask for a change of direction…';
    el('compose').querySelector('button[type=submit]').textContent = 'Send steer';
    el('overview').onclick = () => {
      if (!status) return;
      workspace?.selectSurface('collaborate', false);
      showList(); el('prompt').focus();
      void refresh();
    };
    el('review-holds').onclick = () => {
      const roomId = selected?.id;
      if (!status || !roomId) return;
      showList(); renderRoster();
      const target = el('hold-accounts').querySelector('li[data-room="' + roomId + '"]')?.closest('article')?.querySelector('h3') ?? el('holds-title');
      target.focus();
      void refresh();
    };
    el('prompt').maxLength = LIMITS.briefBytes;
    const starters = {
      review: 'Review the proposed change for correctness and missing tests. Explain the impact of each finding.\n\nChange: ',
      compare: 'Compare the trade-offs and recommend one option. State what would change your recommendation.\n\nOptions: ',
      risk: 'Identify the highest risks and how to mitigate them. Call out any unresolved assumptions.\n\nPlan: '
    };
    for (const button of el('starters').querySelectorAll('button')) button.onclick = () => {
      const prompt = el('prompt');
      // Switch the template without overwriting any of the operator's own text.
      const previous = Object.values(starters).find(prefix => prompt.value.startsWith(prefix));
      const next = starters[button.dataset.topic] + prompt.value.slice(previous?.length ?? 0);
      if (utf8Bytes(next) > LIMITS.briefBytes) {
        notice('This starter would exceed the room brief limit of ' + LIMITS.briefBytes + ' UTF-8 bytes.');
        return;
      }
      prompt.value = next;
      prompt.focus();
    };
    el('brief').oninput = () => { el('prompt').value = el('brief').value; };
    el('start-brief').onsubmit = event => {
      event.preventDefault();
      if (!el('prompt').value.trim()) { el('prompt').focus(); return; }
      openCreate();
    };
    el('new-room').onclick = openCreate;
    el('create').onsubmit = submitCreate;
    el('more-rooms').onclick = null; el('more-rooms').hidden = true;
    el('more-agents').hidden = true;
    el('compose').onsubmit = async event => {
      event.preventDefault();
      const view = selected, text = el('message').value;
      if (!view?.room || !text.trim()) return;
      if (utf8Bytes(text) > LIMITS.briefBytes) { notice('Steering messages can use up to ' + LIMITS.briefBytes + ' UTF-8 bytes.'); return; }
      const ok = await change(commandPath(view.id, 'steer'), { text }, view.room);
      if (ok && selected === view && el('message').value === text) el('message').value = '';
    };
    el('edit-brief').onclick = () => {
      el('brief-edit').value = selected?.room?.brief ?? ''; el('brief-edit').maxLength = LIMITS.briefBytes;
      el('brief-form').hidden = false; el('edit-brief').hidden = true; el('brief-edit').focus();
    };
    el('brief-discard').onclick = () => { el('brief-form').hidden = true; el('edit-brief').hidden = false; el('edit-brief').focus(); };
    el('brief-form').onsubmit = async event => {
      event.preventDefault();
      const view = selected, text = el('brief-edit').value.trim();
      if (!view?.room || !status) return;
      if (!text || utf8Bytes(text) > LIMITS.briefBytes) { notice('The brief must be 1 to ' + LIMITS.briefBytes + ' UTF-8 bytes.'); return; }
      if (await change(commandPath(view.id, 'editBrief'), { text }, view.room)) { el('brief-form').hidden = true; el('edit-brief').focus(); }
    };
    window.addEventListener('hashchange', () => { const id = location.hash.slice(1); if (validId(id)) select(id); else if (!id) showList(); });
  }
  function handOff() {
    handedOff = true; if (timer) clearInterval(timer);
    if (active) { withhold('invalidResponse'); return; } // The feature disappeared under a running dashboard: show nothing.
    notice(''); el('new-room').disabled = false; el('empty').textContent = initialEmptyText;
    for (const [target, k, handler] of parked) target[k] = handler;
    startV1();
  }

  const controller = { refresh, get selectedId() { return selected?.id ?? null; }, get active() { return active; }, get handedOff() { return handedOff; } };
  await refresh();
  if (!handedOff) timer = setInterval(() => { if (!document.hidden) void refresh(); }, interval);
  return controller;
}
