// A04 alpha dashboard controller. Drives the existing Rooms layout (index.html) when the host mounts the A01 alpha
// routes (/api/v2/collaboration); when GET /availability is 404 it hands control back to the unchanged v1 controller.
// Text is only ever set with textContent. Any failed, unauthorized or malformed read withholds every room, brief,
// message and catalog entry held, in the page and in memory.
import { ApiError, validId } from './api.mjs';
import {
  ACTION_TEXT, AUTHORIZATION_TEXT, AlphaAttempts, AlphaFeed, BLOCKED_GENERIC, BLOCKED_TEXT, CLOSED, ELIGIBILITY_TEXT, ENROLLMENT_TEXT, FIRST_SENTENCE,
  HOLDS_PATH, HOLD_REASON_TEXT, HOLD_TEXT, KIND_TEXT, LIMITS, LIST_MARK, NATIVE_TEXT, PROVIDER_TEXT, QUOTA_TEXT, REASON_TEXT, RELEASE_ERROR_TEXT, RELEASE_PATH, RUNTIME_TAG, RUNTIME_TEXT,
  SEAT_HOLD_REASONS, SEAT_TEXT, STUCK_REASONS, USAGE_HOLD_TEXT, actionsOf, alphaRequest, alphaRoomPath, canSelect, commandPath, fixed, humanize, inSeat, isPrompt,
  isExpired, isStopped, parseAccountHolds, parseReleaseReceipt, parseRoom, parseRoomList, parseStatus, releaseRequest, releasedRooms, stateText, titleFrom,
  turnKey, unlistedHold, utf8Bytes, waitsForAgent
} from './alpha.mjs';

