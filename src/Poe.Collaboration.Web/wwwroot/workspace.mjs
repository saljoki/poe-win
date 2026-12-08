// C24 unified workspace controller.
// Mounts five accessible surfaces (Collaborate, Engineering, Live, Memory, Connect) on top of the
// existing local Rooms UI while preserving all v1 routes, deep links (#<room-uuid>), and defaults.

import { ApiError, prefix, request, validId } from './api.mjs';
import {
  SURFACES,
  VALID_SURFACE_IDS,
  defaultOverview,
  renderCollaborateSummary,
  renderConnectPanel,
  renderEngineeringPanel,
  renderLivePanel,
  renderSurfaceTabs,
  syncMemoryPanel
} from './surfaces.mjs';

let activeInstance = null;
let registeredMemoryComponent = null;

/**
 * Returns the live running workspace instance for this page, if initialized.
 */
export function getWorkspaceInstance() {
  return activeInstance;
}

/**
 * Single-instance registration entry point for C29 (Features/Memory/**).
 * May be called before or after initWorkspace(); returns an unregister function.
 * Component may be `{ mount(el, state), update?(el, state), unmount?(el) }` or `(el, state) => cleanupFn`.
 */
export function registerMemoryFeature(component) {
  if (typeof component !== 'function' && (!component || typeof component.mount !== 'function')) {
    throw new TypeError('Memory feature component must be a mount function or an object with a mount() method.');
  }
  registeredMemoryComponent = component;
  activeInstance?.syncMemory();
  return () => {
    if (registeredMemoryComponent === component) {
      registeredMemoryComponent = null;
      activeInstance?.syncMemory();
    }
  };
}

