// Pure, XSS-safe DOM rendering helpers for the five C24 unified workspace surfaces:
// Collaborate, Engineering, Live, Memory (independent C29 mount slot), and Connect.
// Uses createElement + textContent exclusively; never uses HTML interpreters or inline handlers.

export const SURFACES = [
  { id: 'collaborate', label: 'Collaborate', defaultEnabled: true, defaultReason: 'Local loopback Rooms surface active.' },
  { id: 'engineering', label: 'Engineering', defaultEnabled: false, defaultReason: 'Engineering reports and decisions are off on this host.' },
  { id: 'live', label: 'Live', defaultEnabled: false, defaultReason: 'Live sessions are off on this host. They need an enrolled agent.' },
  { id: 'memory', label: 'Memory', defaultEnabled: false, defaultReason: 'Personal and project notes are off on this host.' },
  { id: 'connect', label: 'Connect', defaultEnabled: false, defaultReason: 'Remote access and external connectors are disabled by default; local loopback only.' }
];

export const VALID_SURFACE_IDS = new Set(SURFACES.map(s => s.id));

export function makeNode(tag, value = '', className = '') {
  const node = document.createElement(tag);
  if (value !== '') node.textContent = String(value);
  if (className) node.className = className;
  return node;
}

export function formatTokenCount(value, state) {
  if (state === 'unknown' || !Number.isSafeInteger(value)) return 'Unknown';
  if (state === 'partial') return `${value} reported · partial`;
  return String(value);
}

export function formatUsageSummary(usage) {
  if (!usage || typeof usage !== 'object') {
    return {
      stateLabel: 'Unknown',
      inputLabel: 'Unknown',
      outputLabel: 'Unknown',
      roomsLabel: 'Unknown',
      note: 'Usage telemetry is unavailable; unknown usage is never treated as zero.'
    };
  }
  const state = usage.state === 'measured' || usage.state === 'partial' ? usage.state : 'unknown';
  const stateLabel = state === 'measured' ? 'Measured' : state === 'partial' ? 'Partial (incomplete)' : 'Unknown';
  const roomsLabel = Number.isSafeInteger(usage.activeRooms) && Number.isSafeInteger(usage.maxRooms)
    ? `${usage.activeRooms} / ${usage.maxRooms}`
    : 'Unknown';
  return {
    stateLabel,
    inputLabel: formatTokenCount(usage.inputTokens, state),
    outputLabel: formatTokenCount(usage.outputTokens, state),
    roomsLabel,
    note: typeof usage.note === 'string' && usage.note ? usage.note : ''
  };
}

export function defaultOverview() {
  return {
    schemaVersion: 1,
    surfaces: SURFACES.map(s => ({ id: s.id, label: s.label, enabled: s.defaultEnabled, reason: s.defaultReason, consoleLink: null })),
    capabilities: [],
    enabledModes: ['roundtable'],
    agents: [],
    rooms: [],
    usage: {
      state: 'unknown',
      inputTokens: null,
      outputTokens: null,
      activeRooms: 0,
      maxRooms: 1,
      note: 'Workspace overview API not mounted; room-level telemetry stays on Collaborate.'
    },
    engineering: {
      enabled: false,
      disabledReason: SURFACES[1].defaultReason,
      artifacts: [],
      decisions: []
    },
    live: {
      enabled: false,
      disabledReason: SURFACES[2].defaultReason,
      activeSessions: 0,
      usage: { state: 'unknown', inputTokens: null, outputTokens: null, activeRooms: 0, maxRooms: 0, note: 'Live sessions disabled.' }
    },
    memory: {
      enabled: false,
      disabledReason: SURFACES[3].defaultReason,
      mountId: 'surface-memory-mount',
      componentMounted: false,
      ownerTrack: 'C29'
    },
    connect: {
      enabled: false,
      disabledReason: SURFACES[4].defaultReason,
      loopbackOnly: true,
      publicListenerAllowed: false,
      remoteAccessEnabled: false,
      boundOrigin: 'local loopback',
      requiredGates: [
        'Explicit operator opt-in and Windows-specific authorization design',
        'Mutual authentication and non-public listener verification',
        'Permission checks for every external connector'
      ],
      configuredConnectors: []
    }
  };
}

