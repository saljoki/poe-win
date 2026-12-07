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
  renderMemoryPanel,
  renderSurfaceTabs
} from './surfaces.mjs';

const MODE_LABELS = {
  roundtable: 'Roundtable',
  debate: 'Debate',
  'lead-specialists': 'Lead-Specialists',
  research: 'Research',
  'red-team': 'Red-Team'
};

export function parseSurfaceFromHash(hash) {
  const raw = typeof hash === 'string' ? hash.replace(/^#/, '') : '';
  if (raw.startsWith('surface=')) {
    const id = raw.slice('surface='.length).toLowerCase();
    if (VALID_SURFACE_IDS.has(id)) return id;
  }
  return 'collaborate';
}

export function syncModeOptions(selectEl, overview) {
  if (!selectEl) return;
  const caps = Array.isArray(overview?.capabilities) ? overview.capabilities : [];
  const enabled = Array.isArray(overview?.enabledModes) ? overview.enabledModes : ['roundtable'];
  const allowed = caps.includes('rooms.strategies')
    ? enabled.filter(code => Object.hasOwn(MODE_LABELS, code))
    : ['roundtable'];
  const effective = allowed.length ? allowed : ['roundtable'];
  const current = selectEl.value;
  const existing = [...selectEl.options].map(o => o.value);
  if (existing.length === effective.length && existing.every((v, i) => v === effective[i])) return;
  selectEl.replaceChildren(...effective.map(code => new Option(MODE_LABELS[code], code)));
  if (effective.includes(current)) selectEl.value = current;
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

export async function submitWorkspaceDecision(decisionId, action, fetcher = fetch) {
  if (!validId(decisionId) || (action !== 'approve' && action !== 'reject'))
    throw new ApiError('invalidInput');
  return request(`/workspace/decisions/${decisionId}`, {
    idempotencyKey: crypto.randomUUID(),
    action
  }, fetcher);
}

export function initWorkspace(options = {}) {
  const navEl = document.getElementById('workspace-tabs');
  if (!navEl) return null;

  const panels = new Map(SURFACES.map(s => [s.id, document.getElementById(`panel-${s.id}`)]));
  const breadcrumb = document.getElementById('surface-crumb');
  const collabSummary = document.getElementById('workspace-summary');
  const modeSelect = document.getElementById('mode');
  const noticeEl = document.getElementById('notice');

  let overview = defaultOverview();
  let activeSurface = parseSurfaceFromHash(location.hash);
  let memoryMount = typeof options.memoryMount === 'function' ? options.memoryMount : null;

  function showNotice(message) {
    if (!noticeEl) return;
    noticeEl.textContent = message;
    noticeEl.hidden = !message;
  }

  async function handleDecision(decisionId, action) {
    try {
      await submitWorkspaceDecision(decisionId, action);
      showNotice('');
      await refreshOverview();
    } catch (error) {
      showNotice(error instanceof ApiError ? error.message : 'Unable to submit workspace decision.');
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
    syncModeOptions(modeSelect, overview);
    renderCollaborateSummary(collabSummary, overview);
    if (panels.get('engineering')) renderEngineeringPanel(panels.get('engineering'), overview, handleDecision);
    if (panels.get('live')) renderLivePanel(panels.get('live'), overview);
    if (panels.get('memory')) renderMemoryPanel(panels.get('memory'), overview, memoryMount);
    if (panels.get('connect')) renderConnectPanel(panels.get('connect'), overview);
  }

  function selectSurface(surfaceId, updateHash = true) {
    if (!VALID_SURFACE_IDS.has(surfaceId)) return;
    activeSurface = surfaceId;
    if (updateHash) {
      if (surfaceId === 'collaborate') {
        if (location.hash.startsWith('#surface='))
          history.replaceState(null, '', location.pathname + location.search);
      } else {
        history.replaceState(null, '', `#surface=${surfaceId}`);
      }
    }
    render();
  }

  async function refreshOverview() {
    try {
      const loaded = await fetchWorkspaceOverview();
      overview = loaded ?? defaultOverview();
    } catch {
      overview = defaultOverview();
    }
    render();
  }

  window.addEventListener('hashchange', () => {
    const raw = location.hash.slice(1);
    if (validId(raw)) selectSurface('collaborate', false);
    else selectSurface(parseSurfaceFromHash(location.hash), false);
  });

  render();
  void refreshOverview();

  return {
    selectSurface,
    refreshOverview,
    registerMemoryMount(fn) {
      if (typeof fn === 'function') {
        memoryMount = fn;
        render();
      }
    }
  };
}
