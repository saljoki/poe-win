// A04 alpha dashboard controller. Drives the existing Rooms layout (index.html) when the host mounts the A01 alpha
// routes (/api/v2/collaboration); when GET /availability is 404 it hands control back to the unchanged v1 controller.
// Text is only ever set with textContent. Any failed, unauthorized or malformed read withholds every room, brief,
// message and catalog entry held, in the page and in memory.
import { ApiError, validId } from './api.mjs';
import {
  ACTION_TEXT, AUTHORIZATION_TEXT, AlphaAttempts, AlphaFeed, CLOSED, ELIGIBILITY_TEXT, ENROLLMENT_TEXT, KIND_TEXT, LIMITS, NATIVE_TEXT,
  QUOTA_TEXT, REASON_TEXT, RUNTIME_TAG, RUNTIME_TEXT, SEAT_HOLD_REASONS, STUCK_REASONS, actionsOf, alphaRequest, alphaRoomPath, canSelect, commandPath, fixed, humanize,
  parseRoom, parseRoomList, parseStatus, utf8Bytes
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
  const attempts = new AlphaAttempts();
  const initialEmptyText = el('empty').textContent;
  const read = path => alphaRequest(path, undefined, fetcher);
  // Until the host answers, no v1 control may act: v1 handlers are parked and restored only if the feature is absent.
  const parked = [['new-room', 'onclick'], ['create', 'onsubmit'], ['compose', 'onsubmit'], ['more-rooms', 'onclick'], ['more-agents', 'onclick']]
    .map(([id, k]) => [el(id), k, el(id)[k]]);
  for (const [target, k] of parked) target[k] = event => { event?.preventDefault?.(); notice('Waiting for the room service to answer.'); };

  function notice(message) { el('notice').textContent = message; el('notice').hidden = !message; }
  function fresh(id) { return { id, room: null, feed: new AlphaFeed(), rows: [], count: 0 }; }
  const agentOf = id => status?.agents.find(a => same(a.id, id)) ?? null;
  // Seats of any room seen paused on a usage limit or sign-in failure, kept for this page session (fail closed:
  // a later cancel of that room does not clear it).
  const heldSeats = new Set();
  const selectable = a => canSelect(a) && !heldSeats.has(a.id.toLowerCase());

  // Remove every piece of protected content from the page and from memory. Selection is kept only as an id, so a
  // later valid response reloads the room from the start of its transcript.
  function withhold(reason) {
    status = null; rooms = [];
    if (reason !== 'transport' && reason !== 'unavailable') el('prompt').value = '';
    el('create').reset(); el('ready-count').textContent = '';
    el('overview').disabled = true; el('new-room').disabled = true;
    if (selected) Object.assign(selected, fresh(selected.id));
    el('room-list').replaceChildren(); el('more-rooms').hidden = true;
    el('alpha-agents').replaceChildren(); el('alpha-roster').hidden = true; el('alpha-banner').hidden = true;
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
    el('room-state').textContent = ''; el('compose-state').textContent = ''; delete el('compose').dataset.closed;
    el('room-hold').hidden = true; el('room-hold').textContent = '';
    for (const id of ['messages', 'participants', 'budget', 'events', 'disagreements']) el(id).replaceChildren();
    el('synthesis').textContent = ''; el('outcome').hidden = true; el('brief-text').textContent = ''; el('brief-edit').value = '';
    el('brief-form').hidden = true; el('edit-brief').hidden = true; el('count').textContent = ''; el('messages-note').textContent = '';
    el('message').value = '';
  }
  function failureReason(error) {
    if (!(error instanceof ApiError)) return 'transport';
    return ['unauthorized', 'denied', 'invalidResponse', 'unavailable'].includes(error.code) ? error.code : 'invalidResponse';
  }

  function renderBanner() {
    const native = status.runtime === 'native' ? '' : ' ' + fixed(NATIVE_TEXT, status.nativeState) +
      (status.nativeReason ? ': ' + fixed(REASON_TEXT, status.nativeReason) : '.');
    el('alpha-banner').textContent = RUNTIME_TEXT[status.runtime] + native;
    el('alpha-banner').dataset.runtime = status.runtime; el('alpha-banner').hidden = false;
  }
  function agentLine(a) {
    return [a.modelId, RUNTIME_TAG[a.mode], ENROLLMENT_TEXT[a.enrollment], ELIGIBILITY_TEXT[a.eligibility], AUTHORIZATION_TEXT[a.authorization],
      QUOTA_TEXT[a.quota]].join(' · ');
  }
  function guidance(a) {
    if (selectable(a)) return '';
    const codes = [heldSeats.has(a.id.toLowerCase()) ? 'seatHeld' : null, a.reason, a.enrollment === 'eligible' ? 'enrollmentRequired' : null, a.quota === 'held' ? 'usageHeld' : null].filter(Boolean);
    return codes.length ? [...new Set(codes)].map(c => fixed(REASON_TEXT, c)).join(' ') : 'Not available to take a seat now.';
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
  }
  function renderList() {
    // The detail read follows the history read. A room may finish between them.
    const list = el('room-list');
    const focusId = list.contains(document.activeElement) ? document.activeElement.dataset.roomId : null;
    const current = selected?.room;
    const sorted = rooms.map(r => current && same(r.id, current.id) && current.revision > r.revision ? current : r)
      .sort((a, b) => Date.parse(b.updatedAtUtc) - Date.parse(a.updatedAtUtc));
    const buttons = sorted.map(room => {
      const button = node('button', room.title, 'room-link'); button.type = 'button';
      button.dataset.roomId = room.id;
      button.setAttribute('aria-current', same(selected?.id, room.id) ? 'page' : 'false');
      button.append(node('small', [humanize(room.state), RUNTIME_TAG[room.execution], room.participants.length + ' agents'].join(' · ')));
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
    clearRoomView(); notice('');
    el('room-title').textContent = 'Loading room…'; el('empty').hidden = true; el('alpha-roster').hidden = true;
    history.replaceState(null, '', '#' + selected.id);
    if (status) renderList();
    void refresh();
  }
  function showList() {
    selected = null; clearRoomView();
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
    if (m.agentId === null) return 'Room engine';
    return seatName(room, m.agentId);
  }
  function renderRoom(view) {
    const room = view.room;
    if (!room || view !== selected) return;
    el('room-content').hidden = false; el('empty').hidden = true; el('alpha-roster').hidden = true;
    renderList();
    el('room-title').textContent = room.title;
    el('room-mode').textContent = humanize(room.mode) + ' · ' + RUNTIME_TAG[room.execution];
    el('room-state').textContent = humanize(room.state); el('room-state').hidden = false;
    const closed = CLOSED.includes(room.state);
    const cancelOnly = room.state === 'paused' && STUCK_REASONS.has(room.reason);
    const lines = [];
    if (room.reason && ['paused', 'failed', 'cancelled'].includes(room.state)) lines.push(humanize(room.state) + ': ' + fixed(REASON_TEXT, room.reason) + '.');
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
      li.append(node('small', a ? [a.displayName, agentLine(a)].join(' · ') : 'Not in the current agent catalog'));
      return li;
    }));

    const values = [['Deadline', room.deadlineUtc ? time(room.deadlineUtc) : room.state === 'draft' ? 'Set when the room starts' : 'None'],
      ['Updated', time(room.updatedAtUtc)], ['Revision', String(room.revision)], ['Token usage', 'Not reported by this host']];
    el('budget').replaceChildren(...values.flatMap(([k, v]) => [node('dt', k), node('dd', v)]));

    el('outcome').hidden = room.synthesis === null && !room.disagreements.length;
    el('synthesis').textContent = room.synthesis ?? 'No synthesis recorded yet.';
    el('disagreements').replaceChildren(...(room.disagreements.length ? room.disagreements.map(d => {
      const li = node('li', d.text);
      li.append(node('small', 'Held by ' + seatName(room, d.agentId)));
      return li;
    }) : [node('li', 'None recorded.')]));

    el('messages').replaceChildren(...view.rows.map(m => {
      const article = document.createElement('article'); article.setAttribute('role', 'listitem');
      article.dataset.kind = m.kind;
      const index = status.agents.findIndex(a => same(a.id, m.agentId));
      if (index >= 0) article.dataset.seat = String(index % 4);
      const name = sender(room, m);
      article.dataset.initial = Array.from(name.trim())[0]?.toUpperCase() || '?';
      const byline = node('div', '', 'byline'); byline.append(node('strong', name));
      const agent = status.agents[index];
      const runtime = agent?.mode ?? (m.agentId && room.execution !== 'mixed' ? room.execution : null);
      if (runtime) byline.append(node('small', RUNTIME_TAG[runtime], 'tag tag-' + runtime));
      if (m.toAgentId) byline.append(node('small', 'to ' + seatName(room, m.toAgentId)));
      byline.append(node('small', KIND_TEXT[m.kind] + ' · ' + time(m.atUtc)));
      article.append(byline, node('p', m.text, 'body'));
      return article;
    }));
    el('count').textContent = view.count === 1 ? '1 message' : view.count + ' messages';
    el('messages-note').textContent = !view.rows.length ? 'No messages yet.' : view.count > view.rows.length ? 'Showing the latest ' + view.rows.length + ' messages.' : '';
    el('compose-state').textContent = closed ? 'Conversation closed' : actions.includes('steer') ? '' : 'Steering is unavailable in this state';
    toggle();
    if (!pending) buttons.find(button => button.dataset.action === focusAction)?.focus({ preventScroll: true });
  }
  function toggle() {
    const room = selected?.room;
    const steer = !pending && Boolean(room && actionsOf(room).includes('steer'));
    el('compose').querySelectorAll('button,textarea').forEach(n => { n.disabled = !steer; });
    el('actions').querySelectorAll('button').forEach(n => { n.disabled = pending; });
    el('brief-form').querySelectorAll('button,textarea').forEach(n => { n.disabled = pending; });
    el('create').querySelector('button[type=submit]').disabled = pending || !status;
  }

  // Every read of a cycle is validated before anything from it is rendered, so a failure part-way through never shows
  // a fresh list beside a withheld room (or the reverse).
  async function refresh() {
    if (busy || handedOff) return;
    busy = true;
    const view = selected;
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
      for (const r of [...list, ...(room ? [room] : [])])
        if (r.state === 'paused' && SEAT_HOLD_REASONS.has(r.reason)) r.participants.forEach(p => heldSeats.add(p.agentId.toLowerCase()));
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
        for (const m of transcript.rows) { view.count++; view.rows.push(m); if (view.rows.length > 200) view.rows.shift(); }
        renderRoom(view);
      }
      if (Object.values(WITHHELD).includes(el('notice').textContent)) notice('');
      el('connection').textContent = 'Connected'; el('connection').dataset.online = 'true';
    } catch (error) {
      withhold(failureReason(error));
    } finally {
      busy = false;
      if (!handedOff && selected !== view) void refresh();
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
      if (updated.state === 'paused' && SEAT_HOLD_REASONS.has(updated.reason)) updated.participants.forEach(p => heldSeats.add(p.agentId.toLowerCase()));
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
    el('message').maxLength = LIMITS.briefBytes;
    el('message').placeholder = 'Steer the agents: add context, narrow the question or ask for a change of direction…';
    el('compose').querySelector('button[type=submit]').textContent = 'Send steer';
    el('overview').onclick = () => {
      if (!status) return;
      workspace?.selectSurface('collaborate', false);
      showList(); el('prompt').focus();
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