export function parseSurfaceFromHash(hash) {
  const raw = typeof hash === 'string' ? hash.replace(/^#/, '') : '';
  if (raw.startsWith('surface=')) {
    const id = raw.slice('surface='.length).toLowerCase();
    if (VALID_SURFACE_IDS.has(id)) return id;
  }
  return 'collaborate';
}

export function hasExplicitSurfaceHash(hash) {
  const raw = typeof hash === 'string' ? hash.replace(/^#/, '') : '';
  if (!raw.startsWith('surface=')) return false;
  return VALID_SURFACE_IDS.has(raw.slice('surface='.length).toLowerCase());
}

/**
 * Keeps the v1 room-creation mode selector strictly Roundtable-only until a separately negotiated
 * v2 create endpoint is available, so the dialog never advertises choices POST /rooms cannot perform.
 */
export function syncModeOptions(selectEl) {
  if (!selectEl) return;
  const existing = [...selectEl.options].map(o => o.value);
  if (existing.length === 1 && existing[0] === 'roundtable') return;
  selectEl.replaceChildren(new Option('Roundtable', 'roundtable'));
  selectEl.value = 'roundtable';
}

export async function fetchWorkspaceOverview(fetcher = fetch) {
  const response = await fetcher(prefix + '/workspace', {
    credentials: 'same-origin',
    cache: 'no-store',
    redirect: 'error',
    headers: { Accept: 'application/json' }
  });
  if (response.status === 404) return null;
  let envelope;
  try { envelope = await response.json(); } catch { throw new ApiError('invalidResponse'); }
  if (envelope?.schemaVersion !== 1 || !envelope.data) throw new ApiError('invalidResponse');
  if (!response.ok) throw new ApiError(envelope.data.code);
  return envelope.data;
}

const TERMINAL_DECISION_STATUSES = new Set(['approved', 'rejected', 'expired', 'cancelled', 'superseded']);

function isTerminalDecisionStatus(status) {
  return typeof status === 'string' && TERMINAL_DECISION_STATUSES.has(status);
}

export async function submitWorkspaceDecision(decisionId, action, fetcher = fetch, idempotencyKey = crypto.randomUUID()) {
  if (!validId(decisionId) || (action !== 'approve' && action !== 'reject') || !validId(idempotencyKey))
    throw new ApiError('invalidInput');
  const result = await request(`/workspace/decisions/${decisionId}`, {
    idempotencyKey,
    action
  }, fetcher);
  if (!result || result.decisionId !== decisionId || !isTerminalDecisionStatus(result.status)) {
    throw new ApiError('invalidResponse');
  }
  return result;
}

/**
 * Retains one idempotency key per unresolved (decisionId, action) attempt, preserves settled
 * decision receipts (whether from POST or observed in an overview) across stale overview reads,
 * blocks concurrent duplicate submissions, and reconciles settled/removed decisions against refreshed overviews.
 */
export class DecisionAttemptTracker {
  constructor(fetcher = fetch) {
    this.fetcher = fetcher;
    this.attempts = new Map();
    this.settled = new Map();
    this.pending = false;
  }

  reconcile(overview) {
    const decisions = Array.isArray(overview?.engineering?.decisions) ? overview.engineering.decisions : [];
    for (const d of decisions) {
      if (d && validId(d.decisionId) && isTerminalDecisionStatus(d.status) && !d.actionAllowed && !this.settled.has(d.decisionId)) {
        this.settled.set(d.decisionId, { decisionId: d.decisionId, status: d.status, reason: 'overviewReconciled' });
      }
    }
    // Only drop unresolved attempts after positively observing settlement; temporary omission or read-only status
    // does not prove settlement and must retain the original idempotencyKey for retry.
    for (const [sig, entry] of this.attempts) {
      if (this.settled.has(entry.decisionId)) this.attempts.delete(sig);
    }
  }

  applyToOverview(overview) {
    const decisions = overview?.engineering?.decisions;
    if (!Array.isArray(decisions) || !decisions.length || !this.settled.size) return overview;
    let changed = false;
    const merged = decisions.map(d => {
      const receipt = d && this.settled.get(d.decisionId);
      if (!receipt || (d.status !== 'pending' && !d.actionAllowed)) return d;
      changed = true;
      return { ...d, status: receipt.status, actionAllowed: false };
    });
    if (!changed) return overview;
    return { ...overview, engineering: { ...overview.engineering, decisions: merged } };
  }

  async submit(decisionId, action, onStateChange = null) {
    if (this.pending) return { skipped: true };
    if (!validId(decisionId) || (action !== 'approve' && action !== 'reject'))
      throw new ApiError('invalidInput');
    if (this.settled.has(decisionId)) return { skipped: true, result: this.settled.get(decisionId) };
    const sig = `${decisionId}:${action}`;
    let entry = this.attempts.get(sig);
    if (!entry) {
      entry = { decisionId, action, idempotencyKey: crypto.randomUUID() };
      this.attempts.set(sig, entry);
    }
    this.pending = true;
    onStateChange?.();
    try {
      const result = await submitWorkspaceDecision(decisionId, action, this.fetcher, entry.idempotencyKey);
      if (!result || result.decisionId !== decisionId || !isTerminalDecisionStatus(result.status)) {
        throw new ApiError('invalidResponse');
      }
      for (const [k, v] of this.attempts) {
        if (v.decisionId === decisionId) this.attempts.delete(k);
      }
      this.settled.set(decisionId, result);
      return { skipped: false, result };
    } catch (error) {
      // Retain the exact idempotency key on ambiguous/invalid/transport failures so retry does not create a second operation.
      if (error instanceof ApiError && !['invalidResponse', 'unavailable'].includes(error.code)) {
        this.attempts.delete(sig);
      }
      throw error;
    } finally {
      this.pending = false;
      onStateChange?.();
    }
  }
}

export function initWorkspace(options = {}) {
  const navEl = document.getElementById('workspace-tabs');
  if (!navEl) return null;

  const panels = new Map(SURFACES.map(s => [s.id, document.getElementById(`panel-${s.id}`)]));
  const breadcrumb = document.getElementById('surface-crumb');
  const collabSummary = document.getElementById('workspace-summary');
  const modeSelect = document.getElementById('mode');
  const noticeEl = document.getElementById('notice');
  const getSelectedRoomId = typeof options.getSelectedRoomId === 'function' ? options.getSelectedRoomId : () => null;

  let overview = defaultOverview();
  let activeSurface = parseSurfaceFromHash(location.hash);
  let refreshing = false;
  const decisionTracker = new DecisionAttemptTracker();
  const memoryLifecycle = {
    get component() { return registeredMemoryComponent; },
    mounted: false,
    mountedComponent: null,
    cleanup: null
  };

  if (typeof options.memoryMount === 'function') {
    registeredMemoryComponent = options.memoryMount;
  }

  function showNotice(message) {
    if (!noticeEl) return;
    noticeEl.textContent = message;
    noticeEl.hidden = !message;
  }

  function syncMemory() {
    if (panels.get('memory')) syncMemoryPanel(panels.get('memory'), overview, memoryLifecycle);
  }

  function renderEngineering() {
    if (panels.get('engineering'))
      renderEngineeringPanel(panels.get('engineering'), decisionTracker.applyToOverview(overview), handleDecision, decisionTracker.pending);
  }

  async function handleDecision(decisionId, action) {
    try {
      const outcome = await decisionTracker.submit(decisionId, action, renderEngineering);
      if (outcome.skipped) return;
      showNotice('');
      await refreshOverview();
    } catch (error) {
      showNotice(error instanceof ApiError ? error.message : 'Unable to submit workspace decision. Refreshing status.');
      // Reconcile state after an ambiguous or dropped response.
      await refreshOverview();
    }
  }

  function render() {
    renderSurfaceTabs(navEl, overview, activeSurface, selectSurface);
    for (const [id, panel] of panels) {
      if (!panel) continue;
      panel.hidden = id !== activeSurface;
    }
    const meta = SURFACES.find(s => s.id === activeSurface) ?? SURFACES[0];
    if (breadcrumb) breadcrumb.textContent = meta.label;
    syncModeOptions(modeSelect);
    renderCollaborateSummary(collabSummary, overview);
    renderEngineering();
    if (panels.get('live')) renderLivePanel(panels.get('live'), overview);
    syncMemory();
    if (panels.get('connect')) renderConnectPanel(panels.get('connect'), overview);
  }

  function selectSurface(surfaceId, updateHash = true) {
    if (!VALID_SURFACE_IDS.has(surfaceId)) return;
    activeSurface = surfaceId;
    if (updateHash) {
      if (surfaceId === 'collaborate') {
        const roomId = getSelectedRoomId();
        if (validId(roomId)) {
          history.replaceState(null, '', location.pathname + location.search + `#${roomId}`);
        } else if (location.hash.startsWith('#surface=')) {
          history.replaceState(null, '', location.pathname + location.search);
        }
      } else {
        history.replaceState(null, '', location.pathname + location.search + `#surface=${surfaceId}`);
      }
    }
    render();
  }

  async function refreshOverview() {
    if (refreshing) return;
    refreshing = true;
    try {
      const loaded = await fetchWorkspaceOverview();
      const nextOverview = loaded ?? defaultOverview();
      decisionTracker.reconcile(nextOverview);
      overview = decisionTracker.applyToOverview(nextOverview);
    } catch {
      // Keep last known overview on transient network errors rather than wiping active state.
    } finally {
      refreshing = false;
    }
    render();
  }

  window.addEventListener('hashchange', () => {
    const raw = location.hash.slice(1);
    if (validId(raw)) selectSurface('collaborate', false);
    else selectSurface(parseSurfaceFromHash(location.hash), false);
  });

  const instance = {
    getActiveSurface: () => activeSurface,
    selectSurface,
    refreshOverview,
    syncMemory,
    registerMemoryFeature
  };
  activeInstance = instance;

  render();
  void refreshOverview();
  return instance;
}