// interrupted: the host did not answer. It did not refuse, so what the operator is writing may be kept, out of sight.
export function unavailableOverview(reason = 'Workspace overview is unavailable; cached data is withheld until a fresh authenticated response arrives.', interrupted = false) {
  const base = defaultOverview();
  return {
    ...base,
    surfaces: SURFACES.map(s => ({
      id: s.id,
      label: s.label,
      enabled: s.id === 'collaborate',
      unread: true,
      reason,
      consoleLink: null
    })),
    usage: {
      state: 'unknown',
      inputTokens: null,
      outputTokens: null,
      activeRooms: null,
      maxRooms: null,
      note: reason
    },
    engineering: {
      enabled: false,
      disabledReason: reason,
      artifacts: [],
      decisions: []
    },
    live: {
      enabled: false,
      disabledReason: reason,
      activeSessions: 0,
      usage: { state: 'unknown', inputTokens: null, outputTokens: null, activeRooms: null, maxRooms: null, note: reason }
    },
    memory: {
      enabled: false,
      disabledReason: reason,
      mountId: 'surface-memory-mount',
      componentMounted: false,
      ownerTrack: 'C29',
      interrupted
    },
    connect: {
      ...base.connect,
      enabled: false,
      disabledReason: reason
    }
  };
}

// A tab is offered only for a surface the host has switched on. A link can still open one that is off: it then shows its tab
// and why it is off. While the overview cannot be read, the tabs already on the page stay. With one tab there is no choice to show.
export function renderSurfaceTabs(container, overview, activeId, onSelect) {
  const surfaceList = Array.isArray(overview?.surfaces) ? overview.surfaces : [];
  const descriptors = new Map(surfaceList.filter(s => s && typeof s === 'object').map(s => [s.id, s]));
  const existing = SURFACES.map(meta => container.querySelector?.(`#tab-${meta.id}`) ?? null);
  const reuse = existing.every(Boolean) && container.children?.length === SURFACES.length;

  const buttons = SURFACES.map((meta, idx) => {
    const info = descriptors.get(meta.id);
    const enabled = info ? Boolean(info.enabled) : meta.defaultEnabled;
    const selected = activeId === meta.id;
    let btn = reuse ? existing[idx] : null;
    if (!btn) {
      btn = makeNode('button', '', 'surface-tab');
      btn.type = 'button';
      btn.id = `tab-${meta.id}`;
      btn.setAttribute('role', 'tab');
      btn.setAttribute('aria-controls', `panel-${meta.id}`);
      btn.dataset.surface = meta.id;
      btn.append(makeNode('span', meta.label));
      btn.addEventListener('click', () => onSelect(meta.id));
      btn.addEventListener('keydown', event => {
        const shown = SURFACES.filter(s => container.querySelector(`#tab-${s.id}`)?.hidden === false);
        const currentIdx = shown.findIndex(s => s.id === meta.id);
        let next = -1;
        if (event.key === 'ArrowRight' || event.key === 'ArrowDown') next = (currentIdx + 1) % shown.length;
        else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') next = (currentIdx - 1 + shown.length) % shown.length;
        else if (event.key === 'Home') next = 0;
        else if (event.key === 'End') next = shown.length - 1;
        if (next >= 0) {
          event.preventDefault();
          const nextId = shown[next].id;
          onSelect(nextId);
          container.querySelector(`#tab-${nextId}`)?.focus();
        }
      });
    }
    const hidden = !(enabled || selected || meta.id === 'collaborate' || (info?.unread && reuse && !btn.hidden));
    if (btn.hidden !== hidden) btn.hidden = hidden;
    const selStr = String(selected);
    if (btn.getAttribute?.('aria-selected') !== selStr) btn.setAttribute('aria-selected', selStr);
    const desiredTabIndex = selected ? 0 : -1;
    if (btn.tabIndex !== desiredTabIndex) btn.tabIndex = desiredTabIndex;
    const enStr = String(enabled);
    if (btn.dataset.enabled !== enStr) btn.dataset.enabled = enStr;
    const badge = btn.querySelector?.('.tab-badge') ?? null;
    if (!enabled && !badge) btn.append(makeNode('span', 'Disabled', 'tab-badge'));
    else if (enabled && badge) badge.remove();
    return btn;
  });
  if (!reuse) container.replaceChildren(...buttons);
  container.hidden = buttons.filter(b => !b.hidden).length < 2;
}

function renderDisabledBanner(title, reason, extraLines = []) {
  const box = makeNode('section', '', 'surface-card surface-disabled');
  box.setAttribute('aria-label', `${title} disabled status`);
  const head = makeNode('div', '', 'card-head');
  head.append(makeNode('h2', title), makeNode('span', 'Feature disabled', 'pill pill-muted'));
  box.append(head, makeNode('p', reason, 'placeholder'));
  if (extraLines.length) {
    const list = makeNode('ul', '', 'plain-list');
    for (const line of extraLines) list.append(makeNode('li', line));
    box.append(list);
  }
  return box;
}

