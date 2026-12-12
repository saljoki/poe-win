// A04 alpha dashboard controller. Drives the existing Rooms layout (index.html) when the host mounts the alpha routes;
// when GET /alpha/status is 404 it hands control back to the unchanged v1 controller. Text is only ever set with
// textContent. Any failed, unauthorized or malformed read withholds every room, brief, message and roster item held.
import { ApiError, inventory, validId } from './api.mjs';
import {
  ACTION_TEXT, AlphaAttempts, AlphaFeed, ENROLLMENT_TEXT, HEALTH_TEXT, HOLD_TEXT, MODE_REASON_TEXT, PAGE, PHASE_TEXT, PROVIDER_TEXT,
  RUNTIME_TAG, RUNTIME_TEXT, SETUP_TEXT, SYSTEM_SENDER, TURN_TEXT, alphaRequest, alphaRoomPath, canSelect, fixed, humanize,
  parseEvent, parseMessage, parseRoom, parseStatus, parseSummary, utf8Bytes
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
const CLOSED = ['completed', 'failed', 'cancelled'];
const WITHHELD = {
  unauthorized: 'Operator authorization was lost. Rooms, briefs and messages are hidden until the host authenticates you again.',
  denied: 'The host refused this session. Rooms, briefs and messages are hidden until a fresh authorized response arrives.',
  invalidResponse: 'The host sent an unexpected response. Rooms, briefs and messages are hidden until a valid response arrives.',
  unavailable: 'The room service is unavailable. Rooms, briefs and messages are hidden until it responds again.',
  transport: 'Connection interrupted. Rooms, briefs and messages are hidden until the host responds again.'
};

export async function bootAlpha({ workspace, startV1, fetcher = fetch, interval = 3000 }) {
  let status = null, rooms = [], selected = null, pending = false, busy = false, roomPages = 1, active = false, handedOff = false, timer = null;
  const attempts = new AlphaAttempts();
  const read = path => alphaRequest(path, undefined, fetcher);
  // Until the host answers, no v1 control may act: v1 handlers are parked and restored only if the feature is off.
  const parked = [['new-room', 'onclick'], ['create', 'onsubmit'], ['compose', 'onsubmit'], ['more-rooms', 'onclick'], ['more-agents', 'onclick']]
    .map(([id, key]) => [el(id), key, el(id)[key]]);
  for (const [target, key] of parked) target[key] = event => { event?.preventDefault?.(); notice('Waiting for the room service to answer.'); };
  function notice(message) { el('notice').textContent = message; el('notice').hidden = !message; }
  function fresh(id) {
    return { id, room: null, messages: new AlphaFeed(parseMessage), events: new AlphaFeed(parseEvent), rows: [], log: [], count: 0 };
  }

  // Remove every piece of protected content from the page and from memory. Selection is kept only as an id, so a
  // later valid response can reload the room from the start of its feeds.
  function withhold(reason) {
    status = null; rooms = [];
    // Reset in place: the selection survives as an id only, and the next scheduled read starts its feeds from zero.
    if (selected) Object.assign(selected, fresh(selected.id));
    el('room-list').replaceChildren(); el('more-rooms').hidden = true;
    el('alpha-agents').replaceChildren(); el('alpha-roster').hidden = true; el('alpha-banner').hidden = true;
    clearRoomView();
    el('room-title').textContent = selected ? 'Room withheld' : 'Your workspace';
    el('empty').hidden = false; el('empty').textContent = 'Nothing is shown until the host sends a valid, authorized response.';
    if (el('create-dialog').open) el('create-dialog').close();
    el('agent-options').replaceChildren();
    el('connection').textContent = reason === 'transport' ? 'Disconnected' : 'Withheld'; el('connection').dataset.online = 'false';
    notice(WITHHELD[reason] ?? WITHHELD.invalidResponse);
  }
  function clearRoomView() {
    el('room-content').hidden = true; el('actions').replaceChildren(); el('room-mode').textContent = ''; el('room-state').hidden = true;
    el('room-hold').hidden = true; el('room-hold').textContent = '';
    for (const id of ['messages', 'participants', 'budget', 'events', 'disagreements', 'recipient']) el(id).replaceChildren();
    el('synthesis').textContent = ''; el('outcome').hidden = true; el('brief-text').textContent = ''; el('brief-edit').value = '';
    el('brief-form').hidden = true; el('edit-brief').hidden = true; el('count').textContent = ''; el('messages-note').textContent = '';
    el('message').value = '';
  }
  function failureReason(error) {
    if (!(error instanceof ApiError)) return 'transport';
    return ['unauthorized', 'denied', 'invalidResponse', 'unavailable'].includes(error.code) ? error.code : 'invalidResponse';
  }

  function renderBanner() {
    el('alpha-banner').textContent = RUNTIME_TEXT[status.runtime];
    el('alpha-banner').dataset.runtime = status.runtime; el('alpha-banner').hidden = false;
  }
  function agentLine(a) {
    const parts = [PROVIDER_TEXT[a.provider], RUNTIME_TAG[a.runtime], ENROLLMENT_TEXT[a.enrollment], HEALTH_TEXT[a.health]];
    if (a.usage.hold) parts.push('Usage hold' + (a.usage.hold.untilUtc ? ' until ' + time(a.usage.hold.untilUtc) : ''));
    return parts.join(' · ');
  }
  function guidance(a) {
    const codes = [...new Set([a.blockedReason, a.setup, a.usage.hold ? 'usageHold' : null].filter(Boolean))];
    return codes.map(code => fixed(SETUP_TEXT, code)).join(' ');
  }
  function renderRoster() {
    el('alpha-agents').replaceChildren(...status.agents.map(a => {
      const li = node('li', '');
      li.dataset.enrollment = a.enrollment;
      li.append(node('strong', a.displayName), node('small', agentLine(a)));
      const help = guidance(a);
      if (help) li.append(node('small', help, 'guidance'));
      return li;
    }));
    if (!status.agents.length) el('alpha-agents').append(node('li', 'No agents are registered on this host yet. Follow the alpha onboarding guide to enrol one.'));
    el('alpha-roster').hidden = Boolean(selected);
  }
  function renderList() {
    const sorted = [...rooms].sort((a, b) => Date.parse(b.updatedUtc) - Date.parse(a.updatedUtc));
    el('room-list').replaceChildren(...sorted.map(room => {
      const button = node('button', room.title, 'room-link'); button.type = 'button';
      button.setAttribute('aria-current', String(selected?.id === room.roomId));
      button.append(node('small', [humanize(room.state), RUNTIME_TAG[room.runtime], room.seatCount + ' agents'].join(' · ')));
      button.onclick = () => select(room.roomId);
      return button;
    }));
  }

  function select(id) {
    if (!validId(id) || id.toLowerCase() === selected?.id) return;
    workspace?.selectSurface('collaborate', false);
    selected = fresh(id.toLowerCase());
    clearRoomView(); notice('');
    el('room-title').textContent = 'Loading room…'; el('empty').hidden = true; el('alpha-roster').hidden = true;
    history.replaceState(null, '', '#' + selected.id);
    if (status) renderList();
    void refresh();
  }
  function showList() {
    selected = null; clearRoomView();
    history.replaceState(null, '', location.pathname + location.search);
    el('room-title').textContent = 'Your workspace'; el('empty').hidden = false;
    el('empty').textContent = 'Select a room from your history, or create a new one.';
    if (status) { renderList(); el('alpha-roster').hidden = false; }
  }

  function seatName(room, id) {
    const seat = room.seats.find(s => s.agentId.toLowerCase() === id.toLowerCase());
    return seat ? seat.role + ' (' + seat.displayName + ')' : 'Unknown participant';
  }
  function sender(room, m) {
    if (m.senderKind === 'operator') return 'Operator';
    if (m.senderKind === 'system') return m.senderId === SYSTEM_SENDER ? 'System' : 'Unknown sender';
    if (m.provenance === 'engine.quoted-dissent') return 'Engine-assembled quotation from ' + seatName(room, m.senderId);
    return seatName(room, m.senderId);
  }
  function renderRoom(view) {
    const room = view.room;
    if (!room || view !== selected) return;
    el('room-content').hidden = false; el('empty').hidden = true; el('alpha-roster').hidden = true;
    el('room-title').textContent = room.title;
    const mode = status?.modes.find(m => m.code === room.mode.code)?.label ?? humanize(room.mode.code);
    el('room-mode').textContent = mode + ' · ' + RUNTIME_TAG[room.runtime];
    el('room-state').textContent = humanize(room.state); el('room-state').hidden = false;
    const hold = room.hold ? fixed(HOLD_TEXT, room.hold.code) + (room.hold.agentId ? ' Seat: ' + seatName(room, room.hold.agentId) + '.' : '') : '';
    const error = room.error ? 'Room error: ' + humanize(room.error.code) + '.' : '';
    el('room-hold').textContent = [hold, error].filter(Boolean).join(' ');
    el('room-hold').hidden = !hold && !error;

    el('actions').replaceChildren(...['start', 'resume', 'pause', 'cancel'].filter(a => room.allowedActions.includes(a)).map(action => {
      const button = node('button', ACTION_TEXT[action]); button.type = 'button';
      if (action === 'start' || action === 'resume') button.className = 'primary';
      button.onclick = () => { void change(alphaRoomPath(room.roomId) + '/' + action, {}, room); };
      return button;
    }));

    el('brief-text').textContent = room.brief || 'No brief yet.';
    el('edit-brief').hidden = !room.allowedActions.includes('editBrief') || !el('brief-form').hidden;
    if (!room.allowedActions.includes('editBrief')) el('brief-form').hidden = true;

    const previous = el('recipient').value;
    el('recipient').replaceChildren(new Option('Everyone', ''), ...room.seats.map(s => new Option(s.role, s.agentId)));
    if (room.seats.some(s => s.agentId === previous)) el('recipient').value = previous;
    el('participants').replaceChildren(...room.seats.map(s => {
      const li = node('li', s.role);
      li.append(node('small', [s.displayName, PROVIDER_TEXT[s.provider], RUNTIME_TAG[s.runtime], HEALTH_TEXT[s.health],
        s.turnStatus ? 'Last turn: ' + TURN_TEXT[s.turnStatus] : 'No turn yet'].join(' · ')));
      return li;
    }));

    const usageValue = field => room.usage.state === 'unknown' || room.usage[field] === null ? 'Unknown'
      : room.usage[field] + (room.usage.state === 'partial' ? ' reported · partial' : '');
    const values = [['Rounds', room.progress.completedRounds + ' / ' + room.limits.maxRounds], ['Turns', room.progress.completedTurns + ' / ' + room.limits.maxTurns],
      ['Per turn', room.limits.turnTimeoutSeconds + ' s'], ['Room deadline', room.limits.roomTimeoutSeconds + ' s'], ['Context limit', room.limits.contextBytes + ' bytes'],
      ['Input tokens', usageValue('inputTokens')], ['Output tokens', usageValue('outputTokens')]];
    el('budget').replaceChildren(...values.flatMap(([k, v]) => [node('dt', k), node('dd', v)]));

    const outcome = room.outcome;
    el('outcome').hidden = !outcome;
    el('synthesis').textContent = outcome?.synthesis?.content ?? 'No synthesis recorded yet.';
    el('disagreements').replaceChildren(...(outcome?.disagreements.length ? outcome.disagreements.map(d => {
      const li = node('li', d.text);
      if (d.agentIds.length) li.append(node('small', 'Held by ' + d.agentIds.map(id => seatName(room, id)).join(', ')));
      return li;
    }) : [node('li', 'None recorded.')]));

    el('events').replaceChildren(...view.log.slice(-8).reverse().map(e => node('li', [humanize(e.kind), e.state && humanize(e.state),
      e.turn && seatName(room, e.turn.agentId), e.turn?.status && TURN_TEXT[e.turn.status], e.turn?.diagnosticCode && humanize(e.turn.diagnosticCode),
      e.reason && humanize(e.reason)].filter(Boolean).join(' · '))));

    el('messages').replaceChildren(...view.rows.map(m => {
      const article = document.createElement('article'); article.setAttribute('role', 'listitem');
      article.dataset.sender = m.senderKind;
      const byline = node('div', '', 'byline'); byline.append(node('strong', sender(room, m)));
      const seat = m.senderKind === 'agent' ? room.seats.find(s => s.agentId.toLowerCase() === m.senderId.toLowerCase()) : null;
      if (seat) byline.append(node('small', RUNTIME_TAG[seat.runtime], 'tag tag-' + seat.runtime));
      if (m.recipientIds.length) byline.append(node('small', 'to ' + m.recipientIds.map(id => seatName(room, id)).join(', ')));
      byline.append(node('small', [PHASE_TEXT[m.phase], m.round ? 'Round ' + m.round : '', humanize(m.kind), time(m.createdUtc)].filter(Boolean).join(' · ')));
      article.append(byline, node('p', m.content, 'body'));
      return article;
    }));
    el('count').textContent = view.count === 1 ? '1 message' : view.count + ' messages';
    el('messages-note').textContent = !view.rows.length ? 'No messages yet.' : view.count > view.rows.length ? 'Showing the latest ' + view.rows.length + ' messages.' : '';
    el('compose-state').textContent = CLOSED.includes(room.state) ? 'Conversation closed' : room.allowedActions.includes('steer') ? '' : 'Steering is unavailable in this state';
    toggle();
  }
  function toggle() {
    const room = selected?.room;
    const steer = !pending && Boolean(room?.allowedActions.includes('steer'));
    el('compose').querySelectorAll('button,textarea,select').forEach(n => { n.disabled = !steer; });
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
      const data = await read('/status');
      if (data === null) { handOff(); return; }
      const nextStatus = parseStatus(data);
      const list = await inventory('/rooms', 'roomId', roomPages, read);
      list.items.forEach(parseSummary);
      let room = null, missing = false;
      const messages = [], events = [];
      const cursors = view ? { messages: view.messages.after, events: view.events.after } : null;
      if (view) {
        const path = alphaRoomPath(view.id);
        try { room = parseRoom(await read(path), view.id); }
        catch (error) { if (error instanceof ApiError && error.code === 'notFound') missing = true; else throw error; }
        if (room) {
          for (const [feed, kind, rows] of [[view.messages, 'messages', messages], [view.events, 'events', events]]) {
            const probe = new AlphaFeed(feed.parse); probe.after = feed.after;
            for (let i = 0; i < 4 && await probe.read(path + '/' + kind, room.roomId, row => rows.push(row), read) === PAGE; i++);
            cursors[kind] = probe.after;
          }
        }
      }
      status = nextStatus;
      if (!active) activate();
      rooms = list.items; el('more-rooms').hidden = !list.more;
      renderBanner(); renderRoster(); renderList();
      if (!view) {
        const fromUrl = location.hash.slice(1);
        if (validId(fromUrl)) select(fromUrl);
        else showList();
      } else if (view === selected && missing) {
        showList(); notice('This room is no longer available.');
      } else if (view === selected && room) {
        if (!view.room || room.version >= view.room.version) view.room = room;
        view.messages.after = cursors.messages; view.events.after = cursors.events;
        for (const m of messages) { view.count++; view.rows.push(m); if (view.rows.length > 150) view.rows.shift(); }
        for (const e of events) { view.log.push(e); if (view.log.length > 8) view.log.shift(); }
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
    const { signature, body } = attempts.body(path, fields, room?.version);
    pending = true; toggle();
    try {
      const updated = parseRoom(await alphaRequest(path, body, fetcher), room ? room.roomId : null);
      // A receipt must move the room forward; an older or equal version is a stale or replayed answer.
      if (room && updated.version <= room.version) throw new ApiError('invalidResponse');
      attempts.settle(signature);
      notice(''); if (form) form.textContent = '';
      if (room) { if (view === selected && view?.room && updated.version >= view.room.version) { view.room = updated; renderRoom(view); } }
      else select(updated.roomId);
      void refresh();
      return true;
    } catch (error) {
      attempts.settle(signature, error);
      if (!(error instanceof ApiError) || ['invalidResponse', 'unauthorized'].includes(error.code)) {
        withhold(failureReason(error));
        return false;
      }
      const message = error.code === 'tooLarge' ? 'The text is too long for this room. Shorten it and try again.' : error.message;
      notice(message); if (form) form.textContent = message;
      if (error.code === 'staleVersion' || error.code === 'invalidState') void refresh();
      return false;
    } finally { pending = false; toggle(); }
  }

  // Create dialog.
  function currentMode() { return el('mode').value; }
  function renderModes() {
    const before = el('mode').value;
    el('mode').replaceChildren(...status.modes.map(m => {
      const option = new Option(m.available ? m.label : m.label + ' (unavailable: ' + fixed(MODE_REASON_TEXT, m.reason ?? 'notEnabled') + ')', m.code);
      option.disabled = !m.available; return option;
    }));
    const usable = status.modes.filter(m => m.available);
    el('mode').value = usable.some(m => m.code === before) ? before : (usable[0]?.code ?? '');
  }
  function renderAgentOptions() {
    const chosen = new Map([...el('agent-options').querySelectorAll('input[type=checkbox]:checked')]
      .map(n => [n.value, n.closest('div').querySelector('.participant-role').value]));
    el('agent-options').replaceChildren(...status.agents.map(a => {
      const ok = canSelect(a, currentMode());
      const wrap = node('div', '', 'agent-option'); wrap.dataset.selectable = String(ok);
      const choice = document.createElement('input'); choice.type = 'checkbox'; choice.value = a.agentId; choice.disabled = !ok;
      choice.id = 'seat-' + a.agentId;
      const name = document.createElement('label'); name.htmlFor = choice.id; name.append(choice, document.createTextNode(a.displayName));
      const role = document.createElement('input'); role.className = 'participant-role'; role.type = 'text'; role.maxLength = status.roleMaxBytes;
      role.placeholder = 'Room role'; role.setAttribute('aria-label', 'Room role for ' + a.displayName); role.disabled = true;
      choice.onchange = () => { role.disabled = !choice.checked; role.required = choice.checked; };
      if (ok && chosen.has(a.agentId)) { choice.checked = true; role.disabled = false; role.required = true; role.value = chosen.get(a.agentId); }
      const help = ok ? '' : guidance(a) || (a.modes.includes(currentMode()) ? 'Not available to start a room.' : fixed(SETUP_TEXT, 'modeUnsupported'));
      choice.setAttribute('aria-describedby', 'seat-help-' + a.agentId);
      const describe = node('small', [agentLine(a), help].filter(Boolean).join(' — '), 'guidance'); describe.id = 'seat-help-' + a.agentId;
      role.hidden = !ok;
      wrap.append(name, role, describe);
      return wrap;
    }));
    const usable = status.agents.filter(a => canSelect(a, currentMode())).length;
    el('create-error').textContent = usable < status.seats.min
      ? 'At least ' + status.seats.min + ' enrolled, ready agents are needed. See the setup guidance beside each agent.' : '';
  }
  function openCreate() {
    if (!status) { notice(WITHHELD.invalidResponse); return; }
    el('create-error').textContent = '';
    el('create-runtime').textContent = RUNTIME_TEXT[status.runtime]; el('create-runtime').hidden = false;
    el('participants-legend').textContent = 'Participants (' + status.seats.min + '–' + status.seats.max + ')';
    renderModes(); el('agent-options').replaceChildren(); renderAgentOptions();
    el('brief').maxLength = status.briefMaxBytes; el('title').maxLength = status.titleMaxBytes;
    const fields = [['rounds', 'maxRounds', 1], ['turns', 'maxTurns', 2], ['turn-seconds', 'turnTimeoutSeconds', 1], ['room-seconds', 'roomTimeoutSeconds', 1], ['context-bytes', 'contextBytes', 32768]];
    for (const [id, key, min] of fields) {
      el(id).min = String(min); el(id).max = String(status.limits.max[key]); el(id).value = String(status.limits.defaults[key]);
    }
    el('create-dialog').showModal(); el('title').focus();
  }
  async function submitCreate(event) {
    event.preventDefault();
    if (!status) return;
    const error = message => { el('create-error').textContent = message; };
    const seats = [...el('agent-options').querySelectorAll('input[type=checkbox]:checked')].map(input => {
      const agent = status.agents.find(a => a.agentId === input.value);
      return { agent, role: input.closest('div').querySelector('.participant-role').value.trim() };
    });
    if (seats.length < status.seats.min || seats.length > status.seats.max) return error('Choose ' + status.seats.min + ' to ' + status.seats.max + ' participants.');
    if (seats.some(s => !s.agent || !canSelect(s.agent, currentMode()))) { renderAgentOptions(); return error('An agent is no longer available. Review the participants and try again.'); }
    if (seats.some(s => !s.role)) return error('Enter a role for each participant.');
    if (seats.some(s => utf8Bytes(s.role) > status.roleMaxBytes)) return error('Each role must fit in ' + status.roleMaxBytes + ' UTF-8 bytes.');
    const title = el('title').value.trim(), brief = el('brief').value.trim();
    if (!title || utf8Bytes(title) > status.titleMaxBytes) return error('Enter a room name of up to ' + status.titleMaxBytes + ' UTF-8 bytes.');
    if (!brief) return error('Write a brief for the room.');
    if (utf8Bytes(brief) > status.briefMaxBytes) return error('The brief must fit in ' + status.briefMaxBytes + ' UTF-8 bytes.');
    const mode = status.modes.find(m => m.code === currentMode() && m.available);
    if (!mode) return error('Choose an available mode.');
    const limits = { maxRounds: el('rounds').valueAsNumber, maxTurns: el('turns').valueAsNumber, turnTimeoutSeconds: el('turn-seconds').valueAsNumber,
      roomTimeoutSeconds: el('room-seconds').valueAsNumber, contextBytes: el('context-bytes').valueAsNumber };
    if (Object.entries(limits).some(([k, v]) => !Number.isSafeInteger(v) || v < 1 || v > status.limits.max[k])) return error('Check the room budget against the limits shown.');
    if (limits.turnTimeoutSeconds > limits.roomTimeoutSeconds) return error('A turn cannot exceed the room deadline.');
    const body = { title, mode: { code: mode.code, version: mode.version },
      seats: seats.map(s => ({ agentId: s.agent.agentId, role: s.role, expectedEnrollmentRevision: s.agent.enrollmentRevision })),
      brief, limits, classification: 'nonSensitive' };
    if (await change('/rooms', body, null, el('create-error'))) { el('create-dialog').close(); el('create').reset(); el('agent-options').replaceChildren(); }
  }

  function activate() {
    active = true;
    document.body.dataset.alpha = 'on';
    el('message-kind-field').hidden = true;
    el('brief-field').hidden = false; el('brief').required = true;
    el('message-label').textContent = 'Steering message';
    el('message').placeholder = 'Steer the agents: add context, narrow the question or ask for a change of direction…';
    el('compose').querySelector('button[type=submit]').textContent = 'Send steer';
    el('new-room').onclick = openCreate;
    el('create').onsubmit = submitCreate;
    el('mode').onchange = () => renderAgentOptions();
    el('more-rooms').onclick = () => { roomPages++; void refresh(); };
    el('more-agents').hidden = true;
    el('compose').onsubmit = async event => {
      event.preventDefault();
      const view = selected, content = el('message').value, recipient = el('recipient').value;
      if (!view?.room || !content.trim()) return;
      const ok = await change(alphaRoomPath(view.id) + '/steer', { recipientIds: recipient ? [recipient] : [], content }, view.room);
      if (ok && selected === view && el('message').value === content) el('message').value = '';
    };
    el('edit-brief').onclick = () => {
      el('brief-edit').value = selected?.room?.brief ?? ''; el('brief-edit').maxLength = status?.briefMaxBytes ?? 16384;
      el('brief-form').hidden = false; el('edit-brief').hidden = true; el('brief-edit').focus();
    };
    el('brief-discard').onclick = () => { el('brief-form').hidden = true; el('edit-brief').hidden = false; el('edit-brief').focus(); };
    el('brief-form').onsubmit = async event => {
      event.preventDefault();
      const view = selected, brief = el('brief-edit').value.trim();
      if (!view?.room || !status) return;
      if (!brief || utf8Bytes(brief) > status.briefMaxBytes) { notice('The brief must be 1 to ' + status.briefMaxBytes + ' UTF-8 bytes.'); return; }
      if (await change(alphaRoomPath(view.id) + '/brief', { brief }, view.room)) { el('brief-form').hidden = true; el('edit-brief').focus(); }
    };
    window.addEventListener('hashchange', () => { const id = location.hash.slice(1); if (validId(id)) select(id); else if (!id) showList(); });
  }
  function handOff() {
    handedOff = true; if (timer) clearInterval(timer);
    if (active) { withhold('invalidResponse'); return; } // The feature disappeared under a running dashboard: show nothing.
    for (const [target, key, handler] of parked) target[key] = handler;
    startV1();
  }

  const controller = { refresh, get selectedId() { return selected?.id ?? null; }, get active() { return active; }, get handedOff() { return handedOff; } };
  await refresh();
  if (!handedOff) timer = setInterval(() => { if (!document.hidden) void refresh(); }, interval);
  return controller;
}