const el = id => document.getElementById(id);
const node = (name, value, css) => {
  const n = document.createElement(name);
  n.textContent = value ?? '';
  if (css) n.className = css;
  return n;
};
// What a person or an agent wrote runs in its own direction.
const said = (name, value, css) => { const n = node(name, value, css); n.dir = 'auto'; return n; };
const time = value => {
  const date = new Date(value);
  return Number.isFinite(date.valueOf()) ? date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : 'Unknown time';
};
// A time today, or the day and time of an earlier one.
const moment = value => new Date(value).toDateString() === new Date().toDateString() ? time(value)
  : new Date(value).toLocaleString([], { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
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
const elapsed = from => {
  const s = Math.max(0, Math.floor((Date.now() - Date.parse(from)) / 1000));
  return Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0') + ' so far';
};
// Plain text, one block to a line, so a design can set its first sentence, its list items and its empty lines. The text stays
// exactly what was sent, and nodes that already show it are left alone: a poll must not take the operator's selection.
function prose(target, text) {
  if (target.textContent === text) return target;
  target.dir = 'auto';
  const lines = text.split('\n');
  target.replaceChildren(...lines.map((value, i) => {
    const line = node('span', '', 'line'), end = i < lines.length - 1 ? '\n' : '';
    if (!value.trim()) line.dataset.blank = '';
    const mark = LIST_MARK.exec(value)?.[0];
    if (mark) { line.dataset.item = ''; line.append(node('span', mark, 'mark'), value.slice(mark.length) + end); return line; }
    const lead = i ? null : FIRST_SENTENCE.exec(value)?.[0] ?? (value.length <= 140 ? value : null);
    if (lead) line.append(node('span', lead, 'lead'), value.slice(lead.length) + end);
    else line.append(value + end);
    return line;
  }));
  return target;
}
const STAGES = [['assessment', 'First views'], ['peerReply', 'Replies'], ['synthesis', 'Answer']];
const same = (a, b) => typeof a === 'string' && typeof b === 'string' && a.toLowerCase() === b.toLowerCase();
const WITHHELD = {
  unauthorized: 'Operator authorization was lost. Rooms, briefs and messages are hidden until the host authenticates you again.',
  denied: 'The host refused this session. Rooms, briefs and messages are hidden until a fresh authorized response arrives.',
  invalidResponse: 'The host sent an unexpected response. Rooms, briefs and messages are hidden until a valid response arrives.',
  unavailable: 'The room service is unavailable. Rooms, briefs and messages are hidden until it responds again.',
  transport: 'Connection interrupted. Rooms, briefs and messages are hidden until the host responds again.',
  gone: 'Rooms were switched off on this host. The page shows them again once the host offers them.'
};
const WAITING = 'Waiting for the room service to answer.';
// The page checks the length of a text before it sends it, so the host refuses for a count that is used up.
const full = (path, room) => !room ? 'This host keeps 32 rooms at most and is full. The room recovery guide says how to retire its history.'
  : /\/(steer|edit-brief)$/.test(path) ? 'This room has taken 32 notes and changes to its brief, and can take no more.'
  : /\/(pause|resume)$/.test(path) ? 'This room has been paused and resumed as often as it can be. It can still be cancelled.' : 'The host has no space for this.';

export async function bootAlpha({ workspace, startV1, fetcher = fetch, interval = 3000 }) {
  let status = null, rooms = [], selected = null, pending = false, busy = false, active = false, handedOff = false, timer = null;
  // Codex review of #205, finding 1. A read cycle applies what it read only if nothing superseded it while it ran: a
  // withholding or a release receipt. A refresh asked for while a cycle runs is queued and runs when it ends, so it is
  // never dropped.
  let generation = 0, queued = false;
  // Account holds (#177/#199): the last validated list, or null when withheld, not read yet or not mapped by the host.
  let holds = null, holdsShown = null;
  const holdForms = new Map();
  const attempts = new AlphaAttempts();
  const initialEmptyText = el('empty').textContent;
  const read = path => alphaRequest(path, undefined, fetcher);
  // Until the host answers, no v1 control may act: v1 handlers are parked and restored only if the feature is absent.
  const parked = [['new-room', 'onclick'], ['create', 'onsubmit'], ['compose', 'onsubmit'], ['more-rooms', 'onclick'], ['more-agents', 'onclick']]
    .map(([id, k]) => [el(id), k, el(id)[k]]);
  for (const [target, k] of parked) target[k] = event => { event?.preventDefault?.(); notice(WAITING); };

  function notice(message) { el('notice').textContent = message; el('notice').hidden = !message; }
  function fresh(id) { return { id, room: null, feed: new AlphaFeed(), rows: [], count: 0, prompts: 0, shown: null, points: null, only: null, open: new Set() }; }
  let optionsShown = null, listShown = null;
  // The agents ticked for a new room, with the role typed for each, and whether its text came from an earlier room.
  const chosen = new Map();
  let borrowed = false;
  function clearForm() { el('create').reset(); el('create-error').textContent = ''; el('agent-options').replaceChildren(); optionsShown = null; chosen.clear(); borrowed = false; }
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
    // An unsent form outlives a lost connection whole, so that sending it again repeats the same request. A form that was filled from
    // an earlier room holds the host's text, and nothing from the host stays.
    const typed = !borrowed && ['transport', 'unavailable'].includes(reason) && [['brief', 'title', 'deadline'].map(id => [id, el(id).value]), [...chosen]];
    clearForm(); el('seats-help').textContent = '';
    if (typed) { for (const [id, value] of typed[0]) el(id).value = value; for (const [seat, role] of typed[1]) chosen.set(seat, role); }
    el('overview').disabled = true; el('new-room').disabled = true;
    if (selected) Object.assign(selected, fresh(selected.id));
    el('room-list').replaceChildren(); listShown = null; el('more-rooms').hidden = true; el('rooms').hidden = true;
    el('alpha-roster').hidden = true; el('alpha-banner').hidden = true;
    holds = null; holdsShown = null; holdForms.clear();
    el('hold-accounts').replaceChildren(); el('alpha-holds').hidden = true; el('holds-count').textContent = '';
    el('alpha-banner').textContent = ''; delete el('alpha-banner').dataset.runtime;
    clearRoomView();
    el('room-title').textContent = selected ? 'Room withheld' : 'Your workspace';
    el('empty').hidden = false; el('empty').textContent = 'Nothing is shown until the host sends a valid, authorized response.';
    if (active) el('mode').replaceChildren();
    el('connection').textContent = reason === 'transport' ? 'Disconnected' : 'Withheld'; el('connection').dataset.online = 'false';
    notice(WITHHELD[reason] ?? WITHHELD.invalidResponse);
  }
  function clearRoomView() {
    el('room-content').hidden = true; el('actions').replaceChildren(); el('room-mode').textContent = ''; el('room-state').hidden = true;
    delete el('actions').dataset.roomId; delete el('room-content').dataset.seats; delete el('room-content').dataset.state;
    el('room-state').textContent = ''; delete el('room-state').dataset.state; el('compose-state').textContent = '';
    el('room-agents').hidden = true; el('room-agents').textContent = ''; delete el('room-agents').dataset.runtime;
    el('prompts-field').hidden = true; el('prompts-label').textContent = ''; delete el('compose').dataset.closed;
    el('stopped').hidden = true; el('room-recovery').hidden = true; el('now').hidden = true; delete el('now').dataset.state; el('copy-answer').hidden = true;
    el('more-brief').hidden = true; delete el('brief-text').dataset.open;
    el('open-all').hidden = true; el('open-all').textContent = 'Open all'; el('copy-answer').textContent = 'Copy answer';
    delete el('now-elapsed').dataset.started; delete el('messages').dataset.only;
    for (const id of ['messages', 'participants', 'budget', 'events', 'disagreements', 'seat-filter', 'synthesis', 'brief-text', 'room-hold']) el(id).replaceChildren();
    for (const id of ['room-turn', 'stopped-title', 'outcome-by', 'now-text', 'now-elapsed', 'count', 'messages-note', 'compose-error']) el(id).textContent = '';
    el('outcome').hidden = true; el('brief-edit').value = '';
    el('brief-form').hidden = true; el('edit-brief').hidden = true;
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
  const agentLine = a => [a.modelId, status.runtime === 'mixed' && RUNTIME_TAG[a.mode]].filter(Boolean).join(', ');
  function guidance(a) {
    if (selectable(a)) return '';
    const unknown = a.reason === 'peer.turnUnknown'; // its quota is listed as held too, but no limit was met
    const codes = [isHeld(a.id) ? 'seatHeld' : null, unknown ? 'unknownHeld' : a.reason, a.enrollment === 'eligible' ? 'enrollmentRequired' : null,
      a.quota === 'held' && !unknown ? 'usageHeld' : null].filter(Boolean);
    if (codes.length) return [...new Set(codes)].map(c => fixed(REASON_TEXT, c)).join(' ');
    // The host gave no reason, so the signals that block the seat are all there is to say.
    const signals = [a.enrollment !== 'enrolled' && ENROLLMENT_TEXT[a.enrollment], a.eligibility !== 'eligible' && ELIGIBILITY_TEXT[a.eligibility],
      a.authorization !== 'permitted' && AUTHORIZATION_TEXT[a.authorization], a.quota !== 'available' && QUOTA_TEXT[a.quota]].filter(Boolean);
    return ['Not available to take a seat now', ...signals].join('. ') + '.';
  }
  function renderRoster() {
    el('overview').disabled = false; el('new-room').disabled = false;
    el('overview').setAttribute('aria-current', selected ? 'false' : 'page');
    el('alpha-roster').hidden = Boolean(selected);
    renderAgentOptions();
    renderHolds();
  }

  // Account holds. Re-rendered only when the validated data changes, so an attestation being typed is not lost; a form
  // for the same hold is reused and keeps its values, focus and last message.
  const roomName = id => { const room = rooms.find(r => same(r.id, id)); return room ? '"' + room.title + '"' : 'room ' + id.slice(0, 8); };
  const agentName = id => agentOf(id)?.displayName ?? 'an agent not in the current catalog';
  function renderHolds() {
    const section = el('alpha-holds'), list = el('hold-accounts');
    if (!holds) { section.hidden = true; section.open = false; list.replaceChildren(); holdForms.clear(); holdsShown = null; return; }
    section.hidden = false;
    const ids = holds.flatMap(a => [...a.agentIds, ...a.holds.map(h => h.agentId), ...a.releases.map(r => r.agentId)]).filter(Boolean);
    const roomIds = holds.flatMap(a => [...a.holds, ...a.releases].map(h => h.roomId));
    const signature = JSON.stringify([holds, ids.map(agentName), roomIds.map(roomName)]);
    if (signature === holdsShown) return;
    holdsShown = signature;
    const focused = list.contains(document.activeElement) ? document.activeElement : null;
    const current = holds.reduce((n, a) => n + (a.holds.length || (unlistedHold(a) ? 1 : 0)), 0);
    el('holds-count').textContent = !current ? 'None now' : current === 1 ? '1 current hold' : current + ' current holds';
    // A hold needs the operator, so it opens the list. Without one the list is a line, and stays as the operator left it.
    if (current) section.open = true;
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
  const holdsAgentOf = (a, room) => (a.holds.length || unlistedHold(a)) && a.agentIds.some(id => seatOf(room, id) >= 0);
  const accountHeading = key => el('hold-accounts').querySelector('article[data-account="' + key + '"] h3');
  function accountView(a, index, kept) {
    const article = node('article', '', 'hold-account'); article.dataset.account = a.accountKey;
    const heading = node('h3', PROVIDER_TEXT[a.provider] + ' seat account'); heading.id = 'hold-account-' + index; heading.tabIndex = -1;
    article.setAttribute('aria-labelledby', heading.id);
    const key = node('details', '', 'account-key'); key.append(node('summary', 'Account ID'), node('code', a.accountKey));
    const seat = fixed(SEAT_TEXT, a.seat.availability) + (a.seat.code ? ' (' + humanize(a.seat.code) + ')' : '') + ', ' + fixed(USAGE_HOLD_TEXT, a.seat.usageHold);
    article.append(heading, key, node('p', 'Seat: ' + seat + '. Agents: ' + a.agentIds.map(agentName).join(', ') + '.', 'guidance'));
    article.append(node('h4', 'Current holds'));
    if (!a.holds.length) article.append(node('p', unlistedHold(a) ?? 'No current hold.', 'placeholder'));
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
        li.append(node('small', ['In ' + roomName(r.roomId), 'event ' + r.holdSequence, 'seat ' + agentName(r.agentId), 'held ' + when(r.heldUtc)].join(', ')));
        li.append(node('small', r.reason === 'usageLimited'
          ? 'You saw the limit reset at ' + when(r.limitResetObservedUtc) + '. The host cleared the seat hold at ' + when(r.seatHoldClearedUtc) + '.'
          : r.reason === 'unknown' ? 'Poe confirmed at ' + when(r.clientEndedUtc) + ' that the agent\'s program was no longer running. The turn was not sent again.'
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
    li.append(node('small', inSeat(h) ? 'Poe noted this for the account itself. No room recorded it.'
      : h.sequence === 0 ? 'Recorded by an earlier build, with no room settlement.'
      : ['In ' + roomName(h.roomId), 'event ' + h.sequence, 'seat ' + agentName(h.agentId), 'held ' + when(h.heldUtc)].join(', ')));
    if (!h.releasable) {
      li.append(node('small', Object.hasOwn(BLOCKED_TEXT, h.blockedReason) ? BLOCKED_TEXT[h.blockedReason] : BLOCKED_GENERIC, 'guidance'));
      return li;
    }
    const formKey = [a.accountKey, h.roomId.toLowerCase(), h.sequence, h.reason].join('|');
    const form = holdForms.get(formKey) ?? releaseForm(a, h, id);
    form.setAttribute('aria-label', 'Release the ' + HOLD_TEXT[h.reason] + ' on ' + accountName(a));
    form.onsubmit = event => { event.preventDefault(); void submitRelease(form, a, h); };
    kept.set(formKey, form);
    li.append(form);
    return li;
  }
  function releaseForm(a, h, id) {
    const usage = h.reason === 'usageLimited', unknown = h.reason === 'unknown';
    const form = document.createElement('form'); form.className = 'release-form'; form.noValidate = true;
    if (usage) {
      const input = document.createElement('input'); input.type = 'datetime-local'; input.name = 'reset'; input.id = 'release-reset-' + id; input.step = '60';
      if (h.heldUtc !== null) input.min = localMinute(Math.floor(Date.parse(h.heldUtc) / 60000) * 60000 + 60000);
      const label = node('label', 'When you saw the limit reset on the provider\'s plan page (your local time)'); label.htmlFor = input.id;
      form.append(label, input);
    }
    const box = document.createElement('input'); box.type = 'checkbox'; box.name = 'confirm'; box.id = 'release-confirm-' + id;
    if (unknown) {
      const told = node('p', 'Poe has checked that the agent\'s program is no longer running. ' + (inSeat(h)
        ? 'The seat record shows that a turn started, but not that it ended. If it finished, its room has the answer. '
        : 'The turn may have been done, or have used part of your plan, without Poe seeing its result. Poe will not send it again. ') +
        'Release the hold to let this account take new turns.');
      told.id = 'release-told-' + id; box.setAttribute('aria-describedby', told.id);
      form.append(told);
    }
    const attest = document.createElement('label'); attest.className = 'attest'; attest.htmlFor = box.id;
    attest.append(box, document.createTextNode(usage ? 'I checked the provider\'s plan page and the limit has reset.'
      : unknown ? inSeat(h) ? 'I have read this and want to release the account.' : 'I accept that Poe does not know how this turn ended.'
      : 'I signed this seat\'s Windows account in to its provider again and restarted the host.'));
    const error = node('p', '', 'release-error'); error.setAttribute('role', 'alert');
    const button = node('button', 'Release ' + HOLD_TEXT[h.reason], 'primary'); button.type = 'submit';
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
      notice('Released the ' + HOLD_TEXT[hold.reason] + ' on ' + accountName(account) + (inSeat(hold) ? '. No room recorded it, so the release history does not list it.'
        : rooms.find(r => same(r.id, hold.roomId))?.state === 'paused' ? '. The room that stopped on it stays cancel-only: cancel it, then create a new room.' : '.') +
        (receipt.account.holds.length ? ' The account has another hold, listed below.' : ''));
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
    const list = el('room-list'), current = selected?.room;
    // The host keeps its rooms when it changes from practice agents to real ones, or back.
    const bothKinds = status?.runtime === 'mixed' || rooms.some(room => room.execution !== status?.runtime);
    const items = rooms.map(r => current && same(r.id, current.id) && current.revision > r.revision ? current : r)
      .sort((a, b) => Date.parse(b.updatedAtUtc) - Date.parse(a.updatedAtUtc))
      .map(room => {
        const open = room.disagreements.length, answer = room.synthesis?.trim().split('\n')[0];
        return { id: room.id, state: isStopped(room) ? 'stopped' : room.state, parts: [['strong', room.title, 'room-name'], ['small', stateText(room), 'room-result'],
          open && ['small', open === 1 ? '1 open point' : open + ' open points', 'room-open'],
          bothKinds && ['small', RUNTIME_TAG[room.execution] + ' agents', 'room-kind'],
          answer && ['small', FIRST_SENTENCE.exec(answer)?.[0] ?? answer.slice(0, 140), 'room-answer'],
          ['small', moment(room.updatedAtUtc), 'room-when']].filter(Boolean) };
      });
    // Built again only when something in it changed: a click is lost if its button is replaced between press and release.
    const shown = JSON.stringify([items, selected?.id]);
    if (shown === listShown) return;
    listShown = shown;
    const focusId = list.contains(document.activeElement) ? document.activeElement.dataset.roomId : null;
    const buttons = items.map(({ id, state, parts }) => {
      const button = node('button', '', 'room-link'); button.type = 'button'; button.dataset.roomId = id; button.dataset.state = state;
      button.setAttribute('aria-current', same(selected?.id, id) ? 'page' : 'false');
      // The spaces keep the parts apart where the button is read out.
      button.append(...parts.flatMap(([tag, text, css]) => [(css === 'room-name' || css === 'room-answer' ? said : node)(tag, text, css), ' ']));
      button.onclick = () => select(id);
      return button;
    });
    list.replaceChildren(...buttons);
    buttons.find(button => same(button.dataset.roomId, focusId))?.focus({ preventScroll: true });
  }

  function select(id, title = rooms.find(r => same(r.id, id))?.title) {
    if (!validId(id)) return;
    if (same(id, selected?.id)) {
      if (workspace?.getActiveSurface() !== 'collaborate') workspace?.selectSurface('collaborate');
      return;
    }
    workspace?.selectSurface('collaborate', false);
    // The list goes when a room opens. The keyboard goes on from the room's title.
    const fromList = el('rooms').contains(document.activeElement);
    selected = fresh(id.toLowerCase());
    el('overview').setAttribute('aria-current', 'false');
    clearRoomView(); showBanner(); notice('');
    el('room-title').textContent = title ?? 'Loading room…'; el('empty').hidden = true; el('alpha-roster').hidden = true;
    history.replaceState(null, '', '#' + selected.id);
    showRooms();
    if (fromList) el('room-title').focus();
    void refresh();
  }
  // The start page lists the earlier rooms. An open room has the page to itself.
  function showRooms() { el('rooms').hidden = Boolean(selected); el('new-room').hidden = !selected; if (status) renderList(); }
  function showList() {
    selected = null; clearRoomView(); showBanner();
    // The address of another surface that is on show stays.
    if ((workspace?.getActiveSurface() ?? 'collaborate') === 'collaborate') history.replaceState(null, '', location.pathname + location.search);
    el('room-title').textContent = 'What should the agents work out?'; el('empty').hidden = true;
    el('overview').setAttribute('aria-current', 'page');
    showRooms();
    if (status) renderRoster();
  }
  // The start page with a closed room's brief, name and seats filled in. Nothing is created until the operator asks for it.
  function startAgain(room) {
    showList(); clearForm();
    el('brief').value = room.brief; el('title').value = room.title; borrowed = true;
    for (const p of room.participants) chosen.set(p.agentId.toLowerCase(), p.role);
    renderAgentOptions();
    el('brief').focus();
  }

  const seatOf = (room, id) => id ? room.participants.findIndex(p => same(p.agentId, id)) : -1;
  const roleOf = (room, id) => room.participants[seatOf(room, id)]?.role ?? 'Unknown participant';
  const nameOf = id => agentOf(id)?.displayName ?? 'not in the agent catalog';
  const seatName = (room, id) => seatOf(room, id) < 0 ? 'Unknown participant' : roleOf(room, id) + ' (' + nameOf(id) + ')';

  const task = (room, t) => t.kind === 'assessment' ? 'its first view' : t.kind === 'synthesis' ? 'the answer' : 'its reply to ' + roleOf(room, t.toAgentId);
  // How far the room is, after the word for its state.
  function progress(room) {
    const all = room.turns.length, done = room.turns.filter(t => t.state === 'done').length;
    const at = room.turns.find(t => t.state === 'running' || t.state === 'stopped') ?? room.turns.find(t => t.state === 'waiting');
    const turn = at ? 'turn ' + at.number + ' of ' + all : 'the last turn';
    const until = room.deadlineUtc ? 'Stops at ' + moment(room.deadlineUtc) + ' at the latest.' : '';
    const draft = room.allowedActions.includes('start') ? 'Nothing runs until you start it.' : '';
    const say = (...parts) => parts.filter(Boolean).join(' ');
    // A host that cannot read a room's plan sends no turns, and then there is nothing to count.
    if (room.state === 'draft') return say(all && 'of ' + all + ' turns, one at a time.', draft);
    if (room.state === 'running') return say(all && (at ? turn : 'with every turn written') + '.', until);
    if (isStopped(room)) return say(all && (at?.state === 'stopped' ? 'at ' : 'before ') + turn + '.');
    if (room.state === 'paused') return say(all && 'before ' + turn + '.', until);
    return moment(room.updatedAtUtc) + (all ? ', after ' + (done === all ? all : done + ' of ' + all) + ' turns.' : '');
  }
  const STOPPED_TEXT = { 'peer.usageLimited': ' hit its usage limit.', 'peer.authRequired': ' lost its sign-in.',
    'peer.turnFailed': ' failed to write its turn.', 'peer.timedOut': ' did not finish its turn in time.' };
  function trouble(room) {
    const lines = [], closed = CLOSED.includes(room.state), stopped = isStopped(room), at = room.turns.find(t => t.state === 'stopped');
    const named = stopped && at && Object.hasOwn(STOPPED_TEXT, room.reason);
    if (named) lines.push(seatName(room, at.agentId) + STOPPED_TEXT[room.reason]);
    // A pause or a stop of the host reached the turn too late to take it back.
    else if (stopped && at && !STUCK_REASONS.has(room.reason)) lines.push('Turn ' + at.number + ', by ' + seatName(room, at.agentId) + ', was interrupted and left no answer.');
    else if (stopped && !STUCK_REASONS.has(room.reason) && isExpired(room)) lines.push('The time limit ran out at ' + moment(room.deadlineUtc) + '.');
    // A normal finish shows its outcome, and the operator knows what they paused or cancelled. Any other end or pause has a reason to read.
    else if (room.reason && (closed || room.state === 'paused') && !['peer.quiescent', 'peer.operator'].includes(room.reason))
      lines.push(stateText(room) + ': ' + fixed(REASON_TEXT, room.reason) + '.');
    // An earlier host closed a room normally when a turn failed and nothing was left to do.
    else if (room.state === 'completed' && room.synthesis === null && at) lines.push('Finished without an answer: ' + seatName(room, at.agentId) + ' did not write turn ' + at.number + '.');
    if (stopped) {
      if (room.refusal) lines.push('Refused because: ' + fixed(REASON_TEXT, room.refusal) + '.');
      if (room.failure && room.reason === 'peer.turnFailed') lines.push('Failed because: ' + fixed(REASON_TEXT, room.failure) + '.');
      lines.push('This room can only be cancelled. Its finished turns stay readable.');
      const ready = p => { const a = agentOf(p.agentId); return a && selectable(a); };
      if (['peer.turnFailed', 'peer.timedOut'].includes(room.reason) && room.participants.every(ready)) lines.push('To try again, cancel it and choose Same brief again.');
      if (room.reason === 'peer.usageLimited') lines.push('Poe never switches to paid usage.');
    }
    // The host runs one room at a time.
    const other = room.state === 'draft' && !room.allowedActions.includes('start') &&
      rooms.find(r => !same(r.id, room.id) && ['running', 'paused'].includes(r.state));
    if (other) lines.push('This room can start once “' + other.title + '” has finished or been cancelled.');
    if (!closed) for (const p of room.participants) {
      const a = agentOf(p.agentId);
      // Already said above. A turn that failed says nothing of a hold.
      if (named && SEAT_HOLD_REASONS.has(room.reason) && same(at.agentId, p.agentId)) continue;
      if (a?.quota === 'held') {
        const unknown = a.reason === 'peer.turnUnknown', label = (unknown ? 'An unknown outcome holds ' : 'Usage hold on ') + seatName(room, p.agentId) + '.';
        lines.push(stopped ? label : label + ' The room cannot resume until the owner clears it' + (unknown ? '.' : '; there is no paid fallback.'));
      } else if (!stopped && a && !selectable(a)) lines.push(seatName(room, p.agentId) + ' is not ready: ' + guidance(a));
    }
    return lines.join(' ');
  }

  function byline(room, number, who, agentId, toAgentId, kind, extra = []) {
    const line = node('div', '', 'byline');
    line.append(...[number && node('span', String(number), 'number'), said('strong', who), node('small', kind, 'kind'),
      toAgentId && node('small', 'to ' + roleOf(room, toAgentId), 'to'), agentId && node('small', nameOf(agentId), 'agent'), ...extra].filter(Boolean).flatMap(n => [n, ' ']));
    return line;
  }
  function messageView(view, m) {
    const room = view.room, seat = seatOf(room, m.agentId), article = document.createElement('article');
    article.setAttribute('role', 'listitem'); article.dataset.kind = m.kind; article.dataset.sequence = m.sequence;
    if (seat >= 0) article.dataset.seat = String(seat);
    if (isPrompt(m)) article.dataset.to = String(seatOf(room, m.toAgentId));
    const who = m.kind === 'steer' ? 'You' : isPrompt(m) ? 'Poe' : roleOf(room, m.agentId);
    const kind = isPrompt(m) ? 'Prompt' : KIND_TEXT[m.kind];
    // The label beside the title covers every message, unless the room seats both kinds.
    const runtime = room.execution === 'mixed' ? agentOf(m.agentId)?.mode : null;
    const at = node('time', moment(m.atUtc)); at.dateTime = m.atUtc;
    const turn = room.turns.find(t => turnKey(t) === (m.agentId ? turnKey(m) : ''));
    const more = node('button', 'Show in full', 'more'); more.type = 'button'; more.hidden = true;
    more.setAttribute('aria-label', 'Show in full: ' + who + ', ' + kind.toLowerCase());
    if (view.open.has(m.sequence)) article.dataset.open = '';
    more.onclick = () => {
      if ('open' in article.dataset) { delete article.dataset.open; view.open.delete(m.sequence); }
      else { article.dataset.open = ''; view.open.add(m.sequence); }
      measure();
      // A long turn closed from its middle would leave the reader far below it.
      if (!('open' in article.dataset)) article.scrollIntoView({ block: 'nearest' });
    };
    article.append(byline(room, turn?.number, who, m.agentId, m.toAgentId, kind, [runtime && node('small', RUNTIME_TAG[runtime], 'tag tag-' + runtime), at]),
      prose(node('div', '', 'body prose'), m.text), more);
    return article;
  }
  // A turn nobody has written yet, so the room shows its whole plan.
  function turnView(room, t) {
    const item = node('div', '', 'turn'); item.setAttribute('role', 'listitem');
    // A room that is over writes no more turns, and one that stopped does not either.
    const state = t.state === 'waiting' && (CLOSED.includes(room.state) || isStopped(room)) ? 'skipped' : t.state;
    Object.assign(item.dataset, { kind: t.kind, seat: String(seatOf(room, t.agentId)), state });
    const text = { waiting: 'Not written yet', running: 'Writing', stopped: 'Not written', skipped: 'Not written' }[state];
    const line = node('p', text, 'turn-state');
    if (state === 'running') { const since = node('span', elapsed(t.startedUtc), 'elapsed'); since.dataset.started = t.startedUtc; line.append(' ', since); }
    item.append(byline(room, t.number, roleOf(room, t.agentId), t.agentId, t.toAgentId, KIND_TEXT[t.kind]), line);
    return item;
  }
  // Built again only when something in it changed, so a poll takes neither the operator's selection nor their place.
  function renderTurns(view) {
    const room = view.room, prompts = el('show-prompts').checked;
    const shown = JSON.stringify([room.turns, room.state, isStopped(room), room.synthesis, room.participants, view.rows.at(-1)?.sequence, view.count, prompts,
      status.runtime, status.agents.map(a => [a.id, a.displayName, a.modelId, a.mode, canSelect(a)])]);
    if (view.shown === shown) return;
    view.shown = shown;
    const list = el('messages'), focused = list.contains(document.activeElement) ? document.activeElement.closest('article')?.dataset.sequence : null;
    const stages = new Map(STAGES.map(([kind]) => [kind, []])), written = new Set();
    let stage = STAGES[0][0];
    for (const m of view.rows) {
      if (m.kind === 'peerRequest') { if (prompts || !isPrompt(m)) stages.get('peerReply').push(messageView(view, m)); continue; }
      if (m.kind !== 'steer') { stage = m.kind; written.add(turnKey(m)); }
      // The answer stands above. A note belongs to the turns it came after.
      if (m.kind !== 'synthesis' || m.text !== room.synthesis) stages.get(stage).push(messageView(view, m));
    }
    for (const t of room.turns) if (t.state !== 'done' && !written.has(turnKey(t))) stages.get(t.kind).push(turnView(room, t));
    list.replaceChildren(...STAGES.filter(([kind]) => stages.get(kind).length).map(([kind, title]) => {
      const section = node('section', '', 'stage'), heading = node('h3', title), items = node('div', '', 'stage-turns');
      section.dataset.stage = kind; heading.id = 'stage-' + kind; items.setAttribute('role', 'list'); items.setAttribute('aria-labelledby', heading.id);
      items.append(...stages.get(kind)); section.append(heading, items);
      return section;
    }));
    el('participants').replaceChildren(...room.participants.map((p, i) => {
      const li = node('li', ''), a = agentOf(p.agentId); li.dataset.seat = String(i);
      const ready = CLOSED.includes(room.state) || !a || canSelect(a);
      li.append(said('strong', p.role), ' ', node('small', [a ? a.displayName : 'Not in the current agent catalog', a && agentLine(a), !ready && 'Not ready']
        .filter(Boolean).join(', ')));
      return li;
    }));
    renderFilter(view);
    measure(); // shows the buttons, so it goes before the focus
    if (focused) list.querySelector('article[data-sequence="' + focused + '"] .more')?.focus({ preventScroll: true });
  }
  // Whose turns to show, for a design that has room for one agent's text at a time.
  function renderFilter(view) {
    const names = ['Everyone', ...view.room.participants.map(p => p.role)], filter = el('seat-filter');
    const at = filter.contains(document.activeElement) ? [...filter.children].indexOf(document.activeElement) : -1;
    filter.replaceChildren(...names.map((name, i) => {
      const button = said('button', name), seat = i ? String(i - 1) : null; button.type = 'button';
      button.setAttribute('aria-pressed', String(view.only === seat));
      button.onclick = () => {
        view.only = seat; renderFilter(view); measure();
        // From further down, the chosen turns start above what is in view.
        if (el('messages').getBoundingClientRect().top < filter.closest('.turns-head').getBoundingClientRect().bottom) el('messages').scrollIntoView({ block: 'start' });
      };
      return button;
    }));
    if (view.only === null) delete el('messages').dataset.only; else el('messages').dataset.only = view.only;
    if (at >= 0) filter.children[at]?.focus({ preventScroll: true });
  }
  // A design may cut a long turn short. Only a turn that is cut, or was opened, gets the button.
  function measure() {
    const turns = [...el('messages').querySelectorAll('article')].map(article => [article, article.querySelector('.body'), article.querySelector('.more')]);
    const cut = turns.map(([, body]) => body.scrollHeight > body.clientHeight + 1 || body.scrollWidth > body.clientWidth + 1);
    const can = turns.filter(([article, , more], i) => {
      const open = 'open' in article.dataset;
      more.hidden = !open && !cut[i]; more.textContent = open ? 'Show less' : 'Show in full';
      more.setAttribute('aria-expanded', String(open));
      more.setAttribute('aria-label', more.getAttribute('aria-label').replace(/^[^:]*/, more.textContent));
      return !more.hidden;
    });
    el('open-all').hidden = !can.length;
    el('open-all').textContent = can.length && can.every(([article]) => 'open' in article.dataset) ? 'Close all' : 'Open all';
    measureBrief();
  }
  function measureBrief() {
    const text = el('brief-text'), more = el('more-brief'), open = 'open' in text.dataset;
    more.hidden = !el('brief-form').hidden || !open && text.scrollHeight <= text.clientHeight + 1; // the form shows the whole text
    more.textContent = open ? 'Show less' : 'Show in full'; more.setAttribute('aria-expanded', String(open)); more.setAttribute('aria-label', more.textContent + ': brief');
  }

  function renderRoom(view) {
    const room = view.room;
    if (!room || view !== selected) return;
    const closed = CLOSED.includes(room.state), actions = actionsOf(room), held = document.activeElement;
    el('room-content').hidden = false; el('empty').hidden = true; el('alpha-roster').hidden = true;
    el('room-content').dataset.seats = room.participants.length; el('room-content').dataset.state = isStopped(room) ? 'stopped' : room.state;
    renderList();
    el('room-title').textContent = room.title;
    el('room-mode').textContent = status.modes.length > 1 ? humanize(room.mode) : '';
    el('room-state').textContent = stateText(room); el('room-state').dataset.state = isStopped(room) ? 'stopped' : room.state; el('room-state').hidden = false;
    el('room-turn').textContent = progress(room);
    el('room-agents').textContent = RUNTIME_TAG[room.execution] + ' agents'; el('room-agents').dataset.runtime = room.execution; el('room-agents').hidden = false;
    const lines = trouble(room);
    prose(el('room-hold'), lines); el('stopped').hidden = !lines; el('stopped-title').textContent = stateText(room);
    // A room that waits for an agent links to the host's list (#199) if that holds the agent's account. A practice agent has none.
    el('room-recovery').hidden = !(waitsForAgent(room, status.agents) && holds?.some(a => holdsAgentOf(a, room)));

    // Like the list, built again only when it changed.
    const controls = el('actions'), wanted = [...['start', 'resume', 'pause', 'cancel'].filter(a => actions.includes(a)), closed && 'again'].filter(Boolean);
    if (controls.dataset.roomId !== room.id || [...controls.children].map(b => b.dataset.action).join() !== wanted.join()) controls.replaceChildren(...wanted.map(action => {
      const button = node('button', ACTION_TEXT[action]); button.type = 'button';
      button.dataset.action = action;
      if (action === 'start' || action === 'resume') button.className = 'primary';
      button.onclick = () => act(action);
      return button;
    }));
    controls.dataset.roomId = room.id;
    // The box closes once no turn is left to read a note, but not under one that is being written.
    el('compose').dataset.closed = String(!actions.includes('steer') || !heard(room) && !el('message').value.trim() && !el('compose').contains(held));
    keepRefusal(room);

    prose(el('brief-text'), room.brief || 'No brief yet.'); measureBrief();
    el('edit-brief').hidden = !actions.includes('editBrief') || !el('brief-form').hidden;
    if (!actions.includes('editBrief')) el('brief-form').hidden = true;

    const values = [['Deadline', room.deadlineUtc ? moment(room.deadlineUtc) : room.state === 'draft' ? 'Set when the room starts' : 'None'],
      ['Last change', moment(room.updatedAtUtc)], ['Token usage', 'Not reported by this host']];
    el('budget').replaceChildren(...values.flatMap(([k, v]) => [node('dt', k), node('dd', v)]));

    const answer = view.rows.findLast(m => m.kind === 'synthesis'), points = room.disagreements;
    // Points can be open before there is an answer. Only a room that is over says that it has none.
    const answered = room.synthesis !== null, blank = !answered && !closed;
    el('outcome').hidden = !answered && !points.length;
    el('answer').hidden = blank; el('outcome').setAttribute('aria-labelledby', blank ? 'open-title' : 'outcome-title');
    el('outcome-by').textContent = answer ? 'Written by ' + roleOf(room, answer.agentId) + ' at ' + time(answer.atUtc) : '';
    el('copy-answer').hidden = !answered; el('synthesis').className = answered ? 'prose' : 'placeholder';
    if (answered) prose(el('synthesis'), room.synthesis); else el('synthesis').textContent = blank ? '' : 'This room ended without an answer.';
    const open = JSON.stringify([points, status.agents.map(a => a.displayName)]);
    if (view.points !== open) {
      view.points = open;
      el('disagreements').replaceChildren(...(points.length ? points.map(d => {
        const li = node('li', ''); li.dataset.seat = String(seatOf(room, d.agentId));
        li.append(said('strong', roleOf(room, d.agentId)), ' ', node('small', nameOf(d.agentId)), ' ', prose(node('div', '', 'prose'), d.text));
        return li;
      }) : [node('li', 'Nothing is still open.', 'none')]));
    }

    const turn = room.turns.find(t => t.state === 'running'), since = el('now-elapsed');
    const next = room.state === 'paused' && !isStopped(room) && room.turns.find(t => t.state !== 'done');
    el('now').hidden = room.state !== 'running' && !next; el('now').dataset.state = room.state; el('now-more').hidden = !turn;
    el('now-text').textContent = turn ? roleOf(room, turn.agentId) + ' is writing ' + task(room, turn)
      : next ? 'Paused before ' + roleOf(room, next.agentId) + ' writes ' + task(room, next) : 'Waiting for the next turn';
    if (turn) { since.dataset.started = turn.startedUtc; since.textContent = elapsed(turn.startedUtc); }
    else { delete since.dataset.started; since.textContent = ''; }

    renderTurns(view);
    const total = view.count - view.prompts, showing = view.rows.filter(m => !isPrompt(m)).length, done = room.turns.filter(t => t.state === 'done').length;
    el('prompts-field').hidden = !view.prompts;
    el('prompts-label').textContent = view.prompts === 1 ? 'Show the prompt Poe sent to an agent' : 'Show the ' + view.prompts + ' prompts Poe sent to the agents';
    // Announced when it changes, so a poll that brings nothing new says nothing.
    const count = room.turns.length ? done + ' of ' + room.turns.length + ' written' : total === 1 ? '1 message' : total + ' messages';
    if (el('count').textContent !== count) el('count').textContent = count;
    el('messages-note').textContent = total > showing ? 'Showing the latest ' + showing + ' messages.' : '';
    el('compose-state').textContent = heard(room) ? 'The agents read it from the next turn on.' : 'The last turn is being written, so no agent will read a note.';
    toggle();
    if (!pending) regain(held);
  }
  // Agents read a note at the start of a turn, so it needs one that still waits. A room without a readable plan may have one.
  const heard = room => !room.turns.length || room.turns.some(t => t.state === 'waiting');
  // A refusal stands beside the note box. When the box closes it goes to the top of the page, and once no agent will read a note the
  // box says that instead.
  function keepRefusal(room) {
    const error = el('compose-error'), closed = el('compose').dataset.closed === 'true';
    if (!error.textContent || !closed && heard(room)) return;
    error.textContent = '';
    if (closed) notice('The room changed. Your note was not sent.');
  }
  function act(action) {
    const room = selected?.room, edit = el('brief-edit');
    if (!room) return;
    if (action === 'again') return startAgain(room);
    if (action === 'start' && !el('brief-form').hidden && edit.value.trim() !== room.brief.trim()) {
      notice('Save or discard the changes to the brief before you start the room.'); edit.focus(); return;
    }
    void change(commandPath(room.id, action), {}, room);
  }
  function toggle() {
    const room = selected?.room;
    const steer = !pending && Boolean(room && actionsOf(room).includes('steer'));
    el('compose').querySelectorAll('button,textarea').forEach(n => { n.disabled = !steer || n.type === 'submit' && !heard(room); });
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
      // Account holds are read for the overview, and for a room that waits for an agent so it can link to its recovery. A 404
      // (a host without #199) hides the section; anything else invalid withholds the page like every other read.
      let accounts;
      if (!view || room && waitsForAgent(room, nextStatus.agents)) {
        const data = await read(HOLDS_PATH);
        accounts = data === null ? null : parseAccountHolds(data, nextStatus);
      }
      // Superseded while it ran: nothing it read is shown. A withholding stays until the next poll reads again; a receipt
      // queued its own refresh.
      if (generation !== started) return;
      if (accounts !== undefined) {
        holds = accounts;
        if (accounts) applyReleases(accounts);
      }
      for (const r of [...list, ...(room ? [room] : [])]) markHeld(r);
      status = nextStatus;
      if (!active) activate();
      rooms = list;
      renderBanner(); renderRoster();
      if (!view && selected) return; // a room was opened meanwhile, and is read next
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
      if ([...Object.values(WITHHELD), WAITING].includes(el('notice').textContent)) notice('');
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
    const view = selected, started = generation;
    const { signature, body } = attempts.body(path, fields, room?.revision);
    const used = document.activeElement;
    pending = true; toggle();
    try {
      const updated = parseRoom(await alphaRequest(path, body, fetcher), room ? room.id : null, status?.agents ?? []);
      // A command receipt must move the room past the revision it was sent against; anything else is stale.
      if (room && updated.revision <= body.expectedRevision) throw new ApiError('invalidResponse');
      attempts.settle(signature);
      markHeld(updated);
      // The page withheld meanwhile. The next poll shows what the host recorded.
      if (generation !== started) return !room;
      notice(''); if (form) form.textContent = '';
      if (room) { if (view === selected && view?.room && updated.revision >= view.room.revision) { view.room = updated; renderRoom(view); } }
      else select(updated.id, updated.title);
      void refresh();
      return true;
    } catch (error) {
      attempts.settle(signature, error);
      if (!(error instanceof ApiError) || ['invalidResponse', 'unauthorized'].includes(error.code)) {
        withhold(failureReason(error));
        return false;
      }
      if (generation !== started) return false;
      const message = error.code === 'tooLarge' ? full(path, room)
        : ['staleVersion', 'conflict', 'invalidState'].includes(error.code) ? 'The room changed. Review the refreshed room before acting again.'
        : error.message;
      if (form && view === selected) { notice(''); form.textContent = message; if (view?.room) keepRefusal(view.room); } else notice(message);
      if (['staleVersion', 'conflict', 'invalidState', 'hostBusy'].includes(error.code)) void refresh();
      return false;
    } finally { pending = false; toggle(); regain(used); }
  }
  // Sending disables the control that was used, and a redraw or the answer may take it away. The keyboard goes on from it, from the
  // button that took its place, or from the room's title.
  function regain(used) {
    if (!used || used === document.body || ![document.body, used].includes(document.activeElement)) return;
    const now = used.isConnected ? used : [...el('actions').children].find(b => b.dataset.action === used.dataset.action);
    const to = now && !now.disabled && now.checkVisibility() ? now : el('room-title');
    if (to !== document.activeElement) to.focus({ preventScroll: true });
  }

  // The form for a new room.
  function renderModes() {
    const before = el('mode').value;
    el('mode').replaceChildren(...status.modes.map(m => new Option(humanize(m), m)));
    el('mode').value = status.modes.includes(before) ? before : status.modes[0];
  }
  // The seats to choose from. Built again only when the catalog changed. A seat that is away for one read keeps its tick and its role.
  function renderAgentOptions() {
    const shown = JSON.stringify([status.runtime, status.agents, [...heldSeats.keys()]]);
    if (shown === optionsShown) return;
    optionsShown = shown;
    renderModes();
    const list = el('agent-options'), focused = list.contains(document.activeElement) ? document.activeElement.id : null;
    list.replaceChildren(...status.agents.map(a => {
      const ok = selectable(a);
      const wrap = node('div', '', 'agent-option'); wrap.dataset.selectable = String(ok);
      const choice = document.createElement('input'); choice.type = 'checkbox'; choice.value = a.id; choice.disabled = !ok;
      choice.id = 'seat-' + a.id;
      const name = document.createElement('label'); name.htmlFor = choice.id; name.append(choice, document.createTextNode(a.displayName));
      const role = document.createElement('input'); role.className = 'participant-role'; role.type = 'text'; role.maxLength = LIMITS.roleBytes; role.id = 'role-' + a.id;
      role.placeholder = 'Its role'; role.setAttribute('aria-label', 'Role for ' + a.displayName); role.hidden = !ok; role.disabled = !ok; role.autocomplete = 'off'; role.dir = 'auto';
      const seat = a.id.toLowerCase();
      if (ok && chosen.has(seat)) { choice.checked = true; role.value = chosen.get(seat); }
      const keep = () => { if (choice.checked) chosen.set(seat, role.value); else chosen.delete(seat); role.required = choice.checked; el('create-error').textContent = ''; };
      role.required = choice.checked; choice.onchange = keep;
      // Typing a role seats the agent.
      role.oninput = () => { if (role.value.trim()) choice.checked = true; keep(); };
      const describe = node('small', [agentLine(a), guidance(a)].filter(Boolean).join('. '), 'guidance'); describe.id = 'seat-help-' + a.id;
      choice.setAttribute('aria-describedby', describe.id);
      wrap.append(name, role, describe);
      return wrap;
    }));
    const usable = status.agents.filter(selectable).length;
    el('seats-help').textContent = !status.agents.length ? 'No agents are registered on this host yet. Follow the alpha onboarding guide to enrol one.'
      : usable < LIMITS.seatsMin ? 'At least ' + LIMITS.seatsMin + ' enrolled, eligible agents are needed. The text beside each agent says what it lacks.'
      : 'Choose ' + LIMITS.seatsMin + ' to ' + LIMITS.seatsMax + ' and type a role for each. ' + usable + ' of ' + status.agents.length + ' are ready.';
    if (focused) (el(focused)?.disabled === false ? el(focused) : el('seats-help')).focus({ preventScroll: true });
    toggle();
  }
  async function submitCreate(event) {
    event.preventDefault();
    if (!status) return;
    const error = message => { el('create-error').textContent = message; };
    const seats = [...el('agent-options').querySelectorAll('input[type=checkbox]:checked')].map(input => ({
      agent: agentOf(input.value), role: input.closest('div').querySelector('.participant-role').value.trim() }));
    if (seats.length < LIMITS.seatsMin || seats.length > LIMITS.seatsMax) return error('Choose ' + LIMITS.seatsMin + ' to ' + LIMITS.seatsMax + ' agents.');
    if (seats.some(s => !s.agent || !selectable(s.agent))) { renderAgentOptions(); return error('An agent is no longer available. Review the agents and try again.'); }
    if (seats.some(s => !s.role)) return error('Type a role for each agent.');
    if (seats.some(s => utf8Bytes(s.role) > LIMITS.roleBytes)) return error('Each role must fit in ' + LIMITS.roleBytes + ' UTF-8 bytes.');
    const brief = el('brief').value.trim(), title = el('title').value.trim() || titleFrom(brief), deadlineMinutes = el('deadline').valueAsNumber;
    if (!brief) return error('Write a brief for the room.');
    if (!title || utf8Bytes(title) > LIMITS.titleBytes) return error('Type a room name of up to ' + LIMITS.titleBytes + ' UTF-8 bytes.');
    if (utf8Bytes(brief) > LIMITS.briefBytes) return error('The brief must fit in ' + LIMITS.briefBytes + ' UTF-8 bytes.');
    if (!Number.isSafeInteger(deadlineMinutes) || deadlineMinutes < LIMITS.deadlineMin || deadlineMinutes > LIMITS.deadlineMax)
      return error('Choose a time limit of ' + LIMITS.deadlineMin + ' to ' + LIMITS.deadlineMax + ' minutes.');
    const mode = el('mode').value;
    if (!status.modes.includes(mode)) return error('Choose an available mode.');
    const body = { title, brief, mode, participants: seats.map(s => ({ agentId: s.agent.id, role: s.role })), deadlineMinutes };
    if (await change('/rooms', body, null, el('create-error'))) clearForm();
  }

  function activate() {
    active = true;
    document.body.dataset.alpha = 'on';
    // The start page holds the form itself. Only the v1 page opens it in a dialog.
    el('alpha-roster').prepend(el('create'));
    el('message-kind-field').hidden = true;
    el('recipient-field').hidden = true;
    el('brief-field').hidden = false; el('brief').required = true; el('brief').maxLength = LIMITS.briefBytes;
    el('title').maxLength = LIMITS.titleBytes; el('title').required = false; el('title').setAttribute('aria-describedby', 'title-help');
    // The v1 budget fields are not part of an alpha room; disabled controls take no part in form validation.
    el('budget-fields').querySelectorAll('input').forEach(n => { n.disabled = true; });
    el('participants-legend').textContent = 'Agents';
    el('create-note').textContent = 'Nothing runs until you start the room.';
    el('rooms-label').textContent = 'Earlier rooms'; el('turns-title').textContent = 'Turns';
    el('messages').removeAttribute('role');
    el('facts-label').textContent = 'Time and usage'; el('room-facts').open = false;
    el('show-prompts').onchange = () => { if (selected) renderRoom(selected); };
    el('open-all').onclick = () => {
      const open = el('open-all').textContent === 'Open all';
      for (const article of el('messages').querySelectorAll('article')) {
        if (article.querySelector('.more').hidden) continue;
        if (open) { article.dataset.open = ''; selected.open.add(Number(article.dataset.sequence)); }
        else { delete article.dataset.open; selected.open.delete(Number(article.dataset.sequence)); }
      }
      measure();
    };
    el('copy-answer').onclick = async () => {
      const button = el('copy-answer'), answer = selected?.room?.synthesis;
      if (!answer) return;
      try { await navigator.clipboard.writeText(answer); button.textContent = 'Copied'; }
      catch { notice('The browser refused to copy the answer. Select the text and copy it yourself.'); }
    };
    el('more-brief').onclick = () => { const text = el('brief-text'); if ('open' in text.dataset) delete text.dataset.open; else text.dataset.open = ''; measureBrief(); };
    new ResizeObserver(measure).observe(el('messages'));
    // In a design whose turns scroll by themselves, the keys that scroll a page scroll them from the title too.
    document.addEventListener('keydown', event => {
      const pane = el('conversation'), from = document.activeElement;
      if (!['PageDown', 'PageUp', 'Home', 'End', ' ', 'ArrowDown', 'ArrowUp'].includes(event.key) || from !== document.body && from !== el('room-title')) return;
      if (getComputedStyle(pane).overflowY === 'auto' && pane.scrollHeight > pane.clientHeight) pane.focus({ preventScroll: true });
    });
    document.addEventListener('poe-design', measure);
    el('message-label').textContent = 'Note to all agents';
    el('message').maxLength = LIMITS.briefBytes;
    el('message').placeholder = 'Add a fact or change the question';
    el('compose').querySelector('button[type=submit]').textContent = 'Send note';
    el('overview').onclick = () => {
      if (!status) return;
      workspace?.selectSurface('collaborate', false);
      showList(); notice(''); el('create-error').textContent = ''; el('room-title').focus();
      void refresh();
    };
    el('review-holds').onclick = () => {
      const room = selected?.room;
      if (!status || !room) return;
      showList(); el('alpha-holds').open = true;
      // The account of the room's own hold, or else one that holds an agent of the room.
      const account = holds?.find(a => a.holds.some(h => same(h.roomId, room.id))) ?? holds?.find(a => holdsAgentOf(a, room));
      (account && accountHeading(account.accountKey) || el('holds-title')).focus();
      void refresh();
    };
    el('new-room').onclick = () => {
      if (!status) return;
      workspace?.selectSurface('collaborate', false);
      showList(); notice(''); el('create-error').textContent = ''; el('brief').focus();
      void refresh();
    };
    el('create').onsubmit = submitCreate;
    el('more-rooms').onclick = null; el('more-rooms').hidden = true;
    el('more-agents').hidden = true;
    el('message').oninput = () => { el('compose-error').textContent = ''; };
    el('compose').onsubmit = async event => {
      event.preventDefault();
      const view = selected, text = el('message').value;
      if (!view?.room || !text.trim()) return;
      // Said beside the box, because the top of the page may be out of view.
      if (utf8Bytes(text) > LIMITS.briefBytes) { el('compose-error').textContent = 'A note can use up to ' + LIMITS.briefBytes + ' UTF-8 bytes.'; return; }
      const ok = await change(commandPath(view.id, 'steer'), { text }, view.room, el('compose-error'));
      if (ok && selected === view && el('message').value === text) el('message').value = '';
    };
    el('edit-brief').onclick = () => {
      el('brief-edit').value = selected?.room?.brief ?? ''; el('brief-edit').maxLength = LIMITS.briefBytes;
      el('brief-form').hidden = false; el('edit-brief').hidden = true; measureBrief(); el('brief-edit').focus();
    };
    el('brief-discard').onclick = () => { notice(''); el('brief-form').hidden = true; el('edit-brief').hidden = false; measureBrief(); el('edit-brief').focus(); };
    el('brief-form').onsubmit = async event => {
      event.preventDefault();
      const view = selected, text = el('brief-edit').value.trim();
      if (!view?.room || !status) return;
      if (!text || utf8Bytes(text) > LIMITS.briefBytes) { notice('The brief must be 1 to ' + LIMITS.briefBytes + ' UTF-8 bytes.'); return; }
      if (await change(commandPath(view.id, 'editBrief'), { text }, view.room) && selected === view) {
        el('brief-form').hidden = true; el('edit-brief').hidden = !actionsOf(view.room).includes('editBrief'); measureBrief(); el('edit-brief').focus();
      }
    };
    window.addEventListener('hashchange', () => { const id = location.hash.slice(1); if (validId(id)) select(id); else if (!id) showList(); });
  }
  function handOff() {
    if (active) { withhold('gone'); return; } // The feature disappeared under a running dashboard: show nothing until it is back.
    handedOff = true; if (timer) clearInterval(timer);
    notice(''); el('new-room').disabled = false; el('rooms').hidden = false; el('empty').textContent = initialEmptyText;
    for (const [target, k, handler] of parked) target[k] = handler;
    startV1();
  }

  const controller = { refresh, get selectedId() { return selected?.id ?? null; }, get active() { return active; }, get handedOff() { return handedOff; } };
  await refresh();
  if (!handedOff) {
    timer = setInterval(() => { if (!document.hidden) void refresh(); }, interval);
    setInterval(() => { for (const n of document.querySelectorAll('[data-started]')) n.textContent = elapsed(n.dataset.started); }, 1000);
  }
  return controller;
}