function normalizeWorkspaceRooms(rooms) {
  if (!Array.isArray(rooms)) return [];
  return rooms
    .filter(r => r && typeof r === 'object')
    .map(r => ({
      roomId: typeof r.roomId === 'string' ? r.roomId : '',
      title: typeof r.title === 'string' && r.title ? r.title : 'Untitled room',
      mode: typeof r.mode === 'string' && r.mode ? r.mode : 'roundtable',
      state: typeof r.state === 'string' && r.state ? r.state : 'unknown',
      completedRounds: Number.isSafeInteger(r.completedRounds) ? r.completedRounds : null,
      maxRounds: Number.isSafeInteger(r.maxRounds) ? r.maxRounds : null,
      completedTurns: Number.isSafeInteger(r.completedTurns) ? r.completedTurns : null,
      maxTurns: Number.isSafeInteger(r.maxTurns) ? r.maxTurns : null,
      artifactCount: Number.isSafeInteger(r.artifactCount) ? r.artifactCount : null,
      unresolvedDisagreements: Number.isSafeInteger(r.unresolvedDisagreements) ? r.unresolvedDisagreements : null
    }));
}

function formatBoundPair(completed, max) {
  if (completed === null || max === null) return 'Unknown';
  return `${completed}/${max}`;
}

export function renderCollaborateSummary(container, overview) {
  if (!container) return;
  const usage = formatUsageSummary(overview?.usage);
  const modes = Array.isArray(overview?.enabledModes) && overview.enabledModes.length ? overview.enabledModes : ['roundtable'];
  const agents = Array.isArray(overview?.agents) ? overview.agents : [];
  const rooms = normalizeWorkspaceRooms(overview?.rooms);
  const stamp = JSON.stringify([usage, modes, agents.length, rooms]);
  if (container.dataset?.renderStamp === stamp) return;

  const card = makeNode('section', '', 'surface-card');
  card.setAttribute('aria-label', 'Workspace status');
  const head = makeNode('div', '', 'card-head');
  head.append(makeNode('h2', 'Workspace summary'), makeNode('span', usage.stateLabel, 'pill'));
  card.append(head);

  const dl = makeNode('dl', '', 'compact-dl');
  const rows = [
    ['Room creation', 'Roundtable (v1)'],
    ['Host strategies', modes.join(', ')],
    ['Registered agents', String(agents.length)],
    ['Usage state', usage.stateLabel],
    ['Input tokens', usage.inputLabel],
    ['Output tokens', usage.outputLabel],
    ['Active rooms', usage.roomsLabel]
  ];
  for (const [k, v] of rows) dl.append(makeNode('dt', k), makeNode('dd', v));
  card.append(dl);

  if (rooms.length > 0) {
    card.append(makeNode('h3', 'Workspace rooms', 'workspace-rooms-heading'));
    const roomList = makeNode('ul', '', 'plain-list workspace-rooms');
    roomList.setAttribute('aria-label', 'Workspace rooms');
    for (const r of rooms) {
      const li = makeNode('li', '', 'workspace-room-row');
      if (r.roomId) li.dataset.roomId = r.roomId;
      const parts = [
        `ID ${r.roomId || 'Unknown'}`,
        r.state,
        r.mode,
        `Rounds ${formatBoundPair(r.completedRounds, r.maxRounds)}`,
        `Turns ${formatBoundPair(r.completedTurns, r.maxTurns)}`
      ];
      if (r.artifactCount !== null) parts.push(`Artifacts ${r.artifactCount}`);
      if (r.unresolvedDisagreements !== null) parts.push(`Disagreements ${r.unresolvedDisagreements}`);
      li.append(makeNode('strong', r.title), makeNode('small', parts.join(' · ')));
      roomList.append(li);
    }
    card.append(roomList);
  }

  if (usage.note) card.append(makeNode('p', usage.note, 'placeholder'));
  container.replaceChildren(card);
  if (container.dataset) container.dataset.renderStamp = stamp;
}

export function renderEngineeringPanel(container, overview, onDecision, decisionPending = false) {
  const eng = overview?.engineering;
  const stamp = JSON.stringify([eng ?? null, Boolean(decisionPending)]);
  if (container.dataset?.renderStamp === stamp) return;

  const active = typeof document !== 'undefined' ? document.activeElement : null;
  const focusedDecision = active && container.contains?.(active) && active.dataset?.decisionId && active.dataset?.action
    ? { decisionId: active.dataset.decisionId, action: active.dataset.action }
    : null;

  if (!eng?.enabled) {
    container.replaceChildren(renderDisabledBanner(
      'Engineering workflow',
      eng?.disabledReason || SURFACES[1].defaultReason,
      ['No automated build, review, or merge actions are available while this surface is disabled.']
    ));
    if (container.dataset) container.dataset.renderStamp = stamp;
    return;
  }

  const grid = makeNode('div', '', 'surface-grid');

  const artCard = makeNode('section', '', 'surface-card');
  artCard.append(makeNode('h2', 'Artifacts'));
  const artList = makeNode('ul', '', 'plain-list');
  const artifacts = Array.isArray(eng.artifacts) ? eng.artifacts : [];
  if (!artifacts.length) {
    artList.append(makeNode('li', eng.disabledReason || 'No scoped artifacts recorded yet.'));
  } else {
    for (const a of artifacts) {
      const li = makeNode('li', '');
      li.append(makeNode('strong', a.title), makeNode('small', `${a.scope} · digest ${a.contentDigest} · ${a.exportApproved ? 'Export approved' : 'Local only'}`));
      artList.append(li);
    }
  }
  artCard.append(artList);

  const decCard = makeNode('section', '', 'surface-card');
  decCard.append(makeNode('h2', 'Pending decisions'));
  const decList = makeNode('ul', '', 'plain-list');
  const decisions = Array.isArray(eng.decisions) ? eng.decisions : [];
  let refocusTarget = null;
  if (!decisions.length) {
    decList.append(makeNode('li', 'No pending engineering decisions.'));
  } else {
    for (const d of decisions) {
      const li = makeNode('li', '', 'decision-row');
      const info = makeNode('div', '');
      info.append(makeNode('strong', d.title), makeNode('small', `Digest ${d.digest} · ${d.status}`));
      li.append(info);
      if (d.actionAllowed && d.status === 'pending' && typeof onDecision === 'function') {
        const actions = makeNode('div', '', 'actions');
        const approve = makeNode('button', 'Approve', 'primary');
        approve.type = 'button';
        approve.disabled = Boolean(decisionPending);
        approve.dataset.decisionId = d.decisionId;
        approve.dataset.action = 'approve';
        approve.addEventListener('click', () => onDecision(d.decisionId, 'approve'));
        if (focusedDecision && focusedDecision.decisionId === d.decisionId && focusedDecision.action === 'approve') refocusTarget = approve;
        const reject = makeNode('button', 'Reject');
        reject.type = 'button';
        reject.disabled = Boolean(decisionPending);
        reject.dataset.decisionId = d.decisionId;
        reject.dataset.action = 'reject';
        reject.addEventListener('click', () => onDecision(d.decisionId, 'reject'));
        if (focusedDecision && focusedDecision.decisionId === d.decisionId && focusedDecision.action === 'reject') refocusTarget = reject;
        actions.append(approve, reject);
        li.append(actions);
      }
      decList.append(li);
    }
  }
  decCard.append(decList);

  grid.append(artCard, decCard);
  container.replaceChildren(grid);
  if (container.dataset) container.dataset.renderStamp = stamp;
  if (refocusTarget && !refocusTarget.disabled) refocusTarget.focus({ preventScroll: true });
}

export function renderLivePanel(container, overview) {
  const live = overview?.live;
  const usage = formatUsageSummary(live?.usage);
  if (!live?.enabled) {
    container.replaceChildren(renderDisabledBanner(
      'Live interactive sessions',
      live?.disabledReason || SURFACES[2].defaultReason,
      [
        `Session usage telemetry: ${usage.stateLabel} (input: ${usage.inputLabel}, output: ${usage.outputLabel})`,
        'Live sessions stay off until the owner enrols an agent for them.'
      ]
    ));
    return;
  }

  const card = makeNode('section', '', 'surface-card');
  const head = makeNode('div', '', 'card-head');
  head.append(makeNode('h2', 'Live interactive sessions'), makeNode('span', `${live.activeSessions} active`, 'pill'));
  card.append(head);
  const dl = makeNode('dl', '', 'compact-dl');
  dl.append(
    makeNode('dt', 'Usage state'), makeNode('dd', usage.stateLabel),
    makeNode('dt', 'Input tokens'), makeNode('dd', usage.inputLabel),
    makeNode('dt', 'Output tokens'), makeNode('dd', usage.outputLabel)
  );
  card.append(dl);
  if (usage.note) card.append(makeNode('p', usage.note, 'placeholder'));
  container.replaceChildren(card);
}

/**
 * Maintains a persistent single-instance mount container for C29 (Features/Memory/**) inside #panel-memory.
 * Never replaces the mount element on unrelated tab switches or refreshes; mounts once on enable,
 * calls update() while enabled, hides it while the overview cannot be read, and calls unmount() when disabled, refused or
 * unregistered.
 */
export function syncMemoryPanel(container, overview, lifecycle) {
  const mem = overview?.memory;
  const mountId = mem?.mountId || 'surface-memory-mount';
  const ownerTrack = mem?.ownerTrack || 'C29';

  let bannerHost = container.querySelector('[data-memory-banner-host]');
  let slot = container.querySelector('[data-memory-mount-slot]');
  if (!bannerHost || !slot) {
    bannerHost = makeNode('div', '');
    bannerHost.dataset.memoryBannerHost = '1';
    slot = makeNode('div', '', 'memory-mount-slot');
    slot.dataset.memoryMountSlot = '1';
    container.replaceChildren(bannerHost, slot);
  }
  if (slot.id !== mountId) slot.id = mountId;
  slot.dataset.ownerTrack = ownerTrack;

  const component = lifecycle.component;
  const shouldBeMounted = Boolean(mem?.enabled && component);

  if (shouldBeMounted) {
    bannerHost.hidden = true;
    slot.hidden = false;
    if (!lifecycle.mounted || lifecycle.mountedComponent !== component) {
      unmountMemoryLifecycle(slot, lifecycle);
      lifecycle.mounted = true;
      lifecycle.mountedComponent = component;
      const cleanup = typeof component === 'function'
        ? component(slot, mem)
        : component.mount?.(slot, mem);
      lifecycle.cleanup = typeof cleanup === 'function' ? cleanup : null;
    } else if (typeof component === 'object' && typeof component.update === 'function') {
      component.update(slot, mem);
    }
    return;
  }

  // A lost connection hides the notes but keeps the component, so an unsaved note and the key of an unanswered write
  // survive it. A refusal or a disabled feature ends it.
  if (!(mem?.interrupted && lifecycle.mounted && lifecycle.mountedComponent === component)) unmountMemoryLifecycle(slot, lifecycle);
  slot.hidden = true;
  bannerHost.hidden = false;
  bannerHost.replaceChildren(renderDisabledBanner(
    'Personal & project memory',
    mem?.disabledReason || SURFACES[3].defaultReason,
    ['No note is read or saved while this is off.']
  ));
}

export function unmountMemoryLifecycle(slot, lifecycle) {
  if (!lifecycle.mounted) return;
  try {
    if (typeof lifecycle.cleanup === 'function') {
      lifecycle.cleanup();
    } else if (lifecycle.mountedComponent && typeof lifecycle.mountedComponent === 'object' && typeof lifecycle.mountedComponent.unmount === 'function') {
      lifecycle.mountedComponent.unmount(slot);
    }
  } finally {
    lifecycle.mounted = false;
    lifecycle.mountedComponent = null;
    lifecycle.cleanup = null;
    if (slot) slot.replaceChildren();
  }
}

export function renderConnectPanel(container, overview) {
  const conn = overview?.connect;
  const gates = Array.isArray(conn?.requiredGates) ? conn.requiredGates : defaultOverview().connect.requiredGates;
  const connectors = Array.isArray(conn?.configuredConnectors) ? conn.configuredConnectors : [];

  const card = makeNode('section', '', 'surface-card');
  const head = makeNode('div', '', 'card-head');
  head.append(
    makeNode('h2', 'Remote access & connectors'),
    makeNode('span', conn?.enabled ? 'Opt-in active' : 'Loopback only · Disabled', conn?.enabled ? 'pill' : 'pill pill-muted')
  );
  card.append(head);
  card.append(makeNode('p', conn?.disabledReason || SURFACES[4].defaultReason, 'placeholder'));

  const dl = makeNode('dl', '', 'compact-dl');
  dl.append(
    makeNode('dt', 'Listener boundary'), makeNode('dd', conn?.loopbackOnly !== false ? 'Local loopback only (no public listener)' : 'Custom'),
    makeNode('dt', 'Remote access'), makeNode('dd', conn?.remoteAccessEnabled ? 'Opt-in enabled' : 'Disabled'),
    makeNode('dt', 'Public listener'), makeNode('dd', conn?.publicListenerAllowed ? 'Allowed' : 'Refused'),
    makeNode('dt', 'Configured connectors'), makeNode('dd', connectors.length ? connectors.join(', ') : 'None')
  );
  card.append(dl);

  card.append(makeNode('h3', 'Required gates before opt-in activation'));
  const gateList = makeNode('ul', '', 'plain-list');
  for (const gate of gates) gateList.append(makeNode('li', gate));
  card.append(gateList);

  container.replaceChildren(card);
}
